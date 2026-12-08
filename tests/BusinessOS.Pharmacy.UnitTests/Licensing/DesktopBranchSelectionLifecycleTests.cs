using System.Net;
using System.Security.Cryptography;
using System.Text;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Licensing;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class DesktopBranchSelectionLifecycleTests
{
    private static readonly string Revision = new('a', 64);
    private static readonly DesktopBranchChoice A = new("a", "A", "Branch A");
    private static readonly DesktopBranchChoice B = new("b", "B", "Branch B");
    private static DesktopBranchCatalog Catalog(params DesktopBranchChoice[] branches) =>
        new("tenant-a", "7", Revision, branches, []);

    [Fact]
    public void Single_branch_is_selected_and_replaced_catalog_cannot_be_reused()
    {
        var selection = new DesktopBranchSelection(Catalog(A));
        Assert.Equal(A, selection.Selected);
        var original = selection.SelectionVersion;
        selection.Invalidate();
        Assert.Null(selection.Selected);
        Assert.True(selection.SelectionVersion > original);
        Assert.Throws<InvalidOperationException>(() => selection.Select(A.Id));
        Assert.Equal(A, new DesktopBranchSelection(Catalog(A)).Selected);
    }

    [Fact]
    public void Multi_branch_requires_explicit_selection_and_rejects_unassigned_branch()
    {
        var selection = new DesktopBranchSelection(Catalog(A, B));
        Assert.Null(selection.Selected);
        Assert.Throws<InvalidOperationException>(() => selection.Select("other"));
        selection.Select(A.Id);
        var stamp = selection.SelectionVersion;
        selection.Select(A.Id);
        Assert.Equal(stamp, selection.SelectionVersion);
        selection.Select(B.Id);
        selection.Select(A.Id);
        Assert.True(selection.SelectionVersion > stamp);
    }

    [Fact]
    public async Task New_session_for_same_user_cannot_use_old_catalog()
    {
        var now = DateTimeOffset.UtcNow;
        var user = new UserSessionSnapshot("7", "tenant-a", "activation-a", "device-a", "User",
            "user@example.test", new HashSet<string>(), new HashSet<string>(), now.AddMinutes(-1), now.AddMinutes(5));
        var store = new Store(new DesktopSessionState("old-token", user, now, now, null));
        var handler = new Handler();
        using var http = new HttpClient(handler);
        var client = new DesktopBranchCatalogClient(http, store, new Verifier(user));
        var selected = new DesktopBranchSelection(await client.ReadAsync());
        Assert.Equal("a", selected.Selected?.Id);
        await store.SaveAsync(new DesktopSessionState("new-token", user, now, now, null));
        await Assert.ThrowsAsync<CryptographicException>(() => client.ReadTransfersAsync(selected));
        Assert.Equal(1, handler.Requests);
    }

    private sealed class Store(DesktopSessionState initial) : IUserSessionStore
    {
        private DesktopSessionState? _state = initial;
        public Task<DesktopSessionState?> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(_state);
        public Task SaveAsync(DesktopSessionState state, CancellationToken cancellationToken = default)
        { _state = state; return Task.CompletedTask; }
        public Task ClearAsync(CancellationToken cancellationToken = default)
        { _state = null; return Task.CompletedTask; }
    }

    private sealed class Verifier(UserSessionSnapshot user) : ISignedDesktopSessionVerifier
    {
        public UserSessionSnapshot Verify(string token) => user;
    }

    private sealed class Handler : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var json = """{"data":{"schema_version":1,"tenant_id":"tenant-a","user_id":"7","mode":"assigned","enforcement":"preview_only","revision":"REVISION","branch_ids":["a"],"location_ids":[],"branches":[{"id":"a","code":"A","name":"Branch A"}],"locations":[]}}""".Replace("REVISION", Revision, StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}
