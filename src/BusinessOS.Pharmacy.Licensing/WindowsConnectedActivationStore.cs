using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Protects only the signed connected entitlement, never credentials or an offline user session.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsConnectedActivationStore
{
    private readonly DetachedProtectedAggregateStore _store;
    private readonly StandaloneActivationClient _verifier;

    public WindowsConnectedActivationStore(IApplicationPaths paths, StandaloneActivationClient verifier)
    {
        Directory.CreateDirectory(paths.LicensingDirectory);
        _store = DetachedProtectedAggregateStore.ForConnectedActivation(paths.LicensingDirectory, new ConnectedDpapi());
        _verifier = verifier;
    }

    /// <summary>Returns a current signed entitlement for online sign-in, not local operational authority.</summary>
    public string? ReadForOnlineSignIn(IStandaloneDeviceKey key)
    {
        var stored = Read(key);
        if (stored is null)
            return null;
        if (stored.Lease.ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new CryptographicException("The connected activation needs online verification.");
        return stored.Token;
    }

    public string? ReadIdentityForOnlineVerification(IStandaloneDeviceKey key) => Read(key)?.Token;

    public void SaveOnlineEntitlement(string token, IStandaloneDeviceKey key)
    {
        var next = _verifier.ReadConnectedLease(token, key);
        var prior = Read(key);
        if (prior is not null &&
            (next.ExplicitOnline != prior.Lease.ExplicitOnline || next.TenantId != prior.Lease.TenantId || next.SubscriptionId != prior.Lease.SubscriptionId ||
             next.ActivationId != prior.Lease.ActivationId || next.LicenseId != prior.Lease.LicenseId ||
             next.LicenseVersion != prior.Lease.LicenseVersion || next.Revision < prior.Lease.Revision || next.Edition != prior.Lease.Edition ||
             next.Fingerprint != prior.Lease.Fingerprint || next.IssuedAt < prior.Lease.IssuedAt ||
             (next.Revision == prior.Lease.Revision && next.IssuedAt == prior.Lease.IssuedAt && !string.Equals(prior.Token, token, StringComparison.Ordinal))))
            throw new CryptographicException("Connected activation scope changed or is older than the protected state.");

        if (prior is not null && string.Equals(prior.Token, token, StringComparison.Ordinal))
            return;

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(new Persisted(1, token));
        try
        {
            if (prior is null)
                _store.Initialize(plaintext);
            else
                _store.ReplaceExpected(prior.EnvelopeDigest, plaintext);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private Existing? Read(IStandaloneDeviceKey key)
    {
        var snapshot = _store.Read();
        if (snapshot is null)
            return null;
        try
        {
            var value = JsonSerializer.Deserialize<Persisted>(snapshot.Plaintext);
            if (value is null || value.Version != 1 || string.IsNullOrWhiteSpace(value.Token))
                throw new CryptographicException("The connected activation state is invalid.");
            // A saved expired lease is retained only to prevent identity
            // replacement. ReadForOnlineSignIn rejects it as authority.
            var lease = _verifier.ReadConnectedLease(value.Token, key, allowExpiredForIdentity: true);
            return new Existing(snapshot.EnvelopeSha256, value.Token, lease);
        }
        finally { CryptographicOperations.ZeroMemory(snapshot.Plaintext); }
    }

    private sealed record Persisted(int Version, string Token);
    private sealed record Existing(string EnvelopeDigest, string Token, StandaloneActivationClient.ConnectedLease Lease);

    private sealed class ConnectedDpapi : IProtectedAggregateCodec
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Darmaltoon.Connected.Entitlement.V2");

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
