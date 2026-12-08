using System.Text.Json;
using BusinessOS.Pharmacy.Sync;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Sync;

public sealed class NativePurchaseCommandTests
{
    private static readonly string Revision = new('a', 64);
    private static readonly Guid Key = Guid.Parse("6d097472-24ac-4b2a-a725-e19a989b3f9e");

    [Fact]
    public void Return_uses_exact_scope_and_four_decimal_confirmed_refund()
    {
        var command = NativePurchaseCommand.Return("tenant", "1", Revision, Key,
            new DateOnly(2026, 12, 8), "order", "invoice", "supplier", "line",
            "batch", "location", 3m, 10m, 100m, 80m, 20m, 30m, 30m,
            10m, false, "bank", "REF-1", "Return", DateTimeOffset.UtcNow);
        using var json = JsonDocument.Parse(command.Event.PayloadJson);
        Assert.Equal("purchase.return.v1", command.Event.EventType);
        Assert.Equal(Key.ToString(), json.RootElement.GetProperty("idempotency_key").GetString());
        Assert.Equal("10.0000", json.RootElement.GetProperty("confirmed_refund").GetString());
        Assert.Equal("non_refundable", json.RootElement.GetProperty("landed_cost_treatment").GetString());
        Assert.Equal(Revision, command.ScopeRevision);
    }

    [Fact]
    public void Correction_sorts_original_receipts_and_rejects_duplicate_identity()
    {
        NativePurchaseCommand Create(string[] receipts) => NativePurchaseCommand.Correction(
            "tenant", "1", Revision, Key, new DateOnly(2026, 12, 8),
            "order", "invoice", "supplier", "location", receipts, 50m,
            "Incorrect receipt", DateTimeOffset.UtcNow);
        using var json = JsonDocument.Parse(Create(["r2", "r1"]).Event.PayloadJson);
        Assert.Equal("r1", json.RootElement.GetProperty("expected_receipt_ids")[0].GetString());
        Assert.Throws<ArgumentException>(() => Create(["r1", "r1"]));
    }
}
