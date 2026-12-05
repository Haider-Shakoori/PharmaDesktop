using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Licensing;
using Microsoft.Extensions.Options;

namespace BusinessOS.Pharmacy.LocalServer.Runtime;

/// <summary>Windows protected LAN authority state. Registration is explicitly opt-in.</summary>
internal sealed class WindowsLanProtectedDenialFence : ILanRefreshDenialFence
{
    internal const string DirectoryName = "lan-authority";

    private readonly DetachedProtectedAggregateStore _store;
    private readonly PersistedRefreshDenialPolicy _denial;
    private readonly SignedRefreshRecoveryVerifier _recovery;

    internal WindowsLanProtectedDenialFence(string trustedDirectory, IOptions<LicenseApiOptions> options, ISignedLeaseVerifier leases)
    {
        _store = DetachedProtectedAggregateStore.ForLanAuthority(trustedDirectory, new DpapiCodec());
        var signedDenial = new SignedRefreshDenialVerifier(options, leases);
        _denial = new PersistedRefreshDenialPolicy(signedDenial);
        _recovery = new SignedRefreshRecoveryVerifier(options, leases, signedDenial);
    }

    // Explicit provisioning only; nothing in refresh or startup initializes a missing record.
    internal void Provision(ActivationState cached) => _store.Initialize(Encode(new State(1, Digest(cached.LeaseToken), null, null)));

    public void DemandAdmission(ActivationState cached, string device, DateTimeOffset trustedNow, string? candidateLease = null)
    {
        var (state, _) = Load(cached, device);
        if (state.Denial is null) return;
        _denial.Retain(state.Denial, cached, device, trustedNow);
        if (state.Recovery is not { } recovery)
            throw new LicenseApiException("The exact activation remains denied.", false, HttpStatusCode.Unauthorized);

        if (trustedNow < recovery.VerifiedAt)
            throw InvalidState();

        _recovery.Verify(recovery.Token, recovery.Replacement, cached, state.Denial, device, recovery.VerifiedAt);
        if (candidateLease is not null && Digest(candidateLease) != Digest(recovery.Replacement))
            throw new LicenseApiException("The retained recovery does not authorize the presented lease.", false, HttpStatusCode.Unauthorized);
    }

    public void RecordDenial(string signedEvidence, ActivationState cached, string device, DateTimeOffset trustedNow)
    {
        var (state, version) = Load(cached, device);
        // This opt-in path handles one reviewed recovery cycle. A subsequent
        // authority event needs reconciliation against the new official lease.
        if (state.Recovery is not null)
            throw InvalidState();
        var observed = _denial.Observe(signedEvidence, cached, device, trustedNow, state.Denial);
        _store.ReplaceExpected(version, Encode(state with { Denial = observed }));
    }

    internal void Recover(string proof, string replacement, ActivationState cached, string device, DateTimeOffset trustedNow)
    {
        var (state, version) = Load(cached, device);
        if (state.Denial is null || state.Recovery is not null)
            throw InvalidState();
        _denial.Retain(state.Denial, cached, device, trustedNow);
        _recovery.Verify(proof, replacement, cached, state.Denial, device, trustedNow);
        _store.ReplaceExpected(version, Encode(state with { Recovery = new Recovery(proof, replacement, trustedNow) }));
    }

    private (State State, string Version) Load(ActivationState cached, string device)
    {
        var value = _store.Read() ?? throw InvalidState();
        try
        {
            var state = JsonSerializer.Deserialize<State>(value.Plaintext) ?? throw InvalidState();
            if (state.Schema != 1 || cached.DeviceId != device || state.OriginalLeaseSha256 != Digest(cached.LeaseToken) ||
                state.Recovery is not null && state.Denial is null)
                throw InvalidState();
            return (state, value.EnvelopeSha256);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(value.Plaintext);
        }
    }

    private static byte[] Encode(State state) => JsonSerializer.SerializeToUtf8Bytes(state);
    private static string Digest(string lease) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lease)));
    private static CryptographicException InvalidState() => new("Protected LAN denial state requires reconciliation.");

    private sealed record State(int Schema, string OriginalLeaseSha256, PersistedRefreshDenial? Denial, Recovery? Recovery);
    private sealed record Recovery(string Token, string Replacement, DateTimeOffset VerifiedAt);

    private sealed class DpapiCodec : IProtectedAggregateCodec
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Darmaltoon.LAN.DenialAuthority.v1");

        public byte[] Protect(ReadOnlySpan<byte> plaintext) => Transform(plaintext, true);
        public byte[] Unprotect(ReadOnlySpan<byte> envelope) => Transform(envelope, false);

        [System.Runtime.Versioning.SupportedOSPlatformGuard("windows")]
        private static bool OnWindows => OperatingSystem.IsWindows();

        private static byte[] Transform(ReadOnlySpan<byte> buffer, bool encrypt)
        {
            if (!OnWindows) throw new PlatformNotSupportedException();
            var bytes = buffer.ToArray();
            try
            {
                return encrypt
                    ? ProtectedData.Protect(bytes, Entropy, DataProtectionScope.LocalMachine)
                    : ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.LocalMachine);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }
}
