using System.Text.Json;
using BusinessOS.Pharmacy.Sync;
using BusinessOS.Pharmacy.Domain.Authentication;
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

    private static NativeDesktopScope PreviewScope() => new(
        "tenant", "1", Revision, "all", new HashSet<string> { "location" },
        new HashSet<string> { "purchases.manage", "inventory.adjust", "accounting.manage" },
        true, true, true, new DateOnly(2026, 12, 8));

    private static NativeReturnInput PreviewInput() => new(
        "order", "invoice", "supplier", "line", "batch", "location", 3m, false);

    private static Dictionary<string, string> PreviewData() => new()
    {
        ["scope_revision"] = Revision,
        ["business_date"] = "2026-12-08",
        ["expected_quantity"] = "10.0000",
        ["expected_total"] = "100.0000",
        ["expected_paid"] = "80.0000",
        ["expected_due"] = "20.0000",
        ["expected_credit"] = "30.0000",
        ["expected_inventory_value"] = "35.0000",
        ["confirmed_refund"] = "10.0000",
        ["retained_landed"] = "5.0000",
        ["revised_total"] = "70.0000",
        ["revised_paid"] = "70.0000",
        ["revised_due"] = "0.0000"
    };

    [Fact]
    public void Return_preview_preserves_nonrefundable_landed_cost_and_debt_first_refund()
    {
        var input = PreviewInput();
        var preview = NativeReturnPreview.Parse(PreviewScope(), input,
            JsonSerializer.SerializeToElement(PreviewData()));

        Assert.Equal(input, preview.Input);
        Assert.Equal(35m, preview.InventoryValue);
        Assert.Equal(5m, preview.RetainedLanded);
        Assert.Equal(30m, preview.Credit);
        Assert.Equal(10m, preview.Refund);
        Assert.Equal(0m, preview.RevisedDue);
    }

    [Theory]
    [InlineData("scope_revision", "stale")]
    [InlineData("business_date", "2026-12-09")]
    [InlineData("expected_quantity", "2.0000")]
    [InlineData("expected_credit", "30.00")]
    [InlineData("confirmed_refund", "11.0000")]
    [InlineData("retained_landed", "0.0000")]
    [InlineData("revised_due", "1.0000")]
    public void Return_preview_rejects_stale_or_inconsistent_server_amounts(string field, string value)
    {
        var data = PreviewData();
        data[field] = value;
        Assert.Throws<InvalidOperationException>(() => NativeReturnPreview.Parse(
            PreviewScope(), PreviewInput(), JsonSerializer.SerializeToElement(data)));
    }

    [Fact]
    public void Purchasing_scope_requires_matching_identity_location_and_both_permission_sets()
    {
        var scope = PreviewScope();
        var now = DateTimeOffset.UtcNow;
        var user = new UserSessionSnapshot("1", "tenant", "activation", "device",
            "Test", "test@example.invalid", new HashSet<string>(), scope.Permissions,
            now.AddMinutes(-1), now.AddHours(1));

        scope.DemandPurchase(user, "location", correction: false, refund: false);
        Assert.Throws<InvalidOperationException>(() =>
            scope.DemandPurchase(user, "other-location", false, false));
        Assert.Throws<InvalidOperationException>(() =>
            scope.DemandPurchase(user with { TenantId = "other" }, "location", false, false));
        Assert.Throws<InvalidOperationException>(() =>
            scope.DemandPurchase(user with { Permissions = new HashSet<string>() }, "location", false, false));
        Assert.Throws<InvalidOperationException>(() =>
            (scope with { CorrectionEnabled = false }).DemandPurchase(user, "location", true, false));
        Assert.Throws<InvalidOperationException>(() =>
            scope.DemandPurchase(user, "location", false, true));

        var refundPermissions = new HashSet<string>(scope.Permissions) { "purchases.pay" };
        Assert.Throws<InvalidOperationException>(() =>
            scope.DemandPurchase(user with { Permissions = refundPermissions }, "location", false, true));
        (scope with { Permissions = refundPermissions }).DemandPurchase(
            user with { Permissions = refundPermissions }, "location", false, true);
    }

    [Fact]
    public void Completion_preserves_original_snapshot_and_exact_revised_lines_for_retry()
    {
        var day = new DateOnly(2026, 12, 8);
        var original = new NativeCorrectionDraftLine("line", "medicine", "Medicine", 10m, 5m, 0m, 0m);
        var draft = new NativeCorrectionDraft("order", "PO-COR-test", "location", 50m, [original]);
        var revised = original with { Quantity = 8m, Cost = 6m, Discount = 2m,
            ExpiresAt = day.AddYears(1), SalePrice = 9m };
        var command = NativePurchaseCommand.CompleteCorrection("tenant", "1", Revision, Key,
            day, draft, [revised], day.AddDays(30), DateTimeOffset.UtcNow);
        using var document = JsonDocument.Parse(command.Event.PayloadJson);
        var root = document.RootElement;
        Assert.Equal("purchase.correction.complete.v1", command.Event.EventType);
        Assert.Equal("location", root.GetProperty("stock_location_id").GetString());
        Assert.Equal("10.0000", root.GetProperty("expected_lines")[0].GetProperty("ordered_quantity").GetString());
        Assert.Equal("8.0000", root.GetProperty("lines")[0].GetProperty("ordered_quantity").GetString());
        Assert.Equal("6.0000", root.GetProperty("lines")[0].GetProperty("unit_cost").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("lines")[0].GetProperty("batch_number").ValueKind);
        Assert.Equal(command.Event.PayloadJson, NativePurchaseCommand.Restore(command.Event).Event.PayloadJson);
        Assert.Throws<ArgumentException>(() => NativePurchaseCommand.CompleteCorrection(
            "tenant", "1", Revision, Key, day, draft, [revised, revised], day, DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentException>(() => NativePurchaseCommand.CompleteCorrection(
            "tenant", "1", Revision, Key, day, draft, [revised], day.AddDays(-1), DateTimeOffset.UtcNow));
    }
}
