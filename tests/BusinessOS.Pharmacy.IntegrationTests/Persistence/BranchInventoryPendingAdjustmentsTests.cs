using System.Security.Cryptography;
using System.Text;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Infrastructure;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Persistence;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Inventory;
using BusinessOS.Pharmacy.Domain.Authentication;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class BranchInventoryPendingAdjustmentsTests
{
    [Fact]
    public async Task Branch_pending_acceptance_is_exact_and_retains_the_original_row()
    {
        var root = Path.Combine(Path.GetTempPath(), "darmaltoon-pending-fixture", Guid.NewGuid().ToString("N"));
        string? fixtureConnection = null;
        try
        {
            var services = new ServiceCollection();
            services.AddBusinessOSInfrastructure(new ApplicationPaths(root));
            services.AddSingleton<IPermissionAuthorizer>(new AllowAllPermissionAuthorizer());
            services.AddSingleton<IUserSessionService>(new TestUserSessionService());
            services.AddBusinessOSPersistence();
            await using var provider = services.BuildServiceProvider();
            var identity = await provider.GetRequiredService<ILocalDatabaseInitializer>().InitializeAsync("tenant-a");
            var factory = provider.GetRequiredService<IDbContextFactory<PharmacyDbContext>>();
            var inventory = provider.GetRequiredService<IInventoryService>();
            await inventory.EnsureDefaultsAsync();
            var references = await inventory.GetReferenceDataAsync();
            var branch = Assert.Single(references.Branches).Id;
            var location = Assert.Single(references.Locations).Id;
            await using (var db = await factory.CreateDbContextAsync())
            {
                fixtureConnection = db.Database.GetDbConnection().ConnectionString;
                await db.Database.ExecuteSqlRawAsync("""
                    CREATE TABLE branch_inventory_pending_adjustments (
                      idempotency_key TEXT PRIMARY KEY, tenant_id TEXT NOT NULL, branch_id TEXT NOT NULL,
                      stock_location_id TEXT NOT NULL, user_id TEXT NOT NULL, payload TEXT NOT NULL);
                    """);
                const string payload = "{\"local_id\":\"adjustment\"}";
                await db.Database.ExecuteSqlInterpolatedAsync($$"""
                    INSERT INTO branch_inventory_pending_adjustments VALUES
                      ('test-1', 'tenant-a', {{branch}}, {{location}}, 'staff-a', {{payload}}),
                      ('test-2', 'tenant-b', {{branch}}, {{location}}, 'staff-a', ''),
                      ('test-3', 'tenant-a', {{branch}}, {{location}}, 'staff-b', ''),
                      ('test-4', 'tenant-a', 'branch-b', {{location}}, 'staff-a', ''),
                      ('test-5', 'tenant-a', {{branch}}, 'location-b', 'staff-a', '');
                    """);
            }
            var originalScope = new BranchInventoryWriteScope("staff-a", new BranchReadScope(
                "tenant-a", branch, identity.DatabaseInstanceId, Guid.NewGuid(),
                new HashSet<string>(StringComparer.Ordinal) { location }));
            var gate = new Gate(originalScope);
            var verifier = new Verifier();
            var queue = new BranchInventoryPendingAdjustments(factory, gate, verifier);
            var item = Assert.Single(await queue.ReadAsync(location, 10));
            Assert.Equal("test-1", item.IdempotencyKey);
            Assert.True(item.RequiresExactServerBatchMapping);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queue.ReadAsync("location-b", 10));

            // Older rows have no verifiable history. Never invent authorization for them.
            Assert.Null(await queue.ReadProtectedStagingEvidenceAsync(item));
            byte[] opaque = [14, 98, 21];
            await using (var db = await factory.CreateDbContextAsync())
            {
                await db.Database.ExecuteSqlRawAsync("""
                    CREATE TABLE branch_inventory_adjustment_staging_evidence (
                      idempotency_key TEXT PRIMARY KEY, original_payload_sha256 TEXT NOT NULL,
                      protected_evidence BLOB NOT NULL);
                    """);
                await db.Database.ExecuteSqlInterpolatedAsync($$"""
                    INSERT INTO branch_inventory_adjustment_staging_evidence VALUES
                      ({{item.IdempotencyKey}}, {{item.PayloadSha256}}, {{opaque}});
                    """);
            }
            Assert.Equal(opaque, Assert.IsType<byte[]>(await queue.ReadProtectedStagingEvidenceAsync(item)));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                queue.ReadProtectedStagingEvidenceAsync(item with { DatabaseInstanceId = Guid.NewGuid() }));
            var substituted = "{\"local_id\":\"changed\"}";
            var substitutedDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(substituted)));
            Assert.Null(await queue.ReadProtectedStagingEvidenceAsync(item with
            {
                Payload = substituted,
                PayloadSha256 = substitutedDigest,
            }));
            gate.BeforeCommit = () => gate.Scope = originalScope with
            {
                Branch = originalScope.Branch with { AccessStamp = Guid.NewGuid() },
            };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queue.ReadProtectedStagingEvidenceAsync(item));
            gate.BeforeCommit = null;
            gate.Scope = originalScope;

            verifier.Response = new(item.TenantId, item.DatabaseInstanceId, item.UserId, item.BranchId,
                item.StockLocationId, item.IdempotencyKey, item.PayloadSha256, "server-batch-exact", "receipt-1");
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queue.AcknowledgeAsync(item, "not-authenticated"));
            var valid = verifier.Response!;
            verifier.Response = valid with { TenantId = "tenant-b" };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queue.AcknowledgeAsync(item, "verified"));
            verifier.Response = valid with { OriginalPayloadSha256 = new string('0', 64) };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queue.AcknowledgeAsync(item, "verified"));
            verifier.Response = valid;

            gate.BeforeCommit = () => gate.Scope = originalScope with
            {
                Branch = originalScope.Branch with { AccessStamp = Guid.NewGuid() }
            };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queue.AcknowledgeAsync(item, "verified"));
            gate.BeforeCommit = null;
            var refreshed = Assert.Single(await queue.ReadAsync(location, 10));
            Assert.Equal(item.PayloadSha256, refreshed.PayloadSha256);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queue.AcknowledgeAsync(item, "verified"));

            Assert.Equal(BranchInventoryPendingAckResult.Acknowledged, await queue.AcknowledgeAsync(refreshed, "verified"));
            Assert.Equal(BranchInventoryPendingAckResult.AlreadyAcknowledged, await queue.AcknowledgeAsync(refreshed, "verified"));
            Assert.Equal(BranchInventoryPendingAckResult.AlreadyAcknowledged,
                await queue.AcknowledgeAsync(refreshed, "verified-refreshed"));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                queue.AcknowledgeAsync(refreshed, "verified-refreshed-modified"));
            verifier.Response = valid with { AcceptanceId = "rebound-receipt" };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                queue.AcknowledgeAsync(refreshed, "verified-refreshed"));
            verifier.Response = valid with { ServerBatchId = "other-server-batch" };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queue.AcknowledgeAsync(refreshed, "verified"));
            Assert.Empty(await queue.ReadAsync(location, 10));
            await using var check = await factory.CreateDbContextAsync();
            await check.Database.OpenConnectionAsync();
            using var cmd = check.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM branch_inventory_pending_adjustments";
            Assert.Equal(5L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
            cmd.CommandText = "SELECT evidence_sha256 FROM branch_inventory_adjustment_acceptances";
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("verified"))),
                Assert.IsType<string>(await cmd.ExecuteScalarAsync()));
        }
        finally
        {
            if (fixtureConnection is not null)
            {
                using var idleFixture = new SqliteConnection(fixtureConnection);
                SqliteConnection.ClearPool(idleFixture);
            }
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class Gate(BranchInventoryWriteScope initial) : IBranchInventoryWriteAuthority
    {
        public BranchInventoryWriteScope Scope { get; set; } = initial;
        public Action? BeforeCommit { get; set; }
        public BranchInventoryWriteScope DemandCurrent(BranchInventoryWriteOperation operation)
        {
            Assert.Equal(BranchInventoryWriteOperation.Adjustment, operation);
            return Scope;
        }
        public void Commit(BranchInventoryWriteOperation operation, BranchInventoryWriteScope expected,
            Action commit, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            BeforeCommit?.Invoke();
            commit();
        }
    }

    private sealed class Verifier : IBranchInventoryPendingAcceptanceVerifier
    {
        public BranchInventoryPendingAcceptance? Response { get; set; }
        public BranchInventoryPendingAcceptance VerifyAccepted(string evidence) =>
            (evidence is "verified" or "verified-refreshed") && Response is not null ? Response : throw new UnauthorizedAccessException();
    }
    private sealed class AllowAllPermissionAuthorizer : IPermissionAuthorizer
    {
        public bool HasPermission(string permission) => true;

        public void Demand(string permission)
        {
        }
    }

    private sealed class TestUserSessionService : IUserSessionService
    {
        private static readonly UserSessionSnapshot Session = new(
            "user-inventory",
            "tenant-inventory",
            "activation-inventory",
            "device-inventory",
            "Inventory Tester",
            "inventory@test.local",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "inventory" },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "medicines.manage",
                "inventory.manage",
                "inventory.adjust",
                "inventory.status",
                "pos.sell",
            },
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddHours(8));

        public UserSessionSnapshot? Current => Session;

        public Task<UserSessionSnapshot> LoginAsync(
            string email,
            string password,
            bool allowOfflineSignIn,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Session);

        public Task<UserSessionSnapshot> RefreshAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Session);

        public Task LogoutAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
