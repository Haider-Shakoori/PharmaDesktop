using System.Text.Json;
using BusinessOS.Pharmacy.Sync;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests;

public sealed class ConnectedSettlementAndWriteOffCommandTests
{
    private static readonly string Revision = new('a', 64);
    private static readonly DateOnly Day = new(2026, 12, 9);
    private static readonly DateTimeOffset Created = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false, "mobile.customer.payment")]
    [InlineData(true, "mobile.supplier.payment")]
    public void Settlement_retains_exact_invoice_amount_and_original_scope(bool supplier, string eventType)
    {
        var key = Guid.NewGuid();
        var invoice = new ConnectedSettlementInvoice("invoice-a", "INV-1", "party-a", "Fixture", 15m);
        var command = NativePurchaseCommand.Settlement("tenant-a", "7", Revision, key, Day,
            "location-a", supplier, invoice, 5m, "cash", "receipt-ref", Created);
        var restored = NativePurchaseCommand.Restore(command.Event);
        Assert.Equal(eventType, restored.Event.EventType);
        Assert.Equal(Revision, restored.ScopeRevision);
        Assert.Equal(command.Event.PayloadJson, restored.Event.PayloadJson);
        using var json = JsonDocument.Parse(restored.Event.PayloadJson);
        var payload = json.RootElement;
        Assert.Equal(key.ToString(), payload.GetProperty("idempotency_key").GetString());
        Assert.Equal("invoice-a", payload.GetProperty("invoice_id").GetString());
        Assert.Equal("party-a", payload.GetProperty("party_id").GetString());
        Assert.Equal("location-a", payload.GetProperty("stock_location_id").GetString());
        Assert.Equal("5.0000", payload.GetProperty("amount").GetString());
        Assert.Equal("15.0000", payload.GetProperty("expected_balance").GetString());
        Assert.Equal("AFN", payload.GetProperty("currency").GetString());
        Assert.Equal("2026-12-09", payload.GetProperty("business_date").GetString());
        Assert.Equal("receipt-ref", payload.GetProperty("reference").GetString());
    }

    [Fact]
    public void Settlement_rejects_excess_payment_and_wrong_channel_method()
    {
        var invoice = new ConnectedSettlementInvoice("invoice-a", "INV-1", "party-a", "Fixture", 15m);
        NativePurchaseCommand Build(bool supplier, decimal amount, string method) =>
            NativePurchaseCommand.Settlement("tenant-a", "7", Revision, Guid.NewGuid(), Day,
                "location-a", supplier, invoice, amount, method, null, Created);
        Assert.Throws<ArgumentException>(() => Build(true, 16m, "cash"));
        Assert.Throws<ArgumentException>(() => Build(false, 0m, "cash"));
        Assert.Throws<ArgumentException>(() => Build(false, 5.00001m, "cash"));
        Assert.Throws<ArgumentException>(() => Build(false, 5m, "hawala"));
        Assert.Throws<ArgumentException>(() => Build(true, 5m, "mobile"));
    }

    [Fact]
    public void Write_off_retains_whole_expired_batch_quantity_and_original_request()
    {
        var batch = new ConnectedStockBatch("batch-a", "Medicine", "LOT", "active", 3.25m, "2026-12-08");
        var command = NativePurchaseCommand.WriteOff("tenant-a", "7", Revision, Guid.NewGuid(),
            "location-a", batch, Day, " Expired stock ", Created);
        var restored = NativePurchaseCommand.Restore(command.Event);
        Assert.Equal("mobile.inventory.write_off", restored.Event.EventType);
        Assert.Equal(command.Event.PayloadJson, restored.Event.PayloadJson);
        using var json = JsonDocument.Parse(restored.Event.PayloadJson);
        Assert.Equal("batch-a", json.RootElement.GetProperty("batch_id").GetString());
        Assert.Equal("3.2500", json.RootElement.GetProperty("quantity").GetString());
        Assert.Equal("Expired stock", json.RootElement.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("2026-12-09", "active", 3)]
    [InlineData("2026-12-10", "active", 3)]
    [InlineData(null, "active", 3)]
    [InlineData("invalid", "active", 3)]
    [InlineData("2026-12-08", "recalled", 3)]
    [InlineData("2026-12-08", "active", 0)]
    public void Write_off_rejects_ineligible_batches(string? expiry, string status, int quantity)
    {
        var batch = new ConnectedStockBatch("batch-a", "Medicine", "LOT", status, quantity, expiry);
        Assert.Throws<ArgumentException>(() => NativePurchaseCommand.WriteOff("tenant-a", "7", Revision,
            Guid.NewGuid(), "location-a", batch, Day, "Expired stock", Created));
    }

    [Fact]
    public void Sale_return_preserves_confirmed_original_lines_and_refunds()
    {
        var command = NativePurchaseCommand.SaleReturn("tenant-a", "7", Revision, Guid.NewGuid(), Day,
            "location-a", "sale-a", 3m, 10m, new[] { ("line-a", 1m) },
            new[] { ("credit", 3m), ("cash", 7m) }, "Customer return", Created);
        var restored = NativePurchaseCommand.Restore(command.Event);
        Assert.Equal("mobile.branch.sale.return", restored.Event.EventType);
        Assert.Equal(command.Event.PayloadJson, restored.Event.PayloadJson);
        using var json = JsonDocument.Parse(restored.Event.PayloadJson);
        Assert.Equal("10.0000", json.RootElement.GetProperty("expected_return_total").GetString());
        Assert.Equal("3.0000", json.RootElement.GetProperty("expected_due").GetString());
        Assert.Throws<ArgumentException>(() => NativePurchaseCommand.SaleReturn("tenant-a", "7", Revision, Guid.NewGuid(), Day,
            "location-a", "sale-a", 3m, 10m, new[] { ("line-a", 1m) },
            new[] { ("cash", 9m) }, "Customer return", Created));
    }

    [Fact]
    public void Transfer_commands_preserve_endpoint_and_reject_invalid_action_quantities()
    {
        var request = NativePurchaseCommand.TransferRequest("tenant-a", "7", Revision, Guid.NewGuid(),
            "location-a", "location-b", new[] { ("batch-a", 2m) }, null, Created);
        var restored = NativePurchaseCommand.Restore(request.Event);
        Assert.Equal("connected.branch.transfer.request.v1", restored.Event.EventType);
        Assert.Equal(request.Event.PayloadJson, restored.Event.PayloadJson);
        using var json = JsonDocument.Parse(restored.Event.PayloadJson);
        Assert.Equal("location-b", json.RootElement.GetProperty("destination_location_id").GetString());
        var receive = NativePurchaseCommand.TransferTransition("tenant-a", "7", Revision, Guid.NewGuid(),
            "location-b", "transfer-a", "receive", new[] { ("line-a", 2m) }, Created);
        Assert.Equal("connected.branch.transfer.transition.v1", NativePurchaseCommand.Restore(receive.Event).Event.EventType);
        Assert.Throws<ArgumentException>(() => NativePurchaseCommand.TransferRequest("tenant-a", "7", Revision, Guid.NewGuid(),
            "location-a", "location-a", new[] { ("batch-a", 2m) }, null, Created));
        Assert.Throws<ArgumentException>(() => NativePurchaseCommand.TransferTransition("tenant-a", "7", Revision, Guid.NewGuid(),
            "location-a", "transfer-a", "dispatch", new[] { ("line-a", 2m) }, Created));
    }
}
