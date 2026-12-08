using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Persistence;
using BusinessOS.Pharmacy.Persistence.Branches;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NSec.Cryptography;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class BranchOperationalQueriesTests
{
    [Fact]
    public async Task Each_read_uses_one_branch_and_never_returns_unlabelled_or_conflicting_rows()
    {
        await using var fixture = await Fixture.CreateAsync();
        Assert.Equal("sale-a", Assert.Single(await fixture.Queries.ListSalesAsync()).Id);
        Assert.Null(await fixture.Queries.GetSaleAsync("sale-b"));
        Assert.Null(await fixture.Queries.GetSaleAsync("missing"));
        Assert.Equal("batch-a", Assert.Single(await fixture.Queries.ListStockAsync()).Id);
        Assert.Equal("receipt-a", Assert.Single(await fixture.Queries.ListReceiptsAsync()).Id);
        Assert.Equal("expense-a", Assert.Single(await fixture.Queries.ListExpensesAsync()).Id);
        Assert.Equal("line-a", Assert.Single(await fixture.Queries.ListPostedLedgerLinesAsync()).Id);

        fixture.Authority.Scope = fixture.Authority.Scope with { BranchId = "branch-b", AccessStamp = Guid.NewGuid(), AllowedLocationIds = new HashSet<string> { "loc-b" } };
        Assert.Equal("sale-b", Assert.Single(await fixture.Queries.ListSalesAsync()).Id);
        Assert.Null(await fixture.Queries.GetSaleAsync("sale-a"));
    }

    [Fact]
    public async Task Wrong_tenant_database_inactive_branch_or_missing_permission_is_denied()
    {
        await using var fixture = await Fixture.CreateAsync();
        var allowed = fixture.Authority.Scope;
        fixture.Authority.Scope = allowed with { TenantId = "another-tenant" };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Queries.ListSalesAsync());
        fixture.Authority.Scope = allowed with { DatabaseInstanceId = Guid.NewGuid() };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Queries.ListSalesAsync());
        fixture.Authority.Scope = allowed with { BranchId = "disabled" };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Queries.ListSalesAsync());
        fixture.Authority.Scope = allowed;
        fixture.Authority.Denied = BranchReadResource.PostedLedger;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Queries.ListPostedLedgerLinesAsync());
        Assert.Single(await fixture.Queries.ListSalesAsync());
    }

    [Fact]
    public async Task Switch_or_reauthentication_while_a_query_runs_discards_its_result()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Authority.BeforeDemand = call =>
        {
            if (call == 2)
                fixture.Authority.Scope = fixture.Authority.Scope with { AccessStamp = Guid.NewGuid() };
        };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Queries.ListSalesAsync());
        Assert.Equal(2, fixture.Authority.Calls);
    }

    [WindowsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Windows_signed_grant_controls_real_scoped_reads_during_branch_switch_and_expiration(bool canReadExpenses)
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var fixture = await Fixture.CreateAsync();
        using var server = Key.Create(SignatureAlgorithm.Ed25519);
        var clock = new FixedClock(DateTimeOffset.FromUnixTimeSeconds(1796568000));
        var epoch = clock.UtcNow.ToUnixTimeSeconds();
        var permissions = new[] { "reports.view", canReadExpenses ? "accounting.manage" : "expenses.manage" };
        var lease = Sign(server, new
        {
            v = 1, purpose = "offline_lease", tenant_id = "tenant-a", activation_id = "activation-a",
            device_id = "device-a", platform = "windows", license_id = "license-a", license_version = 1,
            subscription_id = "sub-a", issued_at = epoch - 60, expires_at = epoch + 600,
        });
        var access = Sign(server, new
        {
            v = 1, purpose = "desktop_access", tenant_id = "tenant-a", activation_id = "activation-a",
            device_id = "device-a", user_id = 12, session_version = 1, permissions,
            issued_at = epoch - 60, expires_at = epoch + 600,
        });
        var token = Sign(server, new
        {
            v = 1, purpose = "desktop_branch_offline", schema_version = 1, tenant_id = "tenant-a", user_id = "12",
            activation_id = "activation-a", device_id = "device-a", platform = "windows", license_id = "license-a",
            license_version = 1, subscription_id = "sub-a", session_version = 1, mode = "assigned", revision = new string('a', 64),
            branch_ids = new[] { "branch-a", "branch-b" }, location_ids = new[] { "loc-a", "loc-b" },
            locations = new[] { new { id = "loc-a", branch_id = "branch-a" }, new { id = "loc-b", branch_id = "branch-b" } },
            permissions, issued_at = epoch - 1, expires_at = epoch + 120,
            session_sha256 = Digest(access), activation_lease_sha256 = Digest(lease),
        });
        var paths = new ApplicationPaths(Path.Combine(Path.GetTempPath(), "DarmaltoonBranchFixture-" + Guid.NewGuid().ToString("N")));
        try
        {
            var verifier = new DesktopOfflineBranchGrantVerifier(Convert.ToBase64String(server.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
            var grants = new WindowsOfflineBranchGrantStore(paths, verifier, clock);
            grants.SaveOnlineGrant(token, lease, access);
            var workspace = new WindowsBranchReadWorkspace(grants);
            workspace.Start(lease, access, fixture.Authority.Scope.DatabaseInstanceId);
            var reader = fixture.Connect(workspace);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.ListSalesAsync());
            workspace.SelectBranch("branch-a");
            var a = workspace.WithCurrent(s => s);
            Assert.Equal("loc-a", a.SelectedLocationId);
            Assert.Throws<UnauthorizedAccessException>(() => workspace.SelectLocation("loc-b"));
            Assert.Equal("sale-a", Assert.Single(await reader.ListSalesAsync()).Id);
            Assert.Null(await reader.GetSaleAsync("sale-b"));
            if (canReadExpenses)
                Assert.Equal("expense-a", Assert.Single(await reader.ListExpensesAsync()).Id);
            else
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.ListExpensesAsync());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.ListStockAsync());
            Assert.Throws<UnauthorizedAccessException>(() => workspace.SelectBranch("other-branch"));
            workspace.SelectBranch("branch-b");
            var b = workspace.WithCurrent(s => s);
            Assert.Equal("loc-b", b.SelectedLocationId);
            Assert.NotEqual(a.Branch.AccessStamp, b.Branch.AccessStamp);
            Assert.Equal("sale-b", Assert.Single(await reader.ListSalesAsync()).Id);
            Assert.Null(await reader.GetSaleAsync("sale-a"));
            if (canReadExpenses)
                Assert.Equal("expense-b", Assert.Single(await reader.ListExpensesAsync()).Id);
            clock.UtcNow = DateTimeOffset.FromUnixTimeSeconds(epoch + 120);
            await Assert.ThrowsAsync<CryptographicException>(() => reader.ListSalesAsync());
        }
        finally
        {
            if (Directory.Exists(paths.RootDirectory))
                Directory.Delete(paths.RootDirectory, recursive: true);
        }
    }

    private sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Exercises the protected Windows workspace.";
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    private static string Sign(Key server, object value)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(value);
        return "v1." + Encode(body) + "." + Encode(SignatureAlgorithm.Ed25519.Sign(server, body));
    }

    private static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed class Authority(BranchReadScope scope) : IBranchReadAuthority
    {
        public BranchReadScope Scope { get; set; } = scope;
        public BranchReadResource? Denied { get; set; }
        public Action<int>? BeforeDemand { get; set; }
        public int Calls { get; private set; }

        public BranchReadScope DemandCurrent(BranchReadResource resource)
        {
            BeforeDemand?.Invoke(++Calls);
            return resource == Denied ? throw new UnauthorizedAccessException() : Scope;
        }
    }

    private sealed class Fixture(SqliteConnection connection, Authority authority, BranchOperationalQueries queries) : IAsyncDisposable
    {
        public Authority Authority { get; } = authority;
        public BranchOperationalQueries Queries { get; } = queries;

        public BranchOperationalQueries Connect(IBranchReadAuthority scope) => new(
            new Factory(new DbContextOptionsBuilder<PharmacyDbContext>().UseSqlite(connection).Options), scope);

        public static async Task<Fixture> CreateAsync()
        {
            // The disposable database contains only the schema and columns read
            // by this feature. No production or real customer data is involved.
            var db = new SqliteConnection("Data Source=:memory:");
            await db.OpenAsync();
            try
            {
                var instance = Guid.NewGuid();
                await using var seed = db.CreateCommand();
                seed.CommandText = """
                    CREATE TABLE local_database_identity (Id INTEGER, TenantId TEXT, DatabaseInstanceId TEXT);
                    INSERT INTO local_database_identity VALUES (1, 'tenant-a', $instance);
                    CREATE TABLE branches (id TEXT, is_active INTEGER);
                    INSERT INTO branches VALUES ('branch-a', 1), ('branch-b', 1), ('disabled', 0);
                    CREATE TABLE stock_locations (id TEXT, branch_id TEXT, is_active INTEGER);
                    INSERT INTO stock_locations VALUES ('loc-a', 'branch-a', 1), ('loc-b', 'branch-b', 1),
                        ('loc-other', 'branch-a', 1), ('loc-inactive', 'branch-a', 0);
                    CREATE TABLE product_batches (id TEXT, branch_id TEXT, stock_location_id TEXT, medicine_id TEXT,
                        batch_number TEXT, available_quantity TEXT, status TEXT);
                    INSERT INTO product_batches VALUES
                        ('batch-a', 'branch-a', 'loc-a', 'med-a', 'lot-a', '3', 'active'),
                        ('batch-b', 'branch-b', 'loc-b', 'med-b', 'lot-b', '4', 'active'),
                        ('conflicting', 'branch-a', 'loc-b', 'med-b', 'lot-b', '9', 'active');
                    CREATE TABLE sales (id TEXT, sale_number TEXT, stock_location_id TEXT, business_date TEXT,
                        status TEXT, currency TEXT, grand_total TEXT);
                    INSERT INTO sales VALUES
                        ('sale-a', 'A', 'loc-a', '2026-12-01', 'completed', 'AFN', '4'),
                        ('sale-b', 'B', 'loc-b', '2026-12-01', 'completed', 'AFN', '5'),
                        ('sale-other', 'C', 'loc-other', '2026-12-01', 'completed', 'AFN', '7'),
                        ('sale-inactive', 'D', 'loc-inactive', '2026-12-01', 'completed', 'AFN', '8');
                    CREATE TABLE goods_receipts (id TEXT, receipt_number TEXT, stock_location_id TEXT, status TEXT);
                    INSERT INTO goods_receipts VALUES
                        ('receipt-a', 'A', 'loc-a', 'posted'), ('receipt-b', 'B', 'loc-b', 'posted'),
                        ('receipt-unknown', 'C', NULL, 'posted');
                    CREATE TABLE expenses (id TEXT, expense_number TEXT, stock_location_id TEXT, business_date TEXT,
                        status TEXT, currency TEXT, amount TEXT);
                    INSERT INTO expenses VALUES
                        ('expense-a', 'A', 'loc-a', '2026-12-01', 'posted', 'AFN', '1'),
                        ('expense-b', 'B', 'loc-b', '2026-12-01', 'posted', 'AFN', '2'),
                        ('expense-unknown', 'C', NULL, '2026-12-01', 'posted', 'AFN', '9');
                    CREATE TABLE journal_entries (id TEXT, business_date TEXT, status TEXT, currency TEXT);
                    INSERT INTO journal_entries VALUES
                        ('journal-shared', '2026-12-01', 'posted', 'AFN'), ('journal-draft', '2026-12-02', 'draft', 'AFN');
                    CREATE TABLE journal_lines (id TEXT, journal_entry_id TEXT, ledger_account_id TEXT,
                        stock_location_id TEXT, debit TEXT, credit TEXT);
                    INSERT INTO journal_lines VALUES
                        ('line-a', 'journal-shared', 'acct-a', 'loc-a', '1', '0'),
                        ('line-b', 'journal-shared', 'acct-b', 'loc-b', '0', '1'),
                        ('line-unknown', 'journal-shared', 'acct-c', NULL, '1', '0'),
                        ('line-draft', 'journal-draft', 'acct-a', 'loc-a', '9', '0');
                    """;
                seed.Parameters.AddWithValue("$instance", instance);
                await seed.ExecuteNonQueryAsync();
                var options = new DbContextOptionsBuilder<PharmacyDbContext>().UseSqlite(db).Options;
                var authority = new Authority(new BranchReadScope("tenant-a", "branch-a", instance, Guid.NewGuid(), new HashSet<string> { "loc-a", "loc-inactive" }));
                return new Fixture(db, authority, new BranchOperationalQueries(new Factory(options), authority));
            }
            catch { await db.DisposeAsync(); throw; }
        }

        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }

    private sealed class Factory(DbContextOptions<PharmacyDbContext> options) : IDbContextFactory<PharmacyDbContext>
    {
        public PharmacyDbContext CreateDbContext() => new(options);
    }
}
