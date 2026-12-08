using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Licensing;
using NSec.Cryptography;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class BranchAdjustmentAcceptanceVerifierTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1780000000);
    private static readonly string Local = "3ddaa2f7-ecc7-477c-8bdc-f8746e2ac7d7";
    private static readonly string Batch = "01arz3ndektsv4rrffq69g5fav";
    private static readonly string Server = "01ARZ3NDEKTSV4RRFFQ69G5FBV";
    private static readonly string AcceptanceId = new('a', 64);
    private static readonly string Digest = new('F', 64);
    private static readonly string Revision = new('b', 64);
    private static readonly Guid Database = Guid.Parse("7c110134-a523-445a-be31-22b64d49e7de");
    private static readonly BranchAdjustmentAcceptanceExpectation Expected = new(Database, "branch-a",
        "location-a", Batch, $"inventory-adjustment:{Local}:posted", Local, Digest, Revision, Now.AddMinutes(-15));
    private static readonly VerifiedOfflineBranchGrant Grant = new("tenant-a", 42, "activation-a", "device-a",
        Revision, Now.AddMinutes(-20), Now.AddMinutes(-10), ["branch-a"],
        new Dictionary<string, string> { ["location-a"] = "branch-a" }, ["inventory.adjust"]);
    private static readonly VerifiedOfflineBranchGrant CurrentGrant = Grant with
    {
        IssuedAt = Now.AddSeconds(-30), ExpiresAt = Now.AddMinutes(3),
    };
    private static readonly UserSessionSnapshot Session = new("42", "tenant-a", "activation-a", "device-a",
        "Synthetic", "synthetic@example.test", new HashSet<string>(), new HashSet<string> { "inventory.adjust" },
        Now.AddMinutes(-2), Now.AddMinutes(10));

    [Fact]
    public void Verifies_exact_receipt_after_the_historical_offline_grant_has_expired()
    {
        using var key = Key.Create(SignatureAlgorithm.Ed25519);
        var verified = Verifier(key).Verify(Sign(key, Claims()), Expected, Grant, CurrentGrant, Session, Now);

        Assert.Equal(new BranchAdjustmentAcceptanceIdentity(AcceptanceId, Server), verified.Identity);
        Assert.Equal(Database, verified.DatabaseInstanceId);
        Assert.Equal(Batch, verified.ServerProductBatchId);
        Assert.Equal(Local, verified.LocalId);
        Assert.Equal(Digest, verified.OriginalPayloadSha256);

        var refreshed = Claims();
        refreshed["issued_at"] = Now.ToUnixTimeSeconds();
        refreshed["expires_at"] = Now.AddMinutes(4).ToUnixTimeSeconds();
        Assert.Equal(verified.Identity,
            Verifier(key).Verify(Sign(key, refreshed), Expected, Grant, CurrentGrant, Session, Now, verified.Identity).Identity);
        refreshed["server_id"] = "01ARZ3NDEKTSV4RRFFQ69G5FCV";
        Assert.Throws<CryptographicException>(() =>
            Verifier(key).Verify(Sign(key, refreshed), Expected, Grant, CurrentGrant, Session, Now, verified.Identity));
    }

    [Fact]
    public void New_receipt_revision_requires_fresh_current_scope_but_does_not_replace_the_original_staging_scope()
    {
        using var key = Key.Create(SignatureAlgorithm.Ed25519);
        var verifier = Verifier(key);
        var oldReceipt = Sign(key, Claims());
        var original = verifier.Verify(oldReceipt, Expected, Grant, CurrentGrant, Session, Now);
        var newScope = CurrentGrant with { Revision = new string('c', 64) };
        var claims = Claims();
        claims["scope_revision"] = newScope.Revision;
        var newReceipt = Sign(key, claims);

        Assert.Throws<CryptographicException>(() => verifier.Verify(newReceipt, Expected, Grant, CurrentGrant, Session, Now, original.Identity));
        Assert.Throws<CryptographicException>(() => verifier.Verify(oldReceipt, Expected, Grant, newScope, Session, Now, original.Identity));
        Assert.Throws<CryptographicException>(() => verifier.Verify(newReceipt, Expected with { ScopeRevision = newScope.Revision },
            Grant, newScope, Session, Now, original.Identity));
        var refreshed = verifier.Verify(newReceipt, Expected, Grant, newScope, Session, Now, original.Identity);
        Assert.Equal(original.Identity, refreshed.Identity);
        Assert.Equal(newScope.Revision, refreshed.ScopeRevision);
    }

    [Theory]
    [InlineData("location-removed")]
    [InlineData("location-reassigned")]
    [InlineData("branch-removed")]
    [InlineData("role-removed")]
    [InlineData("wrong-device")]
    [InlineData("grant-expired")]
    [InlineData("grant-issued-in-future")]
    [InlineData("grant-issued-for-prior-session")]
    [InlineData("grant-no-longer-fresh")]
    public void A_valid_new_receipt_never_replaces_missing_or_invalid_current_branch_authority(string scenario)
    {
        using var key = Key.Create(SignatureAlgorithm.Ed25519);
        var current = CurrentGrant with { Revision = new string('c', 64) };
        var session = Session;
        switch (scenario)
        {
            case "location-removed": current = current with { LocationBranches = new Dictionary<string, string>() }; break;
            case "location-reassigned": current = current with { LocationBranches = new Dictionary<string, string>
                { ["location-a"] = "branch-b" } }; break;
            case "branch-removed": current = current with { BranchIds = ["branch-b"] }; break;
            case "role-removed": current = current with { Permissions = [] }; break;
            case "wrong-device": current = current with { DeviceId = "other-device" }; break;
            case "grant-expired": current = current with { ExpiresAt = Now }; break;
            case "grant-issued-in-future": current = current with { IssuedAt = Now.AddSeconds(1) }; break;
            case "grant-issued-for-prior-session": current = current with { IssuedAt = Session.IssuedAt.AddSeconds(-1) }; break;
            case "grant-no-longer-fresh":
                current = current with { IssuedAt = Now.AddMinutes(-6) };
                session = session with { IssuedAt = Now.AddMinutes(-7) };
                break;
        }

        var claims = Claims();
        claims["scope_revision"] = current.Revision;
        Assert.Throws<CryptographicException>(() => Verifier(key).Verify(Sign(key, claims), Expected,
            Grant, current, session, Now, new BranchAdjustmentAcceptanceIdentity(AcceptanceId, Server)));
    }

    [Theory]
    [InlineData("v", "1")]
    [InlineData("purpose", "desktop_branch_offline")]
    [InlineData("schema_version", "1")]
    [InlineData("acceptance_id", "INVALID")]
    [InlineData("tenant_id", "other-tenant")]
    [InlineData("user_id", "0042")]
    [InlineData("activation_id", "other-activation")]
    [InlineData("device_id", "other-device")]
    [InlineData("platform", "android")]
    [InlineData("database_instance_id", "00000000-0000-0000-0000-000000000000")]
    [InlineData("database_instance_id", "7c110134a523445abe3122b64d49e7de")]
    [InlineData("branch_id", "other-branch")]
    [InlineData("stock_location_id", "other-location")]
    [InlineData("server_product_batch_id", "01ARZ3NDEKTSV4RRFFQ69G5FAV")]
    [InlineData("server_product_batch_id", "01arz3ndektsv4rrffq69g5fbv")]
    [InlineData("idempotency_key", "missing-original-key")]
    [InlineData("local_id", "7b74dfc0-45ad-486d-8bb0-aaf6a808d061")]
    [InlineData("original_payload_sha256", "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff")]
    [InlineData("scope_revision", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("server_id", "81ARZ3NDEKTSV4RRFFQ69G5FBV")]
    [InlineData("server_id", "01ARz3NDEKTSV4RRFFQ69G5FBV")]
    public void Rejects_malformed_or_mismatched_authenticated_claims(string property, string replacement)
    {
        using var key = Key.Create(SignatureAlgorithm.Ed25519);
        var claims = Claims();
        claims[property] = replacement;
        Assert.Throws<CryptographicException>(() => Verifier(key).Verify(Sign(key, claims), Expected, Grant, CurrentGrant, Session, Now));
    }

    [Fact]
    public void Rejects_unknown_missing_duplicate_alternate_encoding_and_untrusted_signatures()
    {
        using var trusted = Key.Create(SignatureAlgorithm.Ed25519);
        using var other = Key.Create(SignatureAlgorithm.Ed25519);
        var verifier = Verifier(trusted);
        var claims = Claims();
        var original = JsonSerializer.Serialize(claims);
        var duplicate = original[..^1] + ",\"tenant_id\":\"tenant-a\"}";
        var escapedDuplicate = original[..^1] + ",\"tenant\\u005fid\":\"tenant-a\"}";
        var valid = Sign(trusted, claims).Split('.');
        var changedSignature = (valid[2][0] == 'A' ? "B" : "A") + valid[2][1..];
        var invalid = new List<string>
        {
            SignBytes(trusted, Encoding.UTF8.GetBytes(duplicate)),
            SignBytes(trusted, Encoding.UTF8.GetBytes(escapedDuplicate)),
            Sign(other, claims),
            string.Join(".", valid[0], valid[1] + "=", valid[2]),
            string.Join(".", valid[0], valid[1], changedSignature),
            SignBytes(trusted, Encoding.UTF8.GetBytes(original.Replace("\"issued_at\":", "\"unknown\":", StringComparison.Ordinal))),
        };
        // A valid signed JSON document with legal trailing whitespace that
        // goes over the wire cap must not reach the claim verifier.
        invalid.Add(SignBytes(trusted, Encoding.UTF8.GetBytes(original + new string(' ', 6500))));
        claims.Remove("schema_version");
        invalid.Add(Sign(trusted, claims));
        foreach (var evidence in invalid)
            Assert.Throws<CryptographicException>(() => verifier.Verify(evidence, Expected, Grant, CurrentGrant, Session, Now));
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("future")]
    [InlineData("too-long")]
    [InlineData("outlives-session")]
    [InlineData("expired-session")]
    [InlineData("wrong-staged-location")]
    [InlineData("missing-live-permission")]
    [InlineData("queued-outside-grant")]
    public void Receipt_requires_current_trusted_time_and_historical_and_live_authority(string scenario)
    {
        using var key = Key.Create(SignatureAlgorithm.Ed25519);
        var claims = Claims();
        var expected = Expected;
        var grant = Grant;
        var session = Session;
        switch (scenario)
        {
            case "expired": claims["expires_at"] = Now.ToUnixTimeSeconds(); break;
            case "future": claims["issued_at"] = Now.AddSeconds(1).ToUnixTimeSeconds(); break;
            case "too-long": claims["expires_at"] = Now.AddMinutes(5).ToUnixTimeSeconds(); break;
            case "outlives-session": session = Session with { ExpiresAt = Now.AddMinutes(1) }; break;
            case "expired-session": session = Session with { ExpiresAt = Now }; break;
            case "wrong-staged-location":
                grant = Grant with { LocationBranches = new Dictionary<string, string> { ["location-a"] = "another-branch" } };
                break;
            case "missing-live-permission": session = Session with { Permissions = new HashSet<string>() }; break;
            case "queued-outside-grant": expected = Expected with { StagedAt = Grant.ExpiresAt }; break;
        }
        Assert.Throws<CryptographicException>(() => Verifier(key).Verify(Sign(key, claims), expected, grant, CurrentGrant, session, Now));
    }

    private static DesktopBranchAdjustmentAcceptanceVerifier Verifier(Key key) =>
        new(Convert.ToBase64String(key.PublicKey.Export(KeyBlobFormat.RawPublicKey)));

    private static Dictionary<string, object> Claims() => new()
    {
        ["v"] = 1, ["purpose"] = "desktop_branch_adjustment_acceptance", ["schema_version"] = 1,
        ["acceptance_id"] = AcceptanceId, ["tenant_id"] = "tenant-a", ["user_id"] = "42",
        ["activation_id"] = "activation-a", ["device_id"] = "device-a", ["platform"] = "windows",
        ["database_instance_id"] = Database.ToString("D"), ["branch_id"] = "branch-a", ["stock_location_id"] = "location-a",
        ["server_product_batch_id"] = Batch, ["idempotency_key"] = Expected.IdempotencyKey, ["local_id"] = Local,
        ["original_payload_sha256"] = Digest, ["scope_revision"] = Revision, ["server_id"] = Server,
        ["issued_at"] = Now.AddSeconds(-1).ToUnixTimeSeconds(), ["expires_at"] = Now.AddMinutes(3).ToUnixTimeSeconds(),
    };

    private static string Sign(Key key, Dictionary<string, object> claims) =>
        SignBytes(key, JsonSerializer.SerializeToUtf8Bytes(claims));

    private static string SignBytes(Key key, byte[] body) =>
        $"v1.{Encode(body)}.{Encode(SignatureAlgorithm.Ed25519.Sign(key, body))}";

    private static string Encode(byte[] body) =>
        Convert.ToBase64String(body).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
