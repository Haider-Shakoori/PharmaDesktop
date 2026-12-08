using BusinessOS.Pharmacy.Sync;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Sync;

public sealed class NativeCsvCommandTests
{
    [Fact]
    public void Retained_csv_round_trips_exact_unicode_and_identity()
    {
        var command = NativeCsvCommand.Create("tenant", "1", new string('a', 64), Guid.NewGuid(),
            "medicines", null, "\uFEFFmedicine_code,brand_name\r\nM1,دوای نمونه\r\n", DateTimeOffset.UtcNow);
        var restored = NativeCsvCommand.Restore(command.Event);
        Assert.Equal(command.Event, restored.Event);
        Assert.Equal(command.ScopeRevision, restored.ScopeRevision);
    }

    [Fact]
    public void Inventory_requires_location_and_medicine_import_has_no_location()
    {
        var revision = new string('a', 64);
        Assert.Throws<ArgumentException>(() => NativeCsvCommand.ValidateScope(revision, "inventory", null));
        Assert.Throws<ArgumentException>(() => NativeCsvCommand.ValidateScope(revision, "medicines", "01ARZ3NDEKTSV4RRFFQ69G5FAV"));
        Assert.Throws<ArgumentException>(() => NativeCsvCommand.ValidateScope("wrong", "medicines", null));
        NativeCsvCommand.ValidateScope(revision, "inventory", "01ARZ3NDEKTSV4RRFFQ69G5FAV");
    }

    [Fact]
    public void Rejects_tampered_retained_csv_identity_and_scope()
    {
        var command = NativeCsvCommand.Create("tenant", "1", new string('a', 64),
            Guid.NewGuid(), "medicines", null, "medicine_code,brand_name\r\nM1,Sample\r\n",
            DateTimeOffset.UtcNow);
        Assert.Throws<InvalidOperationException>(() =>
            NativeCsvCommand.Restore(command.Event with { ActorUserId = "2" }));
        Assert.Throws<InvalidOperationException>(() =>
            NativeCsvCommand.Restore(command.Event with { IdempotencyKey = Guid.NewGuid().ToString() }));
        Assert.Throws<ArgumentException>(() =>
            NativeCsvCommand.Create("tenant", "1", new string('a', 64),
                Guid.NewGuid(), "medicines", null, new string('د', 24001), DateTimeOffset.UtcNow));
    }
}
