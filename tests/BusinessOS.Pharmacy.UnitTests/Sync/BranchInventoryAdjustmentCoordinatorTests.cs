using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Sync;
using NSec.Cryptography;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Sync;

public sealed class BranchInventoryAdjustmentCoordinatorTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1780000000);
    private static readonly string Local = "3ddaa2f7-ecc7-477c-8bdc-f8746e2ac7d7";
    private static readonly string Batch = "01arz3ndektsv4rrffq69g5fav";
    private static readonly string Server = "01ARZ3NDEKTSV4RRFFQ69G5FBV";
    private static readonly string AcceptanceId = new('a', 64);
    private static readonly string StagedPayload = JsonSerializer.Serialize(new
    {
        local_id = Local, idempotency_key = $"inventory-adjustment:{Local}:posted",
        branch_id = "branch-a", stock_location_id = "location-a",
        medicine_code = "local-hint-only", batch_number = "local-number-only",
        quantity_delta = "-2.0000", reason_code = "damage", reason = "Synthetic"
    });
    private static readonly string Digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(StagedPayload)));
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
    public async Task Branch_dispatch_requires_original_historical_evidence_and_exact_mapping()
    {
        using var key = Key.Create(SignatureAlgorithm.Ed25519);
        var f = new Fixture(key);
        var queue = new BranchInventoryAdjustmentCoordinator(f, f, Verifier(key));
        f.Pending = null;
        Assert.Equal(BranchInventoryAdjustmentResult.UnsupportedPending, await queue.ProcessAsync(Expected.IdempotencyKey));
        f.Pending = Pending() with { OriginalPayload = StagedPayload + " " };
        Assert.Equal(BranchInventoryAdjustmentResult.UnsupportedPending, await queue.ProcessAsync(Expected.IdempotencyKey));
        f.Pending = Pending();
        f.Mapping = f.Mapping! with { TenantId = "tenant-b" };
        Assert.Equal(BranchInventoryAdjustmentResult.UnsupportedPending, await queue.ProcessAsync(Expected.IdempotencyKey));
        Assert.Equal(0, f.Sends);
        Assert.Equal(0, f.Commits);
    }

    [Fact]
    public async Task Branch_dispatch_authenticates_fresh_scope_and_receipt_without_transmitting_local_hints()
    {
        using var key = Key.Create(SignatureAlgorithm.Ed25519);
        var f = new Fixture(key);
        var queue = new BranchInventoryAdjustmentCoordinator(f, f, Verifier(key));
        Assert.True(Grant.ExpiresAt < Now);
        Assert.Equal(BranchInventoryAdjustmentResult.Acknowledged, await queue.ProcessAsync(Expected.IdempotencyKey));
        var request = Assert.IsType<BranchInventoryAdjustmentDispatch>(f.Request);
        Assert.Equal(Batch, request.ServerProductBatchId);
        Assert.Equal(Digest, request.OriginalPayloadSha256);
        Assert.Equal(1, f.Commits);
        using var payload = JsonDocument.Parse(request.PayloadJson);
        Assert.False(payload.RootElement.TryGetProperty("medicine_code", out _));
        Assert.False(payload.RootElement.TryGetProperty("batch_number", out _));
        Assert.Equal("branch_inventory_adjustment_v1", payload.RootElement.GetProperty("protocol").GetString());
        Assert.Equal(Expected.IdempotencyKey, payload.RootElement.GetProperty("idempotency_key").GetString());
    }

    [Fact]
    public async Task Branch_scope_change_after_network_start_blocks_ack_without_changing_the_key()
    {
        using var key = Key.Create(SignatureAlgorithm.Ed25519);
        var f = new Fixture(key);
        var queue = new BranchInventoryAdjustmentCoordinator(f, f, Verifier(key));
        f.AfterSend = () => f.Context = f.Context with { AccessStamp = Guid.NewGuid() };
        Assert.Equal(BranchInventoryAdjustmentResult.Deferred, await queue.ProcessAsync(Expected.IdempotencyKey));
        Assert.Equal(1, f.Sends);
        Assert.Equal(0, f.Commits);
        Assert.Equal(Expected.IdempotencyKey, f.Pending?.IdempotencyKey);
        f.AfterSend = null;
        f.Response = f.Response with { AcceptanceId = new string('d', 64) };
        Assert.Equal(BranchInventoryAdjustmentResult.Deferred, await queue.ProcessAsync(Expected.IdempotencyKey));
        Assert.Equal(0, f.Commits);
    }

    [Fact]
    public async Task Branch_stale_permission_or_changed_revision_cannot_dispatch_unacknowledged_work()
    {
        using var key = Key.Create(SignatureAlgorithm.Ed25519);
        var f = new Fixture(key);
        var queue = new BranchInventoryAdjustmentCoordinator(f, f, Verifier(key));
        f.Context = f.Context with { FreshGrant = CurrentGrant with { Permissions = [] } };
        Assert.Equal(BranchInventoryAdjustmentResult.Deferred, await queue.ProcessAsync(Expected.IdempotencyKey));
        f.Context = f.Context with { FreshGrant = CurrentGrant with { Revision = new string('c', 64) } };
        Assert.Equal(BranchInventoryAdjustmentResult.Deferred, await queue.ProcessAsync(Expected.IdempotencyKey));
        Assert.Equal(0, f.Sends);
    }

    private static BranchInventoryHistoricalAdjustment Pending() => new("tenant-a", "42", "activation-a", "device-a",
        Database, "branch-a", "location-a", Expected.IdempotencyKey, StagedPayload, Digest, Revision, Expected.StagedAt, Grant);

    private sealed class Fixture(Key key) : IBranchInventoryAdjustmentBridge, IBranchInventoryAdjustmentAuthority
    {
        public BranchInventoryHistoricalAdjustment? Pending { get; set; } = BranchInventoryAdjustmentCoordinatorTests.Pending();
        public BranchInventoryAdjustmentBatchMapping? Mapping { get; set; } =
            new("tenant-a", Database, "branch-a", "location-a", Expected.IdempotencyKey, Digest, Batch);
        public BranchInventoryAdjustmentOnlineContext Context { get; set; } = new(Database, Guid.NewGuid(), Session, CurrentGrant, Now);
        public BranchInventoryAdjustmentTransportResult Response { get; set; } =
            new(Local, Expected.IdempotencyKey, AcceptanceId, Server, Sign(key, Claims()));
        public Action? AfterSend { get; set; }
        public BranchInventoryAdjustmentDispatch? Request { get; private set; }
        public int Sends { get; private set; }
        public int Commits { get; private set; }
        private bool _inAuthority;

        public T WithCurrent<T>(Func<BranchInventoryAdjustmentOnlineContext, T> callback)
        {
            Assert.False(_inAuthority);
            _inAuthority = true;
            try { return callback(Context); }
            finally { _inAuthority = false; }
        }

        public BranchInventoryHistoricalAdjustment? ReadProtectedHistoricalAdjustment(string idempotencyKey) => Pending;
        public BranchInventoryAdjustmentBatchMapping? ResolveExactBatch(BranchInventoryHistoricalAdjustment pending) => Mapping;

        public Task<BranchInventoryAdjustmentTransportResult?> BeginAuthenticatedSend(
            BranchInventoryAdjustmentOnlineContext context, BranchInventoryAdjustmentDispatch request, CancellationToken ct)
        {
            Assert.True(_inAuthority);
            Sends++;
            Request = request;
            AfterSend?.Invoke();
            return Task.FromResult<BranchInventoryAdjustmentTransportResult?>(Response);
        }

        public Task<BranchInventoryAdjustmentResult> CommitVerifiedAsync(BranchInventoryAdjustmentOnlineContext context,
            BranchInventoryHistoricalAdjustment original, VerifiedBranchAdjustmentAcceptance accepted,
            string receipt, CancellationToken ct)
        {
            Assert.True(_inAuthority);
            Assert.Equal(Pending, original);
            Assert.Equal(AcceptanceId, accepted.Identity.AcceptanceId);
            Commits++;
            return Task.FromResult(BranchInventoryAdjustmentResult.Acknowledged);
        }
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
