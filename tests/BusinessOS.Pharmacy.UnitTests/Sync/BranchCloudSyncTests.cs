using System.Net;
using System.Text;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Sync;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Sync;

public sealed class BranchCloudSyncTests
{
    private static readonly string Revision = new('a', 64);
    private static BranchSyncScope Scope(string branch = "branch-a", string? revision = null) =>
        new("tenant-a", "7", "activation-a", branch, revision ?? Revision, ["stock-a"], true);

    [Fact]
    public async Task Pull_sends_real_protocol_header_and_rejects_an_unconfirmed_page()
    {
        using var client = new CloudSyncClient(new CloudSyncOptions("https://darmaltoon.com"), new Handler(req =>
        {
            Assert.Contains(Revision, req.Headers.GetValues("X-Darmaltoon-Branch-Scope"));
            Assert.Contains("cursor=op%2Baque", req.RequestUri!.Query);
            return """{"data":{"stream":"sales","data":[],"next_cursor":"opaque","has_more":false,"scope_revision":"wrong","protocol":"branch_sync_v1"},"server_time":"2026-12-06T12:00:00Z"}""";
        }));
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => client.PullBranchAsync("fixture", Revision, "sales", "op+aque", 20));
    }

    [Fact]
    public async Task Checkpoints_are_scoped_and_stale_page_is_not_applied()
    {
        var scope = Scope();
        Assert.NotEqual(scope.ScopeKey, Scope("branch-b").ScopeKey);
        Assert.NotEqual(scope.ScopeKey, Scope(revision: new('b', 64)).ScopeKey);
        var db = new Store();
        var flow = new BranchCloudSync(new Transport(), db, _ => Task.FromResult<BranchSyncScope?>(scope));
        var page = await flow.PullPageAsync(scope, "synthetic", "sales", 10);
        Assert.Equal("next", db.Cursor);
        Assert.Equal("row-a", Assert.Single(page.Records).ServerId);
        Assert.Equal(1, db.Commits);

        var checks = 0;
        var stale = new BranchCloudSync(new Transport(), db, _ =>
            Task.FromResult<BranchSyncScope?>(++checks == 1 ? scope : Scope("branch-b")));
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => stale.PullPageAsync(scope, "synthetic", "sales", 10));
        Assert.Equal(1, db.Commits);
    }

    [Fact]
    public async Task Old_generation_cannot_apply_a_delayed_page_to_the_same_branch()
    {
        BranchSyncScope NewScope() => new("tenant-a", "7", "activation-a", "branch-a", Revision,
            ["stock-a"], true, Guid.NewGuid());
        var old = NewScope();
        var current = NewScope();
        Assert.Equal(old.ScopeKey, current.ScopeKey);
        var checks = 0;
        var store = new Store();
        var flow = new BranchCloudSync(new Transport(), store, _ =>
            Task.FromResult<BranchSyncScope?>(++checks == 1 ? old : current));
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => flow.PullPageAsync(old, "fixture", "sales", 10));
        Assert.Equal(0, store.Commits);
    }

    [Fact]
    public async Task Pending_sales_preserve_original_keys_and_other_branch_rows()
    {
        var scope = Scope();
        var transport = new Transport();
        var db = new Store();
        var flow = new BranchCloudSync(transport, db, _ => Task.FromResult<BranchSyncScope?>(scope));
        var ok = Sale("a", "stock-a");
        var blocked = Sale("b", "stock-b");
        var reconcile = Sale("c", "stock-a");
        var duplicate = Sale("d", "stock-a");
        Assert.Equal(1, await flow.PushOriginalSalesAsync(scope, "synthetic", [ok, blocked, reconcile, duplicate, duplicate]));
        Assert.Equal(new[] { "a", "c" }, transport.Sent.Select(x => x.IdempotencyKey));
        Assert.Same(ok, Assert.Single(db.Accepted));
    }

    private static CloudSyncOutboxItem Sale(string key, string stock) => new(
        "outbox-" + key, "tenant-a", "7", "sale.completed", key,
        $$"""{"idempotency_key":"{{key}}","stock_location_id":"{{stock}}","cashier_user_id":7}""", 0, DateTimeOffset.UtcNow);

    private sealed class Handler(Func<HttpRequestMessage, string> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(response(request), Encoding.UTF8, "application/json"),
            });
    }

    private sealed class Store : IBranchCloudSyncStore
    {
        public bool CanAcceptOperationalPushes => true;
        public string? Cursor { get; private set; }
        public int Commits { get; private set; }
        public List<CloudSyncOutboxItem> Accepted { get; } = [];
        public Task<string?> ReadCheckpointAsync(BranchSyncScope scope, string stream, CancellationToken ct) => Task.FromResult(Cursor);
        public Task ApplyPageAsync(BranchSyncScope scope, string stream, string? expectedCursor, string? nextCursor,
            IReadOnlyList<CloudSyncRemoteRecord> records, CancellationToken ct)
        {
            Assert.Equal(Cursor, expectedCursor);
            Cursor = nextCursor;
            Commits++;
            return Task.CompletedTask;
        }

        public Task AcceptOriginalAsync(BranchSyncScope scope, CloudSyncOutboxItem row,
            string? serverId, DateTimeOffset? serverUpdatedAt, CancellationToken ct)
        {
            Accepted.Add(row);
            return Task.CompletedTask;
        }
    }

    private sealed class Transport : IBranchCloudSyncTransport
    {
        public IReadOnlyList<CloudSyncOutboxItem> Sent { get; private set; } = [];
        public Task<CloudSyncPullPage> PullBranchAsync(string token, string revision, string stream,
            string? cursor, int limit, CancellationToken ct) =>
            Task.FromResult(new CloudSyncPullPage(stream,
                [new("row-a", """{"id":"row-a","stock_location_id":"stock-a"}""", null),
                 new("row-b", """{"id":"row-b","stock_location_id":"stock-b"}""", null)],
                "next", false, DateTimeOffset.UtcNow));

        public Task<IReadOnlyList<CloudSyncPushAcknowledgement>> PushBranchAsync(string token, string revision,
            IReadOnlyList<CloudSyncOutboxItem> events, CancellationToken ct)
        {
            Sent = events;
            return Task.FromResult<IReadOnlyList<CloudSyncPushAcknowledgement>>(
                [new("a", "accepted", null, null, false, "sale-a", null),
                 new("c", "rejected", "branch_location_denied", null, true, null, null) { RequiresReconciliation = true }]);
        }
    }
}
