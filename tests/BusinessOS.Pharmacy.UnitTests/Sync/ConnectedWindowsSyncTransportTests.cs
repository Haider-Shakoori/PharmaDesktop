using System.Net;
using System.Reflection;
using System.Text;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Sync;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Sync;

public sealed class ConnectedWindowsSyncTransportTests
{
    private static readonly string Revision = new('a', 64);
    private const string Token = "synthetic-verified-session";

    // Synthetic transport fixture only. Real sessions are produced by the
    // proof-verifying connected login client, not by an unsigned JSON profile.
    private static ConnectedWindowsSession Session(DateTimeOffset? expiry = null)
    {
        var session = new ConnectedWindowsSession(Token, "tenant-a", 7, expiry ?? DateTimeOffset.UtcNow.AddMinutes(5));
        typeof(ConnectedWindowsSession).GetProperty(nameof(ConnectedWindowsSession.ActivationId))!.SetValue(session, "activation-a");
        return session;
    }

    [Fact]
    public async Task Connected_transport_uses_only_v2_routes_and_mandatory_revision()
    {
        var paths = new List<string>();
        using var transport = new ConnectedWindowsSyncTransport(Session(), new Handler(request =>
        {
            Assert.Equal(Token, request.Headers.Authorization!.Parameter);
            var path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            if (path.EndsWith("/branch-scope"))
                return Scope();
            if (path.EndsWith("/status"))
                return """{"data":{"enabled":true,"managed_by":"platform","message":"enabled"},"server_time":"2026-12-09T00:00:00Z"}""";
            Assert.Equal(Revision, Assert.Single(request.Headers.GetValues("X-Darmaltoon-Branch-Scope")));
            return $$"""{"data":{"stream":"inventory","data":[],"next_cursor":null,"has_more":false,"scope_revision":"{{Revision}}","protocol":"branch_sync_v1"},"server_time":"2026-12-09T00:00:00Z"}""";
        }));
        Assert.True((await transport.GetPolicyAsync()).Enabled);
        var scope = await transport.SelectScopeAsync();
        Assert.Equal("activation-a", scope.ActivationId);
        Assert.Equal("branch-a", scope.BranchId);
        Assert.True(scope.IncludesLocation("stock-a"));
        Assert.False(scope.IncludesLocation("stock-b"));
        Assert.True(scope.CanPostSales);
        await transport.PullBranchAsync(Token, scope.Revision, "inventory", null, 20);
        Assert.Equal(new[] { "/api/v2/desktop/sync/status", "/api/v2/desktop/access/branch-scope", "/api/v2/desktop/sync/pull/inventory" }, paths);
        Assert.Throws<CloudSyncAuthorizationException>(() => transport.PullBranchAsync("other-token", Revision, "inventory", null, 20));
        Assert.Throws<ArgumentException>(() => transport.PullBranchAsync(Token, "", "inventory", null, 20));
        Assert.Equal(3, paths.Count);
    }

    [Fact]
    public async Task Wrong_identity_and_unassigned_branch_are_denied()
    {
        using var wrong = new ConnectedWindowsSyncTransport(Session(), new Handler(_ => Scope().Replace("tenant-a", "tenant-b")));
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => wrong.SelectScopeAsync());
        using var valid = new ConnectedWindowsSyncTransport(Session(), new Handler(_ => Scope()));
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => valid.SelectScopeAsync("branch-b"));
    }

    [Fact]
    public void Expired_session_cannot_create_transport()
    {
        Assert.Throws<CloudSyncAuthorizationException>(() => new ConnectedWindowsSyncTransport(Session(DateTimeOffset.UtcNow.AddSeconds(-1))));
    }

    private static string Scope() => $$"""
        {"data":{"schema_version":1,"tenant_id":"tenant-a","user_id":"7","mode":"assigned",
        "branch_ids":["branch-a"],"location_ids":["stock-a"],"permissions":["pos.sell"],
        "revision":"{{Revision}}","branches":[{"id":"branch-a"}],"locations":[{"id":"stock-a","branch_id":"branch-a"}],
        "enforcement":"preview_only","offline_authorized":false}}
        """;

    private sealed class Handler(Func<HttpRequestMessage, string> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(response(request), Encoding.UTF8, "application/json")
            });
    }
}
