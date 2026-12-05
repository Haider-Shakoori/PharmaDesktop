using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using BusinessOS.Pharmacy.Desktop.Activation;
using BusinessOS.Pharmacy.Desktop.Authentication;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Domain.Licensing;
using BusinessOS.Pharmacy.Licensing;
using Microsoft.Extensions.Options;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

/// <summary>Compiled only into the disposable RecoveryRehearsal configuration.</summary>
internal static class RecoveryStartupRehearsal
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 1 || args[0] is not ("--recovery-startup" or "--recovery-restart") ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
        {
            return 90;
        }

        var runnerTemp = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        if (string.IsNullOrWhiteSpace(runnerTemp) || !Path.IsPathFullyQualified(runnerTemp))
        {
            return 90;
        }

        var directory = Path.Combine(runnerTemp, "darmaltoon-wpf-recovery");
        if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
        {
            return 90;
        }

        var restart = args[0] == "--recovery-restart";
        var result = Path.Combine(directory, restart ? "restart-result.json" : "startup-result.json");
        var phase = "vector";
        try
        {
            var vectorPath = Path.Combine(directory, "darmaltoon-https-recovery-vector.json");
            var file = new FileInfo(vectorPath);
            Require(file.Exists && file.Length is > 0 and <= 32768 && (file.Attributes & FileAttributes.ReparsePoint) == 0);
            using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(vectorPath));
            var vector = document.RootElement;
            string Text(string name) => vector.GetProperty(name).GetString() ?? throw new InvalidOperationException();
            var options = Options.Create(new LicenseApiOptions { SigningPublicKey = Text("public_key") });
            var leases = new SignedLeaseVerifier(options);
            var denials = new SignedRefreshDenialVerifier(options, leases);
            var verifier = new SignedRefreshRecoveryVerifier(options, leases, denials);
            var device = Text("device");
            var priorToken = Text("old_lease");
            var replacement = Text("replacement");
            var proof = Text("proof");
            var first = DateTimeOffset.FromUnixTimeSeconds(vector.GetProperty("first_verified_at").GetInt64());
            var reviewedAt = DateTimeOffset.FromUnixTimeSeconds(vector.GetProperty("verified_at").GetInt64());
            var prior = leases.Verify(priorToken);
            Require(prior.TenantId == "01J00000000000000000000001" &&
                    prior.ActivationId == "01J00000000000000000000004" &&
                    device == "fe000000-0000-4000-8000-000000000001");
            var activation = new ActivationState(priorToken, device, prior.IssuedAt, prior.IssuedAt, prior);
            var denial = new PersistedRefreshDenialPolicy(denials).Observe(Text("denial"), activation, device, first);
            var store = new DetachedProtectedAggregateStore(directory, new RehearsalDpapi());
            var service = new IsolatedLicenseService(store, leases, reviewedAt);
            var activationVm = new ActivationViewModel(service, options);

            if (!restart)
            {
                phase = "denied-activation-window";
                var originalDigest = store.Initialize(Encode(new State(priorToken, denial, 1)));
                Require(await StartupCoordinator.ResolveOwnerEntitlementAsync(service, activationVm) is null);
                Require(activationVm.StatusMessage.Contains("server rejected", StringComparison.Ordinal));
                var activationWindow = new ActivationWindow(activationVm);
                await RenderAsync(activationWindow);

                phase = "rejected-proof";
                Expect<CryptographicException>(() => Apply(proof + ".invalid"));
                Require(store.Read()?.EnvelopeSha256 == originalDigest);
                Require(await StartupCoordinator.ResolveOwnerEntitlementAsync(service, activationVm) is null);
                activationWindow.Close();

                phase = "validated-transition";
                Apply(proof);
                var committed = store.Read()?.EnvelopeSha256;
                Require(committed is not null && committed != originalDigest);
            }

            phase = "staff-sign-in";
            var entitlement = await StartupCoordinator.ResolveOwnerEntitlementAsync(service, activationVm);
            Require(entitlement?.TenantId == prior.TenantId);
            Require(service.Current.Revision == 2 && service.Current.Denial is null && service.Current.Lease == replacement);
            var committedDigest = store.Read()?.EnvelopeSha256;
            Expect<CryptographicException>(() => Apply(proof));
            Require(store.Read()?.EnvelopeSha256 == committedDigest);
            var login = new LoginWindow(new LoginViewModel(new NoStaffAuthentication()));
            await RenderAsync(login);
            login.Close();

            WriteResult(result, new { success = true, phase, processId = Environment.ProcessId, revision = 2 });
            return 0;

            void Apply(string candidate)
            {
                var snapshot = store.Read() ?? throw new CryptographicException();
                var saved = Decode(snapshot);
                var retained = saved.Denial ?? throw new CryptographicException();
                var verified = verifier.Verify(candidate, replacement, activation with { LeaseToken = saved.Lease }, retained, device, reviewedAt);
                Require(saved.Revision == verified.DenialRevision && verified.AuthorityRevision == 2);
                _ = store.ReplaceExpected(snapshot.EnvelopeSha256, Encode(new State(replacement, null, verified.AuthorityRevision)));
            }
        }
        catch (Exception error)
        {
            WriteResult(result, new { success = false, phase, type = error.GetType().Name });
            return 1;
        }
    }

    private static async Task RenderAsync(Window window)
    {
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.ContentRendered += (_, _) => rendered.TrySetResult();
        window.Show();
        await rendered.Task.WaitAsync(TimeSpan.FromSeconds(12));
        Require(window.IsVisible && PresentationSource.FromVisual(window) is not null);
    }

    private static byte[] Encode(State state) => JsonSerializer.SerializeToUtf8Bytes(state);
    private static State Decode(ProtectedAggregateSnapshot snapshot) =>
        JsonSerializer.Deserialize<State>(snapshot.Plaintext) ?? throw new CryptographicException();

    private static void WriteResult(string path, object value)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, value);
    }

    private static void Require(bool value)
    {
        if (!value) throw new InvalidOperationException("The synthetic startup invariant failed.");
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("A prohibited recovery transition was accepted.");
    }

    private sealed record State(string Lease, PersistedRefreshDenial? Denial, long Revision);

    private sealed class IsolatedLicenseService(
        DetachedProtectedAggregateStore store, SignedLeaseVerifier leases, DateTimeOffset reviewedAt) : ILicenseService
    {
        public State Current => Decode(store.Read() ?? throw new InvalidOperationException());

        public Task<EntitlementSnapshot?> GetCachedEntitlementAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entitlement = leases.Verify(Current.Lease);
            return Task.FromResult<EntitlementSnapshot?>(entitlement.IsOfflineLeaseValidAt(reviewedAt) ? entitlement : null);
        }

        public Task<EntitlementSnapshot> RefreshAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = Current;
            if (state.Denial is not null)
            {
                throw new LicenseApiException("Synthetic authoritative denial.", false, HttpStatusCode.Unauthorized);
            }

            return Task.FromResult(leases.Verify(state.Lease));
        }

        public Task<EntitlementSnapshot> ActivateAsync(string licenseKey, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The disposable harness never activates a license online.");
    }

    private sealed class NoStaffAuthentication : IUserSessionService
    {
        public UserSessionSnapshot? Current => null;
        public Task<UserSessionSnapshot> LoginAsync(string email, string password, bool allowOfflineSignIn, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException();
        public Task<UserSessionSnapshot> RefreshAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException();
        public Task LogoutAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException();
    }

    private sealed class RehearsalDpapi : IProtectedAggregateCodec
    {
        public byte[] Protect(ReadOnlySpan<byte> plaintext)
        {
            var copy = plaintext.ToArray();
            try { return ProtectedData.Protect(copy, null, DataProtectionScope.LocalMachine); }
            finally { CryptographicOperations.ZeroMemory(copy); }
        }

        public byte[] Unprotect(ReadOnlySpan<byte> envelope) =>
            ProtectedData.Unprotect(envelope.ToArray(), null, DataProtectionScope.LocalMachine);
    }
}
