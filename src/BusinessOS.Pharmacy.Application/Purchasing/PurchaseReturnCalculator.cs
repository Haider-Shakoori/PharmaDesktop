using System.Numerics;

namespace BusinessOS.Pharmacy.Application.Purchasing;

/// <summary>Matches the web purchase return component and debt-first settlement rules.
/// Amounts are cumulative rounded differences, never independently rounded unit refunds.</summary>
public static class PurchaseReturnCalculator
{
    private static readonly BigInteger Factor = new(10000);
    private static BigInteger Units(decimal value)
    {
        if (value < 0 || decimal.Round(value, 4) != value)
            throw new ArgumentOutOfRangeException(nameof(value));
        return new BigInteger(value * 10000m);
    }
    private static BigInteger Round(BigInteger numerator, BigInteger denominator) =>
        (2 * numerator + denominator) / (2 * denominator);
    private static decimal Amount(BigInteger units) => (decimal)units / 10000m;

    public static PurchaseReturnComponents Calculate(decimal received, decimal bonus,
        decimal ordered, decimal unitCost, decimal discount, decimal landed,
        decimal alreadyReturned, decimal quantity, bool refundableLanded)
    {
        var r = Units(received);
        var b = Units(bonus);
        var o = Units(ordered);
        var cost = Units(unitCost);
        var d = Units(discount);
        var l = Units(landed);
        var before = Units(alreadyReturned);
        var q = Units(quantity);
        var physical = r + b;
        var after = before + q;
        if (r <= 0 || o <= 0 || r > o || q <= 0 || after > physical)
            throw new ArgumentException("Invalid return quantity allocation.");

        // Receipt discount and landed shares are rounded to 12 decimal places,
        // as in Laravel; gross is exact before cumulative four-decimal rounding.
        var extraScale = BigInteger.Pow(10, 8);
        var gross12 = r * cost * BigInteger.Pow(10, 4);
        var discount12 = Round(d * r * extraScale, o);
        var landed12 = Round(l * r * extraScale, o);
        BigInteger Allocate(BigInteger value) =>
            Round(value * after, physical * extraScale) -
            Round(value * before, physical * extraScale);

        var gross = Allocate(gross12);
        var disc = Allocate(discount12);
        var land = Allocate(landed12);
        var inventory = gross - disc + land;
        var retained = refundableLanded ? BigInteger.Zero : land;
        var credit = inventory - retained;
        if (inventory < 0 || credit < 0)
            throw new ArgumentException("Allocated return value cannot be negative.");
        return new(Amount(gross), Amount(disc), Amount(land), Amount(inventory),
            Amount(land - retained), Amount(retained), Amount(credit));
    }

    public static PurchaseReturnSettlement Settle(decimal total, decimal paid, decimal returned)
    {
        var t = Units(total);
        var p = Units(paid);
        var r = Units(returned);
        if (p > t || r > t) throw new ArgumentException("Invalid purchase return settlement.");
        var excess = BigInteger.Max(BigInteger.Zero, r - (t - p));
        return new(Amount(excess), Amount(t - r), Amount(p - excess),
            Amount(t - r - p + excess));
    }
}

public sealed record PurchaseReturnComponents(decimal Subtotal, decimal Discount,
    decimal Landed, decimal InventoryValue, decimal RefundableLanded,
    decimal RetainedLanded, decimal SupplierCredit);
public sealed record PurchaseReturnSettlement(decimal Excess, decimal Total, decimal Paid, decimal Due);
