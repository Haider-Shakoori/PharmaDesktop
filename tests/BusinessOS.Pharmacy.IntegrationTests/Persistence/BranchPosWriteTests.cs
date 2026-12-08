using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Inventory;
using BusinessOS.Pharmacy.Application.Abstractions.Medicines;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Application.Abstractions.Sales;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Infrastructure;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class BranchPosWriteTests
{
    [Fact]
    public async Task Scope_isolates_POS_and_an_original_sale_can_replay_only_in_its_branch()
    {
        var root = CreateTemporaryRoot();
        try
        {
            await using var provider = BuildProvider(root);
            var fixture = await PrepareAsync(provider, root);
            var request = Request(fixture.FirstLocation, fixture.Medicine, "sale-bound-to-first-branch");
            Assert.Single((await fixture.Pos.GetReferenceDataAsync()).StockLocations);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                fixture.Pos.CheckoutAsync(request with { StockLocationId = fixture.OtherLocation }));
            Assert.Equal(0, await CountSalesAsync(root));

            var sale = await fixture.Pos.CheckoutAsync(request);
            var replay = await fixture.Pos.CheckoutAsync(request);
            Assert.Equal(sale.Sale.Id, replay.Sale.Id);
            Assert.Equal(1, await CountSalesAsync(root));
            Assert.Equal(1, await CountOutboxAsync(root));
            Assert.Equal(3m, await AvailableAsync(provider, fixture.FirstLocation));

            var firstScope = fixture.Authority.Scope;
            fixture.Authority.Scope = firstScope with
            {
                BranchId = "branch-other", AccessStamp = Guid.NewGuid(),
                AllowedLocationIds = new HashSet<string>(StringComparer.Ordinal) { fixture.OtherLocation },
            };
            Assert.Null(await fixture.Pos.GetSaleAsync(sale.Sale.Id));
            Assert.Empty(await fixture.Pos.SearchSalesAsync(new SaleSearchFilter()));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                fixture.Pos.CheckoutAsync(request with { StockLocationId = fixture.OtherLocation }));
            Assert.Equal(1, await CountSalesAsync(root));
            Assert.Equal(1, await CountOutboxAsync(root));
            Assert.Equal(3m, await AvailableAsync(provider, fixture.FirstLocation));

            // Synthetic imported row with contradictory local branch/location metadata.
            fixture.Authority.Scope = firstScope with { AccessStamp = Guid.NewGuid() };
            await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = new ApplicationPaths(root).DatabasePath }.ToString());
            await db.OpenAsync();
            await using var update = db.CreateCommand();
            update.CommandText = "UPDATE product_batches SET branch_id = 'branch-other' WHERE stock_location_id = $location";
            update.Parameters.AddWithValue("$location", fixture.FirstLocation);
            Assert.Equal(1, await update.ExecuteNonQueryAsync());

            Assert.Empty(await fixture.Pos.GetTopProductsAsync(fixture.FirstLocation));
            Assert.Empty(await fixture.Pos.SearchProductsAsync(new PosProductSearchFilter("Synthetic", fixture.FirstLocation)));
            Assert.Empty(await fixture.Pos.SearchSalesAsync(new SaleSearchFilter()));
            Assert.Null(await fixture.Pos.GetSaleAsync(sale.Sale.Id));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Pos.CheckoutAsync(request));
            Assert.Equal(1, await CountSalesAsync(root));
            Assert.Equal(1, await CountOutboxAsync(root));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Wrong_database_user_or_branch_rotation_at_commit_rolls_back_everything()
    {
        var root = CreateTemporaryRoot();
        try
        {
            await using var provider = BuildProvider(root);
            var fixture = await PrepareAsync(provider, root);
            var scope = fixture.Authority.Scope;
            var request = Request(fixture.FirstLocation, fixture.Medicine, "scope-rotated");
            fixture.Authority.Scope = scope with { DatabaseInstanceId = Guid.NewGuid() };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Pos.CheckoutAsync(request));
            fixture.Authority.Scope = scope with { UserId = "different-cashier" };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Pos.CheckoutAsync(request));
            fixture.Authority.Scope = scope;
            fixture.Authority.BeforeCommit = () => fixture.Authority.Scope = scope with { AccessStamp = Guid.NewGuid() };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Pos.CheckoutAsync(request));
            Assert.Equal(0, await CountSalesAsync(root));
            Assert.Equal(0, await CountOutboxAsync(root));
            Assert.Equal(4m, await AvailableAsync(provider, fixture.FirstLocation));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    private static PosCheckoutRequest Request(string location, string medicine, string key) =>
        new(location, null, key, null, null, null, null,
            [new PosCheckoutLineRequest(medicine, 1m)], [new PosPaymentRequest("cash", 20m)]);

    private static async Task<Fixture> PrepareAsync(ServiceProvider provider, string root)
    {
        await InitializeAsync(provider);
        var medicine = await CreateMedicineAsync(provider, "POS-BRANCH-TEST", "Synthetic Medicine");
        var inventory = provider.GetRequiredService<IInventoryService>();
        await inventory.EnsureDefaultsAsync();
        var first = (await inventory.GetReferenceDataAsync()).Locations.Single().Id;
        await inventory.CreateOpeningStockAsync(new CreateOpeningStockRequest(
            medicine, first, "SYNTHETIC", null, new DateOnly(2099, 1, 1), 4m, 10m, 20m, null));
        var connectionString = new SqliteConnectionStringBuilder { DataSource = new ApplicationPaths(root).DatabasePath }.ToString();
        Guid dbInstance;
        string branch;
        await using (var db = new SqliteConnection(connectionString))
        {
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT DatabaseInstanceId FROM local_database_identity WHERE Id = 1";
            dbInstance = Guid.Parse((string)(await cmd.ExecuteScalarAsync())!);
            cmd.CommandText = "SELECT branch_id FROM stock_locations WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", first);
            branch = (string)(await cmd.ExecuteScalarAsync())!;
            cmd.Parameters.Clear();
            cmd.CommandText = """
                INSERT INTO branches(id, code, name, is_default, is_active, created_at, updated_at)
                SELECT 'branch-other', 'OTHER', 'Other', 0, 1, created_at, updated_at FROM branches LIMIT 1;
                INSERT INTO stock_locations(id, branch_id, code, name, kind, is_default, is_active, created_at, updated_at)
                SELECT 'loc-other', 'branch-other', 'OTHER', 'Other', 'store', 0, 1, created_at, updated_at
                FROM stock_locations LIMIT 1;
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var session = provider.GetRequiredService<IUserSessionService>().Current!;
        var authority = new Authority(new BranchPosWriteScope(session.TenantId, session.UserId, session.ActivationId,
            session.DeviceId, branch, dbInstance, Guid.NewGuid(), new HashSet<string>(StringComparer.Ordinal) { first }));
        var pos = new PosService(provider.GetRequiredService<IDbContextFactory<PharmacyDbContext>>(),
            provider.GetRequiredService<IPermissionAuthorizer>(), provider.GetRequiredService<IUserSessionService>(),
            provider.GetRequiredService<IClock>(), provider.GetRequiredService<StockLedger>(), branchAuthority: authority);
        return new Fixture(pos, authority, medicine, first, "loc-other");
    }

    private static async Task<decimal> AvailableAsync(ServiceProvider provider, string location) =>
        Assert.Single(await provider.GetRequiredService<IInventoryService>().SearchBatchesAsync(
            new InventoryBatchFilter(StockLocationId: location))).AvailableQuantity;

    private static Task<int> CountSalesAsync(string root) => CountAsync(root, "SELECT COUNT(*) FROM sales");
    private static Task<int> CountOutboxAsync(string root) =>
        CountAsync(root, "SELECT COUNT(*) FROM cloud_sync_outbox WHERE event_type = 'sale.completed'");

    private static async Task<int> CountAsync(string root, string sql)
    {
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = new ApplicationPaths(root).DatabasePath }.ToString());
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private sealed record Fixture(PosService Pos, Authority Authority, string Medicine, string FirstLocation, string OtherLocation);

    private sealed class Authority(BranchPosWriteScope scope) : IBranchPosWriteAuthority
    {
        public BranchPosWriteScope Scope { get; set; } = scope;
        public Action? BeforeCommit { get; set; }
        public BranchPosWriteScope DemandCurrentPos() => Scope;
        public void CommitPos(BranchPosWriteScope expected, Action commit, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            BeforeCommit?.Invoke();
            commit();
        }
    }

    private static async Task<string> CreateMedicineAsync(
        ServiceProvider provider,
        string code,
        string brandName,
        string? barcode = null,
        bool prescriptionRequired = false)
    {
        var medicines = provider.GetRequiredService<IMedicineCatalogService>();

        return await medicines.CreateAsync(new SaveMedicineRequest(
            null,
            null,
            code,
            barcode,
            brandName,
            null,
            "500mg",
            "tablet",
            "pack",
            "tablet",
            10m,
            0m,
            prescriptionRequired,
            true,
            true,
            true,
            null));
    }

    private static async Task InitializeAsync(ServiceProvider provider)
    {
        await provider.GetRequiredService<ILocalDatabaseInitializer>()
            .InitializeAsync("tenant-pos");
    }

    private static ServiceProvider BuildProvider(string root)
    {
        var services = new ServiceCollection();
        var paths = new ApplicationPaths(root);

        services.AddBusinessOSInfrastructure(paths);
        services.AddSingleton<IPermissionAuthorizer>(new AllowAllPermissionAuthorizer());
        services.AddSingleton<IUserSessionService>(new TestUserSessionService());
        services.AddBusinessOSPersistence();

        return services.BuildServiceProvider(validateScopes: true);
    }

    private static string CreateTemporaryRoot() =>
        Path.Combine(
            Path.GetTempPath(),
            "darmaltoon-pos-tests",
            Guid.NewGuid().ToString("N"));

    private static void DeleteTemporaryRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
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
            "user-pos",
            "tenant-pos",
            "activation-pos",
            "device-pos",
            "POS Tester",
            "pos@test.local",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cashier" },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "pos.sell",
                "pos.discount",
                "pos.price_override",
                "inventory.manage",
                "medicines.manage",
                "customers.manage",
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
