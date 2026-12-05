using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Licensing;
using Microsoft.Extensions.Options;
using NSec.Cryptography;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class PersistedRefreshDenialPolicyTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_796_000_000);
    private const string Device = "55555555-5555-4555-8555-555555555555";

    [Fact]
    public void RetentionOutlivesFirstObservationWindowButFirstObservationDoesNot()
    {
        using var fixture = new Fixture();
        var token = fixture.Denial();
        var record = fixture.Policy.Observe(token, fixture.Cache, Device, Now);
        var later = Now.AddHours(2);
        var persisted = fixture.Policy.Retain(record, fixture.Cache, Device, later);

        Assert.Equal(token, persisted.SignedToken);
        Assert.Equal(Now, persisted.FirstVerifiedAt);
        Assert.Equal(later, persisted.LastTrustedCheckAt);
        Assert.Throws<CryptographicException>(() => fixture.Policy.Observe(token, fixture.Cache, Device, later));
    }

    [Fact]
    public void ExactRetryDoesNotRewriteFirstVerificationAndNewerAuthorityCanReplace()
    {
        using var fixture = new Fixture();
        var token = fixture.Denial();
        var record = fixture.Policy.Observe(token, fixture.Cache, Device, Now);
        var next = Now.AddMinutes(1);
        var retried = fixture.Policy.Observe(token, fixture.Cache, Device, next, record);

        Assert.Equal(Now, retried.FirstVerifiedAt);
        Assert.Equal(next, retried.LastTrustedCheckAt);
        var newer = fixture.Denial(8, next);
        var replaced = fixture.Policy.Observe(newer, fixture.Cache, Device, next, retried);

        Assert.Equal(newer, replaced.SignedToken);
        Assert.Equal(next, replaced.FirstVerifiedAt);
        Assert.Throws<CryptographicException>(() => fixture.Policy.Observe(token, fixture.Cache, Device, next, replaced));
    }

    [Fact]
    public void RejectsConflictingSameRevisionAndBackdatedNewerAuthority()
    {
        using var fixture = new Fixture();
        var record = fixture.Policy.Observe(fixture.Denial(), fixture.Cache, Device, Now);

        var sameRevision = fixture.Denial(7, Now, "license_revoked");
        var olderTime = fixture.Denial(8, Now.AddSeconds(-1));
        Assert.Throws<CryptographicException>(() => fixture.Policy.Observe(sameRevision, fixture.Cache, Device, Now, record));
        Assert.Throws<CryptographicException>(() => fixture.Policy.Observe(olderTime, fixture.Cache, Device, Now, record));
    }

    [Fact]
    public void RejectsVisibleClockRollbackAndAlteredRetentionMetadata()
    {
        using var fixture = new Fixture();
        var record = fixture.Policy.Observe(fixture.Denial(), fixture.Cache, Device, Now);
        var latest = Now.AddHours(2);
        var persisted = fixture.Policy.Retain(record, fixture.Cache, Device, latest);

        Assert.Throws<CryptographicException>(() => fixture.Policy.Retain(persisted, fixture.Cache, Device, latest.AddSeconds(-1)));
        Assert.Throws<CryptographicException>(() =>
            fixture.Policy.Retain(record with { FirstVerifiedAt = Now.AddMinutes(5) }, fixture.Cache, Device, latest));
        Assert.Throws<CryptographicException>(() => fixture.Policy.Retain(
            record with { FirstVerifiedAt = Now.AddMinutes(5), LastTrustedCheckAt = latest }, fixture.Cache, Device, latest));

        var clockMoved = fixture.Cache with { LastTrustedLocalTime = latest.AddSeconds(1) };
        Assert.Throws<CryptographicException>(() => fixture.Policy.Retain(persisted, clockMoved, Device, latest));
    }

    [Fact]
    public void RefusesUnsignedInputsAndDoesNotTreatReplacedLeaseAsRecovery()
    {
        using var fixture = new Fixture();
        var record = fixture.Policy.Observe(fixture.Denial(), fixture.Cache, Device, Now);
        var replacement = fixture.Cache with { LeaseToken = fixture.Lease(Now.AddDays(3)) };

        Assert.Throws<CryptographicException>(() => fixture.Policy.Observe("HTTP 401", fixture.Cache, Device, Now));
        Assert.Throws<CryptographicException>(() =>
            fixture.Policy.Retain(record with { SignedToken = "HTTP 401" }, fixture.Cache, Device, Now));
        Assert.Throws<CryptographicException>(() => fixture.Policy.Retain(record, replacement, Device, Now));
        Assert.Throws<CryptographicException>(() => fixture.Policy.Retain(record, fixture.Cache, "other-device", Now));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly Key key = Key.Create(SignatureAlgorithm.Ed25519);

        public Fixture()
        {
            var options = Options.Create(new LicenseApiOptions
            {
                SigningPublicKey = Convert.ToBase64String(key.PublicKey.Export(KeyBlobFormat.RawPublicKey)),
            });
            var leaseVerifier = new SignedLeaseVerifier(options);
            var lease = Lease(Now.AddDays(2));
            Cache = new ActivationState(lease, Device, Now.AddMinutes(-2), Now.AddMinutes(-2), leaseVerifier.Verify(lease));
            Policy = new PersistedRefreshDenialPolicy(new SignedRefreshDenialVerifier(options, leaseVerifier));
        }

        public ActivationState Cache { get; }
        public PersistedRefreshDenialPolicy Policy { get; }

        public string Denial(long revision = 7, DateTimeOffset? issuedAt = null, string reason = "activation_revoked")
        {
            var issued = issuedAt ?? Now;
            return Sign(new
            {
                v = 1,
                purpose = "desktop_refresh_denial",
                platform = "windows",
                tenant_id = "tenant-1",
                subscription_id = "sub-1",
                license_id = "license-1",
                license_version = 3,
                activation_id = "activation-1",
                device_id = Device,
                lease_sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Cache.LeaseToken))),
                reason,
                authority_revision = revision,
                issued_at = issued.ToUnixTimeSeconds(),
                expires_at = issued.AddMinutes(5).ToUnixTimeSeconds(),
            });
        }

        public string Lease(DateTimeOffset expires) => Sign(new
        {
            v = 1,
            purpose = "offline_lease",
            platform = "windows",
            tenant_id = "tenant-1",
            subscription_id = "sub-1",
            license_id = "license-1",
            license_version = 3,
            activation_id = "activation-1",
            device_id = Device,
            plan_code = "PRO",
            subscription_status = "active",
            issued_at = Now.AddMinutes(-2).ToUnixTimeSeconds(),
            expires_at = expires.ToUnixTimeSeconds(),
        });

        public void Dispose() => key.Dispose();

        private string Sign<T>(T payload)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            return $"v1.{Base64Url(bytes)}.{Base64Url(SignatureAlgorithm.Ed25519.Sign(key, bytes))}";
        }

        private static string Base64Url(byte[] value) =>
            Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
