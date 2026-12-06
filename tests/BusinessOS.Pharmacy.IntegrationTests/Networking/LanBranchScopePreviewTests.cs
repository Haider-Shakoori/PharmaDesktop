using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.LocalServer.Security;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Networking;

public sealed class LanBranchScopePreviewTests
{
    [Theory]
    [InlineData("GET", "/api/local/v1/access/branch-scope", true)]
    [InlineData("GET", "/api/local/v1/branches/stock", true)]
    [InlineData("POST", "/api/local/v1/branches/stock", false)]
    [InlineData("POST", "/api/local/v1/auth/login", true)]
    [InlineData("POST", "/api/local/v1/pos/checkout", false)]
    [InlineData("GET", "/api/local/v1/inventory/references", false)]
    [InlineData("POST", "/api/local/v1/reports/workspace", false)]
    [InlineData("GET", "/api/local/v1/access/branch-scope/", false)]
    [InlineData("POST", "/api/local/v1/access/branch-scope", false)]
    public void Lan_preview_allows_only_explicit_read_and_enrollment_routes(string method, string route, bool allowed) =>
        Assert.Equal(allowed, LanBranchScopePreview.Allows(method, route));

    [Fact]
    public async Task Lan_preview_refuses_another_terminal_or_session_before_fetching()
    {
        var clock = new TestClock();
        var now = clock.UtcNow;
        var roles = new HashSet<string>();
        var permissions = new HashSet<string>();
        var cloud = new UserSessionSnapshot("12", "tenant-a", "activation-a", "device-a",
            "Fixture", "fixture@example.test", roles, permissions, now, now.AddMinutes(10));
        var local = new LocalLanSessionPrincipal("session-a", "terminal-a", "12", "tenant-a",
            "Fixture", "fixture@example.test", roles, permissions, now, now.AddMinutes(4), null);
        using var preview = new LanBranchScopePreview(new UnusedVerifier(), clock);
        preview.Attach(local, new DesktopSessionState("fixture-bearer", cloud, now, now, null));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => preview.ReadCurrentAsync(local with { TerminalId = "terminal-b" }, CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => preview.ReadCurrentAsync(local with { SessionId = "session-b" }, CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => preview.ReadCurrentAsync(local with { UserId = "13" }, CancellationToken.None));
    }

    private sealed class TestClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = DateTimeOffset.UtcNow;
    }

    private sealed class UnusedVerifier : ISignedDesktopSessionVerifier
    {
        public UserSessionSnapshot Verify(string token) => throw new InvalidOperationException("This test must not call the network.");
    }
}
