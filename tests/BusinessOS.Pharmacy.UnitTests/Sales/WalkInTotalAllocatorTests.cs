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

    [Fact]
    public void Proportional_allocations_preserve_exact_total_across_many_small_invoices()
    {
        var random = new Random(20261208);
        for (var trial = 0; trial < 200; trial++)
        {
            var weights = Enumerable.Range(0, random.Next(1, 30))
                .Select(_ => random.Next(1, 1000000) / 10000m).ToArray();
            var extra = random.Next(0, 10000000) / 10000m;
            var result = WalkInTotalAllocator.Distribute(weights, extra);
            Assert.Equal(weights.Length, result.Count);
            Assert.Equal(extra, result.Sum());
            Assert.All(result, amount =>
            {
                Assert.True(amount >= 0m);
                Assert.Equal(amount, decimal.Round(amount, 4));
            });
        }
    }
}
