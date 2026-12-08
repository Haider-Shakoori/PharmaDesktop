using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;

namespace BusinessOS.Pharmacy.Persistence;

/// <summary>Opt-in adapter for the existing scoped services. Never registered in legacy mode.
/// The host must bind the protected workspace to verified provisioning and clear it on session changes.
/// </summary>
public sealed class ConnectedBranchTransactionAuthority(IBranchOperationAuthority workspace, IUserSessionService sessions) :
    IBranchPosWriteAuthority, IBranchPurchaseReceiptAuthority, IBranchExpenseAuthority, IBranchInventoryWriteAuthority, IBranchReadAuthority
{
    public BranchReadScope DemandCurrent(BranchReadResource resource) =>
        With(resource switch
        {
            BranchReadResource.Inventory => "inventory.status",
            BranchReadResource.Sales => "reports.view",
            BranchReadResource.GoodsReceipts => "purchases.manage",
            BranchReadResource.Expenses or BranchReadResource.PostedLedger => "accounting.manage",
            _ => throw Denied(),
        }, s => s.Branch);

    public BranchPosWriteScope DemandCurrentPos() => With("pos.sell", Pos);
    public BranchPurchaseReceiptScope DemandCurrentPurchase() => With("purchases.manage", Purchase);
    public BranchExpenseScope DemandCurrentExpenseScope() => With("accounting.manage", Expense);
    public BranchInventoryWriteScope DemandCurrent(BranchInventoryWriteOperation operation) =>
        With(InventoryPermission(operation), s => new BranchInventoryWriteScope(s.UserId, s.Branch));

    public void CommitPos(BranchPosWriteScope expected, Action commit, CancellationToken ct) =>
        Commit("pos.sell", s => SamePos(expected, Pos(s)), commit, ct);

    public void CommitPurchase(BranchPurchaseReceiptScope expected, Action commit, CancellationToken ct) =>
        Commit("purchases.manage", s => expected == Purchase(s), commit, ct);

    public void CommitExpense(BranchExpenseScope expected, Action commit, CancellationToken ct) =>
        Commit("accounting.manage", s => expected == Expense(s), commit, ct);

    public void Commit(BranchInventoryWriteOperation operation, BranchInventoryWriteScope expected, Action commit, CancellationToken ct) =>
        Commit(InventoryPermission(operation), s => expected.UserId == s.UserId && SameBranch(expected.Branch, s.Branch), commit, ct);

    private T With<T>(string permission, Func<BranchOperationScope, T> callback) =>
        workspace.WithCurrent(s =>
        {
            var user = sessions.Current;
            if (user is null || !user.IsValidAt(DateTimeOffset.UtcNow) || user.UserId != s.UserId || user.TenantId != s.Branch.TenantId ||
                user.ActivationId != s.ActivationId || user.DeviceId != s.DeviceId ||
                !user.Permissions.Contains(permission) || !s.Permissions.Contains(permission) ||
                // PurchasingService may perform secondary payment or receipt actions.
                // Require those signed permissions whenever the current session has them.
                (permission == "purchases.manage" && new[] { "purchases.pay", "inventory.manage" }
                    .Any(p => user.Permissions.Contains(p) && !s.Permissions.Contains(p))))
                throw Denied();
            return callback(s);
        });

    private void Commit(string permission, Func<BranchOperationScope, bool> matches, Action commit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commit);
        With(permission, s =>
        {
            ct.ThrowIfCancellationRequested();
            if (!matches(s)) throw Denied();
            commit();
            return true;
        });
    }

    private static BranchPosWriteScope Pos(BranchOperationScope s) =>
        new(s.Branch.TenantId, s.UserId, s.ActivationId, s.DeviceId, s.Branch.BranchId,
            s.Branch.DatabaseInstanceId, s.Branch.AccessStamp, s.Branch.AllowedLocationIds);
    private static BranchPurchaseReceiptScope Purchase(BranchOperationScope s) =>
        new(s.Branch.TenantId, s.UserId, s.ActivationId, s.DeviceId, s.Branch.BranchId,
            Location(s), s.Branch.DatabaseInstanceId, s.Branch.AccessStamp);
    private static BranchExpenseScope Expense(BranchOperationScope s) =>
        new(s.Branch.TenantId, s.UserId, s.ActivationId, s.DeviceId, s.Branch.BranchId,
            Location(s), s.Branch.DatabaseInstanceId, s.Branch.AccessStamp);
    private static string Location(BranchOperationScope s) =>
        s.SelectedLocationId is { } id && s.Branch.AllowedLocationIds.Contains(id) ? id : throw Denied();

    private static bool SamePos(BranchPosWriteScope a, BranchPosWriteScope b) =>
        a == (b with { AllowedLocationIds = a.AllowedLocationIds }) && a.AllowedLocationIds.SetEquals(b.AllowedLocationIds);
    private static bool SameBranch(BranchReadScope a, BranchReadScope b) =>
        a == (b with { AllowedLocationIds = a.AllowedLocationIds }) && a.AllowedLocationIds.SetEquals(b.AllowedLocationIds);
    private static string InventoryPermission(BranchInventoryWriteOperation operation) => operation switch
    {
        BranchInventoryWriteOperation.OpeningStock => "inventory.manage",
        BranchInventoryWriteOperation.Adjustment => "inventory.adjust",
        BranchInventoryWriteOperation.BatchStatus => "inventory.status",
        _ => throw Denied(),
    };
    private static UnauthorizedAccessException Denied() => new("The current signed branch session does not authorize this transaction.");
}
