using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Infrastructure;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Persistence;
using BusinessOS.Pharmacy.Persistence.Entities;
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
        try
        {
            var services = new ServiceCollection();
            services.AddBusinessOSInfrastructure(new ApplicationPaths(root));
            services.AddBusinessOSPersistence();
            await using var provider = services.BuildServiceProvider();
            var identity = await provider.GetRequiredService<ILocalDatabaseInitializer>().InitializeAsync("tenant-a");
            var factory = provider.GetRequiredService<IDbContextFactory<PharmacyDbContext>>();
            await using (var db = await factory.CreateDbContextAsync())
            {
                var now = DateTimeOffset.UtcNow;
                db.Add(new BranchEntity { Id = "branch-a", Name = "Branch", Code = "TEST",
                    IsActive = true, CreatedAt = now, UpdatedAt = now });
                db.Add(new StockLocationEntity { Id = "location-a", BranchId = "branch-a", Name = "Stock", Code = "TEST",
                    Kind = "store", IsActive = true, CreatedAt = now, UpdatedAt = now });
                await db.SaveChangesAsync();
                await db.Database.ExecuteSqlRawAsync("""
                    CREATE TABLE branch_inventory_pending_adjustments (
                      idempotency_key TEXT PRIMARY KEY, tenant_id TEXT NOT NULL, branch_id TEXT NOT NULL,
                      stock_location_id TEXT NOT NULL, user_id TEXT NOT NULL, payload TEXT NOT NULL);
                    INSERT INTO branch_inventory_pending_adjustments VALUES
                      ('test-1', 'tenant-a', 'branch-a', 'location-a', 'staff-a', '{"local_id":"adjustment"}'),
                      ('test-2', 'tenant-b', 'branch-a', 'location-a', 'staff-a', '{}'),
                      ('test-3', 'tenant-a', 'branch-a', 'location-a', 'staff-b', '{}'),
                      ('test-4', 'tenant-a', 'branch-b', 'location-a', 'staff-a', '{}'),
                      ('test-5', 'tenant-a', 'branch-a', 'location-b', 'staff-a', '{}');
                    """);
            }
            var originalScope = new BranchInventoryWriteScope("staff-a", new BranchReadScope(
                "tenant-a", "branch-a", identity.DatabaseInstanceId, Guid.NewGuid(),
                new HashSet<string>(StringComparer.Ordinal) { "location-a" }));
            var gate = new Gate(originalScope);
            var verifier = new Verifier();
            var queue = new BranchInventoryPendingAdjustments(factory, gate, verifier);
            var item = Assert.Single(await queue.ReadAsync("location-a", 10));
            Assert.Equal("test-1", item.IdempotencyKey);
            Assert.True(item.RequiresExactServerBatchMapping);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queue.ReadAsync("location-b", 10));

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
            var refreshed = Assert.Single(await queue.ReadAsync("location-a", 10));
            Assert.Equal(item.PayloadSha256, refreshed.PayloadSha256);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queue.AcknowledgeAsync(item, "verified"));

            Assert.Equal(BranchInventoryPendingAckResult.Acknowledged, await queue.AcknowledgeAsync(refreshed, "verified"));
            Assert.Equal(BranchInventoryPendingAckResult.AlreadyAcknowledged, await queue.AcknowledgeAsync(refreshed, "verified"));
            verifier.Response = valid with { ServerBatchId = "other-server-batch" };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queue.AcknowledgeAsync(refreshed, "verified"));
            Assert.Empty(await queue.ReadAsync("location-a", 10));
            await using var check = await factory.CreateDbContextAsync();
            await check.Database.OpenConnectionAsync();
            using var cmd = check.Database.GetDbConnection().CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM branch_inventory_pending_adjustments";
            Assert.Equal(5L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }
        finally
        {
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
            evidence == "verified" && Response is not null ? Response : throw new UnauthorizedAccessException();
    }
}
