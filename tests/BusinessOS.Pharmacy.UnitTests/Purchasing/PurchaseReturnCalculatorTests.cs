using BusinessOS.Pharmacy.Application.Purchasing;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Purchasing;

public sealed class PurchaseReturnCalculatorTests
{
    [Fact]
    public void Repeated_returns_conserve_gross_discount_landed_and_bonus_units()
    {
        var parts = Enumerable.Range(0, 3).Select(i =>
            PurchaseReturnCalculator.Calculate(2m, 1m, 2m, 10m, 1m, 2m, i, 1m, true)).ToArray();
        Assert.Equal(20m, parts.Sum(x => x.Subtotal));
        Assert.Equal(1m, parts.Sum(x => x.Discount));
        Assert.Equal(2m, parts.Sum(x => x.Landed));
        Assert.Equal(21m, parts.Sum(x => x.InventoryValue));
        Assert.Equal(21m, parts.Sum(x => x.SupplierCredit));
    }

    [Fact]
    public void Non_refundable_landed_cost_is_separate_from_supplier_credit()
    {
        var value = PurchaseReturnCalculator.Calculate(8m, 2m, 10m, 10m, 5m, 10m, 0m, 5m, false);
        Assert.Equal(40m, value.Subtotal);
        Assert.Equal(2m, value.Discount);
        Assert.Equal(4m, value.RetainedLanded);
        Assert.Equal(42m, value.InventoryValue);
        Assert.Equal(38m, value.SupplierCredit);
    }

    [Theory]
    [InlineData(0, 0, 60, 0, 60)]
    [InlineData(40, 0, 60, 40, 20)]
    [InlineData(80, 20, 60, 60, 0)]
    [InlineData(100, 40, 60, 60, 0)]
    public void Settlement_reduces_debt_before_refund(int paid, int excess, int total, int netPaid, int due)
    {
        var value = PurchaseReturnCalculator.Settle(100m, paid, 40m);
        Assert.Equal((decimal)excess, value.Excess);
        Assert.Equal((decimal)total, value.Total);
        Assert.Equal((decimal)netPaid, value.Paid);
        Assert.Equal((decimal)due, value.Due);
    }

    [Fact]
    public void Rejects_over_return_and_unreconciled_balance()
    {
        Assert.Throws<ArgumentException>(() => PurchaseReturnCalculator.Calculate(2m, 1m, 2m, 10m, 0m, 0m, 2m, 2m, true));
        Assert.Throws<ArgumentException>(() => PurchaseReturnCalculator.Settle(100m, 110m, 10m));
    }
}
