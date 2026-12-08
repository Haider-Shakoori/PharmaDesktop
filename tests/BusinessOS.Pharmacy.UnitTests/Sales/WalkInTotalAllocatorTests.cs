using BusinessOS.Pharmacy.Application.Sales;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Sales;

public sealed class WalkInTotalAllocatorTests
{
    [Fact]
    public void Allocates_twenty_afghanis_across_a_480_afghani_invoice()
    {
        var result = WalkInTotalAllocator.Distribute([200m, 280m], 20m);
        Assert.Equal(new[] { 8.3333m, 11.6667m }, result.ToArray());
        Assert.Equal(20m, result.Sum());
    }

    [Fact]
    public void Rounding_matches_web_and_preserves_exact_total()
    {
        Assert.Equal(new[] { 0m, 0.0001m, 0m },
            WalkInTotalAllocator.Distribute([1m, 1m, 1m], 0.0001m).ToArray());
        Assert.Equal(new[] { 0.0001m, 0m },
            WalkInTotalAllocator.Distribute([1m, 1m], 0.0001m).ToArray());
        Assert.Equal(new[] { 0m, 2m, 0m },
            WalkInTotalAllocator.Distribute([0m, 10m, 0m], 2m).ToArray());
        Assert.Equal(new[] { 0m, 0m },
            WalkInTotalAllocator.Distribute([0m, 0m], 0m).ToArray());
    }

    [Fact]
    public void Rejects_negative_amounts_and_positive_extra_without_eligible_stock()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => WalkInTotalAllocator.Distribute([-1m], 0m));
        Assert.Throws<ArgumentOutOfRangeException>(() => WalkInTotalAllocator.Distribute([1m], -1m));
        Assert.Throws<ArgumentOutOfRangeException>(() => WalkInTotalAllocator.Distribute([1m], 0.00001m));
        Assert.Throws<ArgumentException>(() => WalkInTotalAllocator.Distribute([0m], 1m));
    }

    [Fact]
    public void Large_valid_amounts_do_not_overflow_intermediate_products()
    {
        var result = WalkInTotalAllocator.Distribute([999999999999m, 999999999999m], 999999999999m);
        Assert.Equal(new[] { 499999999999.5m, 499999999999.5m }, result.ToArray());
        Assert.Equal(999999999999m, result.Sum());
    }
}
