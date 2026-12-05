using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Licensing;
using Microsoft.Extensions.Options;
using NSec.Cryptography;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class SignedRefreshDenialVerifierTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_796_000_000);
    private const string Device = "55555555-5555-4555-8555-555555555555";

    [Fact]
    public void AcceptsSignedDenialOnlyForExactPreviouslyVerifiedLease()
    {
        using var fixture = new Fixture();
        var proof = fixture.Verifier.Verify(fixture.SignClaims(), fixture.Cache, Device, Now);

        Assert.Equal("activation_revoked", proof.Reason);
        Assert.Equal(7, proof.AuthorityRevision);
        Assert.Equal(fixture.Claims["lease_sha256"], proof.LeaseSha256);
        Assert.Equal(Now.AddMinutes(5), proof.ExpiresAt);
    }

    [Fact]
    public void AcceptsSharedVectorEmittedByPhpSigner()
    {
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "desktop-refresh-denial.v1.json");
        using var fixture = JsonDocument.Parse(File.ReadAllText(fixturePath));
        var root = fixture.RootElement;
        var now = DateTimeOffset.FromUnixTimeSeconds(root.GetProperty("now").GetInt64());
        var lease = root.GetProperty("lease").GetString()!;
        var denial = root.GetProperty("denial").GetString()!;
        var device = root.GetProperty("lease_claims").GetProperty("device_id").GetString()!;
        var options = Options.Create(new LicenseApiOptions
        {
            SigningPublicKey = root.GetProperty("public_key").GetString()!,
        });
        var leaseVerifier = new SignedLeaseVerifier(options);
        var cache = new ActivationState(lease, device, now.AddMinutes(-2), now.AddMinutes(-2), leaseVerifier.Verify(lease));

        var evidence = new SignedRefreshDenialVerifier(options, leaseVerifier).Verify(denial, cache, device, now);

        Assert.Equal("activation_revoked", evidence.Reason);
        Assert.Equal(3, evidence.AuthorityRevision);
        Assert.Equal(now.AddMinutes(15), evidence.ExpiresAt);
    }

    [Theory]
    [InlineData("purpose", "offline_lease")]
    [InlineData("platform", "android")]
    [InlineData("tenant_id", "other")]
    [InlineData("subscription_id", "other")]
    [InlineData("license_id", "other")]
    [InlineData("activation_id", "other")]
    [InlineData("device_id", "other")]
    [InlineData("lease_sha256", "not-a-digest")]
    [InlineData("reason", "transient_service_unavailable")]
    public void RejectsValidSignatureWithWrongScopeOrPurpose(string field, string value)
    {
        using var fixture = new Fixture();
        fixture.Claims[field] = value;

        Assert.Throws<CryptographicException>(() => fixture.Verifier.Verify(fixture.SignClaims(), fixture.Cache, Device, Now));
    }

    [Fact]
    public void DoesNotAllowOtherTokenPurposesOrFutureAndExpiredEvidence()
    {
        using var fixture = new Fixture();
        Assert.Throws<CryptographicException>(() => fixture.Verifier.Verify(fixture.Cache.LeaseToken, fixture.Cache, Device, Now));
        Assert.Throws<CryptographicException>(() => fixture.Verifier.Verify(fixture.SignClaims(), fixture.Cache, Device, Now.AddMinutes(5)));
        Assert.Throws<CryptographicException>(() => fixture.Verifier.Verify(fixture.SignClaims(), fixture.Cache, Device, Now.AddMinutes(-1)));
        fixture.Claims["authority_revision"] = 0;
        Assert.Throws<CryptographicException>(() => fixture.Verifier.Verify(fixture.SignClaims(), fixture.Cache, Device, Now));
    }

    [Fact]
    public void RejectsAnotherLeaseForSameActivationAndAnotherInstallation()
    {
        using var fixture = new Fixture();
        var newLease = fixture.Cache with { LeaseToken = fixture.CreateLease(Now.AddHours(1)) };
        Assert.Throws<CryptographicException>(() => fixture.Verifier.Verify(fixture.SignClaims(), newLease, Device, Now));
        Assert.Throws<CryptographicException>(() => fixture.Verifier.Verify(fixture.SignClaims(), fixture.Cache, "other-device", Now));
    }

    [Fact]
    public void RejectsDuplicateKeysAndUntrustedSignatures()
    {
        using var fixture = new Fixture();
        using var other = new Fixture();
        Assert.Throws<CryptographicException>(() => fixture.Verifier.Verify(other.SignClaims(), fixture.Cache, Device, Now));
        var json = JsonSerializer.Serialize(fixture.Claims);
        var duplicate = fixture.Sign(Encoding.UTF8.GetBytes(json[..^1] + ",\"tenant_id\":\"tenant-1\"}"));
        Assert.Throws<CryptographicException>(() => fixture.Verifier.Verify(duplicate, fixture.Cache, Device, Now));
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
            var lease = CreateLease(Now.AddHours(-1));
            Cache = new ActivationState(lease, Device, Now.AddHours(-2), Now.AddHours(-2), leaseVerifier.Verify(lease));
            Verifier = new SignedRefreshDenialVerifier(options, leaseVerifier);
            Claims = new Dictionary<string, object>
            {
                ["v"] = 1,
                ["purpose"] = "desktop_refresh_denial",
                ["platform"] = "windows",
                ["tenant_id"] = "tenant-1",
                ["subscription_id"] = "sub-1",
                ["license_id"] = "license-1",
                ["license_version"] = 3,
                ["activation_id"] = "activation-1",
                ["device_id"] = Device,
                ["lease_sha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lease))),
                ["reason"] = "activation_revoked",
                ["authority_revision"] = 7,
                ["issued_at"] = Now.ToUnixTimeSeconds(),
                ["expires_at"] = Now.AddMinutes(5).ToUnixTimeSeconds(),
            };
        }

        public ActivationState Cache { get; }
        public SignedRefreshDenialVerifier Verifier { get; }
        public Dictionary<string, object> Claims { get; }

        public string CreateLease(DateTimeOffset endsAt) => Sign(JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = 1,
            purpose = "offline_lease",
            tenant_id = "tenant-1",
            subscription_id = "sub-1",
            license_id = "license-1",
            license_version = 3,
            activation_id = "activation-1",
            device_id = Device,
            platform = "windows",
            plan_code = "PRO",
            subscription_status = "active",
            issued_at = Now.AddHours(-2).ToUnixTimeSeconds(),
            expires_at = endsAt.ToUnixTimeSeconds(),
        }));

        public string SignClaims() => Sign(JsonSerializer.SerializeToUtf8Bytes(Claims));

        public string Sign(byte[] bytes) =>
            $"v1.{Base64Url(bytes)}.{Base64Url(SignatureAlgorithm.Ed25519.Sign(key, bytes))}";

        public void Dispose() => key.Dispose();

        private static string Base64Url(byte[] value) =>
            Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
