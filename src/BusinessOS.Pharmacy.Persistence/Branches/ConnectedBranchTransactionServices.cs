using BusinessOS.Pharmacy.Application.Abstractions.Accounting;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Purchasing;
using BusinessOS.Pharmacy.Application.Abstractions.Sales;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

/// <summary>Explicit opt-in composition, restricted to the existing guarded transaction paths.
/// Callers must provide a verified connected database, protected workspace, original durable
/// operation keys and current staff. Never register this alongside unrestricted services.
/// The normal host and background synchronization are intentionally not started here.</summary>
public sealed class ConnectedBranchTransactionServices
{
    private readonly ConnectedBranchTransactionAuthority authority;
    private readonly PosService pos;
    private readonly PurchasingService purchasing;
    private readonly ExpenseService expense;
    private readonly bool enabled;

    public ConnectedBranchTransactionServices(IDbContextFactory<PharmacyDbContext> database,
        IBranchOperationAuthority workspace, IUserSessionService sessions, IPermissionAuthorizer permissions,
        IClock clock, bool enableScopedTransactions = false)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(clock);
        enabled = enableScopedTransactions;
        authority = new ConnectedBranchTransactionAuthority(workspace, sessions);
        var ledger = new StockLedger(clock);
        pos = new PosService(database, permissions, sessions, clock, ledger, branchAuthority: authority);
        purchasing = new PurchasingService(database, permissions, sessions, clock, ledger, branchAuthority: authority);
        expense = new ExpenseService(database, permissions, sessions, clock,
            new AccountingProvisioner(database, clock), new LedgerPostingService(clock), authority);
    }

    public Task<SaleDetail> CheckoutAsync(PosCheckoutRequest original, CancellationToken ct = default)
    {
        DemandEnabled();
        ArgumentNullException.ThrowIfNull(original);
        var scope = authority.DemandCurrentPos();
        if (!scope.AllowedLocationIds.Contains(original.StockLocationId) || string.IsNullOrWhiteSpace(original.IdempotencyKey))
            throw Denied();
        return pos.CheckoutAsync(original, ct);
    }

    public Task<string> CompletePurchaseAsync(CompletePurchaseRequest original, CancellationToken ct = default)
    {
        DemandEnabled();
        ArgumentNullException.ThrowIfNull(original);
        _ = authority.DemandCurrentPurchase();
        if (original.BranchOperationId is not { } key || key == Guid.Empty) throw Denied();
        return purchasing.CompletePurchaseAsync(original, ct);
    }

    public Task<ExpenseDetail> PostExpenseAsync(PostExpenseRequest original, CancellationToken ct = default)
    {
        DemandEnabled();
        ArgumentNullException.ThrowIfNull(original);
        var scope = authority.DemandCurrentExpenseScope();
        if (original.StockLocationId != scope.StockLocationId || string.IsNullOrWhiteSpace(original.IdempotencyKey))
            throw Denied();
        return expense.PostAsync(original, ct);
    }

    private void DemandEnabled()
    {
        if (!enabled) throw Denied();
    }

    private static UnauthorizedAccessException Denied() => new("A verified scoped transaction and original operation key are required.");
}
