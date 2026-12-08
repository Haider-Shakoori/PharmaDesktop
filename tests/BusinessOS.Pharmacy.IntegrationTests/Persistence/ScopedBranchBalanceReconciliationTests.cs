using BusinessOS.Pharmacy.Persistence.Branches;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class ScopedBranchBalanceReconciliationTests
{
    [Fact]
    public void Equal_balances_are_review_only_and_differences_never_authorize_a_write()
    {
        Assert.Equal(ScopedBalanceOutcome.Matched, ScopedBranchBalanceReconciliation.Classify(10m, 7m, 10m, 7m, false));
        Assert.Equal(ScopedBalanceOutcome.DifferenceRequiresReview, ScopedBranchBalanceReconciliation.Classify(10m, 7m, 10m, 8m, false));
        Assert.Equal(ScopedBalanceOutcome.DifferenceRequiresReview, ScopedBranchBalanceReconciliation.Classify(10m, 7m, 11m, 7m, false));
    }

    [Fact]
    public void Any_pending_local_work_blocks_even_equal_balances()
    {
        Assert.Equal(ScopedBalanceOutcome.PendingLocalWork, ScopedBranchBalanceReconciliation.Classify(10m, 7m, 10m, 7m, true));
        Assert.Equal(ScopedBalanceOutcome.PendingLocalWork, ScopedBranchBalanceReconciliation.Classify(10m, 7m, 10m, 9m, true));
        Assert.Throws<UnauthorizedAccessException>(() => ScopedBranchBalanceReconciliation.Classify(10m, 11m, 10m, 7m, false));
        Assert.Throws<UnauthorizedAccessException>(() => ScopedBranchBalanceReconciliation.Classify(10m, 7m, 10m, -1m, false));
    }
}
