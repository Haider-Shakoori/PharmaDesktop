using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using Microsoft.Data.Sqlite;
using BusinessOS.Pharmacy.Application.Abstractions.Inventory;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

public sealed class InventoryService : IInventoryService
{
    private static readonly HashSet<string> AllowedBatchStatuses =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "active",
            "quarantined",
            "recalled",
            "damaged",
        };

    private static readonly HashSet<string> AllowedAdjustmentReasons =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "count_correction",
            "damage",
            "wastage",
            "found_stock",
            "other",
        };

    private readonly IDbContextFactory<PharmacyDbContext> _contextFactory;
    private readonly IPermissionAuthorizer _permissions;
    private readonly IUserSessionService _sessions;
    private readonly ILocalSequenceService _sequences;
    private readonly IClock _clock;
    private readonly StockLedger _ledger;
    private readonly IOperationalWriteGate? _writeGate;
    private readonly IBranchInventoryWriteAuthority? _branchWrites;
    private readonly IBranchInventoryAdjustmentStagingProtection? _stagingProtection;

    public InventoryService(
        IDbContextFactory<PharmacyDbContext> contextFactory,
        IPermissionAuthorizer permissions,
        IUserSessionService sessions,
        ILocalSequenceService sequences,
        IClock clock,
        StockLedger ledger,
        IOperationalWriteGate? writeGate = null,
        IBranchInventoryWriteAuthority? branchWrites = null,
        IBranchInventoryAdjustmentStagingProtection? stagingProtection = null)
    {
        _contextFactory = contextFactory;
        _permissions = permissions;
        _sessions = sessions;
        _sequences = sequences;
        _clock = clock;
        _ledger = ledger;
        _writeGate = writeGate;
        _branchWrites = branchWrites;
        _stagingProtection = stagingProtection;
    }

    public async Task EnsureDefaultsAsync(
        CancellationToken cancellationToken = default)
    {
        DemandLegacyInventoryPath();
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await InventoryWriteTransaction.BeginAsync(
            context,
            cancellationToken);

        var now = _clock.UtcNow;

        var branch = await context.Set<BranchEntity>()
            .SingleOrDefaultAsync(x => x.Code == "MAIN", cancellationToken);

        if (branch is null)
        {
            branch = new BranchEntity
            {
                Id = Guid.CreateVersion7().ToString(),
                Code = "MAIN",
                Name = "Main Branch",
                IsDefault = true,
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now,
            };
            context.Add(branch);
            await context.SaveChangesAsync(cancellationToken);
        }

        var location = await context.Set<StockLocationEntity>()
            .SingleOrDefaultAsync(
                x => x.BranchId == branch.Id && x.Code == "MAIN",
                cancellationToken);

        if (location is null)
        {
            location = new StockLocationEntity
            {
                Id = Guid.CreateVersion7().ToString(),
                BranchId = branch.Id,
                Code = "MAIN",
                Name = "Main Stock",
                Kind = "store",
                IsDefault = true,
                IsActive = true,
                CreatedAt = now,
                UpdatedAt = now,
            };
            context.Add(location);
            await context.SaveChangesAsync(cancellationToken);
        }

        await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
    }

    public async Task<InventoryReferenceData> GetReferenceDataAsync(
        CancellationToken cancellationToken = default)
    {
        DemandLegacyInventoryPath();
        DemandView();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var branches = await context.Set<BranchEntity>()
            .AsNoTracking()
            .OrderByDescending(x => x.IsDefault)
            .ThenBy(x => x.Name)
            .Select(x => new BranchReferenceItem(
                x.Id,
                x.Code,
                x.Name,
                x.IsDefault,
                x.IsActive))
            .ToListAsync(cancellationToken);

        var locations = await context.Set<StockLocationEntity>()
            .AsNoTracking()
            .Include(x => x.Branch)
            .OrderByDescending(x => x.IsDefault)
            .ThenBy(x => x.Name)
            .Select(x => new StockLocationReferenceItem(
                x.Id,
                x.BranchId,
                x.Branch.Name,
                x.Code,
                x.Name,
                x.Kind,
                x.IsDefault,
                x.IsActive))
            .ToListAsync(cancellationToken);

        return new InventoryReferenceData(branches, locations);
    }

    public async Task<IReadOnlyList<InventoryBatchListItem>> SearchBatchesAsync(
        InventoryBatchFilter filter,
        CancellationToken cancellationToken = default)
    {
        DemandLegacyInventoryPath();
        DemandView();

        var take = Math.Clamp(filter.Take, 1, 1000);
        var nearExpiryDays = Math.Clamp(filter.NearExpiryDays, 1, 3650);
        var businessDate = filter.BusinessDate ?? StockLedger.BusinessDate(_clock.UtcNow);
        var nearExpiryDate = businessDate.AddDays(nearExpiryDays);
        var search = filter.Search?.Trim();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var query = context.Set<ProductBatchEntity>()
            .AsNoTracking()
            .Include(x => x.Medicine)
            .Include(x => x.StockLocation)
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search}%";
            query = query.Where(x =>
                (x.BatchNumber != null && EF.Functions.Like(x.BatchNumber, pattern)) ||
                EF.Functions.Like(x.Medicine.BrandName, pattern) ||
                (x.Medicine.GenericName != null && EF.Functions.Like(x.Medicine.GenericName, pattern)) ||
                EF.Functions.Like(x.Medicine.MedicineCode, pattern));
        }

        if (!string.IsNullOrWhiteSpace(filter.Status))
        {
            query = query.Where(x => x.Status == filter.Status);
        }

        if (!string.IsNullOrWhiteSpace(filter.StockLocationId))
        {
            query = query.Where(x => x.StockLocationId == filter.StockLocationId);
        }

        query = filter.Expiry?.Trim().ToLowerInvariant() switch
        {
            null or "" => query,
            "expired" => query.Where(x => x.ExpiresAt != null && x.ExpiresAt < businessDate),
            "near" => query.Where(x =>
                x.ExpiresAt != null &&
                x.ExpiresAt >= businessDate &&
                x.ExpiresAt <= nearExpiryDate),
            "no_expiry" => query.Where(x => x.ExpiresAt == null),
            _ => throw new ArgumentException("Unsupported expiry filter.", nameof(filter)),
        };

        var batches = await query
            .OrderBy(x => x.ExpiresAt == null)
            .ThenBy(x => x.ExpiresAt)
            .ThenBy(x => x.Medicine.BrandName)
            .ThenBy(x => x.Id)
            .Take(take)
            .ToListAsync(cancellationToken);

        return batches
            .Select(x => ToListItem(x, businessDate, nearExpiryDate))
            .ToList();
    }

    public async Task<InventorySummary> GetSummaryAsync(
        CancellationToken cancellationToken = default)
    {
        DemandLegacyInventoryPath();
        DemandView();

        var businessDate = StockLedger.BusinessDate(_clock.UtcNow);

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        var rows = await context.Set<ProductBatchEntity>()
            .AsNoTracking()
            .Where(x => x.AvailableQuantity > 0m)
            .Select(x => new
            {
                x.AvailableQuantity,
                x.PurchaseCost,
                x.SalePrice,
                x.Status,
                x.ExpiresAt,
            })
            .ToListAsync(cancellationToken);

        decimal totalStockCost = 0m;
        decimal potentialSalesValue = 0m;
        decimal potentialSellableCost = 0m;
        var sellableBatchCount = 0;

        foreach (var row in rows)
        {
            var quantity = row.AvailableQuantity;
            totalStockCost += quantity * row.PurchaseCost;

            var expired =
                row.ExpiresAt is not null &&
                row.ExpiresAt.Value < businessDate;
            var sellable =
                string.Equals(
                    row.Status,
                    "active",
                    StringComparison.OrdinalIgnoreCase) &&
                !expired &&
                row.SalePrice is not null;

            if (!sellable)
            {
                continue;
            }

            sellableBatchCount++;
            potentialSalesValue += quantity * row.SalePrice!.Value;
            potentialSellableCost += quantity * row.PurchaseCost;
        }

        return new InventorySummary(
            decimal.Round(totalStockCost, 4, MidpointRounding.AwayFromZero),
            decimal.Round(potentialSalesValue, 4, MidpointRounding.AwayFromZero),
            decimal.Round(
                potentialSalesValue - potentialSellableCost,
                4,
                MidpointRounding.AwayFromZero),
            decimal.Round(
                rows.Sum(x => x.AvailableQuantity),
                4,
                MidpointRounding.AwayFromZero),
            rows.Count,
            sellableBatchCount);
    }

    public async Task<InventoryBatchDetail?> GetBatchAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        DemandLegacyInventoryPath();
        DemandView();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var batch = await context.Set<ProductBatchEntity>()
            .AsNoTracking()
            .Include(x => x.Medicine)
            .Include(x => x.StockLocation)
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (batch is null)
        {
            return null;
        }

        var movements = await context.Set<StockMovementEntity>()
            .AsNoTracking()
            .Where(x => x.ProductBatchId == id)
            .OrderByDescending(x => x.Id)
            .Take(100)
            .Select(x => new StockMovementItem(
                x.Id,
                x.MovementType,
                x.QuantityDelta,
                x.BalanceAfter,
                x.UnitCost,
                x.SourceType,
                x.SourceId,
                x.SourceLineId,
                x.Reason,
                x.IdempotencyKey,
                x.ActorId,
                x.OccurredAt))
            .ToListAsync(cancellationToken);

        var statusEvents = await context.Set<BatchStatusEventEntity>()
            .AsNoTracking()
            .Where(x => x.ProductBatchId == id)
            .OrderByDescending(x => x.Id)
            .Take(50)
            .Select(x => new BatchStatusEventItem(
                x.Id,
                x.FromStatus,
                x.ToStatus,
                x.Reason,
                x.ActorId,
                x.ChangedAt))
            .ToListAsync(cancellationToken);

        var businessDate = StockLedger.BusinessDate(_clock.UtcNow);

        return new InventoryBatchDetail(
            ToListItem(batch, businessDate, businessDate.AddDays(90)),
            movements,
            statusEvents);
    }

    public async Task<string> CreateOpeningStockAsync(
        CreateOpeningStockRequest request,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("inventory.manage");
        ValidateOpeningStock(request);

        var actorId = CurrentUserId();
        var scope = CaptureInventoryWriteScope(BranchInventoryWriteOperation.OpeningStock, actorId, request.StockLocationId);
        var authorizedBranchId = scope?.Branch.BranchId;
        var quantity = StockLedger.Scale(request.Quantity);
        var purchaseCost = StockLedger.ScaleMoney(request.PurchaseCost);
        decimal? salePrice = request.SalePrice is null
            ? null
            : StockLedger.ScaleMoney(request.SalePrice.Value);
        var operationId = Guid.CreateVersion7().ToString();
        var importKey = request.ImportIdempotencyKey;
        if (importKey is not null && (importKey.Length != 64 || !importKey.All(Uri.IsHexDigit)))
            throw new ArgumentException("Invalid inventory import identity.");
        var movementKey = importKey is null ? $"opening:{operationId}" : $"opening:csv:v1:{importKey.ToUpperInvariant()}";
        var batchKey = BuildBatchKey(
            request.BatchNumber,
            request.ExpiresAt,
            operationId);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await InventoryWriteTransaction.BeginAsync(
            context,
            cancellationToken);

        await DemandLocalIdentityAsync(context, scope, cancellationToken);

        if (importKey is not null)
        {
            var prior = await context.Set<StockMovementEntity>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.IdempotencyKey == movementKey, cancellationToken);
            if (prior is not null)
            {
                if (prior.MovementType != "opening_stock" || prior.MedicineId != request.MedicineId ||
                    prior.StockLocationId != request.StockLocationId || prior.QuantityDelta != quantity ||
                    prior.UnitCost != purchaseCost)
                    throw new InvalidOperationException("Inventory import identity conflicts with a previous row.");
                await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
                return prior.ProductBatchId;
            }
        }

        var medicine = await context.Set<MedicineEntity>()
            .SingleOrDefaultAsync(
                x => x.Id == request.MedicineId && x.IsActive,
                cancellationToken)
            ?? throw new InvalidOperationException("Medicine was not found or is inactive.");

        var location = await context.Set<StockLocationEntity>()
            .Include(x => x.Branch)
            .SingleOrDefaultAsync(
                x => x.Id == request.StockLocationId &&
                     x.IsActive &&
                     x.Branch.IsActive &&
                     (authorizedBranchId == null || x.BranchId == authorizedBranchId),
                cancellationToken)
            ?? throw new InvalidOperationException("Stock location was not found or is inactive.");

        var batch = await context.Set<ProductBatchEntity>()
            .SingleOrDefaultAsync(
                x => x.MedicineId == medicine.Id &&
                     x.StockLocationId == location.Id &&
                     x.BatchKey == batchKey,
                cancellationToken);

        if (scope is not null && batch is not null && batch.BranchId != scope.Branch.BranchId)
            throw BranchWriteDenied();

        var now = _clock.UtcNow;

        if (batch is null)
        {
            batch = new ProductBatchEntity
            {
                Id = Guid.CreateVersion7().ToString(),
                MedicineId = medicine.Id,
                BranchId = location.BranchId,
                StockLocationId = location.Id,
                BatchNumber = NormalizeOptional(request.BatchNumber, 120),
                BatchKey = batchKey,
                ManufacturedAt = request.ManufacturedAt,
                ExpiresAt = request.ExpiresAt,
                Status = "active",
                ReceivedQuantity = 0m,
                AvailableQuantity = 0m,
                PurchaseCost = 0m,
                SalePrice = salePrice,
                CreatedAt = now,
                UpdatedAt = now,
            };
            context.Add(batch);
            await context.SaveChangesAsync(cancellationToken);
        }

        var oldReceived = batch.ReceivedQuantity;
        var newReceived = StockLedger.Scale(oldReceived + quantity);
        var oldCostTotal = oldReceived * batch.PurchaseCost;
        var incomingCostTotal = quantity * purchaseCost;

        batch.ReceivedQuantity = newReceived;
        batch.PurchaseCost = newReceived == 0m
            ? 0m
            : StockLedger.ScaleMoney((oldCostTotal + incomingCostTotal) / newReceived);

        if (salePrice is not null)
        {
            batch.SalePrice = salePrice;
        }

        batch.UpdatedAt = now;
        await context.SaveChangesAsync(cancellationToken);

        await _ledger.RecordAsync(
            context,
            batch,
            quantity,
            "opening_stock",
            "opening_stock",
            operationId,
            movementKey,
            actorId,
            null,
            NormalizeOptional(request.Notes, 255) ?? "Opening stock",
            purchaseCost,
            null,
            cancellationToken);

        await CommitInventoryWriteAsync(context, transaction, scope, BranchInventoryWriteOperation.OpeningStock, actorId, cancellationToken);
        return batch.Id;
    }

    public async Task<InventoryAdjustmentResult> AdjustAsync(
        InventoryAdjustmentRequest request,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("inventory.adjust");
        ValidateAdjustment(request);

        _writeGate?.DemandAdmission();
        var actorId = CurrentUserId();
        var scope = CaptureInventoryWriteScope(BranchInventoryWriteOperation.Adjustment, actorId);
        // Existing installations keep their current allocation behavior. With
        // the gate enabled, even the sequence is part of the adjustment transaction.
        var sequence = _writeGate is null && scope is null
            ? await _sequences.NextAsync("inventory-adjustment", cancellationToken)
            : 0L;
        var now = _clock.UtcNow;

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await InventoryWriteTransaction.BeginAsync(
            context,
            cancellationToken);

        await DemandLocalIdentityAsync(context, scope, cancellationToken);
        var batch = await FindAuthorizedBatchAsync(context, request.ProductBatchId, scope, cancellationToken);
        if (_writeGate is not null || scope is not null)
        {
            sequence = await LocalSequenceService.NextInTransactionAsync(
                transaction, "inventory-adjustment", now, cancellationToken);
        }
        var number = $"ADJ-{StockLedger.BusinessDate(now):yyyyMMdd}-{sequence:000000}";

        if (string.Equals(batch.Status, "recalled", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Recalled stock cannot be adjusted until its status is reviewed.");
        }

        var adjustment = new InventoryAdjustmentEntity
        {
            Id = Guid.CreateVersion7().ToString(),
            Number = number,
            StockLocationId = batch.StockLocationId,
            ReasonCode = request.ReasonCode,
            Status = "draft",
            Notes = request.Reason,
            CreatedBy = actorId,
            CreatedAt = now,
            UpdatedAt = now,
        };

        var line = new InventoryAdjustmentLineEntity
        {
            Id = Guid.CreateVersion7().ToString(),
            InventoryAdjustmentId = adjustment.Id,
            ProductBatchId = batch.Id,
            QuantityDelta = StockLedger.Scale(request.QuantityDelta),
            Reason = request.Reason,
            CreatedAt = now,
            UpdatedAt = now,
        };

        context.Add(adjustment);
        context.Add(line);
        await context.SaveChangesAsync(cancellationToken);

        var movement = await _ledger.RecordAsync(
            context,
            batch,
            line.QuantityDelta,
            "adjustment",
            "inventory_adjustment",
            adjustment.Id,
            $"adjustment:{adjustment.Id}:{line.Id}",
            actorId,
            line.Id,
            request.Reason,
            batch.PurchaseCost,
            $"{{\"reason_code\":\"{request.ReasonCode}\"}}",
            cancellationToken);

        adjustment.Status = "posted";
        adjustment.PostedBy = actorId;
        adjustment.PostedAt = _clock.UtcNow;
        adjustment.UpdatedAt = adjustment.PostedAt.Value;

        var medicine = await context.Set<MedicineEntity>()
            .SingleAsync(x => x.Id == batch.MedicineId, cancellationToken);
        var location = await context.Set<StockLocationEntity>()
            .SingleAsync(x => x.Id == batch.StockLocationId, cancellationToken);
        PendingAdjustmentStage? pendingStage = null;
        if (scope is null)
            CloudSyncOutboxWriter.QueueInventoryAdjustment(
                context, _sessions.Current, adjustment, line, batch, medicine, location, _clock.UtcNow);
        else
            pendingStage = await StageBranchAdjustmentAsync(transaction, scope, adjustment, line, batch, medicine, cancellationToken);

        await context.SaveChangesAsync(cancellationToken);
        await CommitInventoryWriteAsync(context, transaction, scope, BranchInventoryWriteOperation.Adjustment,
            actorId, cancellationToken, pendingStage);

        return new InventoryAdjustmentResult(
            adjustment.Id,
            adjustment.Number,
            movement.BalanceAfter,
            adjustment.PostedAt.Value);
    }

    public async Task ChangeBatchStatusAsync(
        ChangeBatchStatusRequest request,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("inventory.status");
        ValidateStatusChange(request);

        var actorId = CurrentUserId();
        var scope = CaptureInventoryWriteScope(BranchInventoryWriteOperation.BatchStatus, actorId);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await InventoryWriteTransaction.BeginAsync(
            context,
            cancellationToken);

        await DemandLocalIdentityAsync(context, scope, cancellationToken);
        var batch = await FindAuthorizedBatchAsync(context, request.ProductBatchId, scope, cancellationToken);

        if (string.Equals(batch.Status, request.Status, StringComparison.OrdinalIgnoreCase))
        {
            await CommitInventoryWriteAsync(context, transaction, scope, BranchInventoryWriteOperation.BatchStatus, actorId, cancellationToken);
            return;
        }

        var now = _clock.UtcNow;
        var from = batch.Status;
        batch.Status = request.Status.ToLowerInvariant();
        batch.UpdatedAt = now;

        context.Add(new BatchStatusEventEntity
        {
            Id = Guid.CreateVersion7().ToString(),
            ProductBatchId = batch.Id,
            FromStatus = from,
            ToStatus = batch.Status,
            Reason = request.Reason.Trim(),
            ActorId = actorId,
            ChangedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        });

        await context.SaveChangesAsync(cancellationToken);
        await CommitInventoryWriteAsync(context, transaction, scope, BranchInventoryWriteOperation.BatchStatus, actorId, cancellationToken);
    }

    private void DemandLegacyInventoryPath()
    {
        if (_branchWrites is not null)
            throw BranchWriteDenied();
    }

    private BranchInventoryWriteScope? CaptureInventoryWriteScope(BranchInventoryWriteOperation operation, string userId, string? locationId = null)
    {
        if (_branchWrites is null)
            return null;
        var scope = _branchWrites.DemandCurrent(operation);
        if (scope is null || scope.Branch is null || scope.Branch.AllowedLocationIds is null ||
            string.IsNullOrWhiteSpace(scope.Branch.BranchId) || string.IsNullOrWhiteSpace(scope.Branch.TenantId) ||
            scope.Branch.DatabaseInstanceId == Guid.Empty || scope.Branch.AccessStamp == Guid.Empty ||
            scope.UserId != userId || _sessions.Current?.TenantId != scope.Branch.TenantId ||
            scope.Branch.AllowedLocationIds.Count == 0 ||
            (locationId is not null && !scope.Branch.AllowedLocationIds.Contains(locationId, StringComparer.Ordinal)))
            throw BranchWriteDenied();

        return scope with { Branch = scope.Branch with
        {
            AllowedLocationIds = scope.Branch.AllowedLocationIds.ToHashSet(StringComparer.Ordinal)
        } };
    }

    private Task CommitInventoryWriteAsync(
        PharmacyDbContext context, SqliteTransaction transaction, BranchInventoryWriteScope? scope, BranchInventoryWriteOperation operation, string userId, CancellationToken ct, PendingAdjustmentStage? pendingStage = null)
    {
        if (scope is null)
        {
            if (operation != BranchInventoryWriteOperation.Adjustment || _writeGate is null)
                return InventoryWriteTransaction.CommitAsync(context, transaction, ct);
            _writeGate.Commit(() => InventoryWriteTransaction.Commit(context, transaction, ct), ct);
            return Task.CompletedTask;
        }

        var committed = false;
        _branchWrites!.Commit(operation, scope, () =>
        {
            if (committed) throw BranchWriteDenied();
            ct.ThrowIfCancellationRequested();
            var current = _branchWrites.DemandCurrent(operation);
            if (current is null || current.Branch is null || current.Branch.AllowedLocationIds is null || current.UserId != userId || _sessions.Current?.UserId != userId ||
                _sessions.Current?.TenantId != scope.Branch.TenantId ||
                current.Branch.TenantId != scope.Branch.TenantId || current.Branch.BranchId != scope.Branch.BranchId ||
                current.Branch.DatabaseInstanceId != scope.Branch.DatabaseInstanceId ||
                current.Branch.AccessStamp != scope.Branch.AccessStamp ||
                !scope.Branch.AllowedLocationIds.SetEquals(current.Branch.AllowedLocationIds))
                throw BranchWriteDenied();
            _permissions.Demand(RequiredInventoryPermission(operation));
            void Commit()
            {
                if (operation == BranchInventoryWriteOperation.Adjustment)
                    WriteProtectedStage(transaction, scope, pendingStage ?? throw BranchWriteDenied(), ct);
                InventoryWriteTransaction.Commit(context, transaction, ct);
            }
            if (operation == BranchInventoryWriteOperation.Adjustment && _writeGate is not null)
                _writeGate.Commit(Commit, ct);
            else
                Commit();
            committed = true;
        }, ct);
        if (!committed) throw BranchWriteDenied();
        return Task.CompletedTask;
    }

    private static async Task DemandLocalIdentityAsync(PharmacyDbContext context, BranchInventoryWriteScope? scope, CancellationToken ct)
    {
        if (scope is not null && !await context.Set<LocalDatabaseIdentityEntity>().AsNoTracking().AnyAsync(
            row => row.Id == 1 && row.TenantId == scope.Branch.TenantId &&
                row.DatabaseInstanceId == scope.Branch.DatabaseInstanceId, ct))
            throw BranchWriteDenied();
    }

    private static async Task<ProductBatchEntity> FindAuthorizedBatchAsync(
        PharmacyDbContext context, string batchId, BranchInventoryWriteScope? scope, CancellationToken ct)
    {
        var rows = context.Set<ProductBatchEntity>().Where(x => x.Id == batchId);
        if (scope is not null)
        {
            var branchId = scope.Branch.BranchId;
            var locations = scope.Branch.AllowedLocationIds.ToArray();
            rows = rows.Where(row => row.BranchId == branchId && row.StockLocation.BranchId == branchId &&
                row.StockLocation.IsActive && row.StockLocation.Branch.IsActive && locations.Contains(row.StockLocationId));
        }
        var batch = await rows.SingleOrDefaultAsync(ct);
        if (batch is not null) return batch;
        if (scope is not null) throw BranchWriteDenied();
        throw new InvalidOperationException("Product batch was not found.");
    }

    // Same database and transaction as the inventory ledger; deliberately
    // separate from the tenant-wide legacy uploader. No automatic promotion
    // or deletion: the later scoped uploader must explicitly adopt this row.
    private static async Task<PendingAdjustmentStage> StageBranchAdjustmentAsync(
        SqliteTransaction transaction, BranchInventoryWriteScope scope, InventoryAdjustmentEntity adjustment,
        InventoryAdjustmentLineEntity line, ProductBatchEntity batch, MedicineEntity medicine, CancellationToken ct)
    {
        using var cmd = transaction.Connection!.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS branch_inventory_pending_adjustments (
                idempotency_key TEXT PRIMARY KEY NOT NULL,
                tenant_id TEXT NOT NULL,
                branch_id TEXT NOT NULL,
                stock_location_id TEXT NOT NULL,
                user_id TEXT NOT NULL,
                payload TEXT NOT NULL
            );
            """;
        await cmd.ExecuteNonQueryAsync(ct);
        cmd.CommandText = """
            INSERT INTO branch_inventory_pending_adjustments
                (idempotency_key, tenant_id, branch_id, stock_location_id, user_id, payload)
            VALUES ($key, $tenant, $branch, $location, $user, $payload);
            """;
        var key = $"inventory-adjustment:{adjustment.Id}:posted";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$tenant", scope.Branch.TenantId);
        cmd.Parameters.AddWithValue("$branch", scope.Branch.BranchId);
        cmd.Parameters.AddWithValue("$location", adjustment.StockLocationId);
        cmd.Parameters.AddWithValue("$user", scope.UserId);
        var payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            local_id = adjustment.Id,
            idempotency_key = key,
            number = adjustment.Number,
            branch_id = scope.Branch.BranchId,
            stock_location_id = adjustment.StockLocationId,
            local_product_batch_id = batch.Id,
            medicine_code = medicine.MedicineCode,
            batch_number = batch.BatchNumber,
            quantity_delta = line.QuantityDelta.ToString("0.0000", CultureInfo.InvariantCulture),
            reason_code = adjustment.ReasonCode,
            reason = line.Reason
        });
        cmd.Parameters.AddWithValue("$payload", payload);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidOperationException("Connected inventory pending event was not persisted.");
        return new(key, adjustment.StockLocationId, batch.Id,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))));
    }

    private void WriteProtectedStage(SqliteTransaction tx, BranchInventoryWriteScope scope,
        PendingAdjustmentStage pending, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var session = _sessions.Current;
        if (session is null || session.UserId != scope.UserId || session.TenantId != scope.Branch.TenantId ||
            string.IsNullOrWhiteSpace(session.ActivationId) || string.IsNullOrWhiteSpace(session.DeviceId) ||
            !session.Permissions.Contains("inventory.adjust", StringComparer.Ordinal) ||
            !scope.Branch.AllowedLocationIds.Contains(pending.LocationId, StringComparer.Ordinal) ||
            _stagingProtection is null)
            throw BranchWriteDenied();

        var binding = new InventoryAdjustmentStagingBinding(scope.Branch.TenantId, scope.UserId,
            session.ActivationId, session.DeviceId, scope.Branch.DatabaseInstanceId, scope.Branch.BranchId,
            pending.LocationId, pending.BatchId, pending.Key, pending.Digest, scope.Branch.AccessStamp);
        var verified = _stagingProtection.DemandCurrent(binding);
        if (verified is null || verified.Binding != binding || verified.Revision is not { Length: 64 } revision ||
            !revision.All(c => c is >= 'a' and <= 'f' or >= '0' and <= '9') ||
            verified.TrustedStagedAt.Offset != TimeSpan.Zero ||
            verified.GrantIssuedAt > verified.TrustedStagedAt || verified.GrantExpiresAt <= verified.TrustedStagedAt ||
            session.IssuedAt > verified.TrustedStagedAt || session.ExpiresAt <= verified.TrustedStagedAt)
            throw BranchWriteDenied();
        var envelope = _stagingProtection.Protect(verified);
        if (envelope is not { Length: > 0 and <= 65536 }) throw BranchWriteDenied();

        using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS branch_inventory_adjustment_staging_evidence (
                idempotency_key TEXT PRIMARY KEY NOT NULL,
                original_payload_sha256 TEXT NOT NULL,
                protected_evidence BLOB NOT NULL,
                FOREIGN KEY (idempotency_key) REFERENCES branch_inventory_pending_adjustments (idempotency_key)
            );
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = """
            INSERT INTO branch_inventory_adjustment_staging_evidence
                (idempotency_key, original_payload_sha256, protected_evidence)
            VALUES ($key, $digest, $envelope);
            """;
        cmd.Parameters.AddWithValue("$key", binding.IdempotencyKey);
        cmd.Parameters.AddWithValue("$digest", binding.OriginalPayloadSha256);
        cmd.Parameters.AddWithValue("$envelope", envelope);
        ct.ThrowIfCancellationRequested();
        if (cmd.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Protected branch adjustment evidence was not persisted.");
    }

    private sealed record PendingAdjustmentStage(string Key, string LocationId, string BatchId, string Digest);

    private static string RequiredInventoryPermission(BranchInventoryWriteOperation operation) => operation switch
    {
        BranchInventoryWriteOperation.OpeningStock => "inventory.manage",
        BranchInventoryWriteOperation.Adjustment => "inventory.adjust",
        BranchInventoryWriteOperation.BatchStatus => "inventory.status",
        _ => throw BranchWriteDenied()
    };

    private static UnauthorizedAccessException BranchWriteDenied() =>
        new("The connected branch or requested operation is not currently authorized.");

    private void DemandView()
    {
        if (!_permissions.HasPermission("inventory.status") &&
            !_permissions.HasPermission("inventory.manage"))
        {
            _permissions.Demand("inventory.status");
        }
    }

    private string CurrentUserId() =>
        _sessions.Current?.UserId
        ?? throw new InvalidOperationException("A pharmacy user must be signed in.");

    private static InventoryBatchListItem ToListItem(
        ProductBatchEntity batch,
        DateOnly businessDate,
        DateOnly nearExpiryDate)
    {
        var expired = batch.ExpiresAt is not null &&
                      batch.ExpiresAt.Value < businessDate;
        var near = batch.ExpiresAt is not null &&
                   batch.ExpiresAt.Value >= businessDate &&
                   batch.ExpiresAt.Value <= nearExpiryDate;

        return new InventoryBatchListItem(
            batch.Id,
            batch.MedicineId,
            batch.Medicine.MedicineCode,
            batch.Medicine.BrandName,
            batch.Medicine.GenericName,
            batch.Medicine.Strength,
            batch.StockLocationId,
            batch.StockLocation.Name,
            batch.BatchNumber,
            batch.ManufacturedAt,
            batch.ExpiresAt,
            batch.Status,
            batch.ReceivedQuantity,
            batch.AvailableQuantity,
            batch.PurchaseCost,
            batch.SalePrice,
            batch.LastMovementAt,
            expired,
            near,
            string.Equals(batch.Status, "active", StringComparison.OrdinalIgnoreCase) &&
            !expired &&
            batch.AvailableQuantity > 0m);
    }

    private static void ValidateOpeningStock(CreateOpeningStockRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.MedicineId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.StockLocationId);

        if (request.Quantity <= 0 || request.Quantity > 999_999_999m)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request.Quantity),
                "Opening quantity must be greater than zero and within the supported range.");
        }

        if (request.PurchaseCost < 0 || request.PurchaseCost > 999_999_999_999m)
        {
            throw new ArgumentOutOfRangeException(nameof(request.PurchaseCost));
        }

        if (request.SalePrice is < 0 or > 999_999_999_999m)
        {
            throw new ArgumentOutOfRangeException(nameof(request.SalePrice));
        }

        if (request.ManufacturedAt is not null &&
            request.ExpiresAt is not null &&
            request.ExpiresAt.Value < request.ManufacturedAt.Value)
        {
            throw new ArgumentException(
                "Expiry date cannot be before the manufactured date.");
        }

        _ = NormalizeOptional(request.BatchNumber, 120);
        _ = NormalizeOptional(request.Notes, 255);
    }

    private static void ValidateAdjustment(InventoryAdjustmentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ProductBatchId);

        if (request.QuantityDelta == 0 ||
            request.QuantityDelta > 999_999_999m ||
            request.QuantityDelta < -999_999_999m)
        {
            throw new ArgumentOutOfRangeException(nameof(request.QuantityDelta));
        }

        if (!AllowedAdjustmentReasons.Contains(request.ReasonCode))
        {
            throw new ArgumentException(
                "Unsupported inventory adjustment reason.",
                nameof(request.ReasonCode));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(request.Reason);
        if (request.Reason.Trim().Length > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(request.Reason));
        }
    }

    private static void ValidateStatusChange(ChangeBatchStatusRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ProductBatchId);

        if (!AllowedBatchStatuses.Contains(request.Status))
        {
            throw new ArgumentException(
                "Unsupported batch status.",
                nameof(request.Status));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(request.Reason);
        if (request.Reason.Trim().Length > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(request.Reason));
        }
    }

    private static string BuildBatchKey(
        string? batchNumber,
        DateOnly? expiresAt,
        string fallback)
    {
        var normalizedBatch = NormalizeOptional(batchNumber, 120);
        var expiry = expiresAt?.ToString(
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture);

        var identity = normalizedBatch is not null
            ? $"{normalizedBatch.ToLowerInvariant()}|{expiry ?? "no-expiry"}"
            : $"unbatched|{expiry ?? fallback}";

        return Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(identity)))
            .ToLowerInvariant();
    }

    private static string? NormalizeOptional(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        value = value.Trim();
        if (value.Length > maxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }

        return value;
    }
}
