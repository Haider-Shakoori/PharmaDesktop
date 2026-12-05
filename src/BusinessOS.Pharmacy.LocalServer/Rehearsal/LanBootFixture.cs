using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using BusinessOS.Pharmacy.LocalServer.Runtime;
using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Infrastructure.Networking;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Licensing;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace BusinessOS.Pharmacy.LocalServer.Rehearsal;

internal sealed class LanBootFixture : IDisposable
{
    private readonly string _mode;
    private readonly string _priorDigest;
    private readonly string _networkDigest;
    private readonly FixtureClock _clock;
    private readonly DateTimeOffset _priorExpiry;
    private readonly DateTimeOffset _nextExpiry;
    private readonly string _publicKey;
    private readonly StubAuthority _authority;
    private readonly LanExpiredReadFixture? _archive;

    private LanBootFixture(ApplicationPaths paths, string mode, string priorDigest,
        string networkDigest, DateTimeOffset now, DateTimeOffset priorExpiry, DateTimeOffset nextExpiry, string publicKey, StubAuthority authority,
        string? archivePublicKey, string? archiveGrant)
    {
        Paths = paths;
        _mode = mode;
        _priorDigest = priorDigest;
        _networkDigest = networkDigest;
        _clock = new FixtureClock(now);
        _priorExpiry = priorExpiry;
        _nextExpiry = nextExpiry;
        _publicKey = publicKey;
        _authority = authority;
        _archive = mode is "runtime-read-only" or "runtime-php-archive" or "runtime-php-archive-prepare" ? new LanExpiredReadFixture(paths, archivePublicKey, archiveGrant) : null;
    }

    public ApplicationPaths Paths { get; }
    public FixtureTimeline Monotonic { get; } = new();

    public static async Task<LanBootFixture> CreateAsync(string[] args)
    {
        Require(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
                args.Length == 1 && args[0] is "missing" or "denied" or "invalid" or "upstream-error" or "expired-offline" or "offline" or "online" or
                "runtime-expiry" or "runtime-denial" or "runtime-uncertain" or "runtime-renewal" or "runtime-offline" or "runtime-read-only" or "runtime-php-archive" or "runtime-php-archive-prepare" or "runtime-commit-expiry");
        var root = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        Require(root is not null && Path.IsPathFullyQualified(root));
        var directory = Path.Combine(root!, "darmaltoon-lan-rehearsal");
        Require((File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0);
        var phpArchive = args[0] is "runtime-php-archive" or "runtime-php-archive-prepare";
        var vectorPath = Path.Combine(directory, phpArchive ? "darmaltoon-lan-archive-vector.json" : "darmaltoon-https-recovery-vector.json");
        var file = new FileInfo(vectorPath);
        Require(file.Exists && file.Length is > 0 and <= 32768 && (file.Attributes & FileAttributes.ReparsePoint) == 0);
        using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(vectorPath));
        var vector = doc.RootElement;
        string Read(string name) => vector.GetProperty(name).GetString() ?? throw new InvalidOperationException();
        var mode = args[0];
        var paths = new ApplicationPaths(Path.Combine(directory, mode));
        Require(!Directory.Exists(paths.RootDirectory) && !File.Exists(paths.RootDirectory));
        var options = Options.Create(new LicenseApiOptions { SigningPublicKey = Read("public_key") });
        var verifier = new SignedLeaseVerifier(options);
        var old = Read(phpArchive ? "lease" : "old_lease");
        var replacement = phpArchive ? old : Read("replacement");
        var cached = mode is "offline" or "expired-offline" ? replacement : old;
        var prior = verifier.Verify(cached);
        var updated = verifier.Verify(replacement);
        var device = Read("device");
        Require(prior.TenantId == "01J00000000000000000000001" &&
                prior.ActivationId == "01J00000000000000000000004" &&
                prior.DeviceId == device && device == "fe000000-0000-4000-8000-000000000001");
        var now = mode == "expired-offline" ? prior.ExpiresAt :
            DateTimeOffset.FromUnixTimeSeconds(vector.GetProperty("verified_at").GetInt64());

        await new NetworkConfigurationStore(paths).SaveAsync(new NetworkConfiguration
        {
            Mode = DeploymentMode.Server,
            IsConfigured = true,
            DiscoveryEnabled = false,
            ServerName = "Disposable LAN service rehearsal",
        });
        if (mode != "missing")
        {
            await File.WriteAllTextAsync(paths.InstallationIdPath, device);
            await new WindowsActivationStore(paths).SaveAsync(new ActivationState(
                cached, device, prior.IssuedAt, prior.IssuedAt, prior));
        }

        var data = new LicenseActivationData(updated.ActivationId, replacement, updated.ExpiresAt, "active",
            new TenantSummary(updated.TenantId, "Synthetic", "fixture", "https://example.test", "UTC", "AFN", "en"),
            new PlanSummary("fixture", null, 1, 7, default));
        var previous = data with { LeaseToken = old, LeaseExpiresAt = prior.ExpiresAt };
        return new LanBootFixture(paths, mode, Digest(PathsOrEmpty(paths.ActivationStatePath)),
            Digest(PathsOrEmpty(paths.NetworkConfigurationPath)), now, prior.ExpiresAt, updated.ExpiresAt, options.Value.SigningPublicKey,
            new StubAuthority(mode, cached, device, new LicenseActivationEnvelope(previous, now), new LicenseActivationEnvelope(data, now)),
            phpArchive ? Read("archive_public_key") : null, phpArchive ? Read("archive_grant") : null);
    }

    public Task SeedArchiveIdentityAsync(string tenantId) => _mode is "runtime-php-archive" or "runtime-php-archive-prepare"
        ? (_archive ?? throw new InvalidOperationException()).SeedIdentityAsync(tenantId) : Task.CompletedTask;

    public void Configure(ConfigurationManager configuration) =>
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BusinessOS:Licensing:SigningPublicKey"] = _publicKey,
            ["BusinessOS:Licensing:BaseUrl"] = "http://127.0.0.1:1",
        });

    public void Configure(IServiceCollection services)
    {
        services.RemoveAll<IClock>();
        services.AddSingleton<IClock>(_clock);
        services.RemoveAll<ILicenseActivationClient>();
        services.AddSingleton<ILicenseActivationClient>(_authority);
    }

    public async Task<bool> TryHandleExpiredReadAsync(HttpContext context, LanAccessGate access, LocalServerRuntimeState runtime) =>
        _archive is not null && await _archive.TryHandleAsync(context, access, runtime);

    public void Dispose() => _archive?.Dispose();

    public Task<int> VerifyBlockedAsync()
    {
        Require(_mode is "missing" or "denied" or "invalid" or "upstream-error" or "expired-offline");
        Require(!File.Exists(Paths.DatabasePath) && !File.Exists(Paths.ServerCertificatePath));
        Require(_networkDigest == Digest(PathsOrEmpty(Paths.NetworkConfigurationPath)));
        CheckReadOnly();
        Console.WriteLine($"LAN {_mode}: blocked before SQLite, certificate, discovery or listener.");
        return Task.FromResult(0);
    }

    public async Task<int> VerifyHealthyAsync(WebApplication app, string serverId, string fingerprint, LanAccessGate access)
    {
        Require(_mode is "offline" or "online" || _mode.StartsWith("runtime-", StringComparison.Ordinal));
        Require(File.Exists(Paths.DatabasePath) && File.Exists(Paths.ServerCertificatePath));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(timeout.Token);
        try
        {
            var address = new Uri(app.Urls.Single());
            Require(address.Host == "127.0.0.1" && address.Scheme == "https");
            using var handler = new HttpClientHandler();
            handler.ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
                certificate is not null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
                certificate.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint;
            using var client = new HttpClient(handler);
            using var response = await client.GetAsync(new Uri(address, "/api/local/v1/health"), timeout.Token);
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
            Require(body.RootElement.GetProperty("serverId").GetString() == serverId);
            CheckReadOnly();
            if (_archive is not null)
            {
                var identity = app.Services.GetRequiredService<LocalServerRuntimeState>().Require().Identity;
                await _archive.SeedTestRecordsAsync(identity.TenantId, timeout.Token);
            }
            if (_mode.StartsWith("runtime-", StringComparison.Ordinal))
                await VerifyRuntimeAsync(access, client, address, serverId, timeout.Token);
            else
                Console.WriteLine($"LAN {_mode}: actual Kestrel HTTPS health passed; protected activation unchanged.");
        }
        finally
        {
            await app.StopAsync(TimeSpan.FromSeconds(5));
        }

        return 0;
    }

    private async Task VerifyRuntimeAsync(LanAccessGate access, HttpClient client, Uri address, string serverId, CancellationToken cancellation)
    {
        var acceptedAt = _clock.UtcNow;
        async Task AssertHttp(HttpStatusCode status, string? code = null, bool usePost = false)
        {
            var route = new Uri(address, usePost ? "/api/local/v1/pairing/complete" : "/api/local/v1/health");
            using var response = usePost
                ? await client.PostAsync(route, new StringContent("{}", Encoding.UTF8, "application/json"), cancellation)
                : await client.GetAsync(route, cancellation);
            Require(response.StatusCode == status);
            if (code is not null)
            {
                Require(response.Headers.CacheControl?.NoStore == true);
                using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellation));
                Require(json.RootElement.GetProperty("code").GetString() == code);
            }
        }

        switch (_mode)
        {
            case "runtime-commit-expiry":
                await LanCommitBoundaryFixture.VerifyAsync(Paths.RootDirectory, access, Monotonic,
                    _nextExpiry - acceptedAt, () => _clock.UtcNow = acceptedAt.AddHours(-1), cancellation);
                CheckReadOnly(1);
                break;
            case "runtime-php-archive-prepare":
                CheckReadOnly(1);
                Console.WriteLine("Archive restart fixture prepared from an active Windows process.");
                break;
            case "runtime-php-archive":
            case "runtime-read-only":
                Monotonic.Advance(_nextExpiry - acceptedAt);
                await (_archive ?? throw new InvalidOperationException()).VerifyAsync(client, address, access, serverId, Monotonic, cancellation);
                CheckReadOnly(2);
                break;
            case "runtime-expiry":
                _clock.UtcNow = acceptedAt.AddHours(-1);
                Monotonic.Advance(_nextExpiry - acceptedAt - TimeSpan.FromSeconds(1));
                await AssertHttp(HttpStatusCode.OK);
                Monotonic.Advance(TimeSpan.FromSeconds(1));
                await AssertHttp((HttpStatusCode)423, "lan_license_expired");
                await AssertHttp((HttpStatusCode)423, "lan_license_expired", usePost: true);
                CheckReadOnly(1);
                break;
            case "runtime-denial":
                await access.RevalidateAsync(cancellation);
                await AssertHttp(HttpStatusCode.Forbidden, "lan_license_denied");
                await AssertHttp(HttpStatusCode.Forbidden, "lan_license_denied", usePost: true);
                await access.RevalidateAsync(cancellation);
                await AssertHttp(HttpStatusCode.Forbidden, "lan_license_denied");
                CheckReadOnly(2);
                break;
            case "runtime-uncertain":
                await access.RevalidateAsync(cancellation);
                await AssertHttp(HttpStatusCode.ServiceUnavailable, "lan_license_verification_required");
                await access.RevalidateAsync(cancellation);
                await AssertHttp(HttpStatusCode.ServiceUnavailable, "lan_license_verification_required", usePost: true);
                await access.RevalidateAsync(cancellation);
                await AssertHttp(HttpStatusCode.OK);
                CheckReadOnly(4);
                break;
            case "runtime-renewal":
                await access.RevalidateAsync(cancellation);
                Monotonic.Advance(_priorExpiry - acceptedAt);
                await AssertHttp(HttpStatusCode.OK);
                Monotonic.Advance(_nextExpiry - _priorExpiry);
                await AssertHttp((HttpStatusCode)423, "lan_license_expired");
                CheckReadOnly(2);
                break;
            case "runtime-offline":
                await access.RevalidateAsync(cancellation);
                await AssertHttp(HttpStatusCode.OK);
                Monotonic.Advance(_priorExpiry - acceptedAt);
                await AssertHttp((HttpStatusCode)423, "lan_license_expired");
                CheckReadOnly(2);
                break;
        }

        Console.WriteLine($"LAN {_mode}: live HTTPS request policy passed; protected activation unchanged.");
    }

    private void CheckReadOnly(int? expected = null)
    {
        Require(_priorDigest == Digest(PathsOrEmpty(Paths.ActivationStatePath)));
        Require(_authority.Calls == (expected ?? (_mode == "missing" ? 0 : 1)));
    }

    private static byte[] PathsOrEmpty(string path) => File.Exists(path) ? File.ReadAllBytes(path) : [];
    private static string Digest(byte[] payload) => Convert.ToHexString(SHA256.HashData(payload));
    private static void Require(bool value)
    {
        if (!value) throw new InvalidOperationException("The isolated LAN startup invariant failed.");
    }

    private sealed class FixtureClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    internal sealed class FixtureTimeline : TimeProvider
    {
        private long _current;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _current);
        public void Advance(TimeSpan elapsed)
        {
            Require(elapsed >= TimeSpan.Zero);
            Interlocked.Add(ref _current, elapsed.Ticks);
        }
    }

    private sealed class StubAuthority(string mode, string cached, string device, LicenseActivationEnvelope previous, LicenseActivationEnvelope accepted) : ILicenseActivationClient
    {
        public int Calls { get; private set; }

        public Task<LicenseActivationEnvelope> RefreshAsync(string leaseToken, LicenseRefreshRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(leaseToken == cached && request.DeviceId == device);
            var call = ++Calls;
            return (mode, call) switch
            {
                ("denied", _) or ("runtime-denial", 2) or ("runtime-read-only", 2) or ("runtime-php-archive", 2) => throw new LicenseApiException("Synthetic denial.", false, HttpStatusCode.Unauthorized),
                ("upstream-error", _) or ("runtime-uncertain", 2) => throw new LicenseApiException("Synthetic HTTP error.", true, HttpStatusCode.ServiceUnavailable),
                ("offline" or "expired-offline", _) or ("runtime-uncertain", 3) or ("runtime-offline", 2) =>
                    throw new LicenseApiException("Synthetic connection loss.", true,
                        innerException: new HttpRequestException(HttpRequestError.ConnectionError, "Loopback connection unavailable.")),
                ("invalid", _) => Task.FromResult(accepted with { Data = accepted.Data with { LeaseToken = accepted.Data.LeaseToken + ".invalid" } }),
                ("runtime-renewal", 1) => Task.FromResult(previous),
                ("runtime-offline", 1) => Task.FromResult(previous),
                ("online" or "runtime-expiry" or "runtime-denial" or "runtime-uncertain" or "runtime-renewal" or "runtime-read-only" or "runtime-php-archive" or "runtime-php-archive-prepare" or "runtime-commit-expiry", _) => Task.FromResult(accepted),
                _ => throw new InvalidOperationException("A missing activation must not request remote refresh."),
            };
        }

        public Task<LicenseActivationEnvelope> ActivateAsync(LicenseActivationRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("A LAN startup must never activate a license.");
    }
}
