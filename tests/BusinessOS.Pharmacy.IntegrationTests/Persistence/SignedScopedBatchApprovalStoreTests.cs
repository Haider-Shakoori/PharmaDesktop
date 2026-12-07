using System.Security.Cryptography;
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
            using var signer = RSA.Create(2048);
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
            var pem = signer.ExportSubjectPublicKeyInfoPem();
            var store = new SignedScopedBatchApprovalStore(cs, pem, authority, enabled: true);
            var payload = JsonSerializer.Serialize(approval);
            var signature = Convert.ToBase64String(signer.SignData(Encoding.UTF8.GetBytes(payload),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            store.Save(grant, payload, signature);
            store.Save(grant, payload, signature);
            if (scenario is "renewed" or "renewal-remap")
            {
                authority.Context = authority.Context with { TrustedNow = now.AddMinutes(4) };
                var renewed = approval with { IssuedAt = now.AddMinutes(4), ExpiresAt = now.AddMinutes(9) };
                if (scenario == "renewal-remap") renewed = renewed with { Ticket = ticket with { LocalMedicineId = "different" } };
                var nextPayload = JsonSerializer.Serialize(renewed);
                var nextSignature = Convert.ToBase64String(signer.SignData(Encoding.UTF8.GetBytes(nextPayload),
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
                if (scenario == "renewal-remap")
                {
                    Assert.Throws<UnauthorizedAccessException>(() => store.Save(grant, nextPayload, nextSignature));
                    Assert.Equal(ticket, store.ReadAuthorized(grant, mapping.ServerProductBatchId));
                    return;
                }
                store.Save(grant, nextPayload, nextSignature);
                Assert.Throws<UnauthorizedAccessException>(() => store.Save(grant, payload, signature));
                authority.Context = authority.Context with { TrustedNow = now.AddMinutes(6) };
            }

            // A new instance must verify durable bytes, not use the previously accepted object.
            if (scenario == "revoked") authority.Context = authority.Context with { ActiveSourceRecords = new HashSet<string>() };
            if (scenario == "expired") authority.Context = authority.Context with { TrustedNow = now.AddMinutes(5) };
            if (scenario == "device") authority.Context = authority.Context with { DeviceId = "other" };
            if (scenario == "actor") grant = grant with { Scope = new("tenant", "other", "activation", "branch", new string('a', 64), ["location"], false) };
            if (scenario == "activation") grant = grant with { Scope = new("tenant", "actor", "other", "branch", new string('a', 64), ["location"], false) };
            if (scenario == "database") grant = grant with { DatabaseInstanceId = Guid.NewGuid() };
            if (scenario == "revision") grant = grant with { Scope = new("tenant", "actor", "activation", "branch", new string('b', 64), ["location"], false) };
            if (scenario == "wrong-key") { using var other = RSA.Create(2048); pem = other.ExportSubjectPublicKeyInfoPem(); }
            if (scenario == "tampered")
            {
                using var db = new SqliteConnection(cs);
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "UPDATE scoped_batch_approvals SET payload=replace(payload,'local-med','changed-med')";
                command.ExecuteNonQuery();
            }
            store = new(cs, pem, authority, enabled: scenario != "default-off");
            if (scenario is "valid" or "renewed")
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
