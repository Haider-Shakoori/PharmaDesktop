using System.Numerics;

namespace BusinessOS.Pharmacy.Application.Sales;

/// <summary>
/// Exact four-decimal proportional allocation, matching Laravel's cumulative
/// half-up algorithm. The caller must enforce all checkout policy and persist
/// the adjustment atomically; this helper does not authorize a price change.
/// </summary>
public static class WalkInTotalAllocator
{
    private const decimal Factor = 10_000m;

    public static IReadOnlyList<decimal> Distribute(IReadOnlyList<decimal> weights, decimal extra)
    {
        ArgumentNullException.ThrowIfNull(weights);
        var extraUnits = ToUnits(extra);
        var units = weights.Select(ToUnits).ToArray();
        var total = units.Aggregate(BigInteger.Zero, (sum, value) => sum + value);
        if (extraUnits > BigInteger.Zero && total.IsZero)
        {
            throw new ArgumentException("A positive allocation base is required.", nameof(weights));
        }

        var result = new decimal[units.Length];
        var cumulative = BigInteger.Zero;
        var assigned = BigInteger.Zero;
        for (var i = 0; i < units.Length; i++)
        {
            cumulative += units[i];
            // Integer arithmetic prevents overflowing or rounding the intermediate product.
            var next = total.IsZero
                ? BigInteger.Zero
                : (2 * extraUnits * cumulative + total) / (2 * total);
            result[i] = (decimal)(next - assigned) / Factor;
            assigned = next;
        }

        return Array.AsReadOnly(result);
    }

    private static BigInteger ToUnits(decimal value)
    {
        if (value < 0m || decimal.Round(value, 4) != value)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "A nonnegative four-decimal amount is required.");
        }

        // Avoid decimal multiplication overflow even for large representable inputs.
        var whole = decimal.Truncate(value);
        return new BigInteger(whole) * 10_000 + new BigInteger((value - whole) * Factor);
    }
}
