using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Infrastructure.Networking;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.LocalServer.Runtime;
using BusinessOS.Pharmacy.LocalServer.Security;
using Microsoft.Extensions.Options;

namespace BusinessOS.Pharmacy.LocalServer.Rehearsal;

/// <summary>Disposable second process only. Not an installed-service startup path.</summary>
internal static class LanArchiveRestartFixture
{
    public static async Task<int> RunAsync()
    {
        Require(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted");
        var temporary = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        Require(temporary is not null && Path.IsPathFullyQualified(temporary));
        var root = Path.Combine(temporary!, "darmaltoon-lan-rehearsal");
        CheckPath(root);
        var fixtureRoot = Path.Combine(root, "runtime-php-archive-prepare");
        CheckPath(fixtureRoot);
        var paths = new ApplicationPaths(fixtureRoot);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var vectorPath = Path.Combine(root, "darmaltoon-lan-archive-vector.json");
        CheckPath(vectorPath);
        Require(new FileInfo(vectorPath).Length is > 0 and <= 32768);
        using var vector = JsonDocument.Parse(await File.ReadAllBytesAsync(vectorPath, token));
        string Read(string key) => vector.RootElement.GetProperty(key).GetString() ?? throw new InvalidOperationException();

        // These must already exist; never create a database, network profile,
        // private key or activation file in the restarting archive process.
        var protectedPaths = new[] { paths.ActivationStatePath, paths.InstallationIdPath,
            paths.NetworkSecretsPath, paths.ServerCertificatePath, paths.NetworkConfigurationPath, paths.NetworkLogPath };
        foreach (var path in protectedPaths)
        {
            CheckPath(Path.GetDirectoryName(path)!);
            CheckPath(path);
        }
        CheckPath(paths.DatabasePath);
        var before = protectedPaths.Select(Fingerprint).ToArray();
        using var archive = new LanExpiredReadFixture(paths, Read("archive_public_key"), Read("archive_grant"));
        var databaseBefore = archive.DatabaseFingerprint();

        var config = await new NetworkConfigurationStore(paths).LoadAsync(token);
        var state = await new WindowsActivationStore(paths).LoadAsync(token);
        var device = await File.ReadAllTextAsync(paths.InstallationIdPath, token);
        Require(state is not null && state.LeaseToken == Read("lease") && state.DeviceId == device &&
            device == Read("device") && config.Mode == DeploymentMode.Server &&
            config.ServerId == LanExpiredReadFixture.PhpFixtureServer && !config.DiscoveryEnabled);
        var options = Options.Create(new LicenseApiOptions { SigningPublicKey = Read("public_key") });
        var verifier = new SignedLeaseVerifier(options);
        var lease = verifier.Verify(state!.LeaseToken);
        // Control the clock for reproducibility across CI queue delays. The
        // deployed service cannot use this clock or unsigned fixture input.
        var now = lease.ExpiresAt.AddSeconds(1);
        Require(lease.DeviceId == device && lease.TenantId == "01J00000000000000000000001" &&
            lease.ActivationId == "01J00000000000000000000004" && state.LastServerTime <= now &&
            state.LastTrustedLocalTime <= now && archive.CanServe(lease, now));
        Require(!archive.CanServe(lease, now.AddHours(24)));

        var clock = new RehearsalClock(now);
        var startup = new LanStartupLicense(paths, new WindowsActivationStore(paths), verifier, new DisconnectedAuthority(), clock, options);
        Require(await startup.CheckAsync(token) is null); // No operational boot using an expired lease.
        var gate = new LanAccessGate(startup, clock, new LanBootFixture.FixtureTimeline(), new LanLicenseCheck(lease, false, now));
        Require(gate.CurrentDecision == LanAccessDecision.Expired);

        var password = await new WindowsNetworkSecretStore(paths).LoadServerCertificatePasswordAsync(token);
        Require(!string.IsNullOrEmpty(password));
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(paths.ServerCertificatePath, password,
            X509KeyStorageFlags.MachineKeySet);
        var thumbprint = LocalServerCertificateProvider.Sha256Fingerprint(certificate);
        Require(thumbprint == config.ServerCertificateSha256);

        var runtime = new LocalServerRuntimeState();
        runtime.Initialize(new LocalServerIdentity(LanExpiredReadFixture.PhpFixtureServer, lease.TenantId,
            "Disposable LAN service rehearsal", now, now), config, thumbprint);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate));
        });
        await using var app = builder.Build();
        // No persistence services, normal route registration, UDP, worker, or SCM.
        app.Run(async context =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!await archive.TryHandleAsync(context, gate, runtime))
                context.Response.StatusCode = StatusCodes.Status423Locked;
        });
        await app.StartAsync(token);
        try
        {
            using var handler = new HttpClientHandler();
            handler.ServerCertificateCustomValidationCallback = (_, presented, _, errors) =>
                presented is not null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
                presented.GetCertHashString(HashAlgorithmName.SHA256) == thumbprint;
            using var client = new HttpClient(handler);
            var address = new Uri(app.Urls.Single());
            Require(address.IsLoopback && address.Scheme == "https");
            await archive.VerifyRestartAsync(client, address, token);
        }
        finally
        {
            await app.StopAsync(TimeSpan.FromSeconds(5));
        }
        Require(before.SequenceEqual(protectedPaths.Select(Fingerprint)) && databaseBefore == archive.DatabaseFingerprint());
        Console.WriteLine("Archive cold restart: existing protected files and SQLite/WAL unchanged; archive CSV available, operational listener paths blocked.");
        return 0;
    }

    private static string Fingerprint(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static void CheckPath(string path) => Require((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0);

    private static void Require(bool value)
    {
        if (!value) throw new InvalidOperationException("The isolated cold archive restart invariant failed.");
    }

    private sealed class RehearsalClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; } = now;
    }

    private sealed class DisconnectedAuthority : ILicenseActivationClient
    {
        public Task<LicenseActivationEnvelope> RefreshAsync(string leaseToken, LicenseRefreshRequest request,
            CancellationToken cancellationToken = default) => throw new LicenseApiException(
                "Synthetic connection loss.", true,
                innerException: new HttpRequestException(HttpRequestError.ConnectionError, "Loopback unavailable."));

        public Task<LicenseActivationEnvelope> ActivateAsync(LicenseActivationRequest request,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException();
    }
}
