using System.Net;
using System.Net.Http.Json;
using BusinessOS.Pharmacy.Infrastructure;
using System.Security.Cryptography;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.LocalServer.Runtime;
using Microsoft.Extensions.Options;

namespace BusinessOS.Pharmacy.LocalServer.Rehearsal;

internal static class LanDenialRestartFixture
{
    public static async Task<int> RunAsync(string phase)
    {
        Require(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted");
        var temp = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        Require(temp is not null && Path.IsPathFullyQualified(temp));
        var root = Path.Combine(temp!, "darmaltoon-lan-rehearsal");
        CheckPath(root);
        var vectorFile = Path.Combine(root, "darmaltoon-https-recovery-vector.json");
        CheckPath(vectorFile);
        Require(new FileInfo(vectorFile).Length is > 0 and <= 32768);
        using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(vectorFile));
        string Read(string name) => doc.RootElement.GetProperty(name).GetString() ?? throw new InvalidOperationException();
        var options = Options.Create(new LicenseApiOptions { SigningPublicKey = Read("public_key"), EnableProtectedLanDenialFence = true });
        var leases = new SignedLeaseVerifier(options);
        var old = Read("old_lease");
        var replacement = Read("replacement");
        var device = Read("device");
        var denial = Read("denial");
        var proof = Read("proof");
        var prior = leases.Verify(old);
        var next = leases.Verify(replacement);
        var first = DateTimeOffset.FromUnixTimeSeconds(doc.RootElement.GetProperty("first_verified_at").GetInt64());
        var reviewedAt = DateTimeOffset.FromUnixTimeSeconds(doc.RootElement.GetProperty("verified_at").GetInt64());
        var recording = phase == "denial-fence-record";
        var at = recording ? first : reviewedAt.AddSeconds(2);
        Require(prior.TenantId == "01J00000000000000000000001" &&
            prior.ActivationId == "01J00000000000000000000004" &&
            device == "fe000000-0000-4000-8000-000000000001" && prior.ExpiresAt > at);

        var directory = Path.Combine(root, "durable-denial-rehearsal");
        var paths = new ApplicationPaths(Path.Combine(directory, "activation"));
        var recordDirectory = Path.Combine(paths.LicensingDirectory, WindowsLanProtectedDenialFence.DirectoryName);
        var activation = new WindowsActivationStore(paths);
        if (recording)
        {
            Require(!Directory.Exists(directory));
            Directory.CreateDirectory(recordDirectory);
            paths.EnsureCreated();
            await File.WriteAllTextAsync(paths.InstallationIdPath, device);
            await activation.SaveAsync(new ActivationState(old, device, prior.IssuedAt, prior.IssuedAt, prior));
        }
        foreach (var file in new[] { directory, recordDirectory, paths.RootDirectory, paths.ActivationStatePath, paths.InstallationIdPath })
            CheckPath(file);
        var original = Fingerprint(paths.ActivationStatePath);
        var state = await activation.LoadAsync() ?? throw new InvalidOperationException();
        Require(state.LeaseToken == old && state.DeviceId == device);
        var clock = new FixtureClock(at);
        var stub = new Authority(phase, at, denial, old, replacement, prior.ActivationId, prior.ExpiresAt, next.ExpiresAt);
        using var transport = new HttpClient(stub) { BaseAddress = new Uri("https://darmaltoon.test") };
        var activationClient = new LicenseActivationClient(new FixtureClientFactory(transport), options);
        var services = new ServiceCollection();
        services.AddBusinessOSInfrastructure(paths);
        services.AddSingleton<IClock>(clock);
        services.AddSingleton<IOptions<LicenseApiOptions>>(options);
        services.AddSingleton<ISignedLeaseVerifier>(leases);
        services.AddSingleton<IActivationStore>(activation);
        services.AddSingleton<ILicenseActivationClient>(activationClient);
        services.AddSingleton<LanStartupLicense>();
        var configuration = new ConfigurationManager();
        configuration[$"{LicenseApiOptions.SectionName}:{nameof(LicenseApiOptions.EnableProtectedLanDenialFence)}"] = "true";
        services.AddConfiguredLanDenialFence(configuration);
        await using var provider = services.BuildServiceProvider();
        var fence = (WindowsLanProtectedDenialFence)provider.GetRequiredService<ILanRefreshDenialFence>();
        var boot = provider.GetRequiredService<LanStartupLicense>();

        switch (phase)
        {
            case "denial-fence-record":
                fence.Provision(state);
                var initial = await boot.CheckAsync() ?? throw new InvalidOperationException("The valid initial lease did not start.");
                var gate = new LanAccessGate(boot, clock, new LanBootFixture.FixtureTimeline(), initial);
                Require(gate.CurrentDecision == LanAccessDecision.Allowed);
                await gate.RevalidateAsync(default);
                Require(gate.CurrentDecision == LanAccessDecision.Denied && gate.GetExpiredReadScope() is null && stub.Calls == 2);
                await ExpectDenial(boot);
                Require(stub.Calls == 2);
                Console.WriteLine("Live LAN gate retained a verified signed denial in protected state.");
                break;
            case "denial-fence-restart":
                var unprotected = new LanStartupLicense(paths, activation, leases, activationClient, clock, options);
                Require((await unprotected.CheckAsync()) is { VerifiedOnline: false });
                await ExpectDenial(boot);
                Require(stub.Calls == 1); // The protected check never contacts the unavailable authority.
                Console.WriteLine("Separate Windows process blocked a still-valid cached lease after signed denial.");
                break;
            case "denial-fence-recover":
                await ExpectDenial(boot);
                ExpectInvalid(() => fence.Recover(proof + ".invalid", replacement, state, device, at));
                await ExpectDenial(boot);
                fence.Recover(proof, replacement, state, device, at);
                ExpectInvalid(() => fence.Recover(proof, replacement, state, device, at));
                var online = await boot.CheckAsync();
                Require(online is { VerifiedOnline: true } && online.Entitlement.ExpiresAt == next.ExpiresAt && stub.Calls == 1);
                Console.WriteLine("Exact signed recovery restored the newer lease; altered and duplicate proofs were rejected.");
                break;
            case "denial-fence-recovered-offline":
                await ExpectDenial(boot);
                Require(stub.Calls == 1);
                Console.WriteLine("Recovered state did not permit an offline replay of the denied prior lease.");
                break;
            case "denial-fence-missing":
                var envelope = Path.Combine(recordDirectory, DetachedProtectedAggregateStore.LanAuthorityStateName);
                CheckPath(envelope);
                var hold = Path.Combine(recordDirectory, "fixture-held-envelope.bin");
                File.Move(envelope, hold);
                try
                {
                    try { await boot.CheckAsync(); }
                    catch (CryptographicException) when (stub.Calls == 0)
                    {
                        Console.WriteLine("Missing protected state stopped startup before network or database access.");
                        break;
                    }
                    throw new InvalidOperationException("Missing protected state did not fail closed.");
                }
                finally
                {
                    File.Move(hold, envelope);
                }
            case "denial-fence-corrupt":
                var protectedFile = Path.Combine(recordDirectory, DetachedProtectedAggregateStore.LanAuthorityStateName);
                CheckPath(protectedFile);
                var valid = await File.ReadAllBytesAsync(protectedFile);
                var damaged = valid.ToArray();
                damaged[damaged.Length / 2] ^= 1;
                await File.WriteAllBytesAsync(protectedFile, damaged);
                try
                {
                    await ExpectInvalidAsync(boot, stub);
                    Console.WriteLine("Corrupt protected state blocked startup without network or database access.");
                }
                finally
                {
                    await File.WriteAllBytesAsync(protectedFile, valid);
                }
                break;
            default:
                throw new InvalidOperationException("Invalid isolated test phase.");
        }
        Require(Fingerprint(paths.ActivationStatePath) == original && !File.Exists(paths.DatabasePath) && !File.Exists(paths.ServerCertificatePath));
        return 0;
    }

    private static async Task ExpectDenial(LanStartupLicense startup)
    {
        try { await startup.CheckAsync(); }
        catch (LicenseApiException e) when (e.StatusCode == HttpStatusCode.Unauthorized) { return; }
        throw new InvalidOperationException("The protected licensing check should have rejected the lease.");
    }

    private static async Task ExpectInvalidAsync(LanStartupLicense startup, Authority authority)
    {
        try { await startup.CheckAsync(); }
        catch (CryptographicException) when (authority.Calls == 0) { return; }
        throw new InvalidOperationException("Corrupt authority evidence was not rejected.");
    }

    private static void ExpectInvalid(Action attempt)
    {
        try { attempt(); }
        catch (CryptographicException) { return; }
        throw new InvalidOperationException("An invalid recovery modified protected authority.");
    }

    private static void CheckPath(string path) => Require((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0);
    private static string Fingerprint(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static void Require(bool requirement)
    {
        if (!requirement) throw new InvalidOperationException("The isolated LAN denial restart invariant failed.");
    }

    private sealed class FixtureClock(DateTimeOffset at) : IClock
    {
        public DateTimeOffset UtcNow { get; } = at;
    }

    private sealed class FixtureClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class Authority(string phase, DateTimeOffset at, string denial, string original, string replacement,
        string activation, DateTimeOffset originalExpiry, DateTimeOffset replacementExpiry) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/api/v1/desktop/license/refresh" &&
                request.Headers.Authorization is { Scheme: "Bearer" } auth && auth.Parameter == original);
            var call = ++Calls;
            if (phase == "denial-fence-record" && call == 2)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = JsonContent.Create(new { signed_denial = denial }),
                });
            }
            if (phase is "denial-fence-restart" or "denial-fence-recovered-offline")
                throw new HttpRequestException(HttpRequestError.ConnectionError, "Loopback unavailable.");

            var recovered = phase == "denial-fence-recover";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new LicenseActivationEnvelope(new LicenseActivationData(activation,
                    recovered ? replacement : original, recovered ? replacementExpiry : originalExpiry, "active",
                    new TenantSummary("01J00000000000000000000001", "Synthetic", "fixture", "https://example.test", "UTC", "AFN", "en"),
                    new PlanSummary("fixture", null, 1, 7, JsonSerializer.SerializeToElement(Array.Empty<string>()))), at)),
            });
        }
    }
}
