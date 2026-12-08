namespace BusinessOS.Pharmacy.Application.Abstractions.Branches;

public enum BranchReadResource { Inventory, Sales, GoodsReceipts, Expenses, PostedLedger }

/// <summary>Scope validated by the connected authority, including the local database binding.</summary>
public sealed record BranchReadScope(string TenantId, string BranchId, Guid DatabaseInstanceId, Guid AccessStamp, IReadOnlySet<string> AllowedLocationIds);

public interface IBranchReadAuthority
{
    // Must revalidate the current selected branch, session/lease lifetime and
    // resource permission on each call. Rotate AccessStamp on every switch or
    // reauthentication, including a switch away from and back to one branch.
    BranchReadScope DemandCurrent(BranchReadResource resource);
}

public interface IBranchOperationalQueries
{
    Task<IReadOnlyList<BranchStockRow>> ListStockAsync(int limit = 100, CancellationToken ct = default);
    Task<IReadOnlyList<BranchSaleRow>> ListSalesAsync(int limit = 100, CancellationToken ct = default);
    Task<BranchSaleRow?> GetSaleAsync(string saleId, CancellationToken ct = default);
    Task<IReadOnlyList<BranchReceiptRow>> ListReceiptsAsync(int limit = 100, CancellationToken ct = default);
    Task<IReadOnlyList<BranchExpenseRow>> ListExpensesAsync(int limit = 100, CancellationToken ct = default);
    Task<IReadOnlyList<BranchLedgerLineRow>> ListPostedLedgerLinesAsync(int limit = 100, CancellationToken ct = default);
}

public sealed record BranchStockRow(string Id, string MedicineId, string LocationId, string? BatchNumber, decimal Available, string Status);
public sealed record BranchSaleRow(string Id, string Number, string LocationId, DateOnly BusinessDate, string Status, string Currency, decimal Total);
public sealed record BranchReceiptRow(string Id, string Number, string LocationId, string Status);
public sealed record BranchExpenseRow(string Id, string Number, string LocationId, DateOnly BusinessDate, string Status, string Currency, decimal Amount);
public sealed record BranchLedgerLineRow(string Id, string AccountId, string LocationId, DateOnly BusinessDate, string Currency, decimal Debit, decimal Credit);

/// <summary>Immutable signed branch operation snapshot. No bearer credentials are exposed.</summary>
public sealed record BranchOperationScope(BranchReadScope Branch, string UserId,
    string ActivationId, string DeviceId, string? SelectedLocationId, IReadOnlySet<string> Permissions)
{
    public string? Revision { get; init; }
    public string? SessionBinding { get; init; }
}

/// <summary>Runs a synchronous operation under the same lock as branch selection and closure.
/// Host integration must close the session on logout, activation change or authoritative denial.
/// </summary>
public interface IBranchOperationAuthority
{
    T WithCurrent<T>(Func<BranchOperationScope, T> operation);
}
