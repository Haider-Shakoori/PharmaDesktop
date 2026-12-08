using BusinessOS.Pharmacy.Persistence.Branches;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class ScopedBranchFinancialReconciliationTests
{
    private static readonly FinancialHeader Header = new("sale-key", "stock-a", "AFN",
        new DateOnly(2026, 12, 1), "completed", 100m, 80m, 20m);

    [Fact]
    public void Comparison_does_not_confuse_header_match_with_full_accounting_reconciliation()
    {
        Assert.Equal(FinancialReviewOutcome.MatchedHeaders, ScopedBranchFinancialReconciliation.Compare(Header, Header, false));
        Assert.Equal(FinancialReviewOutcome.Unlinked, ScopedBranchFinancialReconciliation.Compare(null, Header, false));
        Assert.Equal(FinancialReviewOutcome.DifferenceRequiresReview,
            ScopedBranchFinancialReconciliation.Compare(Header, Header with { Paid = 70m, Due = 30m }, false));
        Assert.Equal(FinancialReviewOutcome.DifferenceRequiresReview,
            ScopedBranchFinancialReconciliation.Compare(Header, Header with { Currency = "USD" }, false));
    }

    [Fact]
    public void Pending_work_and_invalid_or_cross_location_headers_cannot_pass()
    {
        Assert.Equal(FinancialReviewOutcome.PendingLocalWork, ScopedBranchFinancialReconciliation.Compare(Header, Header, true));
        Assert.Throws<UnauthorizedAccessException>(() =>
            ScopedBranchFinancialReconciliation.Compare(Header, Header with { LocationId = "stock-b" }, false));
        Assert.Throws<UnauthorizedAccessException>(() =>
            ScopedBranchFinancialReconciliation.Compare(Header, Header with { Key = "other" }, false));
        Assert.Throws<UnauthorizedAccessException>(() =>
            ScopedBranchFinancialReconciliation.Compare(Header, Header with { Due = 19m }, false));
    }
}
