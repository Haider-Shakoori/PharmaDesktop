using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Application.Abstractions.Purchasing;
using BusinessOS.Pharmacy.Application.Purchasing;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;

namespace BusinessOS.Pharmacy.Persistence;

public sealed class PurchasingService : IPurchasingService
{
    private static readonly HashSet<string> PaymentMethods =
        new(StringComparer.OrdinalIgnoreCase) { "cash", "bank", "hawala", "other" };

    private static readonly HashSet<string> ReceivableStatuses =
        new(StringComparer.OrdinalIgnoreCase) { "approved", "partially_received" };

    private readonly IDbContextFactory<PharmacyDbContext> _contextFactory;
    private readonly IPermissionAuthorizer _permissions;
    private readonly IUserSessionService _sessions;
    private readonly IClock _clock;
    private readonly StockLedger _ledger;
    private readonly IPurchaseReceiptWriteGate? _receiptWriteGate;
    private readonly IBranchPurchaseReceiptAuthority? _branchAuthority;

    public PurchasingService(
        IDbContextFactory<PharmacyDbContext> contextFactory,
        IPermissionAuthorizer permissions,
        IUserSessionService sessions,
        IClock clock,
        StockLedger ledger,
        IPurchaseReceiptWriteGate? receiptWriteGate = null,
        IBranchPurchaseReceiptAuthority? branchAuthority = null)
    {
        _contextFactory = contextFactory;
        _permissions = permissions;
        _sessions = sessions;
        _clock = clock;
        _ledger = ledger;
        _receiptWriteGate = receiptWriteGate;
        _branchAuthority = branchAuthority;
    }

    public async Task<PurchaseReferenceData> GetReferenceDataAsync(
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("purchases.manage");

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var session = _sessions.Current;
        var branch = _branchAuthority?.DemandCurrentPurchase();
        if (branch is not null)
            await VerifyBranchDatabaseAsync(context, branch, session, "purchases.manage", false, cancellationToken);

        var suppliers = await context.Set<SupplierEntity>()
            .AsNoTracking()
            .Where(x => x.IsActive)
            .OrderBy(x => x.Name)
            .Select(x => new PurchaseSupplierReferenceItem(
                x.Id,
                x.Code,
                x.Name,
                x.PaymentTermsDays))
            .ToListAsync(cancellationToken);

        var medicines = await context.Set<MedicineEntity>()
            .AsNoTracking()
            .Where(x => x.IsActive)
            .OrderBy(x => x.BrandName)
            .ThenBy(x => x.MedicineCode)
            .Select(x => new PurchaseMedicineReferenceItem(
                x.Id,
                x.MedicineCode,
                x.BrandName,
                x.GenericName,
                x.Strength,
                x.PurchaseUnit,
                x.BatchTrackingRequired,
                x.ExpiryTrackingRequired))
            .ToListAsync(cancellationToken);

        var locationQuery = context.Set<StockLocationEntity>()
            .AsNoTracking()
            .Include(x => x.Branch)
            .Where(x => x.IsActive && x.Branch.IsActive);
        if (branch is not null)
            locationQuery = locationQuery.Where(x => x.Id == branch.StockLocationId && x.BranchId == branch.BranchId);
        var locations = await locationQuery
            .OrderByDescending(x => x.IsDefault)
            .ThenBy(x => x.Name)
            .Select(x => new PurchaseStockLocationReferenceItem(
                x.Id,
                x.Branch.Name,
                x.Name,
                x.IsDefault))
            .ToListAsync(cancellationToken);

        if (branch is not null) RecheckBranchScope(branch, session, "purchases.manage", false);
        return new PurchaseReferenceData(suppliers, medicines, locations);
    }

    public async Task<IReadOnlyList<PurchaseOrderListItem>> SearchOrdersAsync(
        PurchaseOrderSearchFilter filter,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("purchases.manage");
        if (_branchAuthority is not null) throw BranchDenied();

        var take = Math.Clamp(filter.Take, 1, 1000);
        var search = NormalizeOptional(filter.Search, 255);
        var status = NormalizeOptional(filter.Status, 32);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var query = context.Set<PurchaseOrderEntity>()
            .AsNoTracking()
            .Include(x => x.Supplier)
            .AsQueryable();

        if (search is not null)
        {
            var pattern = $"%{search}%";
            query = query.Where(x =>
                EF.Functions.Like(x.Number, pattern) ||
                EF.Functions.Like(x.Supplier.Name, pattern));
        }

        if (status is not null)
        {
            query = query.Where(x => x.Status == status);
        }

        return await query
            .OrderByDescending(x => x.OrderDate)
            .ThenByDescending(x => x.Id)
            .Take(take)
            .Select(x => new PurchaseOrderListItem(
                x.Id,
                x.Number,
                x.SupplierId,
                x.Supplier.Name,
                x.Status,
                x.OrderDate,
                x.ExpectedDate,
                x.Currency,
                x.Subtotal,
                x.DiscountTotal,
                x.LandedCostTotal,
                x.GrandTotal))
            .ToListAsync(cancellationToken);
    }

    public async Task<PurchaseOrderDetail?> GetOrderAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("purchases.manage");
        if (_branchAuthority is not null) throw BranchDenied();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var order = await context.Set<PurchaseOrderEntity>()
            .AsNoTracking()
            .Include(x => x.Supplier)
            .Include(x => x.Lines)
                .ThenInclude(x => x.Medicine)
            .Include(x => x.Receipts)
                .ThenInclude(x => x.StockLocation)
            .Include(x => x.Receipts)
                .ThenInclude(x => x.Lines)
                    .ThenInclude(x => x.Medicine)
            .Include(x => x.Invoices)
                .ThenInclude(x => x.Payments)
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken);

        if (order is null)
        {
            return null;
        }

        var lines = order.Lines
            .OrderBy(x => x.Description)
            .Select(x => new PurchaseOrderLineItem(
                x.Id,
                x.MedicineId,
                x.Medicine.MedicineCode,
                x.Description,
                x.OrderedQuantity,
                x.ReceivedQuantity,
                x.UnitCost,
                x.DiscountAmount,
                x.LandedCostAllocated,
                x.LineTotal,
                x.Medicine.BatchTrackingRequired,
                x.Medicine.ExpiryTrackingRequired))
            .ToList();

        var receipts = order.Receipts
            .OrderByDescending(x => x.ReceivedAt)
            .Select(x => new GoodsReceiptItem(
                x.Id,
                x.ReceiptNumber,
                x.Status,
                x.ReceivedAt,
                x.StockLocationId,
                x.StockLocation?.Name,
                x.InventoryPostedAt,
                x.Notes,
                x.Lines
                    .OrderBy(y => y.Medicine.BrandName)
                    .Select(y => new GoodsReceiptLineItem(
                        y.Id,
                        y.PurchaseOrderLineId,
                        y.MedicineId,
                        y.Medicine.BrandName,
                        y.ReceivedQuantity,
                        y.BonusQuantity,
                        y.BatchNumber,
                        y.ManufacturedAt,
                        y.ExpiresAt,
                        y.UnitCost,
                        y.SalePrice))
                    .ToList()))
            .ToList();

        var invoices = order.Invoices
            .OrderByDescending(x => x.InvoiceDate)
            .Select(x => new PurchaseInvoiceItem(
                x.Id,
                x.InvoiceNumber,
                x.SupplierInvoiceNumber,
                x.InvoiceDate,
                x.DueDate,
                x.Currency,
                x.Status,
                x.GrandTotal,
                x.PaidTotal,
                x.BalanceDue,
                x.GoodsReceiptId,
                x.Notes,
                x.Payments
                    .OrderByDescending(y => y.PaidAt)
                    .Select(y => new SupplierPaymentItem(
                        y.Id,
                        y.PaymentNumber,
                        y.Amount,
                        y.Currency,
                        y.Method,
                        y.Reference,
                        y.PaidAt,
                        y.Notes))
                    .ToList()))
            .ToList();

        return new PurchaseOrderDetail(
            ToListItem(order),
            order.Notes,
            order.CreatedBy,
            order.ApprovedBy,
            order.SubmittedAt,
            order.ApprovedAt,
            order.CancelledAt,
            lines,
            receipts,
            invoices);
    }

    public async Task<string> CreateOrderAsync(
        CreatePurchaseOrderRequest request,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("purchases.manage");
        if (_branchAuthority is not null) throw BranchDenied();
        ValidateOrder(request);

        var actorId = CurrentUserId();
        var now = _clock.UtcNow;
        var number = CreateDocumentNumber("PO", now);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await InventoryWriteTransaction.BeginAsync(context, cancellationToken);

        var supplier = await context.Set<SupplierEntity>()
            .SingleOrDefaultAsync(x => x.Id == request.SupplierId && x.IsActive, cancellationToken)
            ?? throw new InvalidOperationException("Supplier was not found or is inactive.");

        var medicineIds = request.Lines.Select(x => x.MedicineId).Distinct().ToList();
        var medicines = await context.Set<MedicineEntity>()
            .Where(x => medicineIds.Contains(x.Id) && x.IsActive)
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        if (medicines.Count != medicineIds.Count)
        {
            throw new InvalidOperationException("One or more medicines were not found or are inactive.");
        }

        decimal subtotal = 0m;
        decimal discountTotal = 0m;
        decimal landedTotal = 0m;
        var prepared = new List<(CreatePurchaseOrderLineRequest Request, MedicineEntity Medicine, decimal Qty, decimal UnitCost, decimal Discount, decimal Landed, decimal LineTotal)>();

        foreach (var line in request.Lines)
        {
            var medicine = medicines[line.MedicineId];
            var qty = ScaleQuantity(line.OrderedQuantity);
            var unitCost = ScaleMoney(line.UnitCost);
            var discount = ScaleMoney(line.DiscountAmount);
            var landed = ScaleMoney(line.LandedCostAllocated);
            var baseAmount = qty * unitCost;

            if (discount > baseAmount)
            {
                throw new ArgumentException("Line discount cannot exceed the line base amount.");
            }

            var lineTotal = ScaleMoney(baseAmount - discount + landed);
            if (lineTotal < 0m)
            {
                throw new ArgumentException("Line total cannot be negative.");
            }

            subtotal += baseAmount;
            discountTotal += discount;
            landedTotal += landed;
            prepared.Add((line, medicine, qty, unitCost, discount, landed, lineTotal));
        }

        subtotal = ScaleMoney(subtotal);
        discountTotal = ScaleMoney(discountTotal);
        landedTotal = ScaleMoney(landedTotal);
        var grandTotal = ScaleMoney(subtotal - discountTotal + landedTotal);

        var order = new PurchaseOrderEntity
        {
            Id = Guid.CreateVersion7().ToString(),
            SupplierId = supplier.Id,
            Number = number,
            Status = "draft",
            OrderDate = request.OrderDate,
            ExpectedDate = request.ExpectedDate,
            Currency = request.Currency.Trim().ToUpperInvariant(),
            Subtotal = subtotal,
            DiscountTotal = discountTotal,
            LandedCostTotal = landedTotal,
            GrandTotal = grandTotal,
            Notes = NormalizeOptional(request.Notes, 2000),
            CreatedBy = actorId,
            CreatedAt = now,
            UpdatedAt = now,
        };

        context.Add(order);

        foreach (var item in prepared)
        {
            context.Add(new PurchaseOrderLineEntity
            {
                Id = Guid.CreateVersion7().ToString(),
                PurchaseOrderId = order.Id,
                MedicineId = item.Medicine.Id,
                Description = BuildMedicineDescription(item.Medicine),
                OrderedQuantity = item.Qty,
                ReceivedQuantity = 0m,
                UnitCost = item.UnitCost,
                DiscountAmount = item.Discount,
                LandedCostAllocated = item.Landed,
                LineTotal = item.LineTotal,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }

        await context.SaveChangesAsync(cancellationToken);
        await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
        return order.Id;
    }

    public Task<string> CompletePurchaseAsync(
        CompletePurchaseRequest request,
        CancellationToken cancellationToken = default) =>
        CompletePurchaseCoreAsync(request, null, cancellationToken);

    public async Task<string> CompleteCorrectionDraftAsync(CompleteCorrectionDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        _permissions.Demand("purchases.manage");
        _permissions.Demand("inventory.adjust");
        _permissions.Demand("accounting.manage");
        var draft = await GetOrderAsync(request.OrderId, cancellationToken)
            ?? throw new InvalidOperationException("Correction draft was not found.");
        return await CompletePurchaseCoreAsync(new CompletePurchaseRequest(draft.Order.SupplierId,
            draft.Order.OrderDate, draft.Order.Currency, draft.Notes, 0m, "bank", null, null, request.Lines),
            request, cancellationToken);
    }

    private async Task<string> CompletePurchaseCoreAsync(CompletePurchaseRequest request,
        CompleteCorrectionDraftRequest? correction, CancellationToken cancellationToken)
    {
        _permissions.Demand("purchases.manage");
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SupplierId);
        ValidateCurrency(request.Currency);
        _ = NormalizeOptional(request.Notes, 2000);
        _ = NormalizeOptional(request.PaymentReference, 160);
        _ = NormalizeOptional(request.PaymentNotes, 2000);

        if (request.Lines is null || request.Lines.Count is < 1 or > 250)
        {
            throw new ArgumentOutOfRangeException(nameof(request.Lines));
        }

        if (_branchAuthority is not null)
        {
            // Own an immutable snapshot for both fingerprinting and the later writes.
            request = request with { Lines = request.Lines.ToArray() };
            if (request.BranchOperationId is not { } op || op == Guid.Empty)
                throw new ArgumentException("A stable operation ID is required for a branch purchase.", nameof(request));
        }

        if (!PaymentMethods.Contains(request.PaymentMethod))
        {
            throw new ArgumentException("Unsupported supplier payment method.", nameof(request.PaymentMethod));
        }

        ValidateMoney(request.PaymentAmount, nameof(request.PaymentAmount));
        if (request.PaymentAmount > 0m)
        {
            _permissions.Demand("purchases.pay");
        }

        foreach (var line in request.Lines)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(line.MedicineId);
            ValidateQuantity(line.Quantity, nameof(line.Quantity));
            ValidateMoney(line.UnitCost, nameof(line.UnitCost));
            ValidateMoney(line.DiscountAmount, nameof(line.DiscountAmount));
            ValidateMoney(line.LandedCostAllocated, nameof(line.LandedCostAllocated));
            _ = NormalizeOptional(line.BatchNumber, 120);
            if (line.SalePrice is not null)
            {
                ValidateMoney(line.SalePrice.Value, nameof(line.SalePrice));
            }
        }

        _receiptWriteGate?.DemandAdmission();
        var actorId = CurrentUserId();
        var now = _clock.UtcNow;
        var currency = request.Currency.Trim().ToUpperInvariant();
        var session = _sessions.Current;
        var branch = _branchAuthority?.DemandCurrentPurchase();
        var includesPayment = request.PaymentAmount > 0m;

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        // Historical purchases are not backdated or silently reconstructed.
        // Bank-settled and unpaid new standalone purchases receive exact journals.
        if (correction is not null && branch is not null)
            throw BranchDenied();
        var journalPurchase = context.StandaloneWriteGuard is not null &&
            currency == "AFN" && (request.PaymentAmount == 0m ||
                request.PaymentMethod.Trim().Equals("bank", StringComparison.OrdinalIgnoreCase));
        if (journalPurchase)
            await new AccountingProvisioner(_contextFactory, _clock).EnsureDefaultsAsync(cancellationToken);
        await using var transaction = await InventoryWriteTransaction.BeginAsync(context, cancellationToken);
        BranchPurchaseReplay? replay = null;
        if (branch is not null)
        {
            if (session?.UserId != actorId) throw BranchDenied();
            await VerifyBranchDatabaseAsync(context, branch, session, "purchases.manage", includesPayment, cancellationToken);
            replay = BuildBranchPurchaseReplay(branch, request);
            var existing = await context.Set<GoodsReceiptEntity>().AsNoTracking()
                .Where(x => x.Id == replay.ReceiptId)
                .Select(x => new { x.PurchaseOrderId, x.IdempotencyKey, x.StockLocationId, x.CreatedBy, x.Status, x.InventoryPostedAt })
                .SingleOrDefaultAsync(cancellationToken);

            if (existing is not null)
            {
                if (!StringComparer.Ordinal.Equals(existing.IdempotencyKey, replay.Fingerprint) ||
                    existing.StockLocationId != branch.StockLocationId || existing.CreatedBy != actorId ||
                    existing.Status != "posted" || existing.InventoryPostedAt is null)
                    throw BranchDenied();

                await CommitPurchaseAsync(context, transaction, branch, session, "purchases.manage", includesPayment, cancellationToken);
                return existing.PurchaseOrderId;
            }
        }

        PurchaseOrderEntity? replacement = null;
        string? correctionLocation = null;
        string? correctionKey = null;
        if (correction is not null)
        {
            if (!journalPurchase || !Guid.TryParse(correction.IdempotencyKey, out var key))
                throw new InvalidOperationException("Correction posting requires standalone AFN authority and a unique request ID.");
            correctionKey = "correction-post:" + key.ToString("N") + ":" +
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                { actorId, correction.OrderId, correction.ExpectedLines, correction.Lines }))));
            replacement = await context.Set<PurchaseOrderEntity>()
                .Include(x => x.Lines).Include(x => x.Receipts).Include(x => x.Invoices)
                .SingleAsync(x => x.Id == correction.OrderId, cancellationToken);
            if (replacement.Status == "received" && replacement.Receipts.Count == 1 &&
                replacement.Receipts.Single().IdempotencyKey == correctionKey)
            {
                await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
                return replacement.Id;
            }
            if (replacement.Status != "draft" || replacement.Receipts.Count != 0 || replacement.Invoices.Count != 0 ||
                replacement.SupplierId != request.SupplierId || replacement.Currency != request.Currency ||
                replacement.Lines.Any(x => x.ReceivedQuantity != 0m))
                throw new InvalidOperationException("Only the original unreceived correction draft can be posted.");

            var actual = replacement.Lines.OrderBy(x => x.Id, StringComparer.Ordinal)
                .Select(x => (x.Id, x.MedicineId, x.OrderedQuantity, x.UnitCost, x.DiscountAmount, x.LandedCostAllocated));
            var expected = correction.ExpectedLines.OrderBy(x => x.Id, StringComparer.Ordinal)
                .Select(x => (x.Id, x.MedicineId, x.OrderedQuantity, x.UnitCost, x.DiscountAmount, x.LandedCostAllocated));
            if (!actual.SequenceEqual(expected))
                throw new InvalidOperationException("The draft changed; reload before posting.");
            // Require exact saved line values; receipt fields alone may differ.
            var requested = correction.Lines.Select(x => (x.MedicineId, x.Quantity, x.UnitCost, x.DiscountAmount, x.LandedCostAllocated)).ToList();
            foreach (var line in replacement.Lines)
            {
                var index = requested.IndexOf((line.MedicineId, line.OrderedQuantity, line.UnitCost,
                    line.DiscountAmount, line.LandedCostAllocated));
                if (index < 0) throw new InvalidOperationException("Save corrected line values before posting.");
                requested.RemoveAt(index);
            }
            if (requested.Count != 0) throw new InvalidOperationException("Save corrected line values before posting.");
            var sourceRows = await context.Set<StockMovementEntity>().AsNoTracking()
                .Where(x => x.SourceType == "purchase_correction" && x.MetadataJson != null &&
                    x.MetadataJson.Contains(replacement.Id)).ToListAsync(cancellationToken);
            var locations = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in sourceRows)
            {
                using var metadata = JsonDocument.Parse(row.MetadataJson!);
                if (metadata.RootElement.TryGetProperty("replacementId", out var id) && id.GetString() == replacement.Id)
                    locations.Add(row.StockLocationId);
            }
            if (locations.Count != 1) throw new InvalidOperationException("Original correction location requires reconciliation.");
            correctionLocation = locations.Single();
        }

        var supplier = await context.Set<SupplierEntity>()
            .SingleOrDefaultAsync(x => x.Id == request.SupplierId && x.IsActive, cancellationToken)
            ?? throw new InvalidOperationException("Supplier was not found or is inactive.");

        var locationQuery = context.Set<StockLocationEntity>()
            .Include(x => x.Branch)
            .Where(x => x.IsActive && x.Branch.IsActive &&
                (correctionLocation == null || x.Id == correctionLocation));
        if (branch is not null)
            locationQuery = locationQuery.Where(x => x.Id == branch.StockLocationId && x.BranchId == branch.BranchId);
        var stockLocation = await locationQuery
            .OrderByDescending(x => x.IsDefault)
            .ThenBy(x => x.Name)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException(
                "No active stock location exists. Create or enable a stock location before saving a purchase.");

        if (journalPurchase && await DailyClosingService.SalesBlockedAsync(
            context, stockLocation.Id, StockLedger.BusinessDate(now), cancellationToken))
            throw new InvalidOperationException("The business day is finalized.");

        var medicineIds = request.Lines.Select(x => x.MedicineId).Distinct().ToList();
        var medicines = await context.Set<MedicineEntity>()
            .Where(x => medicineIds.Contains(x.Id) && x.IsActive)
            .ToDictionaryAsync(x => x.Id, cancellationToken);

        if (medicines.Count != medicineIds.Count)
        {
            throw new InvalidOperationException("One or more medicines were not found or are inactive.");
        }

        decimal subtotal = 0m;
        decimal discountTotal = 0m;
        decimal landedTotal = 0m;
        var prepared = new List<(CompletePurchaseLineRequest Request, MedicineEntity Medicine, decimal Qty, decimal UnitCost, decimal Discount, decimal Landed, decimal LineTotal)>();

        foreach (var line in request.Lines)
        {
            var medicine = medicines[line.MedicineId];
            var qty = ScaleQuantity(line.Quantity);
            var unitCost = ScaleMoney(line.UnitCost);
            var discount = ScaleMoney(line.DiscountAmount);
            var landed = ScaleMoney(line.LandedCostAllocated);
            var baseAmount = qty * unitCost;

            if (discount > baseAmount)
            {
                throw new ArgumentException("Line discount cannot exceed the line base amount.");
            }

            if (medicine.ExpiryTrackingRequired && line.ExpiresAt is null)
            {
                throw new InvalidOperationException(
                    $"{medicine.BrandName} requires an expiry date. Enter it while preparing the purchase list.");
            }

            var lineTotal = ScaleMoney(baseAmount - discount + landed);
            subtotal += baseAmount;
            discountTotal += discount;
            landedTotal += landed;
            prepared.Add((line, medicine, qty, unitCost, discount, landed, lineTotal));
        }

        subtotal = ScaleMoney(subtotal);
        discountTotal = ScaleMoney(discountTotal);
        landedTotal = ScaleMoney(landedTotal);
        var grandTotal = ScaleMoney(subtotal - discountTotal + landedTotal);
        var paymentAmount = ScaleMoney(request.PaymentAmount);

        if (paymentAmount > grandTotal)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request.PaymentAmount),
                "Payment cannot exceed the purchase total.");
        }

        var order = replacement ?? new PurchaseOrderEntity
        {
            Id = Guid.CreateVersion7().ToString(),
            SupplierId = supplier.Id,
            Number = CreateDocumentNumber("PO", now),
            Status = "received",
            OrderDate = request.OrderDate,
            ExpectedDate = null,
            Currency = currency,
            Subtotal = subtotal,
            DiscountTotal = discountTotal,
            LandedCostTotal = landedTotal,
            GrandTotal = grandTotal,
            Notes = NormalizeOptional(request.Notes, 2000),
            CreatedBy = actorId,
            ApprovedBy = actorId,
            SubmittedAt = now,
            ApprovedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        if (replacement is null) context.Add(order);
        else
        {
            order.Status = "received";
            order.Subtotal = subtotal;
            order.DiscountTotal = discountTotal;
            order.LandedCostTotal = landedTotal;
            order.GrandTotal = grandTotal;
            order.ApprovedBy = actorId;
            order.SubmittedAt = now;
            order.ApprovedAt = now;
            order.UpdatedAt = now;
        }
        var unusedLines = replacement?.Lines.ToList();

        var receipt = new GoodsReceiptEntity
        {
            Id = replay?.ReceiptId ?? Guid.CreateVersion7().ToString(),
            IdempotencyKey = replay?.Fingerprint ?? correctionKey,
            PurchaseOrderId = order.Id,
            SupplierId = supplier.Id,
            ReceiptNumber = CreateDocumentNumber("GRN", now),
            Status = "posted",
            ReceivedAt = now,
            StockLocationId = stockLocation.Id,
            InventoryPostedAt = now,
            CreatedBy = actorId,
            Notes = "Automatically posted by simplified purchase workflow.",
            CreatedAt = now,
            UpdatedAt = now,
        };
        context.Add(receipt);

        foreach (var item in prepared)
        {
            var orderLine = unusedLines?.First(x => x.MedicineId == item.Medicine.Id &&
                x.OrderedQuantity == item.Qty && x.UnitCost == item.UnitCost &&
                x.DiscountAmount == item.Discount && x.LandedCostAllocated == item.Landed)
                ?? new PurchaseOrderLineEntity
            {
                Id = Guid.CreateVersion7().ToString(),
                PurchaseOrderId = order.Id,
                MedicineId = item.Medicine.Id,
                Description = BuildMedicineDescription(item.Medicine),
                OrderedQuantity = item.Qty,
                ReceivedQuantity = item.Qty,
                UnitCost = item.UnitCost,
                DiscountAmount = item.Discount,
                LandedCostAllocated = item.Landed,
                LineTotal = item.LineTotal,
                CreatedAt = now,
                UpdatedAt = now,
            };
            if (unusedLines is null) context.Add(orderLine);
            else
            {
                unusedLines.Remove(orderLine);
                orderLine.ReceivedQuantity = item.Qty;
                orderLine.UpdatedAt = now;
            }

            var receiptLine = new GoodsReceiptLineEntity
            {
                Id = Guid.CreateVersion7().ToString(),
                GoodsReceiptId = receipt.Id,
                PurchaseOrderLineId = orderLine.Id,
                MedicineId = item.Medicine.Id,
                ReceivedQuantity = item.Qty,
                BonusQuantity = 0m,
                BatchNumber = NormalizeOptional(item.Request.BatchNumber, 120),
                ManufacturedAt = null,
                ExpiresAt = item.Request.ExpiresAt,
                UnitCost = item.UnitCost,
                SalePrice = item.Request.SalePrice is null
                    ? null
                    : ScaleMoney(item.Request.SalePrice.Value),
                CreatedAt = now,
                UpdatedAt = now,
            };
            context.Add(receiptLine);

            await context.SaveChangesAsync(cancellationToken);

            // A replacement cannot merge into the reversed lot.
            var batchKey = BuildBatchKey(
                correction is null ? receiptLine.BatchNumber : null,
                receiptLine.ExpiresAt,
                receiptLine.Id);

            var batch = await context.Set<ProductBatchEntity>()
                .SingleOrDefaultAsync(
                    x => x.MedicineId == item.Medicine.Id &&
                         x.StockLocationId == stockLocation.Id &&
                         x.BatchKey == batchKey,
                    cancellationToken);

            if (branch is not null && batch is not null && batch.BranchId != branch.BranchId)
                throw BranchDenied();

            if (batch is null)
            {
                batch = new ProductBatchEntity
                {
                    Id = Guid.CreateVersion7().ToString(),
                    MedicineId = item.Medicine.Id,
                    SupplierId = supplier.Id,
                    PurchaseOrderId = order.Id,
                    GoodsReceiptId = receipt.Id,
                    BranchId = stockLocation.BranchId,
                    StockLocationId = stockLocation.Id,
                    BatchNumber = receiptLine.BatchNumber,
                    BatchKey = batchKey,
                    ManufacturedAt = null,
                    ExpiresAt = receiptLine.ExpiresAt,
                    Status = "active",
                    ReceivedQuantity = 0m,
                    AvailableQuantity = 0m,
                    PurchaseCost = 0m,
                    SalePrice = receiptLine.SalePrice,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                context.Add(batch);
                await context.SaveChangesAsync(cancellationToken);
            }

            var incomingCostTotal = item.LineTotal;
            var oldReceived = batch.ReceivedQuantity;
            var newReceived = ScaleQuantity(oldReceived + item.Qty);
            var oldCostTotal = oldReceived * batch.PurchaseCost;
            var weightedCost = newReceived == 0m
                ? 0m
                : ScaleMoney((oldCostTotal + incomingCostTotal) / newReceived);
            var effectiveIncomingCost = ScaleMoney(incomingCostTotal / item.Qty);

            batch.ReceivedQuantity = newReceived;
            batch.PurchaseCost = weightedCost;
            if (receiptLine.SalePrice is not null)
            {
                batch.SalePrice = receiptLine.SalePrice;
            }

            if (batch.Status == "depleted")
            {
                batch.Status = "active";
            }

            batch.UpdatedAt = now;
            await context.SaveChangesAsync(cancellationToken);

            await _ledger.RecordAsync(
                context,
                batch,
                item.Qty,
                "purchase_receipt",
                "goods_receipt",
                receipt.Id,
                $"quick-purchase:{receipt.Id}:{receiptLine.Id}",
                actorId,
                receiptLine.Id,
                "Purchase saved and posted directly to inventory",
                effectiveIncomingCost,
                null,
                cancellationToken);
        }

        var balanceDue = ScaleMoney(grandTotal - paymentAmount);
        var invoiceStatus = balanceDue == 0m
            ? "paid"
            : paymentAmount == 0m
                ? "open"
                : "partially_paid";

        var invoice = new PurchaseInvoiceEntity
        {
            Id = Guid.CreateVersion7().ToString(),
            SupplierId = supplier.Id,
            PurchaseOrderId = order.Id,
            GoodsReceiptId = receipt.Id,
            InvoiceNumber = CreateDocumentNumber("PINV", now),
            SupplierInvoiceNumber = null,
            InvoiceDate = request.OrderDate,
            DueDate = request.OrderDate.AddDays(supplier.PaymentTermsDays),
            Currency = currency,
            Status = invoiceStatus,
            Subtotal = subtotal,
            DiscountTotal = discountTotal,
            LandedCostTotal = landedTotal,
            GrandTotal = grandTotal,
            PaidTotal = paymentAmount,
            BalanceDue = balanceDue,
            CreatedBy = actorId,
            Notes = NormalizeOptional(request.PaymentNotes, 2000),
            CreatedAt = now,
            UpdatedAt = now,
        };
        context.Add(invoice);

        SupplierPaymentEntity? initialPayment = null;
        if (paymentAmount > 0m)
        {
            initialPayment = new SupplierPaymentEntity
            {
                Id = Guid.CreateVersion7().ToString(),
                PurchaseInvoiceId = invoice.Id,
                SupplierId = supplier.Id,
                PaymentNumber = CreateDocumentNumber("PAY", now),
                Amount = paymentAmount,
                Currency = currency,
                Method = request.PaymentMethod.Trim().ToLowerInvariant(),
                Reference = NormalizeOptional(request.PaymentReference, 160),
                PaidAt = now,
                IdempotencyKey = $"quick-purchase:{order.Id}:payment",
                CreatedBy = actorId,
                Notes = NormalizeOptional(request.PaymentNotes, 2000),
                CreatedAt = now,
                UpdatedAt = now,
            };
            context.Add(initialPayment);
        }

        await context.SaveChangesAsync(cancellationToken);
        if (journalPurchase && grandTotal > 0m)
        {
            var inventory = await context.Set<LedgerAccountEntity>().SingleAsync(
                x => x.SystemKey == "inventory" && x.IsActive, cancellationToken);
            var payable = await context.Set<LedgerAccountEntity>().SingleAsync(
                x => x.SystemKey == "accounts_payable" && x.IsActive, cancellationToken);
            await new LedgerPostingService(_clock).PostAsync(context,
                new JournalPostDraft(StockLedger.BusinessDate(now), now, currency, "purchase_invoice",
                    invoice.Id, "posted", invoice.InvoiceNumber, "accounting:purchase-invoice:" + invoice.Id,
                    null, "Purchase " + invoice.InvoiceNumber, actorId),
                [new JournalLineDraft(inventory, stockLocation.Id, grandTotal, 0m, "supplier", supplier.Id),
                 new JournalLineDraft(payable, null, 0m, grandTotal, "supplier", supplier.Id)], cancellationToken);
            if (initialPayment is not null)
                await PostSupplierSettlementJournalAsync(context, initialPayment, stockLocation.Id, now, cancellationToken);
        }
        await QueuePostedReceiptAsync(context, receipt, stockLocation, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await CommitPurchaseAsync(context, transaction, branch, session, "purchases.manage", includesPayment, cancellationToken);
        return order.Id;
    }

    public async Task SubmitOrderAsync(
        string orderId,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("purchases.manage");
        if (_branchAuthority is not null) throw BranchDenied();
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await InventoryWriteTransaction.BeginAsync(context, cancellationToken);

        var order = await context.Set<PurchaseOrderEntity>()
            .SingleOrDefaultAsync(x => x.Id == orderId, cancellationToken)
            ?? throw new InvalidOperationException("Purchase order was not found.");

        if (!string.Equals(order.Status, "draft", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Only draft purchase orders can be submitted.");
        }

        order.Status = "submitted";
        order.SubmittedAt = _clock.UtcNow;
        order.UpdatedAt = order.SubmittedAt.Value;
        await context.SaveChangesAsync(cancellationToken);
        await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
    }

    public async Task ApproveOrderAsync(
        string orderId,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("purchases.approve");
        if (_branchAuthority is not null) throw BranchDenied();
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);

        var actorId = CurrentUserId();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await InventoryWriteTransaction.BeginAsync(context, cancellationToken);

        var order = await context.Set<PurchaseOrderEntity>()
            .SingleOrDefaultAsync(x => x.Id == orderId, cancellationToken)
            ?? throw new InvalidOperationException("Purchase order was not found.");

        if (!string.Equals(order.Status, "submitted", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Only submitted purchase orders can be approved.");
        }

        order.Status = "approved";
        order.ApprovedBy = actorId;
        order.ApprovedAt = _clock.UtcNow;
        order.UpdatedAt = order.ApprovedAt.Value;
        await context.SaveChangesAsync(cancellationToken);
        await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
    }

    public async Task CancelOrderAsync(
        string orderId,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("purchases.manage");
        if (_branchAuthority is not null) throw BranchDenied();
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await InventoryWriteTransaction.BeginAsync(context, cancellationToken);

        var order = await context.Set<PurchaseOrderEntity>()
            .Include(x => x.Receipts)
            .SingleOrDefaultAsync(x => x.Id == orderId, cancellationToken)
            ?? throw new InvalidOperationException("Purchase order was not found.");

        if (order.Receipts.Count != 0)
        {
            throw new InvalidOperationException("A purchase order with goods receipts cannot be cancelled.");
        }

        if (order.Status is "cancelled" or "closed")
        {
            throw new InvalidOperationException("This purchase order cannot be cancelled.");
        }

        order.Status = "cancelled";
        order.CancelledAt = _clock.UtcNow;
        order.UpdatedAt = order.CancelledAt.Value;
        await context.SaveChangesAsync(cancellationToken);
        await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
    }

    public async Task<string> CaptureGoodsReceiptAsync(
        string orderId,
        CaptureGoodsReceiptRequest request,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("purchases.manage");
        if (_branchAuthority is not null) throw BranchDenied();
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);
        ValidateReceipt(request);

        var actorId = CurrentUserId();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await InventoryWriteTransaction.BeginAsync(context, cancellationToken);

        var order = await context.Set<PurchaseOrderEntity>()
            .Include(x => x.Lines)
                .ThenInclude(x => x.Medicine)
            .SingleOrDefaultAsync(x => x.Id == orderId, cancellationToken)
            ?? throw new InvalidOperationException("Purchase order was not found.");

        if (!ReceivableStatuses.Contains(order.Status))
        {
            throw new InvalidOperationException("This purchase order cannot receive more goods.");
        }

        var idempotencyKey = NormalizeOptional(request.IdempotencyKey, 120);
        if (idempotencyKey is not null)
        {
            var existing = await context.Set<GoodsReceiptEntity>()
                .AsNoTracking()
                .SingleOrDefaultAsync(x => x.IdempotencyKey == idempotencyKey, cancellationToken);

            if (existing is not null)
            {
                if (existing.PurchaseOrderId != order.Id)
                {
                    throw new InvalidOperationException("Idempotency key already belongs to another purchase order.");
                }

                await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
                return existing.Id;
            }
        }

        var positiveLines = request.Lines
            .Where(x => x.ReceivedQuantity > 0m)
            .ToList();

        if (positiveLines.Count == 0)
        {
            throw new ArgumentException("Enter a received quantity for at least one purchase-order line.");
        }

        if (positiveLines.Select(x => x.PurchaseOrderLineId).Distinct().Count() != positiveLines.Count)
        {
            throw new ArgumentException("A purchase-order line can appear only once in a goods receipt.");
        }

        var orderLines = order.Lines.ToDictionary(x => x.Id);

        foreach (var line in positiveLines)
        {
            if (!orderLines.TryGetValue(line.PurchaseOrderLineId, out var orderLine))
            {
                throw new ArgumentException("A receipt line does not belong to this purchase order.");
            }

            var pending = await context.Set<GoodsReceiptLineEntity>()
                .Where(x =>
                    x.PurchaseOrderLineId == orderLine.Id &&
                    x.GoodsReceipt.PurchaseOrderId == order.Id &&
                    x.GoodsReceipt.InventoryPostedAt == null)
                .SumAsync(x => (decimal?)x.ReceivedQuantity, cancellationToken) ?? 0m;

            var received = ScaleQuantity(line.ReceivedQuantity);
            if (ScaleQuantity(orderLine.ReceivedQuantity + pending + received) > orderLine.OrderedQuantity)
            {
                throw new InvalidOperationException("Received quantity exceeds the remaining ordered quantity.");
            }

            if (orderLine.Medicine.ExpiryTrackingRequired &&
                line.ExpiresAt is null)
            {
                throw new InvalidOperationException($"{orderLine.Medicine.BrandName} requires an expiry date.");
            }
        }

        var now = _clock.UtcNow;
        var receipt = new GoodsReceiptEntity
        {
            Id = Guid.CreateVersion7().ToString(),
            PurchaseOrderId = order.Id,
            SupplierId = order.SupplierId,
            ReceiptNumber = CreateDocumentNumber("GRN", now),
            Status = "pending_inventory",
            ReceivedAt = request.ReceivedAt,
            IdempotencyKey = idempotencyKey,
            CreatedBy = actorId,
            Notes = NormalizeOptional(request.Notes, 2000),
            CreatedAt = now,
            UpdatedAt = now,
        };

        context.Add(receipt);

        foreach (var line in positiveLines)
        {
            var orderLine = orderLines[line.PurchaseOrderLineId];
            context.Add(new GoodsReceiptLineEntity
            {
                Id = Guid.CreateVersion7().ToString(),
                GoodsReceiptId = receipt.Id,
                PurchaseOrderLineId = orderLine.Id,
                MedicineId = orderLine.MedicineId,
                ReceivedQuantity = ScaleQuantity(line.ReceivedQuantity),
                BonusQuantity = ScaleQuantity(line.BonusQuantity),
                BatchNumber = NormalizeOptional(line.BatchNumber, 120),
                ManufacturedAt = line.ManufacturedAt,
                ExpiresAt = line.ExpiresAt,
                UnitCost = ScaleMoney(line.UnitCost),
                SalePrice = line.SalePrice is null ? null : ScaleMoney(line.SalePrice.Value),
                CreatedAt = now,
                UpdatedAt = now,
            });
        }

        await context.SaveChangesAsync(cancellationToken);
        await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
        return receipt.Id;
    }

    public async Task PostGoodsReceiptAsync(
        string receiptId,
        string stockLocationId,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("inventory.manage");
        ArgumentException.ThrowIfNullOrWhiteSpace(receiptId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stockLocationId);

        _receiptWriteGate?.DemandAdmission();
        var actorId = CurrentUserId();
        var session = _sessions.Current;
        var branch = _branchAuthority?.DemandCurrentPurchase();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await InventoryWriteTransaction.BeginAsync(context, cancellationToken);

        if (branch is not null)
        {
            if (session?.UserId != actorId || stockLocationId != branch.StockLocationId)
                throw BranchDenied();
            await VerifyBranchDatabaseAsync(context, branch, session, "inventory.manage", false, cancellationToken);
            // Pending receipts are captured against a branch-less order. A destination supplied
            // by the caller does not prove that the original order and receipt belong to it.
            // Allow an acknowledgement for an already-posted original receipt only.
            if (!await context.Set<GoodsReceiptEntity>().AsNoTracking().AnyAsync(x =>
                x.Id == receiptId && x.StockLocationId == branch.StockLocationId &&
                x.CreatedBy == actorId && x.Status == "posted" && x.InventoryPostedAt != null, cancellationToken))
                throw BranchDenied();
            await CommitPurchaseAsync(context, transaction, branch, session, "inventory.manage", false, cancellationToken);
            return;
        }

        var receipt = await context.Set<GoodsReceiptEntity>()
            .Include(x => x.Lines)
                .ThenInclude(x => x.PurchaseOrderLine)
            .Include(x => x.Lines)
                .ThenInclude(x => x.Medicine)
            .SingleOrDefaultAsync(x => x.Id == receiptId, cancellationToken)
            ?? throw new InvalidOperationException("Goods receipt was not found.");

        if (receipt.InventoryPostedAt is not null)
        {
            await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
            return;
        }

        var location = await context.Set<StockLocationEntity>()
            .Include(x => x.Branch)
            .SingleOrDefaultAsync(
                x => x.Id == stockLocationId && x.IsActive && x.Branch.IsActive,
                cancellationToken)
            ?? throw new InvalidOperationException("Stock location was not found or is inactive.");

        foreach (var receiptLine in receipt.Lines)
        {
            var orderLine = receiptLine.PurchaseOrderLine;
            var received = ScaleQuantity(receiptLine.ReceivedQuantity);
            var bonus = ScaleQuantity(receiptLine.BonusQuantity);
            var incomingQuantity = ScaleQuantity(received + bonus);

            if (incomingQuantity <= 0m)
            {
                continue;
            }

            if (orderLine.OrderedQuantity <= 0m)
            {
                throw new InvalidOperationException("Purchase-order quantity must be greater than zero.");
            }

            var batchKey = BuildBatchKey(receiptLine.BatchNumber, receiptLine.ExpiresAt, receiptLine.Id);
            var batch = await context.Set<ProductBatchEntity>()
                .SingleOrDefaultAsync(
                    x => x.MedicineId == receiptLine.MedicineId &&
                         x.StockLocationId == location.Id &&
                         x.BatchKey == batchKey,
                    cancellationToken);

            var now = _clock.UtcNow;
            if (batch is null)
            {
                batch = new ProductBatchEntity
                {
                    Id = Guid.CreateVersion7().ToString(),
                    MedicineId = receiptLine.MedicineId,
                    SupplierId = receipt.SupplierId,
                    PurchaseOrderId = receipt.PurchaseOrderId,
                    GoodsReceiptId = receipt.Id,
                    BranchId = location.BranchId,
                    StockLocationId = location.Id,
                    BatchNumber = receiptLine.BatchNumber,
                    BatchKey = batchKey,
                    ManufacturedAt = receiptLine.ManufacturedAt,
                    ExpiresAt = receiptLine.ExpiresAt,
                    Status = "active",
                    ReceivedQuantity = 0m,
                    AvailableQuantity = 0m,
                    PurchaseCost = 0m,
                    SalePrice = receiptLine.SalePrice,
                    CreatedAt = now,
                    UpdatedAt = now,
                };

                context.Add(batch);
                await context.SaveChangesAsync(cancellationToken);
            }

            var ratio = decimal.Round(
                received / orderLine.OrderedQuantity,
                12,
                MidpointRounding.AwayFromZero);
            var baseAmount = received * receiptLine.UnitCost;
            var discount = orderLine.DiscountAmount * ratio;
            var landed = orderLine.LandedCostAllocated * ratio;
            var incomingCostTotal = baseAmount - discount + landed;

            if (incomingCostTotal < 0m)
            {
                throw new InvalidOperationException("Allocated receipt cost cannot be negative.");
            }

            var oldReceived = batch.ReceivedQuantity;
            var newReceived = ScaleQuantity(oldReceived + incomingQuantity);
            var oldCostTotal = oldReceived * batch.PurchaseCost;
            var weightedCost = newReceived == 0m
                ? 0m
                : ScaleMoney((oldCostTotal + incomingCostTotal) / newReceived);
            var effectiveIncomingCost = ScaleMoney(incomingCostTotal / incomingQuantity);

            batch.ReceivedQuantity = newReceived;
            batch.PurchaseCost = weightedCost;
            if (receiptLine.SalePrice is not null)
            {
                batch.SalePrice = receiptLine.SalePrice;
            }

            if (batch.Status == "depleted")
            {
                batch.Status = "active";
            }

            batch.UpdatedAt = now;
            await context.SaveChangesAsync(cancellationToken);

            await _ledger.RecordAsync(
                context,
                batch,
                incomingQuantity,
                "purchase_receipt",
                "goods_receipt",
                receipt.Id,
                $"grn:{receipt.Id}:{receiptLine.Id}",
                actorId,
                receiptLine.Id,
                "Goods received from supplier",
                effectiveIncomingCost,
                $"{{\"bonus_quantity\":\"{bonus.ToString("0.####", CultureInfo.InvariantCulture)}\"}}",
                cancellationToken);

            var nextReceived = ScaleQuantity(orderLine.ReceivedQuantity + received);
            if (nextReceived > orderLine.OrderedQuantity)
            {
                throw new InvalidOperationException("Posting this receipt would exceed the purchase-order quantity.");
            }

            orderLine.ReceivedQuantity = nextReceived;
            orderLine.UpdatedAt = now;
            await context.SaveChangesAsync(cancellationToken);
        }

        receipt.StockLocationId = location.Id;
        receipt.Status = "posted";
        receipt.InventoryPostedAt = _clock.UtcNow;
        receipt.UpdatedAt = receipt.InventoryPostedAt.Value;

        var allOrderLines = await context.Set<PurchaseOrderLineEntity>()
            .Where(x => x.PurchaseOrderId == receipt.PurchaseOrderId)
            .ToListAsync(cancellationToken);

        var fullyReceived = allOrderLines.All(x => x.ReceivedQuantity >= x.OrderedQuantity);
        var order = await context.Set<PurchaseOrderEntity>()
            .SingleAsync(x => x.Id == receipt.PurchaseOrderId, cancellationToken);
        order.Status = fullyReceived ? "received" : "partially_received";
        order.UpdatedAt = _clock.UtcNow;

        await context.SaveChangesAsync(cancellationToken);
        await QueuePostedReceiptAsync(context, receipt, location, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await CommitPurchaseAsync(context, transaction, null, null, "inventory.manage", false, cancellationToken);
    }

    // The immutable PK is the operation index, independent of branch/user, so using
    // the same retry ID after changing scope cannot silently create a second receipt.
    // Other installed workflows generate v7 receipt IDs and cannot claim this v8 namespace.
    private static BranchPurchaseReplay BuildBranchPurchaseReplay(BranchPurchaseReceiptScope branch,
        CompletePurchaseRequest request)
    {
        var operationId = request.BranchOperationId!.Value;
        var idHash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Domain = "darmaltoon-branch-quick-purchase-receipt-v1",
            branch.TenantId,
            Operation = operationId
        }));
        idHash[6] = (byte)((idHash[6] & 0x0f) | 0x80);
        idHash[8] = (byte)((idHash[8] & 0x3f) | 0x80);
        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Domain = "darmaltoon-branch-quick-purchase-binding-v1",
            branch.TenantId,
            branch.DatabaseInstanceId,
            branch.UserId,
            branch.ActivationId,
            branch.DeviceId,
            branch.BranchId,
            branch.StockLocationId,
            Operation = operationId,
            request.SupplierId,
            request.OrderDate,
            Currency = request.Currency.Trim().ToUpperInvariant(),
            Notes = NormalizeOptional(request.Notes, 2000),
            PaymentAmount = ScaleMoney(request.PaymentAmount).ToString("F4", CultureInfo.InvariantCulture),
            PaymentMethod = request.PaymentMethod.Trim().ToLowerInvariant(),
            PaymentReference = NormalizeOptional(request.PaymentReference, 160),
            PaymentNotes = NormalizeOptional(request.PaymentNotes, 2000),
            Lines = request.Lines.Select(x => new
            {
                x.MedicineId,
                Quantity = ScaleQuantity(x.Quantity).ToString("F4", CultureInfo.InvariantCulture),
                UnitCost = ScaleMoney(x.UnitCost).ToString("F4", CultureInfo.InvariantCulture),
                DiscountAmount = ScaleMoney(x.DiscountAmount).ToString("F4", CultureInfo.InvariantCulture),
                LandedCostAllocated = ScaleMoney(x.LandedCostAllocated).ToString("F4", CultureInfo.InvariantCulture),
                BatchNumber = NormalizeOptional(x.BatchNumber, 120),
                x.ExpiresAt,
                SalePrice = x.SalePrice is null ? null : ScaleMoney(x.SalePrice.Value).ToString("F4", CultureInfo.InvariantCulture)
            }).ToArray()
        }));

        return new BranchPurchaseReplay(new Guid(idHash.AsSpan(0, 16), bigEndian: true).ToString(),
            $"branch-quick-purchase-v1:{Convert.ToHexString(fingerprint)}");
    }

    private sealed record BranchPurchaseReplay(string ReceiptId, string Fingerprint);

    private async Task CommitPurchaseAsync(PharmacyDbContext context, SqliteTransaction transaction,
        BranchPurchaseReceiptScope? branch, UserSessionSnapshot? session, string permission, bool includesPayment,
        CancellationToken ct)
    {
        if (branch is null)
        {
            if (_receiptWriteGate is null)
                await InventoryWriteTransaction.CommitAsync(context, transaction, ct);
            else
                _receiptWriteGate.Commit(() => InventoryWriteTransaction.Commit(context, transaction, ct), ct);
            return;
        }

        await VerifyBranchDatabaseAsync(context, branch, session, permission, includesPayment, ct);
        // Enter the existing receipt gate first; recheck branch + session inside both gates.
        void CommitUnderBranchAuthority() => _branchAuthority!.CommitPurchase(branch, () =>
        {
            ct.ThrowIfCancellationRequested();
            RecheckBranchScope(branch, session, permission, includesPayment);
            InventoryWriteTransaction.Commit(context, transaction, ct);
        }, ct);
        if (_receiptWriteGate is null) CommitUnderBranchAuthority();
        else _receiptWriteGate.Commit(CommitUnderBranchAuthority, ct);
    }

    private async Task VerifyBranchDatabaseAsync(PharmacyDbContext context, BranchPurchaseReceiptScope branch,
        UserSessionSnapshot? session, string permission, bool includesPayment, CancellationToken ct)
    {
        RecheckBranchScope(branch, session, permission, includesPayment);
        var db = await context.Set<LocalDatabaseIdentityEntity>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
        if (db is null || db.TenantId != branch.TenantId || db.DatabaseInstanceId != branch.DatabaseInstanceId ||
            !await context.Set<StockLocationEntity>().AsNoTracking().AnyAsync(x =>
                x.Id == branch.StockLocationId && x.BranchId == branch.BranchId && x.IsActive && x.Branch.IsActive, ct))
            throw BranchDenied();
    }

    private void RecheckBranchScope(BranchPurchaseReceiptScope expected, UserSessionSnapshot? session,
        string permission, bool includesPayment)
    {
        var scope = _branchAuthority!.DemandCurrentPurchase();
        var active = _sessions.Current;
        if (scope != expected || session is null || active is null ||
            expected.DatabaseInstanceId == Guid.Empty || expected.AccessStamp == Guid.Empty ||
            string.IsNullOrWhiteSpace(expected.TenantId) || string.IsNullOrWhiteSpace(expected.UserId) ||
            string.IsNullOrWhiteSpace(expected.ActivationId) || string.IsNullOrWhiteSpace(expected.DeviceId) ||
            string.IsNullOrWhiteSpace(expected.BranchId) || string.IsNullOrWhiteSpace(expected.StockLocationId) ||
            session.UserId != expected.UserId || session.TenantId != expected.TenantId ||
            session.ActivationId != expected.ActivationId || session.DeviceId != expected.DeviceId ||
            active.UserId != expected.UserId || active.TenantId != expected.TenantId ||
            active.ActivationId != expected.ActivationId || active.DeviceId != expected.DeviceId ||
            active.ExpiresAt <= _clock.UtcNow || !active.Permissions.Contains(permission) ||
            (includesPayment && !active.Permissions.Contains("purchases.pay")))
            throw BranchDenied();
    }

    private static UnauthorizedAccessException BranchDenied() =>
        new("The current branch session does not authorize this purchase operation.");

    private async Task QueuePostedReceiptAsync(
        PharmacyDbContext context, GoodsReceiptEntity receipt,
        StockLocationEntity location, CancellationToken cancellationToken)
    {
        var lines = await context.Set<GoodsReceiptLineEntity>()
            .Where(x => x.GoodsReceiptId == receipt.Id)
            .ToListAsync(cancellationToken);
        var ids = lines.Select(x => x.MedicineId).Distinct().ToList();
        var medicines = await context.Set<MedicineEntity>()
            .Where(x => ids.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        CloudSyncOutboxWriter.QueueGoodsReceipt(
            context, _sessions.Current, receipt, location, lines, medicines, _clock.UtcNow);
    }

    public async Task<string> CreateInvoiceAsync(
        string orderId,
        CreatePurchaseInvoiceRequest request,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("purchases.manage");
        if (_branchAuthority is not null) throw BranchDenied();
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);
        ValidateInvoice(request);

        var actorId = CurrentUserId();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await InventoryWriteTransaction.BeginAsync(context, cancellationToken);

        var order = await context.Set<PurchaseOrderEntity>()
            .Include(x => x.Supplier)
            .Include(x => x.Invoices)
            .SingleOrDefaultAsync(x => x.Id == orderId, cancellationToken)
            ?? throw new InvalidOperationException("Purchase order was not found.");

        if (order.Status is not ("approved" or "partially_received" or "received"))
        {
            throw new InvalidOperationException("This purchase order cannot be invoiced.");
        }

        if (order.Invoices.Any(x => x.Status != "cancelled"))
        {
            throw new InvalidOperationException("This purchase order already has an active invoice.");
        }

        var goodsReceiptId = NormalizeOptional(request.GoodsReceiptId, 36);
        if (goodsReceiptId is not null)
        {
            var belongs = await context.Set<GoodsReceiptEntity>()
                .AnyAsync(x => x.Id == goodsReceiptId && x.PurchaseOrderId == order.Id, cancellationToken);
            if (!belongs)
            {
                throw new ArgumentException("The selected goods receipt does not belong to this purchase order.");
            }
        }

        var supplierInvoiceNumber = NormalizeOptional(request.SupplierInvoiceNumber, 120);
        if (supplierInvoiceNumber is not null &&
            await context.Set<PurchaseInvoiceEntity>().AnyAsync(
                x => x.SupplierId == order.SupplierId &&
                     x.SupplierInvoiceNumber == supplierInvoiceNumber,
                cancellationToken))
        {
            throw new ArgumentException("This supplier invoice number has already been recorded.");
        }

        var dueDate = request.DueDate ??
                      request.InvoiceDate.AddDays(order.Supplier.PaymentTermsDays);

        var now = _clock.UtcNow;
        var invoice = new PurchaseInvoiceEntity
        {
            Id = Guid.CreateVersion7().ToString(),
            SupplierId = order.SupplierId,
            PurchaseOrderId = order.Id,
            GoodsReceiptId = goodsReceiptId,
            InvoiceNumber = CreateDocumentNumber("PINV", now),
            SupplierInvoiceNumber = supplierInvoiceNumber,
            InvoiceDate = request.InvoiceDate,
            DueDate = dueDate,
            Currency = order.Currency,
            Status = "open",
            Subtotal = order.Subtotal,
            DiscountTotal = order.DiscountTotal,
            LandedCostTotal = order.LandedCostTotal,
            GrandTotal = order.GrandTotal,
            PaidTotal = 0m,
            BalanceDue = order.GrandTotal,
            CreatedBy = actorId,
            Notes = NormalizeOptional(request.Notes, 2000),
            CreatedAt = now,
            UpdatedAt = now,
        };

        context.Add(invoice);
        await context.SaveChangesAsync(cancellationToken);
        await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
        return invoice.Id;
    }

    public async Task<string> RecordSupplierPaymentAsync(
        string invoiceId,
        RecordSupplierPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        _permissions.Demand("purchases.pay");
        if (_branchAuthority is not null) throw BranchDenied();
        ArgumentException.ThrowIfNullOrWhiteSpace(invoiceId);
        ValidatePayment(request);

        var actorId = CurrentUserId();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await InventoryWriteTransaction.BeginAsync(context, cancellationToken);

        var idempotencyKey = NormalizeOptional(request.IdempotencyKey, 120);
        if (idempotencyKey is not null)
        {
            var existing = await context.Set<SupplierPaymentEntity>()
                .AsNoTracking()
                .SingleOrDefaultAsync(x => x.IdempotencyKey == idempotencyKey, cancellationToken);

            if (existing is not null)
            {
                if (existing.PurchaseInvoiceId != invoiceId || existing.CreatedBy != actorId ||
                    existing.Amount != ScaleMoney(request.Amount) ||
                    !existing.Method.Equals(request.Method.Trim(), StringComparison.OrdinalIgnoreCase) ||
                    existing.Currency != request.Currency.Trim().ToUpperInvariant() ||
                    existing.Reference != NormalizeOptional(request.Reference, 160))
                    throw new InvalidOperationException("Supplier payment key was used for a different payment.");
                await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
                return existing.Id;
            }
        }

        var invoice = await context.Set<PurchaseInvoiceEntity>()
            .SingleOrDefaultAsync(x => x.Id == invoiceId, cancellationToken)
            ?? throw new InvalidOperationException("Purchase invoice was not found.");

        if (invoice.Status == "cancelled")
        {
            throw new InvalidOperationException("Cancelled invoices cannot receive payments.");
        }

        var currency = request.Currency.Trim().ToUpperInvariant();
        if (currency != invoice.Currency)
        {
            throw new ArgumentException("Payment currency must match invoice currency.");
        }

        var amount = ScaleMoney(request.Amount);
        if (amount <= 0m || amount > invoice.BalanceDue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request.Amount),
                "Payment must be greater than zero and cannot exceed the balance due.");
        }

        var now = _clock.UtcNow;
        var payment = new SupplierPaymentEntity
        {
            Id = Guid.CreateVersion7().ToString(),
            PurchaseInvoiceId = invoice.Id,
            SupplierId = invoice.SupplierId,
            PaymentNumber = CreateDocumentNumber("PAY", now),
            Amount = amount,
            Currency = currency,
            Method = request.Method.Trim().ToLowerInvariant(),
            Reference = NormalizeOptional(request.Reference, 160),
            PaidAt = request.PaidAt,
            IdempotencyKey = idempotencyKey,
            CreatedBy = actorId,
            Notes = NormalizeOptional(request.Notes, 2000),
            CreatedAt = now,
            UpdatedAt = now,
        };

        string? journalLocation = null;
        if (context.StandaloneWriteGuard is not null &&
            await context.Set<JournalEntryEntity>().AnyAsync(x =>
                x.IdempotencyKey == "accounting:purchase-invoice:" + invoice.Id && x.Status == "posted", cancellationToken))
        {
            if (payment.Method != "bank")
                throw new InvalidOperationException("Journal-backed supplier payments currently require bank settlement.");
            var receipt = await context.Set<GoodsReceiptEntity>().AsNoTracking()
                .SingleAsync(x => x.Id == invoice.GoodsReceiptId && x.Status == "posted", cancellationToken);
            journalLocation = receipt.StockLocationId
                ?? throw new InvalidOperationException("Original purchase location is missing.");
            if (StockLedger.BusinessDate(payment.PaidAt) != StockLedger.BusinessDate(now) ||
                await DailyClosingService.SalesBlockedAsync(context, journalLocation, StockLedger.BusinessDate(now), cancellationToken))
                throw new InvalidOperationException("Record the bank payment on the current open business day.");
        }
        context.Add(payment);

        invoice.PaidTotal = ScaleMoney(invoice.PaidTotal + amount);
        invoice.BalanceDue = ScaleMoney(invoice.GrandTotal - invoice.PaidTotal);
        invoice.Status = invoice.BalanceDue == 0m ? "paid" : "partially_paid";
        invoice.UpdatedAt = now;

        await context.SaveChangesAsync(cancellationToken);
        if (journalLocation is not null)
            await PostSupplierSettlementJournalAsync(context, payment, journalLocation, now, cancellationToken);
        await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
        return payment.Id;
    }

    public async Task<IReadOnlyList<PurchaseReturnCandidate>> GetReturnCandidatesAsync(
        string orderId, CancellationToken cancellationToken = default)
    {
        _permissions.Demand("inventory.adjust");
        _permissions.Demand("purchases.manage");
        _permissions.Demand("accounting.manage");
        _ = CurrentUserId();
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        if (context.StandaloneWriteGuard is null) return [];
        var invoices = await context.Set<PurchaseInvoiceEntity>().AsNoTracking()
            .Where(x => x.PurchaseOrderId == orderId && x.GoodsReceiptId != null &&
                x.Currency == "AFN" && x.Status != "cancelled" && x.Status != "draft")
            .ToListAsync(cancellationToken);
        var result = new List<PurchaseReturnCandidate>();
        foreach (var invoice in invoices)
        {
            if (!await context.Set<JournalEntryEntity>().AnyAsync(x =>
                x.IdempotencyKey == "accounting:purchase-invoice:" + invoice.Id &&
                x.Status == "posted", cancellationToken)) continue;
            var lines = await context.Set<GoodsReceiptLineEntity>().AsNoTracking()
                .Include(x => x.Medicine).Include(x => x.GoodsReceipt)
                .Include(x => x.PurchaseOrderLine)
                .Where(x => x.GoodsReceiptId == invoice.GoodsReceiptId &&
                    x.GoodsReceipt.Status == "posted" && x.GoodsReceipt.InventoryPostedAt != null)
                .ToListAsync(cancellationToken);
            var batches = await context.Set<ProductBatchEntity>().AsNoTracking()
                .Include(x => x.StockLocation).ThenInclude(x => x.Branch)
                .Where(x => x.GoodsReceiptId == invoice.GoodsReceiptId &&
                    x.SupplierId == invoice.SupplierId && x.Status != "recalled" &&
                    x.AvailableQuantity > 0m && x.StockLocation.IsActive && x.StockLocation.Branch.IsActive)
                .ToListAsync(cancellationToken);
            var ids = batches.Select(x => x.Id).ToList();
            var movements = await context.Set<StockMovementEntity>().AsNoTracking()
                .Where(x => ids.Contains(x.ProductBatchId) && x.QuantityDelta > 0m)
                .ToListAsync(cancellationToken);
            foreach (var batch in batches)
            {
                var incoming = movements.Where(x => x.ProductBatchId == batch.Id).ToArray();
                if (incoming.Length != 1 || incoming[0].MovementType != "purchase_receipt" ||
                    incoming[0].SourceId != invoice.GoodsReceiptId ||
                    incoming[0].QuantityDelta != batch.ReceivedQuantity) continue;
                var line = lines.SingleOrDefault(x => x.Id == incoming[0].SourceLineId);
                if (line is null || line.MedicineId != batch.MedicineId ||
                    line.GoodsReceipt.StockLocationId != batch.StockLocationId ||
                    line.ReceivedQuantity + line.BonusQuantity != batch.ReceivedQuantity) continue;
                result.Add(new PurchaseReturnCandidate(invoice.Id, invoice.InvoiceNumber, line.Id,
                    line.GoodsReceipt.ReceiptNumber, batch.Id, line.Medicine.BrandName,
                    batch.BatchNumber, batch.ExpiresAt, batch.AvailableQuantity,
                    line.PurchaseOrderLine.LandedCostAllocated > 0m));
            }
        }
        return result.OrderBy(x => x.MedicineName).ThenBy(x => x.ReceiptNumber).ToArray();
    }

    public async Task<PurchaseReturnPreview> PreviewReturnAsync(
        PurchaseReturnPreviewRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        _permissions.Demand("inventory.adjust");
        _permissions.Demand("purchases.manage");
        _permissions.Demand("accounting.manage");
        _ = CurrentUserId();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await PreviewReturnCoreAsync(context, request, cancellationToken);
    }

    private async Task<PurchaseReturnPreview> PreviewReturnCoreAsync(
        PharmacyDbContext context, PurchaseReturnPreviewRequest request, CancellationToken cancellationToken)
    {
        var invoice = await context.Set<PurchaseInvoiceEntity>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == request.InvoiceId, cancellationToken)
            ?? throw new InvalidOperationException("Purchase invoice was not found.");
        var line = await context.Set<GoodsReceiptLineEntity>().AsNoTracking()
            .Include(x => x.GoodsReceipt).Include(x => x.PurchaseOrderLine)
            .SingleOrDefaultAsync(x => x.Id == request.ReceiptLineId, cancellationToken)
            ?? throw new InvalidOperationException("Original receipt line was not found.");
        var receipt = line.GoodsReceipt;
        var batch = await context.Set<ProductBatchEntity>().AsNoTracking()
            .Include(x => x.StockLocation).ThenInclude(x => x.Branch)
            .SingleOrDefaultAsync(x => x.Id == request.BatchId, cancellationToken)
            ?? throw new InvalidOperationException("Original batch was not found.");

        if (invoice.Currency != "AFN" || invoice.Status is "cancelled" or "draft" ||
            invoice.GoodsReceiptId != receipt.Id || invoice.SupplierId != receipt.SupplierId ||
            invoice.PurchaseOrderId != receipt.PurchaseOrderId || receipt.Status != "posted" ||
            receipt.InventoryPostedAt is null || batch.GoodsReceiptId != receipt.Id ||
            batch.SupplierId != invoice.SupplierId || batch.MedicineId != line.MedicineId ||
            batch.StockLocationId != receipt.StockLocationId || batch.Status == "recalled" ||
            !batch.StockLocation.IsActive || !batch.StockLocation.Branch.IsActive)
            throw new InvalidOperationException("Return requires an exact posted receipt, invoice and active original location.");

        // A historical named lot can contain several receipts or transfers.
        // Refuse ambiguous provenance instead of applying the latest cost.
        var movements = await context.Set<StockMovementEntity>().AsNoTracking()
            .Where(x => x.ProductBatchId == batch.Id).ToListAsync(cancellationToken);
        var incoming = movements.Where(x => x.QuantityDelta > 0m).ToArray();
        if (incoming.Length != 1 || incoming[0].MovementType != "purchase_receipt" ||
            incoming[0].SourceId != receipt.Id || incoming[0].SourceLineId != line.Id ||
            incoming[0].QuantityDelta != line.ReceivedQuantity + line.BonusQuantity ||
            batch.ReceivedQuantity != incoming[0].QuantityDelta)
            throw new InvalidOperationException("Mixed or transferred stock requires provenance reconciliation before a return.");

        var businessDate = StockLedger.BusinessDate(_clock.UtcNow);
        if (await DailyClosingService.SalesBlockedAsync(context, batch.StockLocationId, businessDate, cancellationToken))
            throw new InvalidOperationException("The business day is finalized.");
        if (request.Quantity <= 0m || request.Quantity > batch.AvailableQuantity)
            throw new ArgumentOutOfRangeException(nameof(request.Quantity));
        if (invoice.GrandTotal - invoice.PaidTotal != invoice.BalanceDue)
            throw new InvalidOperationException("Invoice balances require reconciliation.");

        var returned = -movements.Where(x => x.MovementType == "supplier_return")
            .Sum(x => x.QuantityDelta);
        var orderLine = line.PurchaseOrderLine;
        var values = PurchaseReturnCalculator.Calculate(line.ReceivedQuantity,
            line.BonusQuantity, orderLine.OrderedQuantity, line.UnitCost,
            orderLine.DiscountAmount, orderLine.LandedCostAllocated,
            returned, request.Quantity, request.RefundableLanded);
        var settlement = PurchaseReturnCalculator.Settle(invoice.GrandTotal,
            invoice.PaidTotal, values.SupplierCredit);
        return new PurchaseReturnPreview(invoice.Id, receipt.Id, line.Id, batch.Id,
            batch.StockLocationId, batch.AvailableQuantity, returned, request.Quantity,
            values.Subtotal, values.Discount, values.Landed, values.InventoryValue,
            values.SupplierCredit, values.RetainedLanded, settlement.Excess,
            settlement.Total, settlement.Paid, settlement.Due);
    }

    public async Task<string> PostReturnAsync(PostPurchaseReturnRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        _permissions.Demand("inventory.adjust");
        _permissions.Demand("purchases.manage");
        _permissions.Demand("accounting.manage");
        var actor = CurrentUserId();
        var reason = NormalizeOptional(request.Reason, 255)
            ?? throw new ArgumentException("Return reason is required.");
        if (!Guid.TryParse(request.IdempotencyKey, out var returnGuid))
            throw new ArgumentException("A unique return request ID is required.");
        var returnId = returnGuid.ToString();
        var key = $"supplier-return:{returnId}";
        var refundMethod = NormalizeOptional(request.RefundMethod, 32)?.ToLowerInvariant();
        var refundReference = NormalizeOptional(request.RefundReference, 160);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { actor, request.Return, request.Expected, reason,
                refundMethod, request.ConfirmedRefund, refundReference }))));
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        if (context.StandaloneWriteGuard is null)
            throw new InvalidOperationException("Supplier return posting is not enabled for synchronized clients.");
        await using var transaction = await InventoryWriteTransaction.BeginAsync(context, cancellationToken);
        var previous = await context.Set<StockMovementEntity>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.IdempotencyKey == key, cancellationToken);
        if (previous is not null)
        {
            if (previous.ActorId != actor || previous.MetadataJson is null ||
                JsonDocument.Parse(previous.MetadataJson).RootElement.GetProperty("requestHash").GetString() != hash)
                throw new InvalidOperationException("Return request was already used with different details.");
            await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
            return previous.SourceId;
        }

        var preview = await PreviewReturnCoreAsync(context, request.Return, cancellationToken);
        if (preview != request.Expected)
            throw new InvalidOperationException("Purchase return changed; review the refreshed calculation.");
        if (request.ConfirmedRefund != preview.RefundRequired ||
            (preview.RefundRequired > 0m && (refundMethod is not ("bank" or "cash") || refundReference is null)) ||
            (preview.RefundRequired == 0m && (refundMethod is not null || refundReference is not null)))
            throw new InvalidOperationException("Confirm the exact received refund and its payment method and reference.");
        if (preview.RefundRequired > 0m)
            _permissions.Demand("purchases.pay");
        if (refundMethod == "cash" && !await context.Set<CashierShiftEntity>().AnyAsync(x =>
            x.StockLocationId == preview.StockLocationId && x.UserId == actor &&
            x.BusinessDate == StockLedger.BusinessDate(_clock.UtcNow) && x.Status == "open", cancellationToken))
            throw new InvalidOperationException("Open a cashier shift to receive a cash supplier refund.");
        if (preview.SupplierCredit <= 0m || preview.InventoryValue <= 0m)
            throw new InvalidOperationException("Return must have a positive valuation.");

        var invoice = await context.Set<PurchaseInvoiceEntity>()
            .SingleAsync(x => x.Id == preview.InvoiceId, cancellationToken);
        await AssertSupplierPaymentsReconciledAsync(context, invoice, preview.StockLocationId, cancellationToken);
        var batch = await context.Set<ProductBatchEntity>()
            .SingleAsync(x => x.Id == preview.BatchId, cancellationToken);
        var originalJournal = await context.Set<JournalEntryEntity>().AsNoTracking()
            .Include(x => x.Lines).ThenInclude(x => x.LedgerAccount)
            .SingleOrDefaultAsync(x => x.IdempotencyKey == "accounting:purchase-invoice:" + invoice.Id &&
                x.SourceType == "purchase_invoice" && x.SourceId == invoice.Id && x.Status == "posted",
                cancellationToken);
        if (originalJournal is null || originalJournal.Currency != "AFN" ||
            originalJournal.Lines.Where(x => x.LedgerAccount.SystemKey == "inventory" &&
                x.StockLocationId == preview.StockLocationId).Sum(x => x.Debit - x.Credit) < preview.InventoryValue ||
            originalJournal.Lines.Where(x => x.LedgerAccount.SystemKey == "accounts_payable" &&
                x.CounterpartyId == invoice.SupplierId).Sum(x => x.Credit - x.Debit) < invoice.GrandTotal)
            throw new InvalidOperationException("Original purchase accounting requires reconciliation before returning stock.");

        var refundableLanded = preview.Landed - preview.RetainedLanded;
        if (invoice.GrandTotal != invoice.Subtotal - invoice.DiscountTotal + invoice.LandedCostTotal ||
            invoice.Subtotal < preview.Subtotal || invoice.DiscountTotal < preview.Discount ||
            invoice.LandedCostTotal < refundableLanded)
            throw new InvalidOperationException("Remaining invoice components require reconciliation.");

        async Task<LedgerAccountEntity> Account(string systemKey) =>
            await context.Set<LedgerAccountEntity>().SingleAsync(x => x.SystemKey == systemKey && x.IsActive,
                cancellationToken);
        var payable = await Account("accounts_payable");
        var inventory = await Account("inventory");
        var lines = new List<JournalLineDraft>
        {
            new(payable, null, preview.SupplierCredit, 0m, "supplier", invoice.SupplierId),
            new(inventory, preview.StockLocationId, 0m, preview.InventoryValue, "supplier", invoice.SupplierId)
        };
        if (preview.RetainedLanded > 0m)
            lines.Add(new JournalLineDraft(await Account("inventory_adjustment"), preview.StockLocationId,
                preview.RetainedLanded, 0m, "supplier", invoice.SupplierId));

        var now = _clock.UtcNow;
        var metadata = JsonSerializer.Serialize(new { requestHash = hash, preview, reason, refundMethod, refundReference });
        await _ledger.RecordAsync(context, batch, -preview.Quantity, "supplier_return",
            "purchase_return", returnId, key, actor, preview.ReceiptLineId, reason,
            preview.InventoryValue / preview.Quantity, metadata, cancellationToken);
        invoice.Subtotal -= preview.Subtotal;
        invoice.DiscountTotal -= preview.Discount;
        invoice.LandedCostTotal -= refundableLanded;
        invoice.GrandTotal = preview.RevisedTotal;
        invoice.PaidTotal = preview.RevisedPaid;
        invoice.BalanceDue = preview.RevisedDue;
        invoice.Status = invoice.BalanceDue == 0m ? "paid" : invoice.PaidTotal == 0m ? "open" : "partially_paid";
        invoice.UpdatedAt = now;
        await new LedgerPostingService(_clock).PostAsync(context,
            new JournalPostDraft(StockLedger.BusinessDate(now), now, "AFN", "purchase_return", returnId,
                "posted", invoice.InvoiceNumber, "accounting:purchase-return:" + returnId,
                null, reason, actor), lines, cancellationToken);
        if (preview.RefundRequired > 0m)
        {
            var refund = new SupplierPaymentEntity
            {
                Id = Guid.CreateVersion7().ToString(),
                PurchaseInvoiceId = invoice.Id, SupplierId = invoice.SupplierId,
                PaymentNumber = CreateDocumentNumber("REF", now), Amount = -preview.RefundRequired,
                Currency = "AFN", Method = refundMethod!, Reference = refundReference,
                IdempotencyKey = key + ":refund", PaidAt = now, CreatedBy = actor,
                Notes = reason, CreatedAt = now, UpdatedAt = now
            };
            context.Add(refund);
            await PostSupplierSettlementJournalAsync(context, refund, preview.StockLocationId, now, cancellationToken);
        }
        await context.SaveChangesAsync(cancellationToken);
        await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
        return returnId;
    }

    private static string SupplierSettlementAccount(string method) => method switch
    {
        "bank" => "bank",
        "cash" => "cash_on_hand",
        _ => throw new InvalidOperationException("Unsupported journal-backed supplier settlement method.")
    };

    private async Task PostSupplierSettlementJournalAsync(PharmacyDbContext context,
        SupplierPaymentEntity payment, string location, DateTimeOffset now, CancellationToken ct)
    {
        var refund = payment.Amount < 0m;
        var amount = Math.Abs(payment.Amount);
        var type = refund ? "supplier_refund" : "supplier_payment";
        var payable = await context.Set<LedgerAccountEntity>().SingleAsync(
            x => x.SystemKey == "accounts_payable" && x.IsActive, ct);
        var accountKey = SupplierSettlementAccount(payment.Method);
        var account = await context.Set<LedgerAccountEntity>().SingleAsync(
            x => x.SystemKey == accountKey && x.IsActive, ct);
        await new LedgerPostingService(_clock).PostAsync(context,
            new JournalPostDraft(StockLedger.BusinessDate(now), now, payment.Currency, type,
                payment.Id, "posted", payment.PaymentNumber, $"accounting:{type}:{payment.Id}",
                payment.Reference, payment.Notes ?? type, payment.CreatedBy),
            [new JournalLineDraft(payable, null, refund ? 0m : amount, refund ? amount : 0m, "supplier", payment.SupplierId),
             new JournalLineDraft(account, location, refund ? amount : 0m, refund ? 0m : amount, "supplier", payment.SupplierId)], ct);
    }

    private static async Task AssertSupplierPaymentsReconciledAsync(PharmacyDbContext context,
        PurchaseInvoiceEntity invoice, string location, CancellationToken ct)
    {
        var payments = await context.Set<SupplierPaymentEntity>().AsNoTracking()
            .Where(x => x.PurchaseInvoiceId == invoice.Id).ToListAsync(ct);
        if (payments.Sum(x => x.Amount) != invoice.PaidTotal)
            throw new InvalidOperationException("Supplier payment totals require reconciliation.");
        foreach (var payment in payments)
        {
            var type = payment.Amount < 0m ? "supplier_refund" : "supplier_payment";
            var key = $"accounting:{type}:{payment.Id}";
            var journal = await context.Set<JournalEntryEntity>().AsNoTracking()
                .Include(x => x.Lines).ThenInclude(x => x.LedgerAccount)
                .SingleOrDefaultAsync(x => x.IdempotencyKey == key && x.SourceType == type &&
                    x.SourceId == payment.Id && x.Status == "posted", ct);
            var account = SupplierSettlementAccount(payment.Method);
            if (payment.Currency != "AFN" || payment.SupplierId != invoice.SupplierId ||
                journal is null || journal.Currency != "AFN" || journal.Lines.Count != 2 ||
                journal.Lines.Where(x => x.LedgerAccount.SystemKey == "accounts_payable" &&
                    x.CounterpartyId == invoice.SupplierId).Sum(x => x.Debit - x.Credit) != payment.Amount ||
                journal.Lines.Where(x => x.LedgerAccount.SystemKey == account &&
                    x.StockLocationId == location && x.CounterpartyId == invoice.SupplierId)
                    .Sum(x => x.Credit - x.Debit) != payment.Amount)
                throw new InvalidOperationException("Original supplier settlement accounting requires reconciliation.");
        }
    }

    public async Task UpdatePurchaseDraftAsync(UpdatePurchaseDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        _permissions.Demand("purchases.manage");
        _ = CurrentUserId();
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        if (context.StandaloneWriteGuard is null)
            throw new InvalidOperationException("Draft correction requires standalone authority.");
        await using var transaction = await InventoryWriteTransaction.BeginAsync(context, cancellationToken);
        var order = await context.Set<PurchaseOrderEntity>()
            .Include(x => x.Lines).Include(x => x.Receipts).Include(x => x.Invoices)
            .SingleOrDefaultAsync(x => x.Id == request.OrderId, cancellationToken)
            ?? throw new InvalidOperationException("Purchase draft was not found.");
        if (order.Status != "draft" || order.Receipts.Count != 0 || order.Invoices.Count != 0 ||
            order.Lines.Any(x => x.ReceivedQuantity != 0m))
            throw new InvalidOperationException("Only an unreceived purchase draft can be edited.");
        var actual = order.Lines.OrderBy(x => x.Id, StringComparer.Ordinal)
            .Select(x => (x.Id, x.MedicineId, x.OrderedQuantity, x.UnitCost, x.DiscountAmount, x.LandedCostAllocated));
        var expected = request.ExpectedLines.OrderBy(x => x.Id, StringComparer.Ordinal)
            .Select(x => (x.Id, x.MedicineId, x.OrderedQuantity, x.UnitCost, x.DiscountAmount, x.LandedCostAllocated));
        if (!actual.SequenceEqual(expected))
            throw new InvalidOperationException("The purchase draft changed. Reload before editing.");
        ValidateOrder(new CreatePurchaseOrderRequest(order.SupplierId, order.OrderDate,
            order.ExpectedDate, order.Currency, order.Notes, request.Lines));
        if (!await context.Set<SupplierEntity>().AnyAsync(x => x.Id == order.SupplierId && x.IsActive, cancellationToken))
            throw new InvalidOperationException("The original supplier is inactive.");
        var ids = request.Lines.Select(x => x.MedicineId).Distinct().ToList();
        var medicines = await context.Set<MedicineEntity>().Where(x => ids.Contains(x.Id) && x.IsActive)
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        if (medicines.Count != ids.Count)
            throw new InvalidOperationException("One or more medicines are inactive.");
        var now = _clock.UtcNow;
        var replacements = new List<PurchaseOrderLineEntity>();
        decimal subtotal = 0m, discountTotal = 0m, landedTotal = 0m;
        foreach (var line in request.Lines)
        {
            var quantity = ScaleQuantity(line.OrderedQuantity);
            var cost = ScaleMoney(line.UnitCost);
            var discount = ScaleMoney(line.DiscountAmount);
            var landed = ScaleMoney(line.LandedCostAllocated);
            var gross = quantity * cost;
            if (quantity <= 0m || discount > gross)
                throw new ArgumentException("Invalid purchase line quantity or discount.");
            subtotal += gross;
            discountTotal += discount;
            landedTotal += landed;
            replacements.Add(new PurchaseOrderLineEntity
            {
                Id = Guid.CreateVersion7().ToString(), PurchaseOrderId = order.Id,
                MedicineId = line.MedicineId, Description = BuildMedicineDescription(medicines[line.MedicineId]),
                OrderedQuantity = quantity, ReceivedQuantity = 0m, UnitCost = cost,
                DiscountAmount = discount, LandedCostAllocated = landed,
                LineTotal = ScaleMoney(gross - discount + landed), CreatedAt = now, UpdatedAt = now
            });
        }
        context.RemoveRange(order.Lines);
        context.AddRange(replacements);
        order.Subtotal = ScaleMoney(subtotal);
        order.DiscountTotal = ScaleMoney(discountTotal);
        order.LandedCostTotal = ScaleMoney(landedTotal);
        order.GrandTotal = ScaleMoney(order.Subtotal - order.DiscountTotal + order.LandedCostTotal);
        order.UpdatedAt = now;
        await context.SaveChangesAsync(cancellationToken);
        await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
    }

    public async Task<string> ReversePostedPurchaseAsync(ReversePostedPurchaseRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        _permissions.Demand("purchases.manage");
        _permissions.Demand("inventory.adjust");
        _permissions.Demand("accounting.manage");
        var actor = CurrentUserId();
        var reason = NormalizeOptional(request.Reason, 255)
            ?? throw new ArgumentException("A correction reason is required.");
        if (!Guid.TryParse(request.IdempotencyKey, out var requestGuid))
            throw new ArgumentException("A unique correction request ID is required.");
        var correctionId = requestGuid.ToString();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { actor, request.OrderId, reason, request.CreateReplacementDraft }))));
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        if (context.StandaloneWriteGuard is null)
            throw new InvalidOperationException("Posted purchase correction requires standalone authority.");
        await using var transaction = await InventoryWriteTransaction.BeginAsync(context, cancellationToken);

        var existing = await context.Set<StockMovementEntity>().AsNoTracking()
            .FirstOrDefaultAsync(x => x.SourceType == "purchase_correction" && x.SourceId == correctionId,
                cancellationToken);
        if (existing is not null)
        {
            using var metadata = JsonDocument.Parse(existing.MetadataJson ?? "{}");
            if (existing.ActorId != actor || !metadata.RootElement.TryGetProperty("requestHash", out var saved) ||
                saved.GetString() != hash)
                throw new InvalidOperationException("Correction key was already used with different details.");
            await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
            return request.CreateReplacementDraft
                ? metadata.RootElement.GetProperty("replacementId").GetString()
                    ?? throw new InvalidOperationException("Replacement purchase identity is missing.")
                : correctionId;
        }

        var order = await context.Set<PurchaseOrderEntity>()
            .Include(x => x.Lines)
            .Include(x => x.Receipts).ThenInclude(x => x.Lines)
            .Include(x => x.Invoices).ThenInclude(x => x.Payments)
            .SingleOrDefaultAsync(x => x.Id == request.OrderId, cancellationToken)
            ?? throw new InvalidOperationException("Original purchase was not found.");
        if (order.Status != "received" || order.Receipts.Count != 1 || order.Invoices.Count != 1)
            throw new InvalidOperationException("Full correction requires one fully received purchase and its original invoice.");
        var receipt = order.Receipts.Single();
        var invoice = order.Invoices.Single();
        if (receipt.Status != "posted" || receipt.InventoryPostedAt is null ||
            receipt.StockLocationId is null || receipt.Lines.Count == 0 ||
            receipt.SupplierId != order.SupplierId || invoice.SupplierId != order.SupplierId ||
            invoice.GoodsReceiptId != receipt.Id || invoice.Currency != "AFN" ||
            invoice.Status != "open" || invoice.PaidTotal != 0m || invoice.Payments.Count != 0 ||
            invoice.GrandTotal <= 0m || invoice.BalanceDue != invoice.GrandTotal ||
            invoice.GrandTotal != order.GrandTotal ||
            invoice.GrandTotal != invoice.Subtotal - invoice.DiscountTotal + invoice.LandedCostTotal)
            throw new InvalidOperationException("Paid or changed purchases require the supplier-return workflow.");

        var location = await context.Set<StockLocationEntity>().AsNoTracking().Include(x => x.Branch)
            .SingleOrDefaultAsync(x => x.Id == receipt.StockLocationId && x.IsActive && x.Branch.IsActive,
                cancellationToken) ?? throw new InvalidOperationException("Original location is inactive.");
        var now = _clock.UtcNow;
        if (await DailyClosingService.SalesBlockedAsync(context, location.Id,
            StockLedger.BusinessDate(now), cancellationToken))
            throw new InvalidOperationException("The current business day is finalized.");

        var originalJournal = await context.Set<JournalEntryEntity>()
            .Include(x => x.Lines).ThenInclude(x => x.LedgerAccount)
            .SingleOrDefaultAsync(x => x.IdempotencyKey == "accounting:purchase-invoice:" + invoice.Id &&
                x.SourceType == "purchase_invoice" && x.SourceId == invoice.Id && x.Status == "posted",
                cancellationToken);
        if (originalJournal is null || originalJournal.Currency != "AFN" ||
            originalJournal.TotalDebit != invoice.GrandTotal || originalJournal.TotalCredit != invoice.GrandTotal ||
            originalJournal.Lines.Count != 2 ||
            originalJournal.Lines.Where(x => x.LedgerAccount.SystemKey == "inventory" &&
                x.StockLocationId == location.Id).Sum(x => x.Debit - x.Credit) != invoice.GrandTotal ||
            originalJournal.Lines.Where(x => x.LedgerAccount.SystemKey == "accounts_payable" &&
                x.CounterpartyId == invoice.SupplierId).Sum(x => x.Credit - x.Debit) != invoice.GrandTotal)
            throw new InvalidOperationException("Original purchase accounting requires reconciliation.");

        // Validate every receipt line before changing any stock. The web full
        // reversal contract deliberately excludes mixed, sold or adjusted lots.
        var items = new List<(GoodsReceiptLineEntity Line, ProductBatchEntity Batch, StockMovementEntity Movement)>();
        var batchIds = new HashSet<string>(StringComparer.Ordinal);
        decimal totalValue = 0m;
        foreach (var line in receipt.Lines.OrderBy(x => x.Id, StringComparer.Ordinal))
        {
            var movement = await context.Set<StockMovementEntity>().AsNoTracking()
                .SingleOrDefaultAsync(x => x.SourceType == "goods_receipt" && x.SourceId == receipt.Id &&
                    x.SourceLineId == line.Id && x.MovementType == "purchase_receipt", cancellationToken)
                ?? throw new InvalidOperationException("Original receipt stock movement is missing.");
            var batch = await context.Set<ProductBatchEntity>()
                .SingleAsync(x => x.Id == movement.ProductBatchId, cancellationToken);
            var quantity = line.ReceivedQuantity + line.BonusQuantity;
            if (!batchIds.Add(batch.Id) || batch.GoodsReceiptId != receipt.Id ||
                batch.SupplierId != order.SupplierId || batch.PurchaseOrderId != order.Id ||
                batch.MedicineId != line.MedicineId || batch.StockLocationId != location.Id ||
                movement.StockLocationId != location.Id || batch.Status == "recalled" ||
                quantity <= 0m || batch.ReceivedQuantity != quantity || batch.AvailableQuantity != quantity ||
                movement.QuantityDelta != quantity || movement.UnitCost != batch.PurchaseCost ||
                await context.Set<StockMovementEntity>().CountAsync(x => x.ProductBatchId == batch.Id, cancellationToken) != 1)
                throw new InvalidOperationException("Mixed, sold, transferred or adjusted stock cannot be fully corrected.");
            totalValue += quantity * batch.PurchaseCost;
            items.Add((line, batch, movement));
        }
        if (totalValue != invoice.GrandTotal)
            throw new InvalidOperationException("Receipt valuation differs from the invoice; use a financial correction.");

        string? replacementId = null;
        if (request.CreateReplacementDraft)
        {
            if (order.Lines.Count == 0 ||
                !await context.Set<SupplierEntity>().AnyAsync(x => x.Id == order.SupplierId && x.IsActive, cancellationToken))
                throw new InvalidOperationException("The original supplier or purchase lines are no longer eligible.");
            var medicineIds = order.Lines.Select(x => x.MedicineId).Distinct().ToList();
            if (await context.Set<MedicineEntity>().CountAsync(x => medicineIds.Contains(x.Id) && x.IsActive,
                    cancellationToken) != medicineIds.Count)
                throw new InvalidOperationException("The original purchase contains inactive medicines.");

            replacementId = Guid.CreateVersion7().ToString();
            var replacement = new PurchaseOrderEntity
            {
                Id = replacementId, SupplierId = order.SupplierId, Number = CreateDocumentNumber("PO", now),
                Status = "draft", OrderDate = StockLedger.BusinessDate(now), Currency = order.Currency,
                Subtotal = order.Subtotal, DiscountTotal = order.DiscountTotal,
                LandedCostTotal = order.LandedCostTotal, GrandTotal = order.GrandTotal,
                Notes = $"Correction of {order.Number} ({order.Id}); correction {correctionId}",
                CreatedBy = actor, CreatedAt = now, UpdatedAt = now
            };
            context.Add(replacement);
            foreach (var source in order.Lines)
            {
                context.Add(new PurchaseOrderLineEntity
                {
                    Id = Guid.CreateVersion7().ToString(), PurchaseOrderId = replacementId,
                    MedicineId = source.MedicineId, Description = source.Description,
                    OrderedQuantity = source.OrderedQuantity, ReceivedQuantity = 0m,
                    UnitCost = source.UnitCost, DiscountAmount = source.DiscountAmount,
                    LandedCostAllocated = source.LandedCostAllocated, LineTotal = source.LineTotal,
                    CreatedAt = now, UpdatedAt = now
                });
            }
        }

        foreach (var item in items)
        {
            var metadata = JsonSerializer.Serialize(new { requestHash = hash, orderId = order.Id,
                invoiceId = invoice.Id, originalMovementId = item.Movement.Id, receiptId = receipt.Id, replacementId });
            await _ledger.RecordAsync(context, item.Batch, -item.Movement.QuantityDelta,
                "purchase_return", "purchase_correction", correctionId,
                $"purchase-correction:{correctionId}:{item.Line.Id}", actor, item.Line.Id,
                reason, item.Batch.PurchaseCost, metadata, cancellationToken);
        }
        await new LedgerPostingService(_clock).ReverseAsync(context, originalJournal, reason, actor, cancellationToken);
        invoice.Status = "cancelled";
        invoice.BalanceDue = 0m;
        invoice.UpdatedAt = now;
        order.Status = "cancelled";
        order.CancelledAt = now;
        order.UpdatedAt = now;
        await context.SaveChangesAsync(cancellationToken);
        await InventoryWriteTransaction.CommitAsync(context, transaction, cancellationToken);
        return replacementId ?? correctionId;
    }

    private string CurrentUserId() =>
        _sessions.Current?.UserId
        ?? throw new InvalidOperationException("A pharmacy user must be signed in.");

    private static PurchaseOrderListItem ToListItem(PurchaseOrderEntity order) =>
        new(
            order.Id,
            order.Number,
            order.SupplierId,
            order.Supplier.Name,
            order.Status,
            order.OrderDate,
            order.ExpectedDate,
            order.Currency,
            order.Subtotal,
            order.DiscountTotal,
            order.LandedCostTotal,
            order.GrandTotal);

    private static string BuildMedicineDescription(MedicineEntity medicine) =>
        string.Join(
            " ",
            new[] { medicine.BrandName, medicine.Strength }
                .Where(x => !string.IsNullOrWhiteSpace(x)))
        .Trim();

    private static void ValidateOrder(CreatePurchaseOrderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SupplierId);
        ValidateCurrency(request.Currency);
        _ = NormalizeOptional(request.Notes, 2000);

        if (request.ExpectedDate is not null && request.ExpectedDate.Value < request.OrderDate)
        {
            throw new ArgumentException("Expected date cannot be before order date.");
        }

        if (request.Lines is null || request.Lines.Count is < 1 or > 250)
        {
            throw new ArgumentOutOfRangeException(nameof(request.Lines));
        }

        foreach (var line in request.Lines)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(line.MedicineId);
            ValidateQuantity(line.OrderedQuantity, nameof(line.OrderedQuantity));
            ValidateMoney(line.UnitCost, nameof(line.UnitCost));
            ValidateMoney(line.DiscountAmount, nameof(line.DiscountAmount));
            ValidateMoney(line.LandedCostAllocated, nameof(line.LandedCostAllocated));
        }
    }

    private static void ValidateReceipt(CaptureGoodsReceiptRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        _ = NormalizeOptional(request.IdempotencyKey, 120);
        _ = NormalizeOptional(request.Notes, 2000);

        if (request.Lines is null || request.Lines.Count is < 1 or > 250)
        {
            throw new ArgumentOutOfRangeException(nameof(request.Lines));
        }

        foreach (var line in request.Lines)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(line.PurchaseOrderLineId);
            if (line.ReceivedQuantity < 0m || line.ReceivedQuantity > 999_999_999m)
            {
                throw new ArgumentOutOfRangeException(nameof(line.ReceivedQuantity));
            }

            if (line.BonusQuantity < 0m || line.BonusQuantity > 999_999_999m)
            {
                throw new ArgumentOutOfRangeException(nameof(line.BonusQuantity));
            }

            ValidateMoney(line.UnitCost, nameof(line.UnitCost));
            if (line.SalePrice is not null)
            {
                ValidateMoney(line.SalePrice.Value, nameof(line.SalePrice));
            }

            _ = NormalizeOptional(line.BatchNumber, 120);
        }
    }

    private static void ValidateInvoice(CreatePurchaseInvoiceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        _ = NormalizeOptional(request.SupplierInvoiceNumber, 120);
        _ = NormalizeOptional(request.GoodsReceiptId, 36);
        _ = NormalizeOptional(request.Notes, 2000);

        if (request.DueDate is not null && request.DueDate.Value < request.InvoiceDate)
        {
            throw new ArgumentException("Due date cannot be before invoice date.");
        }
    }

    private static void ValidatePayment(RecordSupplierPaymentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateMoney(request.Amount, nameof(request.Amount));
        if (request.Amount <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(request.Amount));
        }

        ValidateCurrency(request.Currency);

        if (!PaymentMethods.Contains(request.Method))
        {
            throw new ArgumentException("Unsupported supplier payment method.", nameof(request.Method));
        }

        _ = NormalizeOptional(request.Reference, 160);
        _ = NormalizeOptional(request.IdempotencyKey, 120);
        _ = NormalizeOptional(request.Notes, 2000);
    }

    private static void ValidateCurrency(string currency)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);
        currency = currency.Trim();
        if (currency.Length != 3 || !currency.All(char.IsLetter))
        {
            throw new ArgumentException("Currency must be a three-letter code.", nameof(currency));
        }
    }

    private static void ValidateQuantity(decimal value, string parameter)
    {
        if (value <= 0m || value > 999_999_999m)
        {
            throw new ArgumentOutOfRangeException(parameter);
        }
    }

    private static void ValidateMoney(decimal value, string parameter)
    {
        if (value < 0m || value > 999_999_999_999m)
        {
            throw new ArgumentOutOfRangeException(parameter);
        }
    }

    private static decimal ScaleQuantity(decimal value) =>
        decimal.Round(value, 4, MidpointRounding.AwayFromZero);

    private static decimal ScaleMoney(decimal value) =>
        decimal.Round(value, 4, MidpointRounding.AwayFromZero);

    private static string CreateDocumentNumber(string prefix, DateTimeOffset now) =>
        $"{prefix}-{StockLedger.BusinessDate(now):yyyyMMdd}-{Guid.CreateVersion7():N}".ToUpperInvariant();

    private static string BuildBatchKey(
        string? batchNumber,
        DateOnly? expiresAt,
        string fallback)
    {
        var normalizedBatch = NormalizeOptional(batchNumber, 120);
        var expiry = expiresAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var identity = normalizedBatch is not null
            ? $"{normalizedBatch.ToLowerInvariant()}|{expiry ?? "no-expiry"}"
            // A missing printed lot must never merge unrelated receipts by expiry.
            : $"unbatched|{fallback}";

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
