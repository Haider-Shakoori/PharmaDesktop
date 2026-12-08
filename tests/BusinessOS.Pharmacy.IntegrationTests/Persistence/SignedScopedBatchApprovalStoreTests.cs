using NSec.Cryptography;
using BusinessOS.Pharmacy.Licensing;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Persistence.Branches;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class SignedScopedBatchApprovalStoreTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("renewed")]
    [InlineData("same-expiry-renewal")]
    [InlineData("renewal-remap")]
    [InlineData("revoked")]
    [InlineData("expired")]
    [InlineData("device")]
    [InlineData("actor")]
    [InlineData("activation")]
    [InlineData("database")]
    [InlineData("revision")]
    [InlineData("tampered")]
    [InlineData("wrong-key")]
    [InlineData("content")]
    [InlineData("default-off")]
    public void Durable_approval_is_independently_verified_on_every_use(string scenario)
    {
        var dir = Directory.CreateTempSubdirectory("branch-approval-");
        try
        {
            using var signer = Key.Create(SignatureAlgorithm.Ed25519);
            var cs = new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(dir.FullName, "approvals.sqlite"), Pooling = false }.ToString();
            var now = new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);
            var grant = new BranchStockMetadataGrant(new BranchSyncScope("tenant", "actor", "activation", "branch",
                new string('a', 64), ["location"], false), Guid.NewGuid(), Guid.NewGuid());
            var mapping = new BranchProductBatchMapping(new("tenant", grant.DatabaseInstanceId, "branch", "location", "local"),
                "01arz3ndektsv4rrffq69g5fav", "audit");
            var evidence = new BranchProductBatchEvidence(BranchProductBatchEvidenceKind.VerifiedOriginalLineage, "backend", "audit");
            var ticket = new ScopedBatchOriginTicket(mapping, evidence, "server-med", "local-med", new string('B', 64), "opaque");
            var approval = new SignedScopedBatchApproval("desktop_scoped_batch_approval_v1", "audit", "actor", "activation",
                "device", grant.Scope.Revision, now, now.AddMinutes(5), ticket, new string('C', 64));
            var authority = new Authority(grant, new("device", now, new HashSet<string> { "audit" }));
            var verifier = new DesktopBatchApprovalSignatureVerifier(Convert.ToBase64String(signer.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
            var store = new SignedScopedBatchApprovalStore(cs, verifier, authority, enabled: true);
            var payload = JsonSerializer.Serialize(approval);
            var signature = Convert.ToBase64String(SignatureAlgorithm.Ed25519.Sign(signer, Encoding.UTF8.GetBytes(payload)));
            var token = "v1." + Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)).TrimEnd('=').Replace('+', '-').Replace('/', '_') +
                "." + signature.TrimEnd('=').Replace('+', '-').Replace('/', '_');
            store.SaveToken(grant, token);
            store.Save(grant, payload, signature);
            if (scenario is "renewed" or "renewal-remap" or "same-expiry-renewal")
            {
                authority.Context = authority.Context with { TrustedNow = now.AddMinutes(4) };
                var renewed = approval with { IssuedAt = now.AddMinutes(4), ExpiresAt = scenario == "same-expiry-renewal" ? now.AddMinutes(5) : now.AddMinutes(9) };
                if (scenario == "renewal-remap") renewed = renewed with { Ticket = ticket with { LocalMedicineId = "different" } };
                var nextPayload = JsonSerializer.Serialize(renewed);
                var nextSignature = Convert.ToBase64String(SignatureAlgorithm.Ed25519.Sign(signer, Encoding.UTF8.GetBytes(nextPayload)));
                if (scenario == "renewal-remap")
                {
                    Assert.Throws<UnauthorizedAccessException>(() => store.Save(grant, nextPayload, nextSignature));
                    Assert.Equal(ticket, store.ReadAuthorized(grant, mapping.ServerProductBatchId));
                    return;
                }
                store.Save(grant, nextPayload, nextSignature);
                Assert.Throws<UnauthorizedAccessException>(() => store.Save(grant, payload, signature));
                authority.Context = authority.Context with { TrustedNow = scenario == "same-expiry-renewal" ? now.AddMinutes(4).AddSeconds(1) : now.AddMinutes(6) };
            }

            // A new instance must verify durable bytes, not use the previously accepted object.
            if (scenario == "revoked") authority.Context = authority.Context with { ActiveSourceRecords = new HashSet<string>() };
            if (scenario == "expired") authority.Context = authority.Context with { TrustedNow = now.AddMinutes(5) };
            if (scenario == "device") authority.Context = authority.Context with { DeviceId = "other" };
            if (scenario == "actor") grant = grant with { Scope = new("tenant", "other", "activation", "branch", new string('a', 64), ["location"], false) };
            if (scenario == "activation") grant = grant with { Scope = new("tenant", "actor", "other", "branch", new string('a', 64), ["location"], false) };
            if (scenario == "database") grant = grant with { DatabaseInstanceId = Guid.NewGuid() };
            if (scenario == "revision") grant = grant with { Scope = new("tenant", "actor", "activation", "branch", new string('b', 64), ["location"], false) };
            if (scenario == "wrong-key") { using var other = Key.Create(SignatureAlgorithm.Ed25519); verifier = new DesktopBatchApprovalSignatureVerifier(Convert.ToBase64String(other.PublicKey.Export(KeyBlobFormat.RawPublicKey))); }
            if (scenario == "tampered")
            {
                using var db = new SqliteConnection(cs);
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "UPDATE scoped_batch_approvals SET payload=replace(payload,'local-med','changed-med')";
                command.ExecuteNonQuery();
            }
            store = new(cs, verifier, authority, enabled: scenario != "default-off");
            if (scenario is "valid" or "renewed" or "same-expiry-renewal")
            {
                Assert.Equal(ticket, store.ReadAuthorized(grant, mapping.ServerProductBatchId));
                store.DemandVerifiedOrigin(grant, mapping, evidence, new string('C', 64));
            }
            else if (scenario == "default-off") Assert.Null(store.ReadAuthorized(grant, mapping.ServerProductBatchId));
            else if (scenario == "content") Assert.Throws<UnauthorizedAccessException>(() =>
                store.DemandVerifiedOrigin(grant, mapping, evidence, new string('D', 64)));
            else Assert.Throws<UnauthorizedAccessException>(() => store.ReadAuthorized(grant, mapping.ServerProductBatchId));
        }
        finally { dir.Delete(true); }
    }

    private sealed class Authority(BranchStockMetadataGrant expected, ScopedBatchApprovalContext current) : IScopedBatchApprovalAuthority
    {
        public ScopedBatchApprovalContext Context { get; set; } = current;
        public T WithCurrent<T>(BranchStockMetadataGrant grant, Func<ScopedBatchApprovalContext, T> consume)
        {
            if (grant != expected) throw new UnauthorizedAccessException();
            return consume(Context);
        }
    }
}
