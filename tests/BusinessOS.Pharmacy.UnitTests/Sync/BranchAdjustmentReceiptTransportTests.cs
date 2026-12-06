using System.Net;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Sync;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Sync;

public sealed class BranchAdjustmentReceiptTransportTests
{
    private static readonly string Revision = new('a', 64);
    private const string LocalId = "cb6ce6a4-d046-46d2-8e0f-d8fbd205e757";
    private const string ServerId = "01arz3ndektsv4rrffq69g5fav";
    private const string Key = "original-key";
    private const string AcceptanceId = "synthetic-acceptance-id";

    [Theory]
    [InlineData("valid")]
    [InlineData("size-limit")]
    [InlineData("size-exceeded")]
    [InlineData("missing-server")]
    [InlineData("missing-local")]
    [InlineData("wrong-local")]
    [InlineData("wrong-key")]
    [InlineData("wrong-aggregate")]
    [InlineData("missing-acceptance-id")]
    [InlineData("missing-receipt")]
    [InlineData("malformed-receipt")]
    [InlineData("duplicate-receipt-property")]
    [InlineData("duplicate-result")]
    [InlineData("missing-result")]
    [InlineData("rejected-receipt")]
    [InlineData("rejected-without-receipt")]
    public async Task Branch_adjustment_accepted_result_requires_one_exact_scoped_receipt(string sample)
    {
        var body = new Dictionary<string, object?>
        {
            ["local_id"] = LocalId, ["server_id"] = ServerId, ["idempotency_key"] = Key,
            ["status"] = "accepted", ["aggregate_type"] = "inventory_adjustment", ["acceptance_id"] = AcceptanceId,
            ["acceptance_receipt"] = "opaque.fixture.token", ["retryable"] = false,
        };
        switch (sample)
        {
            case "size-limit": body["acceptance_receipt"] = new string('a', 8192); break;
            case "size-exceeded": body["acceptance_receipt"] = new string('a', 8193); break;
            case "missing-server": body.Remove("server_id"); break;
            case "missing-local": body.Remove("local_id"); break;
            case "wrong-local": body["local_id"] = "wrong"; break;
            case "wrong-key": body["idempotency_key"] = "wrong"; break;
            case "wrong-aggregate": body["aggregate_type"] = "sale"; break;
            case "missing-acceptance-id": body.Remove("acceptance_id"); break;
            case "missing-receipt": body.Remove("acceptance_receipt"); break;
            case "malformed-receipt": body["acceptance_receipt"] = new[] { "unsafe" }; break;
            case "duplicate-receipt-property": body["ACCEPTANCE_RECEIPT"] = "second"; break;
            case "rejected-receipt": body["status"] = "rejected"; break;
            case "rejected-without-receipt":
                body["status"] = "rejected"; body["requires_reconciliation"] = true;
                body.Remove("acceptance_receipt"); body.Remove("acceptance_id"); break;
        }
        Dictionary<string, object?>[] rows = sample == "missing-result" ? [] : sample == "duplicate-result" ? new[] { body, body } : new[] { body };
        using var client = Client(request =>
        {
            Assert.Equal(Revision, Assert.Single(request.Headers.GetValues("X-Darmaltoon-Branch-Scope")));
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            return JsonSerializer.Serialize(new { data = new { results = rows } });
        });

        if (sample is "valid" or "size-limit")
        {
            var row = Assert.Single(await client.PushBranchAsync("fixture", Revision, [Adjustment()]));
            var receipt = Assert.IsType<CloudSyncBranchAdjustmentReceipt>(row.BranchAdjustmentReceipt);
            Assert.Equal(LocalId, receipt.LocalId);
            Assert.Equal(ServerId, receipt.ServerId);
            Assert.Equal(Key, receipt.IdempotencyKey);
            Assert.Equal(AcceptanceId, receipt.AcceptanceId);
            Assert.Equal(body["acceptance_receipt"], receipt.AcceptanceReceipt);
        }
        else if (sample == "rejected-without-receipt")
        {
            var row = Assert.Single(await client.PushBranchAsync("fixture", Revision, [Adjustment()]));
            Assert.Null(row.BranchAdjustmentReceipt);
            Assert.True(row.RequiresReconciliation);
        }
        else
            await Assert.ThrowsAsync<CloudSyncTransportException>(() => client.PushBranchAsync("fixture", Revision, [Adjustment()]));
    }

    [Fact]
    public async Task Legacy_cannot_send_the_scoped_adjustment_and_ignores_receipt_metadata_for_ordinary_events()
    {
        var sends = 0;
        using var client = Client(req =>
        {
            sends++;
            Assert.False(req.Headers.Contains("X-Darmaltoon-Branch-Scope"));
            return """{"data":{"results":[{"idempotency_key":"original-key","status":"accepted","server_id":"legacy","acceptance_receipt":"unexpected"}]}}""";
        });
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => client.PushAsync("fixture", [Adjustment()]));
        Assert.Equal(0, sends);
        var legacy = Adjustment() with { PayloadJson = """{"idempotency_key":"original-key","stock_location_id":"legacy"}""" };
        var ack = Assert.Single(await client.PushAsync("fixture", [legacy]));
        Assert.Equal("legacy", ack.ServerId);
        Assert.Null(ack.BranchAdjustmentReceipt);
        Assert.Equal(1, sends);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Branch_sale_preserves_acknowledgement_but_cannot_receive_adjustment_receipt(bool injectReceipt)
    {
        var row = new Dictionary<string, object?> { ["idempotency_key"] = Key, ["status"] = "accepted", ["server_id"] = ServerId };
        if (injectReceipt) row["acceptance_id"] = AcceptanceId;
        using var client = Client(_ => JsonSerializer.Serialize(new { data = new { results = new[] { row } } }));
        var sale = Adjustment() with { EventType = "sale.completed" };
        if (injectReceipt)
            await Assert.ThrowsAsync<CloudSyncTransportException>(() => client.PushBranchAsync("fixture", Revision, [sale]));
        else
        {
            var ack = Assert.Single(await client.PushBranchAsync("fixture", Revision, [sale]));
            Assert.Equal(ServerId, ack.ServerId);
            Assert.Null(ack.BranchAdjustmentReceipt);
        }
    }

    [Fact]
    public async Task Oversized_stream_without_content_length_is_rejected_before_json_parsing()
    {
        const int limit = 256 * 1024;
        // Deliberately invalid JSON, so an exception from JSON parsing is distinguishable.
        using var stream = new UnknownLengthStream(Enumerable.Repeat((byte)'!', limit + 4096).ToArray());
        using var client = new CloudSyncClient(new CloudSyncOptions("https://darmaltoon.com"), new StreamingHandler(stream));

        var error = await Assert.ThrowsAsync<CloudSyncTransportException>(() =>
            client.PushBranchAsync("fixture", Revision, [Adjustment()]));
        Assert.False(error.Retryable);
        Assert.Null(error.InnerException);
        Assert.Contains("response size limit", error.Message);
        Assert.Equal(limit + 1, stream.BytesRead);
    }

    private sealed class UnknownLengthStream(byte[] bytes) : MemoryStream(bytes)
    {
        public int BytesRead { get; private set; }
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = base.Read(buffer.Span);
            BytesRead += read;
            return ValueTask.FromResult(read);
        }
    }

    private sealed class StreamingHandler(Stream stream) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var content = new StreamContent(stream);
            Assert.Null(content.Headers.ContentLength);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("wrong-id")]
    [InlineData("wrong-revision")]
    [InlineData("wrong-location")]
    [InlineData("extra-field")]
    [InlineData("duplicate-id")]
    [InlineData("oversize")]
    public async Task Branch_batch_identity_is_exact_minimal_and_authenticated(string scenario)
    {
        const string branch = "01arz3ndektsv4rrffq69g5faw";
        const string location = "01arz3ndektsv4rrffq69g5fax";
        var scope = new BranchSyncScope("tenant", "7", "activation", branch, Revision, [location], false);
        var row = new Dictionary<string, object?>
        {
            ["protocol"] = "desktop_branch_batch_identity_v1", ["scope_revision"] = Revision,
            ["branch_id"] = branch, ["stock_location_id"] = location, ["id"] = ServerId,
        };
        if (scenario == "wrong-id") row["id"] = ServerId.ToUpperInvariant();
        if (scenario == "wrong-revision") row["scope_revision"] = new string('f', 64);
        if (scenario == "wrong-location") row["stock_location_id"] = branch;
        if (scenario == "extra-field") row["quantity"] = 4;
        var response = JsonSerializer.Serialize(new { data = row });
        if (scenario == "duplicate-id") response = response.Insert(response.Length - 2, ",\"id\":\"" + ServerId + "\"");
        if (scenario == "oversize") response += new string(' ', 4096);
        using var client = Client(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"/api/v1/desktop/branches/{branch}/locations/{location}/inventory-batches/{ServerId}/identity",
                request.RequestUri!.AbsolutePath);
            Assert.Equal("fixture", request.Headers.Authorization!.Parameter);
            Assert.Equal(Revision, Assert.Single(request.Headers.GetValues("X-Darmaltoon-Branch-Scope")));
            return response;
        });
        if (scenario == "valid")
            Assert.Equal(new BranchServerBatchIdentity(Revision, branch, location, ServerId),
                await client.ReadBranchBatchIdentityAsync("fixture", scope, location, ServerId));
        else if (scenario == "oversize")
            await Assert.ThrowsAsync<CloudSyncTransportException>(() => client.ReadBranchBatchIdentityAsync("fixture", scope, location, ServerId));
        else
            await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => client.ReadBranchBatchIdentityAsync("fixture", scope, location, ServerId));

        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => client.ReadBranchBatchIdentityAsync("fixture", scope, branch, ServerId));
    }

    private static CloudSyncOutboxItem Adjustment() => new("outbox", "tenant", "7", "inventory.adjusted", Key,
        JsonSerializer.Serialize(new { protocol = "branch_inventory_adjustment_v1", local_id = LocalId, idempotency_key = Key }),
        0, DateTimeOffset.UtcNow);

    private static CloudSyncClient Client(Func<HttpRequestMessage, string> response) =>
        new(new CloudSyncOptions("https://darmaltoon.com"), new Handler(response));

    private sealed class Handler(Func<HttpRequestMessage, string> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response(request), Encoding.UTF8, "application/json")
            });
    }
}
