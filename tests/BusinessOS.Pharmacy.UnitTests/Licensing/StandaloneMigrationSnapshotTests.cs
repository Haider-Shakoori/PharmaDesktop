using BusinessOS.Pharmacy.Application.Abstractions.Backup;
using BusinessOS.Pharmacy.Licensing;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class StandaloneMigrationSnapshotTests
{
    private static readonly Guid DatabaseId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1796700000);

    [Fact]
    public void VerifiedBackupIsBoundToConfirmedDatabaseAndRevision()
    {
        var result = StandaloneMigrationSnapshot.FromVerified(Identity(), Backup(), Now);
        Assert.Equal("tenant-a", result.TenantId);
        Assert.Equal("subscription-a", result.SubscriptionId);
        Assert.Equal(2, result.Revision);
        Assert.Equal(DatabaseId, result.DatabaseId);
        Assert.Equal(new string('a', 64), result.BackupSha256);
    }

    [Fact]
    public void RejectsOtherTenantDatabaseAndUnverifiedBackup()
    {
        foreach (var backup in new[]
        {
            Backup() with { TenantId = "tenant-b" },
            Backup() with { DatabaseInstanceId = Guid.NewGuid() },
            Backup() with { IsVerified = false },
            Backup() with { Sha256 = "invalid" },
            Backup() with { LatestMigration = null },
        })
            Assert.Throws<InvalidOperationException>(() =>
                StandaloneMigrationSnapshot.FromVerified(Identity(), backup, Now));
    }

    [Fact]
    public void RejectsExpiredAndUnconfirmedInstallation()
    {
        Assert.Throws<InvalidOperationException>(() =>
            StandaloneMigrationSnapshot.FromVerified(Identity() with { DatabaseId = null }, Backup(), Now));
        Assert.Throws<InvalidOperationException>(() =>
            StandaloneMigrationSnapshot.FromVerified(Identity(), Backup(), Now.AddHours(1)));
    }

    private static StandaloneEntitlement Identity() => new("fixture-token", "tenant-a", "subscription-a",
        "license-a", 1, "activation-a", "device-a", 2, Now.AddMinutes(-1).ToUnixTimeSeconds(),
        Now.AddHours(1).ToUnixTimeSeconds(), Now.AddDays(1).ToUnixTimeSeconds())
        { DatabaseId = DatabaseId };

    private static LocalBackupSnapshot Backup() => new("fixture.db", "fixture.db", "tenant-a",
        DatabaseId, Now, 4096, new string('A', 64), "fixture-migration", "manual", true);
}
