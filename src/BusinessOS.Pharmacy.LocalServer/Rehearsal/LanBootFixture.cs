using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Infrastructure.Networking;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Licensing;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace BusinessOS.Pharmacy.LocalServer.Rehearsal;

internal sealed class LanBootFixture
{
    private readonly string _mode;
    private readonly string _priorDigest;
    private readonly string _networkDigest;
    private readonly DateTimeOffset _now;
    private readonly string _publicKey;
    private readonly StubAuthority _authority;

    private LanBootFixture(ApplicationPaths paths, string mode, string priorDigest,
        string networkDigest, DateTimeOffset now, string publicKey, StubAuthority authority)
    {
        Paths = paths;
        _mode = mode;
        _priorDigest = priorDigest;
        _networkDigest = networkDigest;
        _now = now;
        _publicKey = publicKey;
        _authority = authority;
    }

    public ApplicationPaths Paths { get; }

    public static async Task<LanBootFixture> CreateAsync(string[] args)
    {
        Require(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
                args.Length == 1 && args[0] is "missing" or "denied" or "invalid" or "upstream-error" or "expired-offline" or "offline" or "online");
        var root = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        Require(root is not null && Path.IsPathFullyQualified(root));
        var directory = Path.Combine(root!, "darmaltoon-lan-rehearsal");
        Require((File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0);
        var vectorPath = Path.Combine(directory, "darmaltoon-https-recovery-vector.json");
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
        var old = Read("old_lease");
        var replacement = Read("replacement");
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
        return new LanBootFixture(paths, mode, Digest(PathsOrEmpty(paths.ActivationStatePath)),
            Digest(PathsOrEmpty(paths.NetworkConfigurationPath)), now, options.Value.SigningPublicKey,
            new StubAuthority(mode, cached, device, new LicenseActivationEnvelope(data, now)));
    }

    public void Configure(ConfigurationManager configuration) =>
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BusinessOS:Licensing:SigningPublicKey"] = _publicKey,
            ["BusinessOS:Licensing:BaseUrl"] = "http://127.0.0.1:1",
        });

    public void Configure(IServiceCollection services)
    {
        services.RemoveAll<IClock>();
        services.AddSingleton<IClock>(new FixedClock(_now));
        services.RemoveAll<ILicenseActivationClient>();
        services.AddSingleton<ILicenseActivationClient>(_authority);
    }

    public Task<int> VerifyBlockedAsync()
    {
        Require(_mode is not ("offline" or "online"));
        Require(!File.Exists(Paths.DatabasePath) && !File.Exists(Paths.ServerCertificatePath));
        Require(_networkDigest == Digest(PathsOrEmpty(Paths.NetworkConfigurationPath)));
        CheckReadOnly();
        Console.WriteLine($"LAN {_mode}: blocked before SQLite, certificate, discovery or listener.");
        return Task.FromResult(0);
    }

    public async Task<int> VerifyHealthyAsync(WebApplication app, string serverId, string fingerprint)
    {
        Require(_mode is "offline" or "online");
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
            Console.WriteLine($"LAN {_mode}: actual Kestrel HTTPS health passed; protected activation unchanged.");
        }
        finally
        {
            await app.StopAsync(TimeSpan.FromSeconds(5));
        }

        return 0;
    }

    private void CheckReadOnly()
    {
        Require(_priorDigest == Digest(PathsOrEmpty(Paths.ActivationStatePath)));
        Require(_authority.Calls == (_mode == "missing" ? 0 : 1));
    }

    private static byte[] PathsOrEmpty(string path) => File.Exists(path) ? File.ReadAllBytes(path) : [];
    private static string Digest(byte[] payload) => Convert.ToHexString(SHA256.HashData(payload));
    private static void Require(bool value)
    {
        if (!value) throw new InvalidOperationException("The isolated LAN startup invariant failed.");
    }

    private sealed record FixedClock(DateTimeOffset UtcNow) : IClock;

    private sealed class StubAuthority(string mode, string cached, string device, LicenseActivationEnvelope accepted) : ILicenseActivationClient
    {
        public int Calls { get; private set; }

        public Task<LicenseActivationEnvelope> RefreshAsync(string leaseToken, LicenseRefreshRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(leaseToken == cached && request.DeviceId == device && Calls++ == 0);
            return mode switch
            {
                "denied" => throw new LicenseApiException("Synthetic denial.", false, HttpStatusCode.Unauthorized),
                "upstream-error" => throw new LicenseApiException("Synthetic HTTP error.", true, HttpStatusCode.ServiceUnavailable),
                "offline" or "expired-offline" => throw new LicenseApiException("Synthetic connection loss.", true,
                    innerException: new HttpRequestException(HttpRequestError.ConnectionError, "Loopback connection unavailable.")),
                "invalid" => Task.FromResult(accepted with { Data = accepted.Data with { LeaseToken = accepted.Data.LeaseToken + ".invalid" } }),
                "online" => Task.FromResult(accepted),
                _ => throw new InvalidOperationException("A missing activation must not request remote refresh."),
            };
        }

        public Task<LicenseActivationEnvelope> ActivateAsync(LicenseActivationRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("A LAN startup must never activate a license.");
    }
}
