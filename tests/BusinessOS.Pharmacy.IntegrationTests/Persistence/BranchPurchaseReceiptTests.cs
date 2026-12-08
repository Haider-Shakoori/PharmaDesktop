using BusinessOS.Pharmacy.Application.Abstractions.Purchasing;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Inventory;
using BusinessOS.Pharmacy.Application.Abstractions.Medicines;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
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

public sealed class BranchPurchaseReceiptTests
{
    [Fact]
    public async Task Quick_receipt_posts_to_selected_non_default_branch_and_replay_cannot_cross_branch()
    {
        var root = CreateTemporaryRoot();
        try
        {
            await using var provider = BuildProvider(root);
            var fixture = await PrepareAsync(provider, root);
            var request = Request(fixture, 3m);
            var attempts = await Task.WhenAll(
                Task.Run(() => fixture.Service.CompletePurchaseAsync(request)),
                Task.Run(() => fixture.Service.CompletePurchaseAsync(request)));
            var order = attempts[0];
            Assert.Equal(order, attempts[1]);
            var restartedService = new PurchasingService(provider.GetRequiredService<IDbContextFactory<PharmacyDbContext>>(),
                provider.GetRequiredService<IPermissionAuthorizer>(), fixture.Sessions, provider.GetRequiredService<IClock>(),
                provider.GetRequiredService<StockLedger>(), branchAuthority: fixture.Authority);
            fixture.Authority.Scope = fixture.Authority.Scope with { AccessStamp = Guid.NewGuid() };
            Assert.Equal(order, await restartedService.CompletePurchaseAsync(request with
            {
                PaymentAmount = 3.0000m,
                Currency = "afn",
                Lines = [request.Lines[0] with { Quantity = 4.0000m }],
            }));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                restartedService.CompletePurchaseAsync(request with { PaymentAmount = 4m }));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                restartedService.CompletePurchaseAsync(request with { BranchOperationId = null }));
            Assert.Equal("loc-other", Assert.Single((await fixture.Service.GetReferenceDataAsync()).StockLocations).Id);
            Assert.Equal(0, await CountAsync(root, "SELECT COUNT(*) FROM product_batches WHERE stock_location_id <> 'loc-other'"));
            Assert.Equal(1, await CountAsync(root, "SELECT COUNT(*) FROM product_batches WHERE branch_id = 'branch-other'"));
            Assert.Equal(1, await CountAsync(root, "SELECT COUNT(*) FROM supplier_payments"));
            Assert.Equal(4m, Assert.Single(await provider.GetRequiredService<IInventoryService>()
                .SearchBatchesAsync(new InventoryBatchFilter(StockLocationId: "loc-other"))).AvailableQuantity);
            var receipt = (string)(await ScalarAsync(root, "SELECT id FROM goods_receipts"))!;
            await fixture.Service.PostGoodsReceiptAsync(receipt, "loc-other");
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.GetOrderAsync(order));
            fixture.Authority.Scope = fixture.Authority.Scope with
            {
                BranchId = fixture.DefaultBranch, StockLocationId = fixture.DefaultLocation, AccessStamp = Guid.NewGuid(),
            };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                fixture.Service.PostGoodsReceiptAsync(receipt, fixture.DefaultLocation));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                fixture.Service.CompletePurchaseAsync(request));
            Assert.Equal(1, await CountAsync(root, "SELECT COUNT(*) FROM goods_receipts"));
            Assert.Equal(1, await CountAsync(root, "SELECT COUNT(*) FROM cloud_sync_outbox WHERE event_type = 'goods.receipt.posted'"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Denial_on_db_selection_or_permission_change_never_leaves_partial_documents_stock_or_outbox()
    {
        var root = CreateTemporaryRoot();
        try
        {
            await using var provider = BuildProvider(root);
            var fixture = await PrepareAsync(provider, root);
            var scope = fixture.Authority.Scope;
            var request = Request(fixture, 3m);
            fixture.Authority.Scope = scope with { DatabaseInstanceId = Guid.NewGuid() };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.CompletePurchaseAsync(request));
            fixture.Authority.Scope = scope with { StockLocationId = fixture.DefaultLocation };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.CompletePurchaseAsync(request));
            fixture.Authority.Scope = scope;
            fixture.Authority.BeforeCommit = () => fixture.Authority.Scope = scope with { AccessStamp = Guid.NewGuid() };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.CompletePurchaseAsync(request));
            fixture.Authority.Scope = scope;
            fixture.Authority.BeforeCommit = () => fixture.Sessions.Permissions.Remove("purchases.pay");
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.CompletePurchaseAsync(request));
            foreach (var table in new[] { "purchase_orders", "goods_receipts", "product_batches",
                "purchase_invoices", "supplier_payments" })
                Assert.Equal(0, await CountAsync(root, $"SELECT COUNT(*) FROM {table}"));
            Assert.Equal(0, await CountAsync(root, "SELECT COUNT(*) FROM cloud_sync_outbox WHERE event_type = 'goods.receipt.posted'"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Pending_branchless_capture_is_preserved_and_cannot_be_claimed_by_a_selected_destination()
    {
        var root = CreateTemporaryRoot();
        try
        {
            await using var provider = BuildProvider(root);
            var fixture = await PrepareAsync(provider, root);
            var legacy = provider.GetRequiredService<IPurchasingService>();
            var order = await legacy.CompletePurchaseAsync(Request(fixture, 0m));
            var receipt = (string)(await ScalarAsync(root, "SELECT id FROM goods_receipts"))!;
            // Synthetic pre-scope receipt metadata: remove the destination evidence, not the record.
            await ExecuteAsync(root, "UPDATE goods_receipts SET stock_location_id = NULL, inventory_posted_at = NULL, status = 'pending_inventory'");
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.PostGoodsReceiptAsync(receipt, "loc-other"));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                fixture.Service.CaptureGoodsReceiptAsync(order, new CaptureGoodsReceiptRequest(DateTimeOffset.UtcNow, null, null, [])));
            Assert.Equal(1, await CountAsync(root, "SELECT COUNT(*) FROM goods_receipts WHERE stock_location_id IS NULL AND inventory_posted_at IS NULL"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    private static CompletePurchaseRequest Request(Fixture fixture, decimal payment) => new(
        "supplier-synthetic", new DateOnly(2026, 12, 6), "AFN", null, payment, "cash", null, null,
        [new CompletePurchaseLineRequest(fixture.Medicine, 4m, 10m, BatchNumber: "SYNTHETIC",
            ExpiresAt: new DateOnly(2099, 1, 1))])
        { BranchOperationId = Guid.NewGuid() };

    private static async Task<Fixture> PrepareAsync(ServiceProvider provider, string root)
    {
        await InitializeAsync(provider);
        var medicine = await CreateMedicineAsync(provider, "PURCHASE-BRANCH-TEST", "Synthetic Medicine");
        var inventory = provider.GetRequiredService<IInventoryService>();
        await inventory.EnsureDefaultsAsync();
        var first = (await inventory.GetReferenceDataAsync()).Locations.Single().Id;
        var dbInstance = Guid.Parse((string)(await ScalarAsync(root, "SELECT DatabaseInstanceId FROM local_database_identity WHERE Id = 1"))!);
        var branch = (string)(await ScalarAsync(root, "SELECT branch_id FROM stock_locations WHERE is_default = 1"))!;
        await ExecuteAsync(root, """
            INSERT INTO branches(id, code, name, is_default, is_active, created_at, updated_at)
            SELECT 'branch-other', 'OTHER', 'Other', 0, 1, created_at, updated_at FROM branches LIMIT 1;
            INSERT INTO stock_locations(id, branch_id, code, name, kind, is_default, is_active, created_at, updated_at)
            SELECT 'loc-other', 'branch-other', 'OTHER', 'Other', 'store', 0, 1, created_at, updated_at FROM stock_locations LIMIT 1;
            INSERT INTO suppliers(id, code, name, payment_terms_days, opening_balance, is_active, created_at, updated_at)
            SELECT 'supplier-synthetic', 'SYN', 'Synthetic Supplier', 0, 0, 1, created_at, updated_at FROM branches LIMIT 1;
            """);

        var sessions = (TestUserSessionService)provider.GetRequiredService<IUserSessionService>();
        var session = sessions.Current!;
        var authority = new Authority(new BranchPurchaseReceiptScope(session.TenantId, session.UserId, session.ActivationId,
            session.DeviceId, "branch-other", "loc-other", dbInstance, Guid.NewGuid()));
        var service = new PurchasingService(provider.GetRequiredService<IDbContextFactory<PharmacyDbContext>>(),
            provider.GetRequiredService<IPermissionAuthorizer>(), sessions, provider.GetRequiredService<IClock>(),
            provider.GetRequiredService<StockLedger>(), branchAuthority: authority);
        return new Fixture(service, authority, sessions, medicine, branch, first);
    }

    private static async Task<int> CountAsync(string root, string sql) =>
        Convert.ToInt32(await ScalarAsync(root, sql));

    private static async Task<object?> ScalarAsync(string root, string sql)
    {
        await using var db = Connection(root);
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    private static async Task ExecuteAsync(string root, string sql)
    {
        await using var db = Connection(root);
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static SqliteConnection Connection(string root) => new(new SqliteConnectionStringBuilder
        { DataSource = new ApplicationPaths(root).DatabasePath }.ToString());

    private sealed record Fixture(PurchasingService Service, Authority Authority, TestUserSessionService Sessions,
        string Medicine, string DefaultBranch, string DefaultLocation);

    private sealed class Authority(BranchPurchaseReceiptScope scope) : IBranchPurchaseReceiptAuthority
    {
        public BranchPurchaseReceiptScope Scope { get; set; } = scope;
        public Action? BeforeCommit { get; set; }
        public BranchPurchaseReceiptScope DemandCurrentPurchase() => Scope;
        public void CommitPurchase(BranchPurchaseReceiptScope expected, Action commit, CancellationToken ct)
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
            .InitializeAsync("tenant-purchase");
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
            "darmaltoon-purchase-branch-tests",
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
        public HashSet<string> Permissions { get; } = new(StringComparer.OrdinalIgnoreCase)
        {
            "purchases.manage", "purchases.pay", "inventory.manage", "medicines.manage",
        };

        public UserSessionSnapshot? Current => new("purchase-user", "tenant-purchase", "activation-purchase",
            "device-purchase", "Purchase Tester", "purchase@test.local",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "purchaser" }, Permissions,
            DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(8));

        public Task<UserSessionSnapshot> LoginAsync(string email, string password,
            bool allowOfflineSignIn, CancellationToken cancellationToken = default) => Task.FromResult(Current!);

        public Task<UserSessionSnapshot> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Current!);

        public Task LogoutAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
