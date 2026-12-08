namespace BusinessOS.Pharmacy.Application.Abstractions.Purchasing;

public interface IPurchasingService
{
    Task<string> CompleteCorrectionDraftAsync(CompleteCorrectionDraftRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromException<string>(new NotSupportedException("Correction draft posting is unavailable."));
    Task UpdatePurchaseDraftAsync(UpdatePurchaseDraftRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromException(new NotSupportedException("Purchase draft editing is unavailable."));
    Task<string> ReversePostedPurchaseAsync(ReversePostedPurchaseRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromException<string>(new NotSupportedException("Posted purchase correction is unavailable."));
    Task<IReadOnlyList<PurchaseReturnCandidate>> GetReturnCandidatesAsync(
        string orderId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<PurchaseReturnCandidate>>([]);
    Task<string> PostReturnAsync(PostPurchaseReturnRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromException<string>(new NotSupportedException("Return posting is unavailable."));
    Task<PurchaseReturnPreview> PreviewReturnAsync(
        PurchaseReturnPreviewRequest request,
        CancellationToken cancellationToken = default) =>
        Task.FromException<PurchaseReturnPreview>(new NotSupportedException("Return preview is unavailable."));
    Task<PurchaseReferenceData> GetReferenceDataAsync(
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PurchaseOrderListItem>> SearchOrdersAsync(
        PurchaseOrderSearchFilter filter,
        CancellationToken cancellationToken = default);

    Task<PurchaseOrderDetail?> GetOrderAsync(
        string id,
        CancellationToken cancellationToken = default);

    Task<string> CreateOrderAsync(
        CreatePurchaseOrderRequest request,
        CancellationToken cancellationToken = default);

    Task<string> CompletePurchaseAsync(
        CompletePurchaseRequest request,
        CancellationToken cancellationToken = default);

    Task SubmitOrderAsync(
        string orderId,
        CancellationToken cancellationToken = default);

    Task ApproveOrderAsync(
        string orderId,
        CancellationToken cancellationToken = default);

    Task CancelOrderAsync(
        string orderId,
        CancellationToken cancellationToken = default);

    Task<string> CaptureGoodsReceiptAsync(
        string orderId,
        CaptureGoodsReceiptRequest request,
        CancellationToken cancellationToken = default);

    Task PostGoodsReceiptAsync(
        string receiptId,
        string stockLocationId,
        CancellationToken cancellationToken = default);

    Task<string> CreateInvoiceAsync(
        string orderId,
        CreatePurchaseInvoiceRequest request,
        CancellationToken cancellationToken = default);

    Task<string> RecordSupplierPaymentAsync(
        string invoiceId,
        RecordSupplierPaymentRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record PurchaseOrderSearchFilter(
    string? Search = null,
    string? Status = null,
    int Take = 250);

public sealed record PurchaseReferenceData(
    IReadOnlyList<PurchaseSupplierReferenceItem> Suppliers,
    IReadOnlyList<PurchaseMedicineReferenceItem> Medicines,
    IReadOnlyList<PurchaseStockLocationReferenceItem> StockLocations);

public sealed record PurchaseSupplierReferenceItem(
    string Id,
    string Code,
    string Name,
    int PaymentTermsDays);

public sealed record PurchaseMedicineReferenceItem(
    string Id,
    string MedicineCode,
    string BrandName,
    string? GenericName,
    string? Strength,
    string PurchaseUnit,
    bool BatchTrackingRequired,
    bool ExpiryTrackingRequired);

public sealed record PurchaseStockLocationReferenceItem(
    string Id,
    string BranchName,
    string Name,
    bool IsDefault);

public sealed record PurchaseOrderListItem(
    string Id,
    string Number,
    string SupplierId,
    string SupplierName,
    string Status,
    DateOnly OrderDate,
    DateOnly? ExpectedDate,
    string Currency,
    decimal Subtotal,
    decimal DiscountTotal,
    decimal LandedCostTotal,
    decimal GrandTotal);

public sealed record PurchaseOrderDetail(
    PurchaseOrderListItem Order,
    string? Notes,
    string CreatedBy,
    string? ApprovedBy,
    DateTimeOffset? SubmittedAt,
    DateTimeOffset? ApprovedAt,
    DateTimeOffset? CancelledAt,
    IReadOnlyList<PurchaseOrderLineItem> Lines,
    IReadOnlyList<GoodsReceiptItem> Receipts,
    IReadOnlyList<PurchaseInvoiceItem> Invoices);

public sealed record PurchaseOrderLineItem(
    string Id,
    string MedicineId,
    string MedicineCode,
    string Description,
    decimal OrderedQuantity,
    decimal ReceivedQuantity,
    decimal UnitCost,
    decimal DiscountAmount,
    decimal LandedCostAllocated,
    decimal LineTotal,
    bool BatchTrackingRequired,
    bool ExpiryTrackingRequired);

public sealed record CreatePurchaseOrderRequest(
    string SupplierId,
    DateOnly OrderDate,
    DateOnly? ExpectedDate,
    string Currency,
    string? Notes,
    IReadOnlyList<CreatePurchaseOrderLineRequest> Lines);

public sealed record CreatePurchaseOrderLineRequest(
    string MedicineId,
    decimal OrderedQuantity,
    decimal UnitCost,
    decimal DiscountAmount = 0m,
    decimal LandedCostAllocated = 0m);

public sealed record CompletePurchaseRequest(
    string SupplierId,
    DateOnly OrderDate,
    string Currency,
    string? Notes,
    decimal PaymentAmount,
    string PaymentMethod,
    string? PaymentReference,
    string? PaymentNotes,
    IReadOnlyList<CompletePurchaseLineRequest> Lines)
{
    // Required only when branch authority is explicitly enabled. Use one random
    // value for the original command and its retries. The caller must durably
    // store the ID together with the pending request before submission; a changed
    // order is a new explicit operation and must use a new ID. Until the UI does
    // this, the branch purchase path must remain disabled.
    public Guid? BranchOperationId { get; init; }
}

public sealed record CompletePurchaseLineRequest(
    string MedicineId,
    decimal Quantity,
    decimal UnitCost,
    decimal DiscountAmount = 0m,
    decimal LandedCostAllocated = 0m,
    string? BatchNumber = null,
    DateOnly? ExpiresAt = null,
    decimal? SalePrice = null);

public sealed record CaptureGoodsReceiptRequest(
    DateTimeOffset ReceivedAt,
    string? IdempotencyKey,
    string? Notes,
    IReadOnlyList<CaptureGoodsReceiptLineRequest> Lines);

public sealed record CaptureGoodsReceiptLineRequest(
    string PurchaseOrderLineId,
    decimal ReceivedQuantity,
    decimal BonusQuantity,
    string? BatchNumber,
    DateOnly? ManufacturedAt,
    DateOnly? ExpiresAt,
    decimal UnitCost,
    decimal? SalePrice);

public sealed record GoodsReceiptItem(
    string Id,
    string ReceiptNumber,
    string Status,
    DateTimeOffset ReceivedAt,
    string? StockLocationId,
    string? StockLocationName,
    DateTimeOffset? InventoryPostedAt,
    string? Notes,
    IReadOnlyList<GoodsReceiptLineItem> Lines);

public sealed record GoodsReceiptLineItem(
    string Id,
    string PurchaseOrderLineId,
    string MedicineId,
    string MedicineName,
    decimal ReceivedQuantity,
    decimal BonusQuantity,
    string? BatchNumber,
    DateOnly? ManufacturedAt,
    DateOnly? ExpiresAt,
    decimal UnitCost,
    decimal? SalePrice);

public sealed record CreatePurchaseInvoiceRequest(
    string? SupplierInvoiceNumber,
    string? GoodsReceiptId,
    DateOnly InvoiceDate,
    DateOnly? DueDate,
    string? Notes);

public sealed record PurchaseInvoiceItem(
    string Id,
    string InvoiceNumber,
    string? SupplierInvoiceNumber,
    DateOnly InvoiceDate,
    DateOnly? DueDate,
    string Currency,
    string Status,
    decimal GrandTotal,
    decimal PaidTotal,
    decimal BalanceDue,
    string? GoodsReceiptId,
    string? Notes,
    IReadOnlyList<SupplierPaymentItem> Payments);

public sealed record RecordSupplierPaymentRequest(
    decimal Amount,
    string Currency,
    string Method,
    string? Reference,
    DateTimeOffset PaidAt,
    string? IdempotencyKey,
    string? Notes);

public sealed record SupplierPaymentItem(
    string Id,
    string PaymentNumber,
    decimal Amount,
    string Currency,
    string Method,
    string? Reference,
    DateTimeOffset PaidAt,
    string? Notes);

public sealed record PurchaseReturnPreviewRequest(
    string InvoiceId, string ReceiptLineId, string BatchId,
    decimal Quantity, bool RefundableLanded);

public sealed record PurchaseReturnPreview(
    string InvoiceId, string ReceiptId, string ReceiptLineId, string BatchId,
    string StockLocationId, decimal AvailableQuantity, decimal AlreadyReturned,
    decimal Quantity, decimal Subtotal, decimal Discount, decimal Landed,
    decimal InventoryValue, decimal SupplierCredit, decimal RetainedLanded,
    decimal RefundRequired, decimal RevisedTotal, decimal RevisedPaid, decimal RevisedDue);

public sealed record PostPurchaseReturnRequest(
    PurchaseReturnPreviewRequest Return,
    PurchaseReturnPreview Expected,
    string IdempotencyKey,
    string Reason,
    string? RefundMethod = null,
    decimal ConfirmedRefund = 0m,
    string? RefundReference = null);

public sealed record PurchaseReturnCandidate(
    string InvoiceId, string InvoiceNumber, string ReceiptLineId, string ReceiptNumber,
    string BatchId, string MedicineName, string? BatchNumber, DateOnly? Expiry,
    decimal AvailableQuantity, bool HasLandedCost);

public sealed record ReversePostedPurchaseRequest(string OrderId, string IdempotencyKey, string Reason,
    bool CreateReplacementDraft = false);

public sealed record UpdatePurchaseDraftRequest(
    string OrderId, IReadOnlyList<PurchaseOrderLineItem> ExpectedLines,
    IReadOnlyList<CreatePurchaseOrderLineRequest> Lines);

public sealed record CompleteCorrectionDraftRequest(
    string OrderId, IReadOnlyList<PurchaseOrderLineItem> ExpectedLines,
    IReadOnlyList<CompletePurchaseLineRequest> Lines, string IdempotencyKey);
