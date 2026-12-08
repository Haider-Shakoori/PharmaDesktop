using System.Security.Cryptography;
using System.Text;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Sync;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Sync;

public sealed class ConnectedBranchSalePushTests
{
    [Fact]
    public async Task Lost_acknowledgement_retries_original_payload_and_key()
    {
        var f = new Fixture();
        f.Lose = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => f.Push.PushOnceAsync());
        Assert.Empty(f.Accepted);
        Assert.Equal(1, await f.Push.PushOnceAsync());
        Assert.Equal(2, f.Sent.Count);
        Assert.Equal(f.Sent[0], f.Sent[1]);
        Assert.Same(f.Original, Assert.Single(f.Accepted));
    }

    [Fact]
    public async Task Replaced_token_or_branch_generation_never_acknowledges_original()
    {
        var f = new Fixture();
        f.AfterSend = () => f.Scope = f.Scope with { Branch = f.Scope.Branch with { AccessStamp = Guid.NewGuid() } };
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => f.Push.PushOnceAsync());
        Assert.Empty(f.Accepted);
        f.AfterSend = null;
        f.Token = "other-token";
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => f.Push.PushOnceAsync());
        Assert.Single(f.Sent);
        Assert.Empty(f.Accepted);
    }

    private sealed class Fixture : IBranchOperationAuthority, IUserSessionService, IUserSessionStore,
        ISignedDesktopSessionVerifier, IBranchCloudSyncTransport, IBranchOriginalSaleOutbox, IClock
    {
        public DateTimeOffset UtcNow { get; } = DateTimeOffset.UtcNow;
        public UserSessionSnapshot? Current { get; }
        public string Token { get; set; } = "fixture-token";
        public BranchOperationScope Scope { get; set; }
        public CloudSyncOutboxItem Original { get; }
        public List<CloudSyncOutboxItem> Sent { get; } = [];
        public List<CloudSyncOutboxItem> Accepted { get; } = [];
        public bool Lose { get; set; }
        public Action? AfterSend { get; set; }
        public ConnectedBranchSalePush Push { get; }
        public Fixture()
        {
            var permissions = new HashSet<string> { "pos.sell" };
            Current = new UserSessionSnapshot("7", "tenant", "activation", "device", "Fixture",
                "fixture@example.test", new HashSet<string>(), permissions, UtcNow.AddMinutes(-1), UtcNow.AddMinutes(5));
            Scope = new BranchOperationScope(new BranchReadScope("tenant", "branch-a", Guid.NewGuid(),
                Guid.NewGuid(), new HashSet<string> { "loc-a" }), "7", "activation", "device", "loc-a", permissions)
            { Revision = new string('a', 64), SessionBinding = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Token))) };
            Original = new("event-a", "tenant", "7", "sale.completed", "key-a",
                """{"local_id":"sale-a","idempotency_key":"key-a","stock_location_id":"loc-a","cashier_user_id":"7"}""", 0, UtcNow);
            Push = new ConnectedBranchSalePush(new ConnectedBranchSyncScope(this, this, this), this, this, this, this, this);
        }
        public T WithCurrent<T>(Func<BranchOperationScope, T> operation) => operation(Scope);
        public Task<DesktopSessionState?> LoadAsync(CancellationToken ct = default) =>
            Task.FromResult<DesktopSessionState?>(new(Token, Current!, UtcNow, UtcNow, null));
        public Task SaveAsync(DesktopSessionState state, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ClearAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public UserSessionSnapshot Verify(string token) => Current!;
        public Task<UserSessionSnapshot> LoginAsync(string email, string password, bool allowOfflineSignIn, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<UserSessionSnapshot> RefreshAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task LogoutAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<CloudSyncOutboxItem>> ReadPendingAsync(BranchSyncScope expected, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CloudSyncOutboxItem>>([Original]);
        public Task AcceptOriginalAsync(BranchSyncScope expected, CloudSyncOutboxItem original, string? serverId,
            DateTimeOffset? serverUpdatedAt, CancellationToken ct = default)
        { Accepted.Add(original); return Task.CompletedTask; }
        public Task<CloudSyncPullPage> PullBranchAsync(string token, string revision, string stream, string? cursor,
            int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<CloudSyncPushAcknowledgement>> PushBranchAsync(string token, string revision,
            IReadOnlyList<CloudSyncOutboxItem> events, CancellationToken ct = default)
        {
            Sent.Add(Assert.Single(events));
            if (Lose) { Lose = false; throw new HttpRequestException("Synthetic lost response."); }
            AfterSend?.Invoke();
            return Task.FromResult<IReadOnlyList<CloudSyncPushAcknowledgement>>(
                [new("key-a", "accepted", null, null, false, "server-a", null)]);
        }
    }
}
