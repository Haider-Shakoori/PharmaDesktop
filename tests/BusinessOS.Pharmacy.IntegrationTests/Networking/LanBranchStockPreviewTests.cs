using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.LocalServer.Security;
using BusinessOS.Pharmacy.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Networking;

public sealed class LanBranchStockPreviewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
    private static readonly string Revision = new('a', 64);
    private static readonly HashSet<string> Permissions = new(StringComparer.Ordinal) { "inventory.status" };
    private static readonly LocalLanSessionPrincipal Principal = new("session-a", "terminal-a", "12", "tenant-a",
        "Fixture", "fixture@example.test", new HashSet<string>(), Permissions, Now, Now.AddHours(1), null);

    [Fact]
    public async Task Reads_the_host_database_only_in_the_explicit_authenticated_branch_and_locations()
    {
        await using var fixture = await Fixture.OpenAsync();
        var authority = Scope();
        var cloudCalls = 0;
        var authentications = 0;
        var result = await fixture.Reader.ReadAsync(Principal, "branch-a", Revision, fixture.Database, "activation", "device",
            _ => { cloudCalls++; return Task.FromResult(authority); },
            _ => { authentications++; return Task.FromResult(true); }, _ => true, () => true, CancellationToken.None);
        Assert.Equal("batch-a", Assert.Single(result.Rows).Id);
        Assert.Equal("branch-a", result.BranchId);
        Assert.Equal(Revision, result.Revision);
        Assert.Equal(2, cloudCalls);
        Assert.Equal(2, authentications);
    }

    [Theory]
    [InlineData("wrong-branch")]
    [InlineData("stale-revision")]
    [InlineData("wrong-database")]
    [InlineData("wrong-device")]
    [InlineData("wrong-local-user")]
    [InlineData("no-cloud-permission")]
    [InlineData("replaced-session-after-read")]
    [InlineData("changed-locations-after-read")]
    [InlineData("revoked-cloud-permission-after-read")]
    [InlineData("revoked-local-session-after-read")]
    [InlineData("replaced-session-during-final-local-check-after-read")]
    public async Task Denies_before_returning_rows_if_any_authority_check_fails(string denial)
    {
        await using var fixture = await Fixture.OpenAsync();
        var before = Scope();
        var after = denial switch
        {
            "replaced-session-after-read" => before with { SessionStamp = new object() },
            "changed-locations-after-read" => before with { Access = before.Access with { Catalog = before.Access.Catalog with
                { Locations = [new("loc-extra", "branch-a")] } } },
            "revoked-cloud-permission-after-read" => before with { Access = before.Access with { CanReadInventory = false } },
            _ => before,
        };
        if (denial == "no-cloud-permission") before = before with { Access = before.Access with { CanReadInventory = false } };
        var calls = 0;
        var authentications = 0;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Reader.ReadAsync(
            denial == "wrong-local-user" ? Principal with { UserId = "13" } : Principal,
            denial == "wrong-branch" ? "branch-b" : "branch-a",
            denial == "stale-revision" ? new string('b', 64) : Revision,
            denial == "wrong-database" ? fixture.Database with { DatabaseInstanceId = Guid.NewGuid() } : fixture.Database,
            "activation", denial == "wrong-device" ? "other-device" : "device",
            _ => Task.FromResult(++calls == 1 ? before : after),
            _ => Task.FromResult(++authentications == 1 || denial != "revoked-local-session-after-read"),
            _ => denial != "replaced-session-during-final-local-check-after-read", () => true, CancellationToken.None));
        if (denial.EndsWith("after-read", StringComparison.Ordinal)) Assert.Equal(2, calls);
    }

    private static LanBranchStockAuthority Scope() => new(new DesktopBranchInventoryAccess(
        new DesktopBranchCatalog("tenant-a", "12", Revision, [new("branch-a", "A", "Main")],
            [new("loc-a", "branch-a")]), true, "activation", "device"), new object());

    private sealed class Fixture(SqliteConnection connection, LocalDatabaseIdentity database, LanBranchStockPreview reader)
        : IAsyncDisposable
    {
        public LocalDatabaseIdentity Database { get; } = database;
        public LanBranchStockPreview Reader { get; } = reader;

        public static async Task<Fixture> OpenAsync()
        {
            var db = new SqliteConnection("Data Source=:memory:");
            try
            {
                await db.OpenAsync();
                var id = Guid.NewGuid();
                await using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE local_database_identity (Id INTEGER, TenantId TEXT, DatabaseInstanceId TEXT);
                    INSERT INTO local_database_identity VALUES (1, 'tenant-a', $id);
                    CREATE TABLE branches (id TEXT, is_active INTEGER);
                    INSERT INTO branches VALUES ('branch-a', 1), ('branch-b', 1);
                    CREATE TABLE stock_locations (id TEXT, branch_id TEXT, is_active INTEGER);
                    INSERT INTO stock_locations VALUES ('loc-a', 'branch-a', 1), ('loc-b', 'branch-b', 1),
                      ('loc-extra', 'branch-a', 1);
                    CREATE TABLE product_batches (id TEXT, branch_id TEXT, stock_location_id TEXT, medicine_id TEXT,
                      batch_number TEXT, available_quantity TEXT, status TEXT);
                    INSERT INTO product_batches VALUES
                      ('batch-a', 'branch-a', 'loc-a', 'synthetic-med', 'lot-a', '3', 'active'),
                      ('batch-b', 'branch-b', 'loc-b', 'synthetic-med', 'lot-b', '4', 'active'),
                      ('batch-extra', 'branch-a', 'loc-extra', 'synthetic-med', 'lot-c', '4', 'active');
                    """;
                cmd.Parameters.AddWithValue("$id", id);
                await cmd.ExecuteNonQueryAsync();
                var factory = new TestFactory(new DbContextOptionsBuilder<PharmacyDbContext>().UseSqlite(db).Options);
                return new Fixture(db, new LocalDatabaseIdentity(id, "tenant-a", Now, Now), new LanBranchStockPreview(factory));
            }
            catch { await db.DisposeAsync(); throw; }
        }

        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }

    private sealed class TestFactory(DbContextOptions<PharmacyDbContext> options) : IDbContextFactory<PharmacyDbContext>
    {
        public PharmacyDbContext CreateDbContext() => new(options);
    }
}
