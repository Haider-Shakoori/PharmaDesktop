using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using System.Globalization;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sales;
using BusinessOS.Pharmacy.Application.Sales;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

public sealed class PosService : IPosService
{
    private static readonly HashSet<string> PaymentMethods =
        new(StringComparer.OrdinalIgnoreCase) { "cash", "bank", "mobile", "credit" };

    private readonly IDbContextFactory<PharmacyDbContext> _contextFactory;
    private readonly IPermissionAuthorizer _permissions;
    private readonly IUserSessionService _sessions;
    private readonly IClock _clock;
    private readonly StockLedger _ledger;
    private readonly ICloudSyncChangeSignal? _cloudSignal;
    private readonly IBranchPosWriteAuthority? _branchAuthority;
    private readonly bool _standaloneAdjustmentSupported;
    public const string WalkInAdjustmentPolicyKey = "sales.allow_walk_in_total_override";

    public PosService(
        IDbContextFactory<PharmacyDbContext> contextFactory,
        IPermissionAuthorizer permissions,
        IUserSessionService sessions,
        IClock clock,
        StockLedger ledger,
        ICloudSyncChangeSignal? cloudSignal = null,
        IBranchPosWriteAuthority? branchAuthority = null,
        bool standaloneAdjustmentSupported = false)
    {
        _contextFactory = contextFactory;
        _permissions = permissions;
        _sessions = sessions;
        _clock = clock;
        _ledger = ledger;
        _cloudSignal = cloudSignal;
        _branchAuthority = branchAuthority;
        _standaloneAdjustmentSupported = standaloneAdjustmentSupported;
    }

    public async Task<bool> GetWalkInAdjustmentEnabledAsync(CancellationToken cancellationToken = default)
    {
        if (!_permissions.HasPermission("pos.sell") ||
            !_permissions.HasPermission("pos.price_override")) return false;
        if (!_standaloneAdjustmentSupported)
            return _sessions.Current is { NativeWalkInAdjustmentEnabled: true } session &&
                session.IsValidAt(_clock.UtcNow);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var enabled = await context.Set<LocalSettingEntity>()
            .Where(x => x.Key == WalkInAdjustmentPolicyKey)
            .Select(x => x.Value)
            .SingleOrDefaultAsync(cancellationToken);
        return string.Equals(enabled, "true", StringComparison.Ordinal);
    }

    public async Task<PosReferenceData> GetReferenceDataAsync(
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("pos.sell");

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var session = _sessions.Current;
        var branch = _branchAuthority?.DemandCurrentPos();
        if (branch is not null)
            await VerifyBranchDatabaseAsync(context, branch, session, null, cancellationToken);

        var branchId = branch?.BranchId;
        var locationIds = branch?.AllowedLocationIds.ToArray() ?? [];

        var locations = await context.Set<StockLocationEntity>()
            .AsNoTracking()
            .Include(x => x.Branch)
            .Where(x => x.IsActive && x.Branch.IsActive && (branchId == null || (x.BranchId == branchId && locationIds.Contains(x.Id))))
            .OrderByDescending(x => x.IsDefault)
            .ThenBy(x => x.Name)
            .Select(x => new PosStockLocationItem(
                x.Id,
                x.Branch.Name,
                x.Name,
                x.IsDefault))
            .ToListAsync(cancellationToken);

        var customers = await context.Set<CustomerEntity>()
            .AsNoTracking()
            .Where(x => x.IsActive)
            .OrderBy(x => x.Name)
            .Take(500)
            .Select(x => new PosCustomerItem(
                x.Id,
                x.Name,
                x.Phone,
                x.CreditLimit))
            .ToListAsync(cancellationToken);

        RecheckBranchScope(branch, session);
        return new PosReferenceData(locations, customers);
    }

    public async Task<IReadOnlyList<PosProductSearchItem>> SearchProductsAsync(
        PosProductSearchFilter filter,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("pos.sell");

        ArgumentNullException.ThrowIfNull(filter);
        ArgumentException.ThrowIfNullOrWhiteSpace(filter.StockLocationId);

        var queryText = filter.Query?.Trim() ?? string.Empty;
        if (queryText.Length == 0 && !filter.BrowseAvailable)
        {
            return [];
        }
        if (filter.Offset < 0 || filter.Offset > 100000)
            throw new ArgumentOutOfRangeException(nameof(filter.Offset));

        if (queryText.Length > 120)
        {
            throw new ArgumentOutOfRangeException(nameof(filter.Query));
        }

        var take = Math.Clamp(filter.Take, 1, 100);
        var businessDate = StockLedger.BusinessDate(_clock.UtcNow);
        var pattern = $"%{queryText}%";

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var session = _sessions.Current;
        var branch = _branchAuthority?.DemandCurrentPos();
        if (branch is not null)
            await VerifyBranchDatabaseAsync(context, branch, session, filter.StockLocationId, cancellationToken);
        var branchId = branch?.BranchId;

        var locationExists = await context.Set<StockLocationEntity>()
            .AsNoTracking()
            .AnyAsync(
                x => x.Id == filter.StockLocationId &&
                     x.IsActive &&
                     x.Branch.IsActive,
                cancellationToken);

        if (!locationExists)
        {
            throw new InvalidOperationException("Stock location was not found or is inactive.");
        }

        var medicines = await context.Set<MedicineEntity>()
            .AsNoTracking()
            .Where(x =>
                x.IsActive &&
                (
                    (filter.BrowseAvailable && queryText.Length == 0) ||
                    x.Barcode == queryText ||
                    EF.Functions.Like(x.MedicineCode, pattern) ||
                    EF.Functions.Like(x.BrandName, pattern) ||
                    (x.GenericName != null && EF.Functions.Like(x.GenericName, pattern)) ||
                    (x.Strength != null && EF.Functions.Like(x.Strength, pattern))
                ) &&
                context.Set<ProductBatchEntity>().Any(batch =>
                    batch.MedicineId == x.Id &&
                    batch.StockLocationId == filter.StockLocationId &&
                    (branchId == null || batch.BranchId == branchId) &&
                    batch.Status == "active" &&
                    batch.AvailableQuantity > 0m &&
                    batch.SalePrice != null &&
                    (batch.ExpiresAt == null || batch.ExpiresAt >= businessDate)))
            .OrderByDescending(x => x.Barcode == queryText)
            .ThenBy(x => x.BrandName)
            .ThenBy(x => x.Id)
            .Skip(filter.Offset)
            .Take(take)
            .Select(x => new
            {
                x.Id,
                x.MedicineCode,
                x.Barcode,
                x.BrandName,
                x.GenericName,
                x.Strength,
                x.SaleUnit,
                x.PrescriptionRequired,
            })
            .ToListAsync(cancellationToken);

        if (medicines.Count == 0)
        {
            return [];
        }

        var medicineIds = medicines.Select(x => x.Id).ToList();
        var batches = await context.Set<ProductBatchEntity>()
            .AsNoTracking()
            .Where(x =>
                medicineIds.Contains(x.MedicineId) &&
                x.StockLocationId == filter.StockLocationId &&
                (branchId == null || x.BranchId == branchId) &&
                x.Status == "active" &&
                x.AvailableQuantity > 0m &&
                x.SalePrice != null &&
                (x.ExpiresAt == null || x.ExpiresAt >= businessDate))
            .OrderBy(x => x.MedicineId)
            .ThenBy(x => x.ExpiresAt == null)
            .ThenBy(x => x.ExpiresAt)
            .ThenBy(x => x.Id)
            .Select(x => new
            {
                x.Id,
                x.MedicineId,
                x.BatchNumber,
                x.AvailableQuantity,
                SalePrice = x.SalePrice!.Value,
                x.ExpiresAt,
                x.CreatedAt,
            })
            .ToListAsync(cancellationToken);

        var batchesByMedicine = batches
            .GroupBy(x => x.MedicineId)
            .ToDictionary(x => x.Key, x => x.ToList(), StringComparer.Ordinal);

        var result = new List<PosProductSearchItem>(medicines.Count);
        foreach (var medicine in medicines)
        {
            if (!batchesByMedicine.TryGetValue(medicine.Id, out var eligible) ||
                eligible.Count == 0)
            {
                continue;
            }

            var ordered = eligible
                .OrderBy(x => x.ExpiresAt == null)
                .ThenBy(x => x.ExpiresAt)
                .ThenBy(x => x.CreatedAt)
                .ToList();
            var prices = ordered.Select(x => x.SalePrice).ToList();

            result.Add(new PosProductSearchItem(
                medicine.Id,
                medicine.MedicineCode,
                medicine.Barcode,
                medicine.BrandName,
                medicine.GenericName,
                medicine.Strength,
                medicine.SaleUnit,
                StockLedger.Scale(ordered.Sum(x => x.AvailableQuantity)),
                ordered[0].SalePrice,
                prices.Min(),
                prices.Max(),
                medicine.PrescriptionRequired,
                ordered.Select(x => new PosBatchPriceItem(
                    x.Id,
                    x.BatchNumber,
                    x.AvailableQuantity,
                    x.SalePrice,
                    x.ExpiresAt)).ToList()));
        }

        RecheckBranchScope(branch, session);
        return result;
    }

    public async Task<IReadOnlyList<PosTopProductItem>> GetTopProductsAsync(
        string stockLocationId,
        int take = 10,
        int days = 30,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("pos.sell");

        ArgumentException.ThrowIfNullOrWhiteSpace(stockLocationId);
        take = Math.Clamp(take, 1, 50);
        days = Math.Clamp(days, 1, 365);
        var from = StockLedger.BusinessDate(_clock.UtcNow).AddDays(-(days - 1));

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var session = _sessions.Current;
        var branch = _branchAuthority?.DemandCurrentPos();
        if (branch is not null)
            await VerifyBranchDatabaseAsync(context, branch, session, stockLocationId, cancellationToken);

        var locationExists = await context.Set<StockLocationEntity>()
            .AsNoTracking()
            .AnyAsync(
                x => x.Id == stockLocationId && x.IsActive && x.Branch.IsActive,
                cancellationToken);

        if (!locationExists)
        {
            throw new InvalidOperationException("Stock location was not found or is inactive.");
        }

        var permittedLines = branch is null ? context.Set<SaleLineEntity>().AsQueryable()
            : ScopeSales(context.Set<SaleEntity>(), branch).SelectMany(sale => sale.Lines);
        var quantities = await permittedLines
            .AsNoTracking()
            .Where(line =>
                line.Sale.StockLocationId == stockLocationId &&
                line.Sale.Status == "completed" &&
                line.Sale.BusinessDate >= from)
            .GroupBy(line => line.MedicineId)
            .Select(group => new
            {
                MedicineId = group.Key,
                Quantity = group.Sum(x => x.Quantity),
            })
            .OrderByDescending(x => x.Quantity)
            .Take(take)
            .ToListAsync(cancellationToken);

        if (quantities.Count == 0)
        {
            return [];
        }

        var ids = quantities.Select(x => x.MedicineId).ToList();

        var medicines = await context.Set<MedicineEntity>()
            .AsNoTracking()
            .Where(x => ids.Contains(x.Id))
            .Select(x => new
            {
                x.Id,
                x.MedicineCode,
                x.BrandName,
                x.Strength,
                x.SaleUnit,
            })
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        var lastPrices = await permittedLines
            .AsNoTracking()
            .Where(line =>
                line.Sale.StockLocationId == stockLocationId &&
                line.Sale.Status == "completed" &&
                line.Sale.BusinessDate >= from &&
                ids.Contains(line.MedicineId))
            .GroupBy(line => line.MedicineId)
            .Select(group => new
            {
                MedicineId = group.Key,
                Price = group
                    .OrderByDescending(x => x.CreatedAt)
                    .Select(x => x.UnitPrice)
                    .First(),
            })
            .ToDictionaryAsync(x => x.MedicineId, x => x.Price, cancellationToken);

        RecheckBranchScope(branch, session);
        return quantities
            .Where(x => medicines.ContainsKey(x.MedicineId))
            .Select(x =>
            {
                var medicine = medicines[x.MedicineId];
                return new PosTopProductItem(
                    medicine.Id,
                    medicine.MedicineCode,
                    medicine.BrandName,
                    medicine.Strength,
                    medicine.SaleUnit,
                    StockLedger.Scale(x.Quantity),
                    lastPrices.GetValueOrDefault(x.MedicineId));
            })
            .ToList();
    }

    public async Task<SaleDetail> CheckoutAsync(
        PosCheckoutRequest request,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("pos.sell");
        ValidateCheckout(request);

        var session = _sessions.Current
            ?? throw new InvalidOperationException("A pharmacy user must be signed in.");
        var actorId = session.UserId;
        var now = _clock.UtcNow;
        var businessDate = StockLedger.BusinessDate(now);
        var idempotencyKey = request.IdempotencyKey.Trim();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await InventoryWriteTransaction.BeginAsync(
            context,
            cancellationToken);

        var branch = _branchAuthority?.DemandCurrentPos();
        if (branch is not null)
        {
            await VerifyBranchDatabaseAsync(context, branch, session, request.StockLocationId, cancellationToken);
        }

        var replayExists = false;
        if (branch is not null)
        {
            // An idempotency key is global. Inspect only its routing metadata
            // before materializing the sale or customer details.
            var replay = await context.Set<SaleEntity>().AsNoTracking()
                .Where(x => x.IdempotencyKey == idempotencyKey)
                .Select(x => new { x.StockLocationId, x.StockLocation.BranchId, x.CreatedBy, x.Status })
                .SingleOrDefaultAsync(cancellationToken);
            replayExists = replay is not null;
            if (replay is not null && (replay.StockLocationId != request.StockLocationId ||
                replay.BranchId != branch.BranchId || replay.CreatedBy != actorId || replay.Status != "completed"))
                throw BranchDenied();
        }

        var existing = await ScopeSales(QuerySale(context), branch)
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.IdempotencyKey == idempotencyKey,
                cancellationToken);

        if (replayExists && existing is null) throw BranchDenied();

        if (existing is not null)
        {
            VerifySaleAllocations(existing, branch);
            await CommitCheckoutAsync(context, transaction, branch, session, cancellationToken);
            RecheckBranchScope(branch, session);
            return ToDetail(existing, session);
        }

        var location = await context.Set<StockLocationEntity>()
            .Include(x => x.Branch)
            .SingleOrDefaultAsync(
                x => x.Id == request.StockLocationId && x.IsActive && x.Branch.IsActive,
                cancellationToken)
            ?? throw new InvalidOperationException("Stock location was not found or is inactive.");

        if (await DailyClosingService.SalesBlockedAsync(context, location.Id, businessDate, cancellationToken))
        {
            throw new InvalidOperationException("This business day is finalized. Reopen Daily Closing before posting a sale.");
        }

        CustomerEntity? customer = null;
        if (!string.IsNullOrWhiteSpace(request.CustomerId))
        {
            customer = await context.Set<CustomerEntity>()
                .SingleOrDefaultAsync(
                    x => x.Id == request.CustomerId && x.IsActive,
                    cancellationToken)
                ?? throw new InvalidOperationException("Customer was not found or is inactive.");
        }

        if (request.WalkInTotal is not null)
        {
            if ((!_standaloneAdjustmentSupported &&
                 (!session.NativeWalkInAdjustmentEnabled || !session.IsValidAt(now) ||
                  request.Lines.Any(x => x.OverridePrice))) ||
                customer is not null ||
                !_permissions.HasPermission("pos.price_override") ||
                request.Payments.Any(x => !string.Equals(x.Method.Trim(), "cash", StringComparison.OrdinalIgnoreCase)))
            {
                throw new UnauthorizedAccessException("Walk-in total adjustment is not authorized for this sale.");
            }

            if (_standaloneAdjustmentSupported)
            {
                var enabled = await context.Set<LocalSettingEntity>()
                    .Where(x => x.Key == WalkInAdjustmentPolicyKey)
                    .Select(x => x.Value)
                    .SingleOrDefaultAsync(cancellationToken);
                if (!string.Equals(enabled, "true", StringComparison.Ordinal))
                    throw new UnauthorizedAccessException("Walk-in total adjustment is disabled.");
            }
        }

        var medicineIds = request.Lines.Select(x => x.MedicineId).Distinct().ToList();
        var medicines = await context.Set<MedicineEntity>()
            .Where(x => medicineIds.Contains(x.Id) && x.IsActive)
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        if (medicines.Count != medicineIds.Count)
        {
            throw new InvalidOperationException("One or more medicines were not found or are inactive.");
        }

        if (request.Lines.Any(x => medicines[x.MedicineId].PrescriptionRequired) &&
            string.IsNullOrWhiteSpace(request.PrescriptionReference))
        {
            throw new InvalidOperationException(
                "A prescription reference is required for prescription-only medicines.");
        }

        var selectedBranchId = branch?.BranchId;
        var eligibleBatches = await context.Set<ProductBatchEntity>()
            .Where(x =>
                medicineIds.Contains(x.MedicineId) &&
                x.StockLocationId == location.Id &&
                (selectedBranchId == null || x.BranchId == selectedBranchId) &&
                x.Status == "active" &&
                x.AvailableQuantity > 0m &&
                x.SalePrice != null &&
                (x.ExpiresAt == null || x.ExpiresAt >= businessDate))
            .OrderBy(x => x.MedicineId)
            .ThenBy(x => x.ExpiresAt == null)
            .ThenBy(x => x.ExpiresAt)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);

        var batchesByMedicine = eligibleBatches
            .GroupBy(x => x.MedicineId)
            .ToDictionary(x => x.Key, x => x.ToList(), StringComparer.Ordinal);

        var sale = new SaleEntity
        {
            Id = Guid.CreateVersion7().ToString(),
            SaleNumber = CreateDocumentNumber("POS", businessDate),
            StockLocationId = location.Id,
            CustomerId = customer?.Id,
            PrescriptionReference = NormalizeOptional(request.PrescriptionReference, 120),
            PrescriberName = NormalizeOptional(request.PrescriberName, 160),
            PrescriptionDate = request.PrescriptionDate,
            BusinessDate = businessDate,
            Status = "processing",
            Currency = "AFN",
            PaymentStatus = "unpaid",
            IdempotencyKey = idempotencyKey,
            Notes = NormalizeOptional(request.Notes, 1000),
            CreatedBy = actorId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        context.Add(sale);

        decimal subtotal = 0m;
        decimal discountTotal = 0m;

        for (var index = 0; index < request.Lines.Count; index++)
        {
            var input = request.Lines[index];
            var medicine = medicines[input.MedicineId];
            var quantity = ScaleQuantity(input.Quantity);
            var discount = ScaleMoney(input.DiscountAmount);

            if (quantity <= 0m)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(input.Quantity),
                    "Sale quantity must be at least 0.0001.");
            }

            if (input.OverridePrice && !_permissions.HasPermission("pos.price_override"))
            {
                throw new UnauthorizedAccessException(
                    "You do not have permission to override the sale price.");
            }

            if (input.OverridePrice && input.UnitPrice is null)
            {
                throw new ArgumentException("Enter the override price.");
            }

            if (discount > 0m && !_permissions.HasPermission("pos.discount"))
            {
                throw new UnauthorizedAccessException(
                    "You do not have permission to apply discounts.");
            }

            var overridePrice = input.OverridePrice
                ? ScaleMoney(input.UnitPrice!.Value)
                : (decimal?)null;

            var line = new SaleLineEntity
            {
                Id = Guid.CreateVersion7().ToString(),
                SaleId = sale.Id,
                MedicineId = medicine.Id,
                Description = BuildDescription(medicine),
                SaleUnit = medicine.SaleUnit,
                Quantity = quantity,
                UnitPrice = 0m,
                DiscountAmount = 0m,
                TaxAmount = 0m,
                LineTotal = 0m,
                CostTotal = 0m,
                PrescriptionRequired = medicine.PrescriptionRequired,
                CreatedAt = now,
                UpdatedAt = now,
            };
            sale.Lines.Add(line);

            var candidates = batchesByMedicine.TryGetValue(medicine.Id, out var prefetched)
                ? prefetched
                : [];

            var remaining = quantity;
            decimal costTotal = 0m;
            decimal lineSubtotal = 0m;

            foreach (var batch in candidates)
            {
                if (remaining == 0m)
                {
                    break;
                }

                // Repeated scans intentionally remain independent sale lines. A prior line
                // may already have exhausted an earlier FEFO batch in this same checkout,
                // so skip depleted candidates instead of attempting a zero movement.
                if (batch.AvailableQuantity <= 0m)
                {
                    continue;
                }

                var allocatedQuantity = ScaleQuantity(
                    batch.AvailableQuantity < remaining
                        ? batch.AvailableQuantity
                        : remaining);

                if (allocatedQuantity <= 0m)
                {
                    continue;
                }

                var chargedUnitPrice = overridePrice ?? batch.SalePrice!.Value;
                chargedUnitPrice = ScaleMoney(chargedUnitPrice);
                var allocationTotal = ScaleMoney(allocatedQuantity * chargedUnitPrice);

                var movement = await _ledger.RecordAsync(
                    context,
                    batch,
                    -allocatedQuantity,
                    "sale",
                    "sale",
                    sale.Id,
                    $"sale:{sale.Id}:line:{line.Id}:{batch.Id}",
                    actorId,
                    line.Id,
                    $"POS {sale.SaleNumber}",
                    batch.PurchaseCost,
                    null,
                    cancellationToken);

                line.Allocations.Add(new SaleBatchAllocationEntity
                {
                    Id = Guid.CreateVersion7().ToString(),
                    SaleLineId = line.Id,
                    ProductBatchId = batch.Id,
                    StockMovementId = movement.Id,
                    Quantity = allocatedQuantity,
                    UnitCost = ScaleMoney(batch.PurchaseCost),
                    UnitPrice = chargedUnitPrice,
                    LineTotal = allocationTotal,
                    CreatedAt = now,
                    UpdatedAt = now,
                });

                costTotal += allocatedQuantity * batch.PurchaseCost;
                lineSubtotal += allocationTotal;
                remaining = ScaleQuantity(remaining - allocatedQuantity);
            }

            if (remaining != 0m)
            {
                throw new InvalidOperationException(
                    $"Insufficient eligible stock for {medicine.BrandName}. Expired and non-active batches are excluded.");
            }

            lineSubtotal = ScaleMoney(lineSubtotal);
            costTotal = ScaleMoney(costTotal);

            if (discount > lineSubtotal)
            {
                throw new ArgumentException("Discount cannot exceed the line subtotal.");
            }

            var lineTotal = ScaleMoney(lineSubtotal - discount);
            var weightedUnitPrice = ScaleMoney(lineSubtotal / quantity);

            line.UnitPrice = weightedUnitPrice;
            line.DiscountAmount = discount;
            line.LineTotal = lineTotal;
            line.CostTotal = costTotal;
            line.UpdatedAt = now;

            subtotal += lineSubtotal;
            discountTotal += discount;
        }

        subtotal = ScaleMoney(subtotal);
        discountTotal = ScaleMoney(discountTotal);
        var grandTotal = ScaleMoney(subtotal - discountTotal);
        var originalGrandTotal = grandTotal;
        var originalLineTotals = new Dictionary<string, decimal>(StringComparer.Ordinal);
        if (request.WalkInTotal is decimal target)
        {
            if (grandTotal <= 0m || target < grandTotal)
            {
                throw new ArgumentException("The adjusted total cannot be below the original walk-in sale total.");
            }

            var lines = sale.Lines.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
            var shares = WalkInTotalAllocator.Distribute(lines.Select(x => x.LineTotal).ToArray(), target - grandTotal);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                originalLineTotals[line.Id] = line.LineTotal;
                var net = line.LineTotal + shares[i];
                var gross = net + line.DiscountAmount;
                var allocations = line.Allocations.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
                var allocationTotals = WalkInTotalAllocator.Distribute(allocations.Select(x => x.LineTotal).ToArray(), gross);
                for (var j = 0; j < allocations.Length; j++)
                {
                    var allocation = allocations[j];
                    allocation.LineTotal = allocationTotals[j];
                    allocation.UnitPrice = ScaleMoney(allocation.LineTotal / allocation.Quantity);
                    if (allocation.UnitPrice > 999_999_999_999m)
                        throw new ArgumentOutOfRangeException(nameof(request.WalkInTotal));
                }
                line.LineTotal = net;
                line.UnitPrice = ScaleMoney(gross / line.Quantity);
                if (line.UnitPrice > 999_999_999_999m)
                    throw new ArgumentOutOfRangeException(nameof(request.WalkInTotal));
            }
            var audit = FormattableString.Invariant($"Walk-in total adjustment: {grandTotal:0.0000} -> {target:0.0000} AFN");
            sale.Notes = NormalizeOptional(string.Join("\n", new[] { sale.Notes, audit }.Where(x => !string.IsNullOrWhiteSpace(x))), 1000);
            grandTotal = target;
            subtotal = target + discountTotal;
        }

        decimal paidInput = 0m;
        decimal credit = 0m;
        var hasCash = false;

        foreach (var payment in request.Payments)
        {
            var method = payment.Method.Trim().ToLowerInvariant();
            var amount = ScaleMoney(payment.Amount);

            if (amount <= 0m)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(payment.Amount),
                    "Payment amount must be at least 0.0001.");
            }

            if (!PaymentMethods.Contains(method))
            {
                throw new ArgumentException($"Unsupported payment method: {payment.Method}.");
            }

            if (method == "credit")
            {
                if (customer is null)
                {
                    throw new InvalidOperationException("A customer is required for credit sales.");
                }

                credit += amount;
            }
            else
            {
                paidInput += amount;
                hasCash |= method == "cash";
            }

            sale.Payments.Add(new SalePaymentEntity
            {
                Id = Guid.CreateVersion7().ToString(),
                SaleId = sale.Id,
                PaymentNumber = CreateRandomDocumentNumber("PAY"),
                Method = method,
                Amount = amount,
                Currency = "AFN",
                Reference = NormalizeOptional(payment.Reference, 160),
                PaidAt = now,
                CreatedBy = actorId,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }

        credit = ScaleMoney(credit);
        paidInput = ScaleMoney(paidInput);
        var settled = ScaleMoney(paidInput + credit);
        if (request.WalkInTotal is decimal adjustedTarget && settled != adjustedTarget)
        {
            throw new ArgumentException("Adjusted invoice total must equal the cash received.");
        }

        if (settled < grandTotal)
        {
            throw new InvalidOperationException("Payments and credit do not cover the sale total.");
        }

        if (credit > 0m)
        {
            if (customer is null)
            {
                throw new InvalidOperationException("A customer is required for credit sales.");
            }

            if (credit > ScaleMoney(customer.CreditLimit))
            {
                throw new InvalidOperationException(
                    "Credit amount exceeds this customer credit limit.");
            }

            if (settled > grandTotal)
            {
                throw new InvalidOperationException("Credit sales cannot exceed the sale total.");
            }
        }

        var change = ScaleMoney(settled - grandTotal);
        if (change > 0m && !hasCash)
        {
            throw new InvalidOperationException(
                "Overpayment can only be returned as cash change.");
        }

        var paidTotal = ScaleMoney(grandTotal - credit);
        sale.Subtotal = subtotal;
        sale.DiscountTotal = discountTotal;
        sale.TaxTotal = 0m;
        sale.GrandTotal = grandTotal;
        sale.PaidTotal = paidTotal;
        sale.DueTotal = credit;
        sale.ChangeTotal = change;
        sale.PaymentStatus = credit == 0m
            ? "paid"
            : paidTotal == 0m
                ? "credit"
                : "partial";
        sale.Status = "completed";
        sale.CompletedAt = now;
        sale.UpdatedAt = now;

        var syncPayload = new Dictionary<string, object?>
        {
            ["v"] = 1,
            ["reference_resolution_v"] = 1,
            ["local_id"] = sale.Id,
            ["idempotency_key"] = sale.IdempotencyKey,
            ["stock_location_id"] = sale.StockLocationId,
            ["stock_location_code"] = location.Code,
            ["customer_id"] = sale.CustomerId,
            ["customer_name"] = customer?.Name,
            ["customer_phone"] = customer?.Phone,
            ["customer_email"] = customer?.Email,
            ["cashier_user_id"] = actorId,
            ["business_date"] = sale.BusinessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["currency"] = sale.Currency,
            ["prescription_reference"] = sale.PrescriptionReference,
            ["prescriber_name"] = sale.PrescriberName,
            ["prescription_date"] = sale.PrescriptionDate?
                .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["lines"] = (request.WalkInTotal is null
                ? sale.Lines.AsEnumerable()
                : sale.Lines.OrderBy(x => x.Id, StringComparer.Ordinal))
                .Select(line => new Dictionary<string, object?>
            {
                ["medicine_id"] = line.MedicineId,
                ["medicine_code"] = medicines[line.MedicineId].MedicineCode,
                ["quantity"] = line.Quantity.ToString("0.0000", CultureInfo.InvariantCulture),
                ["unit_price"] = line.UnitPrice.ToString("0.0000", CultureInfo.InvariantCulture),
                ["discount_amount"] = line.DiscountAmount.ToString("0.0000", CultureInfo.InvariantCulture),
                ["original_line_total"] = originalLineTotals.TryGetValue(line.Id, out var original)
                    ? original.ToString("0.0000", CultureInfo.InvariantCulture) : null,
                ["adjusted_line_total"] = request.WalkInTotal is null
                    ? null : line.LineTotal.ToString("0.0000", CultureInfo.InvariantCulture),
            }).ToList(),
            ["payments"] = sale.Payments.Select(payment => new Dictionary<string, object?>
            {
                ["method"] = payment.Method,
                ["amount"] = payment.Amount.ToString("0.0000", CultureInfo.InvariantCulture),
                ["reference"] = payment.Reference,
            }).ToList(),
        };

        if (request.WalkInTotal is decimal adjusted)
        {
            syncPayload["walk_in_adjustment_v1"] = new Dictionary<string, string>
            {
                ["original_total"] = originalGrandTotal.ToString("0.0000", CultureInfo.InvariantCulture),
                ["target_total"] = adjusted.ToString("0.0000", CultureInfo.InvariantCulture),
            };
        }
        else
        {
            foreach (var line in (List<Dictionary<string, object?>>)syncPayload["lines"]!)
            {
                line.Remove("original_line_total");
                line.Remove("adjusted_line_total");
            }
        }

        context.Add(new CloudSyncOutboxEntity
        {
            Id = Guid.CreateVersion7().ToString(),
            TenantId = session.TenantId,
            ActorUserId = actorId,
            EventType = "sale.completed",
            IdempotencyKey = sale.IdempotencyKey,
            PayloadJson = JsonSerializer.Serialize(syncPayload),
            Status = "pending",
            AttemptCount = 0,
            CreatedAt = now,
            UpdatedAt = now,
        });

        await context.SaveChangesAsync(cancellationToken);
        await CommitCheckoutAsync(context, transaction, branch, session, cancellationToken);
        _cloudSignal?.Notify();

        await using var readContext = await _contextFactory.CreateDbContextAsync(cancellationToken);
        if (branch is not null)
            await VerifyBranchDatabaseAsync(readContext, branch, session, location.Id, cancellationToken);
        var completed = await ScopeSales(QuerySale(readContext), branch)
            .AsNoTracking()
            .SingleAsync(x => x.Id == sale.Id, cancellationToken);

        VerifySaleAllocations(completed, branch);
        RecheckBranchScope(branch, session);
        return ToDetail(completed, session);
    }

    public async Task<IReadOnlyList<SaleListItem>> SearchSalesAsync(
        SaleSearchFilter filter,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("pos.sell");
        ArgumentNullException.ThrowIfNull(filter);

        var take = Math.Clamp(filter.Take, 1, 1000);
        var search = NormalizeOptional(filter.Search, 180);
        var paymentStatus = NormalizeOptional(filter.PaymentStatus, 32)?.ToLowerInvariant();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var session = _sessions.Current;
        var branch = _branchAuthority?.DemandCurrentPos();
        if (branch is not null)
            await VerifyBranchDatabaseAsync(context, branch, session, null, cancellationToken);

        var query = ScopeSales(context.Set<SaleEntity>()
            .AsNoTracking()
            .Include(x => x.Customer)
            .Include(x => x.StockLocation)
            .Where(x => x.Status == "completed"), branch);

        if (filter.From is not null)
        {
            query = query.Where(x => x.BusinessDate >= filter.From.Value);
        }

        if (filter.To is not null)
        {
            query = query.Where(x => x.BusinessDate <= filter.To.Value);
        }

        if (paymentStatus is not null)
        {
            query = query.Where(x => x.PaymentStatus == paymentStatus);
        }

        if (search is not null)
        {
            var pattern = $"%{search}%";
            query = query.Where(x =>
                EF.Functions.Like(x.SaleNumber, pattern) ||
                (x.Customer != null &&
                    (EF.Functions.Like(x.Customer.Name, pattern) ||
                     (x.Customer.Phone != null &&
                      EF.Functions.Like(x.Customer.Phone, pattern)))));
        }

        var result = await query
            .OrderByDescending(x => x.BusinessDate)
            .ThenByDescending(x => x.Id)
            .Take(take)
            .Select(x => new SaleListItem(
                x.Id,
                x.SaleNumber,
                x.BusinessDate,
                x.CompletedAt,
                x.Customer == null ? null : x.Customer.Name,
                x.StockLocation.Name,
                x.PaymentStatus,
                x.GrandTotal,
                x.PaidTotal,
                x.DueTotal,
                x.ChangeTotal))
            .ToListAsync(cancellationToken);
        RecheckBranchScope(branch, session);
        return result;
    }

    public async Task<SaleDetail?> GetSaleAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("pos.sell");
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var session = _sessions.Current;
        var branch = _branchAuthority?.DemandCurrentPos();
        if (branch is not null)
            await VerifyBranchDatabaseAsync(context, branch, session, null, cancellationToken);
        var sale = await ScopeSales(QuerySale(context), branch)
            .AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (sale is not null) VerifySaleAllocations(sale, branch);
        RecheckBranchScope(branch, session);
        return sale is null
            ? null
            : ToDetail(sale, session);
    }

    private async Task CommitCheckoutAsync(PharmacyDbContext context, SqliteTransaction transaction,
        BranchPosWriteScope? branch, UserSessionSnapshot session, CancellationToken ct)
    {
        if (branch is null)
        {
            await InventoryWriteTransaction.CommitAsync(context, transaction, ct);
            return;
        }

        _branchAuthority!.CommitPos(branch, () =>
        {
            RecheckBranchScope(branch, session);
            InventoryWriteTransaction.Commit(context, transaction, ct);
        }, ct);
    }

    private async Task VerifyBranchDatabaseAsync(PharmacyDbContext context, BranchPosWriteScope scope,
        UserSessionSnapshot? session, string? locationId, CancellationToken ct)
    {
        RecheckBranchScope(scope, session);
        var identity = await context.Set<LocalDatabaseIdentityEntity>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1, ct);
        if (identity is null || identity.TenantId != scope.TenantId || identity.DatabaseInstanceId != scope.DatabaseInstanceId ||
            !await context.Set<BranchEntity>().AsNoTracking().AnyAsync(x => x.Id == scope.BranchId && x.IsActive, ct))
            throw BranchDenied();
        if (locationId is not null && (!scope.AllowedLocationIds.Contains(locationId) ||
            !await context.Set<StockLocationEntity>().AsNoTracking().AnyAsync(x =>
                x.Id == locationId && x.BranchId == scope.BranchId && x.IsActive, ct)))
            throw BranchDenied();
    }

    private void RecheckBranchScope(BranchPosWriteScope? expected, UserSessionSnapshot? session)
    {
        if (expected is null) return;
        var current = _branchAuthority!.DemandCurrentPos();
        var activeSession = _sessions.Current;
        if (session is null || activeSession is null || expected.DatabaseInstanceId == Guid.Empty ||
            expected.AccessStamp == Guid.Empty || string.IsNullOrWhiteSpace(expected.BranchId) ||
            current.TenantId != expected.TenantId || current.DatabaseInstanceId != expected.DatabaseInstanceId ||
            current.BranchId != expected.BranchId || current.AccessStamp != expected.AccessStamp ||
            current.UserId != expected.UserId || current.ActivationId != expected.ActivationId ||
            current.DeviceId != expected.DeviceId || !expected.AllowedLocationIds.SetEquals(current.AllowedLocationIds) ||
            session.UserId != expected.UserId || session.TenantId != expected.TenantId ||
            session.ActivationId != expected.ActivationId || session.DeviceId != expected.DeviceId ||
            activeSession.UserId != session.UserId || activeSession.TenantId != session.TenantId ||
            activeSession.ActivationId != session.ActivationId || activeSession.DeviceId != session.DeviceId ||
            activeSession.ExpiresAt <= _clock.UtcNow || !activeSession.Permissions.Contains("pos.sell"))
            throw BranchDenied();
    }

    private static IQueryable<SaleEntity> ScopeSales(IQueryable<SaleEntity> query, BranchPosWriteScope? branch)
    {
        if (branch is null) return query;
        var allowed = branch.AllowedLocationIds.ToArray();
        var branchId = branch.BranchId;
        return query.Where(x => x.StockLocation.BranchId == branchId && x.StockLocation.IsActive &&
            allowed.Contains(x.StockLocationId) &&
            !x.Lines.Any(line => line.Allocations.Any(allocation =>
                allocation.ProductBatch.BranchId != branchId || allocation.ProductBatch.StockLocationId != x.StockLocationId)));
    }

    private static void VerifySaleAllocations(SaleEntity sale, BranchPosWriteScope? branch)
    {
        if (branch is not null && sale.Lines.SelectMany(x => x.Allocations).Any(x =>
            x.ProductBatch.BranchId != branch.BranchId || x.ProductBatch.StockLocationId != sale.StockLocationId))
            throw BranchDenied();
    }

    private static UnauthorizedAccessException BranchDenied() =>
        new("The current branch session does not authorize this POS operation.");

    private static IQueryable<SaleEntity> QuerySale(PharmacyDbContext context) =>
        context.Set<SaleEntity>()
            .Include(x => x.StockLocation)
            .Include(x => x.Customer)
            .Include(x => x.Lines)
                .ThenInclude(x => x.Medicine)
            .Include(x => x.Lines)
                .ThenInclude(x => x.Allocations)
                    .ThenInclude(x => x.ProductBatch)
            .Include(x => x.Payments);

    private static SaleDetail ToDetail(
        SaleEntity sale,
        UserSessionSnapshot? session)
    {
        var cashierName = session?.UserId == sale.CreatedBy
            ? session.Name
            : sale.CreatedBy;

        var lines = sale.Lines
            .OrderBy(x => x.Description)
            .Select(x => new SaleLineItem(
                x.Id,
                x.MedicineId,
                x.Description,
                x.SaleUnit,
                x.Quantity,
                x.UnitPrice,
                x.DiscountAmount,
                x.TaxAmount,
                x.LineTotal,
                x.CostTotal,
                x.PrescriptionRequired,
                x.Allocations
                    .OrderBy(a => a.ProductBatch.ExpiresAt == null)
                    .ThenBy(a => a.ProductBatch.ExpiresAt)
                    .Select(a => new SaleBatchAllocationItem(
                        a.Id,
                        a.ProductBatchId,
                        a.ProductBatch.BatchNumber,
                        a.ProductBatch.ExpiresAt,
                        a.Quantity,
                        a.UnitCost,
                        a.UnitPrice,
                        a.LineTotal))
                    .ToList()))
            .ToList();

        var payments = sale.Payments
            .OrderBy(x => x.PaidAt)
            .ThenBy(x => x.PaymentNumber)
            .Select(x => new SalePaymentItem(
                x.Id,
                x.PaymentNumber,
                x.Method,
                x.Amount,
                x.Currency,
                x.Reference,
                x.PaidAt))
            .ToList();

        return new SaleDetail(
            new SaleListItem(
                sale.Id,
                sale.SaleNumber,
                sale.BusinessDate,
                sale.CompletedAt,
                sale.Customer?.Name,
                sale.StockLocation.Name,
                sale.PaymentStatus,
                sale.GrandTotal,
                sale.PaidTotal,
                sale.DueTotal,
                sale.ChangeTotal),
            sale.Currency,
            sale.Subtotal,
            sale.DiscountTotal,
            sale.TaxTotal,
            cashierName,
            sale.Customer?.Phone,
            sale.PrescriptionReference,
            sale.PrescriberName,
            sale.PrescriptionDate,
            sale.Notes,
            lines,
            payments);
    }

    private static void ValidateCheckout(PosCheckoutRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.StockLocationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.IdempotencyKey);

        if (request.IdempotencyKey.Trim().Length > 191)
        {
            throw new ArgumentOutOfRangeException(nameof(request.IdempotencyKey));
        }

        if (request.WalkInTotal is decimal target &&
            (target <= 0m || target > 999_999_999_999m || ScaleMoney(target) != target))
        {
            throw new ArgumentOutOfRangeException(nameof(request.WalkInTotal));
        }

        if (request.Lines.Count is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(request.Lines));
        }

        if (request.Payments.Count is < 1 or > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(request.Payments));
        }

        if (request.Notes?.Trim().Length > 1000 ||
            request.PrescriptionReference?.Trim().Length > 120 ||
            request.PrescriberName?.Trim().Length > 160)
        {
            throw new ArgumentOutOfRangeException(nameof(request));
        }

        foreach (var line in request.Lines)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(line.MedicineId);

            if (line.Quantity <= 0m || line.Quantity > 99_999_999m)
            {
                throw new ArgumentOutOfRangeException(nameof(line.Quantity));
            }

            if (line.UnitPrice is < 0m or > 999_999_999_999m)
            {
                throw new ArgumentOutOfRangeException(nameof(line.UnitPrice));
            }

            if (line.DiscountAmount < 0m || line.DiscountAmount > 999_999_999_999m)
            {
                throw new ArgumentOutOfRangeException(nameof(line.DiscountAmount));
            }
        }

        foreach (var payment in request.Payments)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(payment.Method);

            if (payment.Amount <= 0m || payment.Amount > 999_999_999_999m)
            {
                throw new ArgumentOutOfRangeException(nameof(payment.Amount));
            }

            if (payment.Reference?.Trim().Length > 160)
            {
                throw new ArgumentOutOfRangeException(nameof(payment.Reference));
            }
        }
    }

    private static decimal ScaleQuantity(decimal value) =>
        decimal.Round(value, 4, MidpointRounding.AwayFromZero);

    private static decimal ScaleMoney(decimal value) =>
        decimal.Round(value, 4, MidpointRounding.AwayFromZero);

    private static string BuildDescription(MedicineEntity medicine) =>
        string.Join(
            " ",
            new[] { medicine.BrandName, medicine.Strength }
                .Where(x => !string.IsNullOrWhiteSpace(x)));

    private static string CreateDocumentNumber(string prefix, DateOnly businessDate) =>
        $"{prefix}-{businessDate:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..10].ToUpperInvariant()}";

    private static string CreateRandomDocumentNumber(string prefix) =>
        $"{prefix}-{Guid.NewGuid().ToString("N")[..18].ToUpperInvariant()}";

    private static string? NormalizeOptional(string? value, int maxLength)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (normalized?.Length > maxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }

        return normalized;
    }
}
