using System.Security.Cryptography;
using System.Text;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using Microsoft.EntityFrameworkCore;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Inventory;
using BusinessOS.Pharmacy.Application.Abstractions.Medicines;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Infrastructure;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class InventoryBatchTests
{
    [Fact]
    public async Task Connected_Branch_opening_stock_checks_location_and_rolls_back_scope_change_at_commit()
    {
        var root = CreateTemporaryRoot();
        try
        {
            await using var provider = BuildProvider(root);
            var identity = await provider.GetRequiredService<ILocalDatabaseInitializer>()
                .InitializeAsync("tenant-inventory");
            var legacy = provider.GetRequiredService<IInventoryService>();
            await legacy.EnsureDefaultsAsync();
            var locations = await legacy.GetReferenceDataAsync();
            var location = Assert.Single(locations.Locations);
            var branch = Assert.Single(locations.Branches);
            var medicine = await CreateMedicineAsync(provider.GetRequiredService<IMedicineCatalogService>(), "BR-OPEN", "Branch stock");
            var scope = new BranchInventoryWriteScope("user-inventory", new BranchReadScope(
                identity.TenantId, branch.Id, identity.DatabaseInstanceId, Guid.NewGuid(),
                new HashSet<string>(StringComparer.Ordinal) { location.Id }));
            var gate = new BranchGate(scope);
            var protection = new SyntheticStageProtection();
            var inventory = new InventoryService(provider.GetRequiredService<IDbContextFactory<PharmacyDbContext>>(),
                provider.GetRequiredService<IPermissionAuthorizer>(), provider.GetRequiredService<IUserSessionService>(),
                provider.GetRequiredService<ILocalSequenceService>(), provider.GetRequiredService<IClock>(),
                provider.GetRequiredService<StockLedger>(), branchWrites: gate, stagingProtection: protection);
            var expiry = new DateOnly(2027, 1, 1);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => inventory.EnsureDefaultsAsync());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => inventory.GetReferenceDataAsync());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                OpenAsync(inventory, medicine, "foreign-location", "SCOPED-LOT", expiry, 5m));

            gate.SwitchAtCommit = true;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                OpenAsync(inventory, medicine, location.Id, "SCOPED-LOT", expiry, 5m));
            gate.SwitchAtCommit = false;

            var batch = await OpenAsync(inventory, medicine, location.Id, "SCOPED-LOT", expiry, 2m);
            var detail = await legacy.GetBatchAsync(batch);
            Assert.Equal(2m, detail!.Batch.AvailableQuantity);
            Assert.Single(detail.Movements);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => inventory.GetBatchAsync(batch));

            var status = new ChangeBatchStatusRequest(batch, "quarantined", "Review this batch");
            gate.DenyOperation = BranchInventoryWriteOperation.BatchStatus;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => inventory.ChangeBatchStatusAsync(status));
            gate.DenyOperation = null;
            gate.SwitchAtCommit = true;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => inventory.ChangeBatchStatusAsync(status));
            Assert.Equal("active", (await legacy.GetBatchAsync(batch))!.Batch.Status);
            gate.SwitchAtCommit = false;
            await inventory.ChangeBatchStatusAsync(status);
            Assert.Equal("quarantined", (await legacy.GetBatchAsync(batch))!.Batch.Status);
            await inventory.ChangeBatchStatusAsync(new ChangeBatchStatusRequest(batch, "active", "Review is complete"));
            var adjust = new InventoryAdjustmentRequest(batch, 1m, "count_correction", "Verified count");
            gate.DenyOperation = BranchInventoryWriteOperation.Adjustment;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => inventory.AdjustAsync(adjust));
            gate.DenyOperation = null;
            gate.SwitchAtCommit = true;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => inventory.AdjustAsync(adjust));
            gate.SwitchAtCommit = false;
            Assert.Equal(2m, (await legacy.GetBatchAsync(batch))!.Batch.AvailableQuantity);

            await using var sqlite = new SqliteConnection($"Data Source={new ApplicationPaths(root).DatabasePath}");
            await sqlite.OpenAsync();
            await using var check = sqlite.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='branch_inventory_pending_adjustments';";
            Assert.Equal(0L, Convert.ToInt64(await check.ExecuteScalarAsync()));

            protection.WrongDatabase = true;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => inventory.AdjustAsync(adjust));
            protection.WrongDatabase = false;
            protection.SerializationFails = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => inventory.AdjustAsync(adjust));
            protection.SerializationFails = false;
            Assert.Equal(2m, (await legacy.GetBatchAsync(batch))!.Batch.AvailableQuantity);
            Assert.Equal(0L, Convert.ToInt64(await check.ExecuteScalarAsync()));

            var adjusted = await inventory.AdjustAsync(adjust);
            Assert.Equal(3m, adjusted.BalanceAfter);
            check.CommandText = "SELECT COUNT(*) FROM branch_inventory_pending_adjustments WHERE tenant_id=$tenant AND branch_id=$branch AND stock_location_id=$location AND user_id='user-inventory';";
            check.Parameters.AddWithValue("$tenant", identity.TenantId);
            check.Parameters.AddWithValue("$branch", branch.Id);
            check.Parameters.AddWithValue("$location", location.Id);
            Assert.Equal(1L, Convert.ToInt64(await check.ExecuteScalarAsync()));
            check.Parameters.Clear();
            check.CommandText = "SELECT payload FROM branch_inventory_pending_adjustments;";
            var original = Assert.IsType<string>(await check.ExecuteScalarAsync());
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(original)));
            check.CommandText = "SELECT original_payload_sha256 FROM branch_inventory_adjustment_staging_evidence;";
            Assert.Equal(digest, Assert.IsType<string>(await check.ExecuteScalarAsync()));
            check.CommandText = "SELECT protected_evidence FROM branch_inventory_adjustment_staging_evidence;";
            Assert.Equal(SyntheticStageProtection.Opaque, Assert.IsType<byte[]>(await check.ExecuteScalarAsync()));
            check.CommandText = """
                CREATE TRIGGER reject_evidence BEFORE INSERT ON branch_inventory_adjustment_staging_evidence
                BEGIN SELECT RAISE(ABORT, 'synthetic protected write failure'); END;
                """;
            await check.ExecuteNonQueryAsync();
            await Assert.ThrowsAsync<SqliteException>(() => inventory.AdjustAsync(adjust));
            Assert.Equal(3m, (await legacy.GetBatchAsync(batch))!.Batch.AvailableQuantity);
            check.CommandText = "SELECT payload FROM branch_inventory_pending_adjustments;";
            Assert.Equal(original, Assert.IsType<string>(await check.ExecuteScalarAsync()));
            check.CommandText = "SELECT COUNT(*) FROM branch_inventory_pending_adjustments;";
            Assert.Equal(1L, Convert.ToInt64(await check.ExecuteScalarAsync()));
            check.CommandText = "SELECT COUNT(*) FROM branch_inventory_adjustment_staging_evidence;";
            Assert.Equal(1L, Convert.ToInt64(await check.ExecuteScalarAsync()));
            check.CommandText = "SELECT COUNT(*) FROM cloud_sync_outbox WHERE event_type='inventory.adjusted';";
            Assert.Equal(0L, Convert.ToInt64(await check.ExecuteScalarAsync()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    private sealed class SyntheticStageProtection : IBranchInventoryAdjustmentStagingProtection
    {
        public static readonly byte[] Opaque = [42, 80, 99];
        public bool WrongDatabase { get; set; }
        public bool SerializationFails { get; set; }
        public VerifiedInventoryAdjustmentStage DemandCurrent(InventoryAdjustmentStagingBinding exact)
        {
            var now = DateTimeOffset.UtcNow;
            return new(WrongDatabase ? exact with { DatabaseInstanceId = Guid.NewGuid() } : exact,
                new string('a', 64), now, now.AddSeconds(-1), now.AddMinutes(1));
        }

        public byte[] Protect(VerifiedInventoryAdjustmentStage verified) => SerializationFails
            ? throw new InvalidOperationException("Synthetic serializer failure.")
            : Opaque;
    }

    private sealed class BranchGate(BranchInventoryWriteScope scope) : IBranchInventoryWriteAuthority
    {
        private BranchInventoryWriteScope _scope = scope;
        public bool SwitchAtCommit { get; set; }

        public BranchInventoryWriteOperation? DenyOperation { get; set; }

        public BranchInventoryWriteScope DemandCurrent(BranchInventoryWriteOperation operation) =>
            operation == DenyOperation ? throw new UnauthorizedAccessException() : _scope;

        public void Commit(BranchInventoryWriteOperation operation, BranchInventoryWriteScope expected, Action commit, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (SwitchAtCommit)
                _scope = _scope with { Branch = _scope.Branch with { AccessStamp = Guid.NewGuid() } };
            commit();
        }
    }

    [Fact]
    public async Task Inventory_defaults_and_opening_stock_create_audited_batch()
    {
        var root = CreateTemporaryRoot();

        try
        {
            await using var provider = BuildProvider(root);
            await InitializeAsync(provider);

            var inventory = provider.GetRequiredService<IInventoryService>();
            var catalog = provider.GetRequiredService<IMedicineCatalogService>();

            await inventory.EnsureDefaultsAsync();
            await inventory.EnsureDefaultsAsync();

            var references = await inventory.GetReferenceDataAsync();
            var branch = Assert.Single(references.Branches);
            var location = Assert.Single(references.Locations);

            Assert.Equal("MAIN", branch.Code);
            Assert.True(branch.IsDefault);
            Assert.Equal("MAIN", location.Code);
            Assert.True(location.IsDefault);

            var medicineId = await CreateMedicineAsync(catalog, "INV-001", "Inventory Medicine");
            var batchId = await inventory.CreateOpeningStockAsync(
                new CreateOpeningStockRequest(
                    medicineId,
                    location.Id,
                    "LOT-001",
                    new DateOnly(2026, 9, 1),
                    new DateOnly(2027, 9, 1),
                    10m,
                    50m,
                    75m,
                    "Opening count"));

            var detail = await inventory.GetBatchAsync(batchId);
            Assert.NotNull(detail);
            Assert.Equal(10m, detail!.Batch.ReceivedQuantity);
            Assert.Equal(10m, detail.Batch.AvailableQuantity);
            Assert.Equal(50m, detail.Batch.PurchaseCost);
            Assert.Equal(75m, detail.Batch.SalePrice);
            Assert.Equal("active", detail.Batch.Status);

            var movement = Assert.Single(detail.Movements);
            Assert.Equal("opening_stock", movement.MovementType);
            Assert.Equal(10m, movement.QuantityDelta);
            Assert.Equal(10m, movement.BalanceAfter);
            Assert.Equal("Opening count", movement.Reason);

            var sameBatchId = await inventory.CreateOpeningStockAsync(
                new CreateOpeningStockRequest(
                    medicineId,
                    location.Id,
                    "LOT-001",
                    new DateOnly(2026, 9, 1),
                    new DateOnly(2027, 9, 1),
                    10m,
                    70m,
                    80m,
                    "Second opening count"));

            Assert.Equal(batchId, sameBatchId);

            var updated = await inventory.GetBatchAsync(batchId);
            Assert.NotNull(updated);
            Assert.Equal(20m, updated!.Batch.ReceivedQuantity);
            Assert.Equal(20m, updated.Batch.AvailableQuantity);
            Assert.Equal(60m, updated.Batch.PurchaseCost);
            Assert.Equal(80m, updated.Batch.SalePrice);
            Assert.Equal(2, updated.Movements.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Negative_adjustment_rolls_back_without_partial_inventory_state()
    {
        var root = CreateTemporaryRoot();

        try
        {
            await using var provider = BuildProvider(root);
            await InitializeAsync(provider);

            var inventory = provider.GetRequiredService<IInventoryService>();
            var catalog = provider.GetRequiredService<IMedicineCatalogService>();
            await inventory.EnsureDefaultsAsync();
            var location = (await inventory.GetReferenceDataAsync()).Locations.Single();

            var medicineId = await CreateMedicineAsync(catalog, "INV-GUARD", "Guard Medicine");
            var batchId = await inventory.CreateOpeningStockAsync(
                new CreateOpeningStockRequest(
                    medicineId,
                    location.Id,
                    "GUARD-1",
                    null,
                    new DateOnly(2027, 1, 1),
                    5m,
                    10m,
                    15m,
                    null));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                inventory.AdjustAsync(
                    new InventoryAdjustmentRequest(
                        batchId,
                        -6m,
                        "count_correction",
                        "Impossible negative count")));

            var detail = await inventory.GetBatchAsync(batchId);
            Assert.NotNull(detail);
            Assert.Equal(5m, detail!.Batch.AvailableQuantity);
            Assert.Single(detail.Movements);
            Assert.DoesNotContain(detail.Movements, x => x.MovementType == "adjustment");

            var paths = provider.GetRequiredService<ApplicationPaths>();
            await using var connection = new SqliteConnection($"Data Source={paths.DatabasePath}");
            await connection.OpenAsync();

            await using var count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM inventory_adjustments;";
            Assert.Equal(0L, Convert.ToInt64(await count.ExecuteScalarAsync()));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Adjustment_blocked_at_commit_rolls_back_records_stock_outbox_and_sequence()
    {
        var root = CreateTemporaryRoot();
        var gate = new AdjustmentWriteGate { BlockAtCommit = true };

        try
        {
            await using var provider = BuildProvider(root, gate);
            await InitializeAsync(provider);

            var inventory = provider.GetRequiredService<IInventoryService>();
            var catalog = provider.GetRequiredService<IMedicineCatalogService>();
            await inventory.EnsureDefaultsAsync();
            var location = (await inventory.GetReferenceDataAsync()).Locations.Single();
            var medicine = await CreateMedicineAsync(catalog, "INV-COMMIT-GUARD", "Commit guard test");
            var batch = await OpenAsync(inventory, medicine, location.Id, "COMMIT-GUARD", new DateOnly(2035, 1, 1), 5m);
            var request = new InventoryAdjustmentRequest(batch, -2m, "damage", "Unposted test adjustment");

            var rejected = await Assert.ThrowsAsync<OperationalWriteBlockedException>(() => inventory.AdjustAsync(request));
            Assert.Equal(OperationalWriteBlock.Expired, rejected.Reason);
            Assert.Equal(1, gate.Admissions);
            Assert.Equal(1, gate.CommitAttempts);
            var unchanged = await inventory.GetBatchAsync(batch);
            Assert.Equal(5m, unchanged!.Batch.AvailableQuantity);
            Assert.Single(unchanged.Movements);

            var paths = provider.GetRequiredService<ApplicationPaths>();
            await using var db = new SqliteConnection($"Data Source={paths.DatabasePath};Mode=ReadOnly");
            await db.OpenAsync();

            async Task<long> CountAsync(string sql)
            {
                await using var query = db.CreateCommand();
                query.CommandText = sql;
                return Convert.ToInt64(await query.ExecuteScalarAsync());
            }

            Assert.Equal(0L, await CountAsync("SELECT COUNT(*) FROM inventory_adjustments"));
            Assert.Equal(0L, await CountAsync("SELECT COUNT(*) FROM inventory_adjustment_lines"));
            Assert.Equal(0L, await CountAsync("SELECT COUNT(*) FROM cloud_sync_outbox WHERE event_type='inventory.adjusted'"));
            Assert.Equal(0L, await CountAsync("SELECT COUNT(*) FROM local_sequences WHERE \"Key\"='inventory-adjustment'"));

            gate.BlockAtCommit = false;
            var committed = await inventory.AdjustAsync(request);
            Assert.Equal(3m, committed.BalanceAfter);
            Assert.EndsWith("-000001", committed.Number, StringComparison.Ordinal);
            Assert.Equal(1L, await CountAsync("SELECT COUNT(*) FROM inventory_adjustments"));
            Assert.Equal(1L, await CountAsync("SELECT COUNT(*) FROM inventory_adjustment_lines"));
            Assert.Equal(1L, await CountAsync("SELECT COUNT(*) FROM cloud_sync_outbox WHERE event_type='inventory.adjusted'"));
            Assert.Equal(1L, await CountAsync("SELECT \"CurrentValue\" FROM local_sequences WHERE \"Key\"='inventory-adjustment'"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Adjustment_and_batch_status_changes_are_audited()
    {
        var root = CreateTemporaryRoot();

        try
        {
            await using var provider = BuildProvider(root);
            await InitializeAsync(provider);

            var inventory = provider.GetRequiredService<IInventoryService>();
            var catalog = provider.GetRequiredService<IMedicineCatalogService>();
            await inventory.EnsureDefaultsAsync();
            var location = (await inventory.GetReferenceDataAsync()).Locations.Single();

            var medicineId = await CreateMedicineAsync(catalog, "INV-AUDIT", "Audit Medicine");
            var batchId = await inventory.CreateOpeningStockAsync(
                new CreateOpeningStockRequest(
                    medicineId,
                    location.Id,
                    "AUDIT-1",
                    null,
                    new DateOnly(2027, 6, 1),
                    10m,
                    20m,
                    30m,
                    null));

            var adjustment = await inventory.AdjustAsync(
                new InventoryAdjustmentRequest(
                    batchId,
                    -2m,
                    "damage",
                    "Two damaged units"));

            Assert.StartsWith("ADJ-", adjustment.Number, StringComparison.Ordinal);
            Assert.Equal(8m, adjustment.BalanceAfter);

            await inventory.ChangeBatchStatusAsync(
                new ChangeBatchStatusRequest(
                    batchId,
                    "quarantined",
                    "Quality review"));

            var detail = await inventory.GetBatchAsync(batchId);
            Assert.NotNull(detail);
            Assert.Equal(8m, detail!.Batch.AvailableQuantity);
            Assert.Equal("quarantined", detail.Batch.Status);
            Assert.Contains(detail.Movements, movement =>
                movement.MovementType == "adjustment" &&
                movement.QuantityDelta == -2m &&
                movement.BalanceAfter == 8m);

            var status = Assert.Single(detail.StatusEvents);
            Assert.Equal("active", status.FromStatus);
            Assert.Equal("quarantined", status.ToStatus);
            Assert.Equal("Quality review", status.Reason);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Fefo_skips_expired_and_non_active_batches_and_is_idempotent()
    {
        var root = CreateTemporaryRoot();

        try
        {
            await using var provider = BuildProvider(root);
            await InitializeAsync(provider);

            var inventory = provider.GetRequiredService<IInventoryService>();
            var allocation = provider.GetRequiredService<IStockAllocationService>();
            var catalog = provider.GetRequiredService<IMedicineCatalogService>();

            await inventory.EnsureDefaultsAsync();
            var location = (await inventory.GetReferenceDataAsync()).Locations.Single();
            var medicineId = await CreateMedicineAsync(catalog, "INV-FEFO", "FEFO Medicine");

            var expired = await OpenAsync(inventory, medicineId, location.Id, "EXPIRED", new DateOnly(2020, 9, 29), 5m);
            var quarantined = await OpenAsync(inventory, medicineId, location.Id, "QUAR", new DateOnly(2030, 10, 10), 5m);
            var early = await OpenAsync(inventory, medicineId, location.Id, "EARLY", new DateOnly(2030, 10, 20), 5m);
            var late = await OpenAsync(inventory, medicineId, location.Id, "LATE", new DateOnly(2030, 12, 1), 5m);

            await inventory.ChangeBatchStatusAsync(
                new ChangeBatchStatusRequest(
                    quarantined,
                    "quarantined",
                    "Hold for review"));

            var request = new StockAllocationRequest(
                medicineId,
                location.Id,
                6m,
                "test_sale",
                "SALE-001",
                "sale-001",
                "FEFO regression",
                RequirePriced: true);

            var first = await allocation.ConsumeFefoAsync(request);
            Assert.Equal(2, first.Count);
            Assert.Equal(early, first[0].ProductBatchId);
            Assert.Equal(5m, first[0].Quantity);
            Assert.Equal(late, first[1].ProductBatchId);
            Assert.Equal(1m, first[1].Quantity);

            var replay = await allocation.ConsumeFefoAsync(request);
            Assert.Equal(
                first.Select(x => x.StockMovementId),
                replay.Select(x => x.StockMovementId));

            Assert.Equal(5m, (await inventory.GetBatchAsync(expired))!.Batch.AvailableQuantity);
            Assert.Equal(5m, (await inventory.GetBatchAsync(quarantined))!.Batch.AvailableQuantity);
            Assert.Equal(0m, (await inventory.GetBatchAsync(early))!.Batch.AvailableQuantity);
            Assert.Equal("depleted", (await inventory.GetBatchAsync(early))!.Batch.Status);
            Assert.Equal(4m, (await inventory.GetBatchAsync(late))!.Batch.AvailableQuantity);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Two_simultaneous_allocations_cannot_drive_stock_negative()
    {
        var root = CreateTemporaryRoot();

        try
        {
            await using var provider = BuildProvider(root);
            await InitializeAsync(provider);

            var inventory = provider.GetRequiredService<IInventoryService>();
            var allocation = provider.GetRequiredService<IStockAllocationService>();
            var catalog = provider.GetRequiredService<IMedicineCatalogService>();

            await inventory.EnsureDefaultsAsync();
            var location = (await inventory.GetReferenceDataAsync()).Locations.Single();
            var medicineId = await CreateMedicineAsync(catalog, "INV-CONC", "Concurrent Medicine");
            var batchId = await OpenAsync(
                inventory,
                medicineId,
                location.Id,
                "CONC-1",
                new DateOnly(2027, 1, 1),
                5m);

            async Task<bool> AttemptAsync(string saleId)
            {
                try
                {
                    await allocation.ConsumeFefoAsync(
                        new StockAllocationRequest(
                            medicineId,
                            location.Id,
                            4m,
                            "test_sale",
                            saleId,
                            saleId.ToLowerInvariant(),
                            RequirePriced: true));
                    return true;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }

            var outcomes = await Task.WhenAll(
                AttemptAsync("SALE-A"),
                AttemptAsync("SALE-B"));

            Assert.Equal(1, outcomes.Count(success => success));
            Assert.Equal(1, outcomes.Count(success => !success));

            var detail = await inventory.GetBatchAsync(batchId);
            Assert.NotNull(detail);
            Assert.Equal(1m, detail!.Batch.AvailableQuantity);
            Assert.DoesNotContain(detail.Movements, movement => movement.BalanceAfter < 0);
            Assert.Single(detail.Movements, x => x.MovementType == "sale");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    private static async Task InitializeAsync(ServiceProvider provider)
    {
        await provider.GetRequiredService<ILocalDatabaseInitializer>()
            .InitializeAsync("tenant-inventory");
    }

    private static async Task<string> CreateMedicineAsync(
        IMedicineCatalogService catalog,
        string code,
        string name) =>
        await catalog.CreateAsync(
            new SaveMedicineRequest(
                null,
                null,
                code,
                null,
                name,
                name,
                "500 mg",
                "Tablet",
                "box",
                "tablet",
                100m,
                10m,
                false,
                true,
                true,
                true,
                null));

    private static Task<string> OpenAsync(
        IInventoryService inventory,
        string medicineId,
        string locationId,
        string batch,
        DateOnly expiresAt,
        decimal quantity) =>
        inventory.CreateOpeningStockAsync(
            new CreateOpeningStockRequest(
                medicineId,
                locationId,
                batch,
                null,
                expiresAt,
                quantity,
                10m,
                20m,
                null));

    private static ServiceProvider BuildProvider(string root, IOperationalWriteGate? gate = null)
    {
        var services = new ServiceCollection();
        var paths = new ApplicationPaths(root);

        services.AddBusinessOSInfrastructure(paths);
        services.AddSingleton<IPermissionAuthorizer>(new AllowAllPermissionAuthorizer());
        services.AddSingleton<IUserSessionService>(new TestUserSessionService());
        if (gate is not null)
            services.AddSingleton(gate);
        services.AddBusinessOSPersistence();

        return services.BuildServiceProvider(validateScopes: true);
    }

    private static string CreateTemporaryRoot() =>
        Path.Combine(
            Path.GetTempPath(),
            "darmaltoon-inventory-tests",
            Guid.NewGuid().ToString("N"));

    private static void DeleteTemporaryRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class AdjustmentWriteGate : IOperationalWriteGate
    {
        public bool BlockAtCommit { get; set; }
        public int Admissions { get; private set; }
        public int CommitAttempts { get; private set; }

        public void DemandAdmission() => Admissions++;

        public void Commit(Action commit, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CommitAttempts++;
            if (BlockAtCommit)
                throw new OperationalWriteBlockedException(OperationalWriteBlock.Expired);
            commit();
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
