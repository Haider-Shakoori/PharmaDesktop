using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;
using BusinessOS.Pharmacy.Application.Abstractions.Time;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>
/// Dedicated Windows-user storage for signed branch metadata. Callers still
/// need current branch-specific operational authorization; this never enables
/// legacy local reads or writes and stores neither bearer token nor password.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsOfflineBranchGrantStore : IOnlineBranchGrantSink
{
    private readonly DetachedProtectedAggregateStore _store;
    private readonly DesktopOfflineBranchGrantVerifier _verifier;
    private readonly IClock _clock;

    public WindowsOfflineBranchGrantStore(IApplicationPaths paths, DesktopOfflineBranchGrantVerifier verifier, IClock clock)
    {
        Directory.CreateDirectory(paths.LicensingDirectory);
        _store = DetachedProtectedAggregateStore.ForOfflineBranchGrant(paths.LicensingDirectory, new GrantDpapi());
        _verifier = verifier;
        _clock = clock;
    }

    public void SaveOnlineGrant(string signedGrant, string activationLease, string accessToken) =>
        Save(signedGrant, activationLease, accessToken, null);

    public void SaveOnlineCatalogGrant(string signedGrant, string activationLease, string accessToken, DesktopBranchCatalog catalog) =>
        Save(signedGrant, activationLease, accessToken, catalog);

    public void DenyOnlineGrant(string tenantId, string activationId, string deviceId)
    {
        var prior = ReadStored();
        if (prior is null || prior.State.Denied)
            return;
        if (prior.State.TenantId != tenantId || prior.State.ActivationId != activationId || prior.State.DeviceId != deviceId)
            throw new CryptographicException("The grant denial does not match this protected installation.");
        Persist(prior.State with
        {
            Denied = true,
            HighWaterEpoch = Math.Max(prior.State.HighWaterEpoch, _clock.UtcNow.ToUnixTimeSeconds()),
        }, prior.Digest);
    }

    private void Save(string signedGrant, string activationLease, string accessToken, DesktopBranchCatalog? catalog)
    {
        var observed = _clock.UtcNow;
        var verified = _verifier.Verify(signedGrant, activationLease, accessToken, observed);
        if (catalog is not null && (catalog.TenantId != verified.TenantId ||
            catalog.UserId != verified.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
            catalog.Revision != verified.Revision ||
            !catalog.Branches.Select(x => x.Id).ToHashSet(StringComparer.Ordinal).SetEquals(verified.BranchIds) ||
            catalog.Locations.Count != verified.LocationBranches.Count ||
            catalog.Locations.Any(x => !verified.LocationBranches.TryGetValue(x.Id, out var branch) || branch != x.BranchId)))
            throw new CryptographicException("The signed grant does not match the current branch catalog.");
        var prior = ReadStored();
        if (prior is not null && (observed.ToUnixTimeSeconds() < prior.State.HighWaterEpoch ||
            verified.TenantId != prior.State.TenantId || verified.DeviceId != prior.State.DeviceId ||
            verified.ActivationId != prior.State.ActivationId ||
            verified.IssuedAt.ToUnixTimeSeconds() < prior.State.IssuedEpoch ||
            (prior.State.Denied && verified.IssuedAt.ToUnixTimeSeconds() <= prior.State.HighWaterEpoch) ||
            (verified.UserId != prior.State.UserId && verified.IssuedAt.ToUnixTimeSeconds() <= prior.State.IssuedEpoch) ||
            (verified.IssuedAt.ToUnixTimeSeconds() == prior.State.IssuedEpoch &&
             !string.Equals(prior.State.SignedGrant, signedGrant, StringComparison.Ordinal))))
            throw new CryptographicException("Offline branch grant replacement requires current scoped online verification.");

        var next = new Persisted(
            1, signedGrant, verified.TenantId, verified.UserId, verified.ActivationId, verified.DeviceId,
            verified.IssuedAt.ToUnixTimeSeconds(), observed.ToUnixTimeSeconds());
        Persist(next, prior?.Digest);
    }

    public VerifiedOfflineBranchGrant? ReadCurrent(string activationLease, string accessToken)
    {
        var saved = ReadStored();
        if (saved is null)
            return null;

        var observed = _clock.UtcNow;
        var epoch = observed.ToUnixTimeSeconds();
        if (epoch < saved.State.HighWaterEpoch)
            throw new CryptographicException("Local time moved backward. Online branch verification is required.");
        // Persist even an expired observation, so restarting and moving
        // the clock back does not revive a previously expired grant.
        if (epoch > saved.State.HighWaterEpoch)
            Persist(saved.State with { HighWaterEpoch = epoch }, saved.Digest);

        if (saved.State.Denied)
            throw new CryptographicException("Online authority no longer permits this offline branch grant.");

        var result = _verifier.Verify(saved.State.SignedGrant, activationLease, accessToken, observed);
        if (result.TenantId != saved.State.TenantId || result.UserId != saved.State.UserId ||
            result.ActivationId != saved.State.ActivationId || result.DeviceId != saved.State.DeviceId ||
            result.IssuedAt.ToUnixTimeSeconds() != saved.State.IssuedEpoch)
            throw new CryptographicException("The stored offline branch grant is not bound to this installation.");

        return result;
    }

    private Stored? ReadStored()
    {
        var snapshot = _store.Read();
        if (snapshot is null)
            return null;
        try
        {
            var state = JsonSerializer.Deserialize<Persisted>(snapshot.Plaintext);
            if (state is null || state.Version != 1 || string.IsNullOrWhiteSpace(state.SignedGrant)
                || state.UserId <= 0 || state.IssuedEpoch <= 0 || state.HighWaterEpoch < state.IssuedEpoch)
                throw new CryptographicException("The protected offline branch grant is invalid.");
            return new Stored(snapshot.EnvelopeSha256, state);
        }
        finally { CryptographicOperations.ZeroMemory(snapshot.Plaintext); }
    }

    private void Persist(Persisted state, string? expected)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(state);
        try
        {
            if (expected is null) _store.Initialize(plaintext);
            else _store.ReplaceExpected(expected, plaintext);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private sealed record Stored(string Digest, Persisted State);
    private sealed record Persisted(int Version, string SignedGrant, string TenantId, long UserId, string ActivationId,
        string DeviceId, long IssuedEpoch, long HighWaterEpoch, bool Denied = false);

    private sealed class GrantDpapi : IProtectedAggregateCodec
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Darmaltoon.Desktop.OfflineBranchGrant.V1");

        public byte[] Protect(ReadOnlySpan<byte> plaintext)
        {
            var copy = plaintext.ToArray();
            try { return ProtectedData.Protect(copy, Entropy, DataProtectionScope.CurrentUser); }
            finally { CryptographicOperations.ZeroMemory(copy); }
        }

        public byte[] Unprotect(ReadOnlySpan<byte> envelope) =>
            ProtectedData.Unprotect(envelope.ToArray(), Entropy, DataProtectionScope.CurrentUser);
    }
}
