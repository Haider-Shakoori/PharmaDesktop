using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Persistence;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class ConnectedBranchTransactionAuthorityTests
{
    [Fact]
    public void All_commits_deny_replaced_branch_location_or_staff_and_never_call_the_commit()
    {
        var permissions = new HashSet<string> { "pos.sell", "purchases.manage", "accounting.manage", "inventory.adjust", "reports.view" };
        var branch = new BranchReadScope("tenant-a", "branch-a", Guid.NewGuid(), Guid.NewGuid(),
            new HashSet<string> { "loc-a", "loc-b" });
        var workspace = new Workspace(new BranchOperationScope(branch, "7", "activation", "device", "loc-a", permissions));
        var staff = new Staff(new UserSessionSnapshot("7", "tenant-a", "activation", "device", "Fixture", "fixture@example.test",
            new HashSet<string>(), permissions, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5)));
        var authority = new ConnectedBranchTransactionAuthority(workspace, staff);
        var pos = authority.DemandCurrentPos();
        var purchase = authority.DemandCurrentPurchase();
        var expense = authority.DemandCurrentExpenseScope();
        var adjustment = authority.DemandCurrent(BranchInventoryWriteOperation.Adjustment);
        var commits = 0;
        authority.CommitPos(pos, () => commits++, default);
        authority.CommitPurchase(purchase, () => commits++, default);
        authority.CommitExpense(expense, () => commits++, default);
        authority.Commit(BranchInventoryWriteOperation.Adjustment, adjustment, () => commits++, default);
        Assert.Equal(4, commits);

        workspace.Scope = workspace.Scope with { Branch = branch with { AccessStamp = Guid.NewGuid() }, SelectedLocationId = "loc-b" };
        Assert.Throws<UnauthorizedAccessException>(() => authority.CommitPos(pos, () => commits++, default));
        Assert.Throws<UnauthorizedAccessException>(() => authority.CommitPurchase(purchase, () => commits++, default));
        Assert.Throws<UnauthorizedAccessException>(() => authority.CommitExpense(expense, () => commits++, default));
        Assert.Throws<UnauthorizedAccessException>(() => authority.Commit(BranchInventoryWriteOperation.Adjustment, adjustment, () => commits++, default));
        Assert.Equal(4, commits);
        Assert.Equal("loc-b", authority.DemandCurrentPurchase().StockLocationId);

        staff.Current = null;
        Assert.Throws<UnauthorizedAccessException>(() => authority.DemandCurrentPos());
        Assert.Throws<UnauthorizedAccessException>(() => authority.DemandCurrent(BranchReadResource.Sales));
    }

    [Fact]
    public void Signed_grant_and_staff_must_both_authorize_the_resource_and_location()
    {
        var branch = new BranchReadScope("tenant-a", "branch-a", Guid.NewGuid(), Guid.NewGuid(), new HashSet<string> { "loc-a" });
        var workspace = new Workspace(new BranchOperationScope(branch, "7", "activation", "device", null,
            new HashSet<string> { "purchases.manage", "reports.view" }));
        var staff = new Staff(new UserSessionSnapshot("7", "tenant-a", "activation", "device", "Fixture", "fixture@example.test",
            new HashSet<string>(), new HashSet<string> { "purchases.manage", "reports.view" },
            DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5)));
        var authority = new ConnectedBranchTransactionAuthority(workspace, staff);
        Assert.Equal(branch, authority.DemandCurrent(BranchReadResource.Sales));
        Assert.Throws<UnauthorizedAccessException>(() => authority.DemandCurrent(BranchReadResource.Inventory));
        Assert.Throws<UnauthorizedAccessException>(() => authority.DemandCurrentPurchase());
        workspace.Scope = workspace.Scope with { SelectedLocationId = "loc-other" };
        Assert.Throws<UnauthorizedAccessException>(() => authority.DemandCurrentPurchase());
        workspace.Scope = workspace.Scope with { SelectedLocationId = "loc-a" };
        Assert.Equal("loc-a", authority.DemandCurrentPurchase().StockLocationId);
        staff.Current = staff.Current! with { Permissions = new HashSet<string> { "reports.view", "purchases.manage", "purchases.pay" } };
        Assert.Throws<UnauthorizedAccessException>(() => authority.DemandCurrentPurchase());
    }

    private sealed class Workspace(BranchOperationScope scope) : IBranchOperationAuthority
    {
        public BranchOperationScope Scope { get; set; } = scope;
        public T WithCurrent<T>(Func<BranchOperationScope, T> operation) => operation(Scope);
    }

    private sealed class Staff(UserSessionSnapshot current) : IUserSessionService
    {
        public UserSessionSnapshot? Current { get; set; } = current;
        public Task<UserSessionSnapshot> LoginAsync(string email, string password, bool allowOfflineSignIn, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<UserSessionSnapshot> RefreshAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task LogoutAsync(CancellationToken cancellationToken = default) { Current = null; return Task.CompletedTask; }
    }
}
