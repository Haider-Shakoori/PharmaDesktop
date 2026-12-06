using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Standalone-only durable state; never writes the legacy activation file.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsStandaloneEntitlementStore
{
    private readonly DetachedProtectedAggregateStore _store;
    private readonly StandaloneActivationClient _verifier;

    public WindowsStandaloneEntitlementStore(IApplicationPaths paths, StandaloneActivationClient verifier)
    {
        Directory.CreateDirectory(paths.LicensingDirectory);
        _store = DetachedProtectedAggregateStore.ForStandaloneActivation(paths.LicensingDirectory, new DeviceBoundDpapi());
        _verifier = verifier;
    }

    public sealed record State(string EnvelopeDigest, StandaloneEntitlement Entitlement, long LastTrustedTime, bool Denied = false);

    public State? Load(IStandaloneDeviceKey key)
    {
        var snapshot = _store.Read();
        if (snapshot is null) return null;
        try
        {
            var persisted = JsonSerializer.Deserialize<Persisted>(snapshot.Plaintext)
                ?? throw new CryptographicException("Invalid standalone activation state.");
            var entitlement = _verifier.VerifyEntitlement(persisted.Token, key);
            if (persisted.LastTrustedTime < entitlement.IssuedAt ||
                string.IsNullOrWhiteSpace(persisted.GrantId))
                throw new CryptographicException("Invalid standalone trusted time or enrollment identity.");
            var database = persisted.Confirmation is null ? null : _verifier.VerifySetup(persisted.Confirmation, entitlement, key,
                persisted.GrantId, true, Math.Min(persisted.LastTrustedTime, entitlement.ExpiresAt - 1));
            entitlement = entitlement with { SetupGrantId = persisted.GrantId, SetupConfirmation = persisted.Confirmation, DatabaseId = database };
            return new State(snapshot.EnvelopeSha256, entitlement, persisted.LastTrustedTime, persisted.Denied);
        }
        finally { CryptographicOperations.ZeroMemory(snapshot.Plaintext); }
    }

    public State Save(StandaloneEntitlement received, IStandaloneDeviceKey key, long trustedTime, State? previous, bool onlineVerified = false)
    {
        var entitlement = _verifier.VerifyEntitlement(received.Token, key);
        var grantId = received.SetupGrantId;
        if (string.IsNullOrWhiteSpace(grantId))
            throw new CryptographicException("Missing standalone enrollment identity.");
        Guid? databaseId = null;
        if (received.SetupConfirmation is not null)
            databaseId = _verifier.VerifySetup(received.SetupConfirmation, entitlement, key, grantId, true, trustedTime);
        else if (received.SetupGrant is not null)
            _verifier.VerifySetup(received.SetupGrant, entitlement, key, grantId, false, trustedTime);
        if (databaseId != received.DatabaseId ||
            (previous is not null && (previous.Entitlement.SetupGrantId != grantId ||
             previous.Entitlement.DatabaseId is { } priorDatabase && databaseId != priorDatabase)))
            throw new CryptographicException("Standalone enrollment identity changed.");
        entitlement = entitlement with { SetupGrantId = grantId, SetupGrant = received.SetupGrant,
            SetupConfirmation = received.SetupConfirmation, DatabaseId = databaseId };
        if (trustedTime < entitlement.IssuedAt || trustedTime >= entitlement.ExpiresAt ||
            (previous is not null && (trustedTime < previous.LastTrustedTime ||
             entitlement.IssuedAt < previous.Entitlement.IssuedAt ||
             entitlement.ActivationId != previous.Entitlement.ActivationId ||
             entitlement.TenantId != previous.Entitlement.TenantId ||
             entitlement.SubscriptionId != previous.Entitlement.SubscriptionId ||
             entitlement.LicenseId != previous.Entitlement.LicenseId ||
             entitlement.LicenseVersion != previous.Entitlement.LicenseVersion ||
             entitlement.Revision < previous.Entitlement.Revision ||
             (entitlement.Revision > previous.Entitlement.Revision && (!onlineVerified ||
              entitlement.MaxActiveUsers != previous.Entitlement.MaxActiveUsers ||
              entitlement.MaxBranches != previous.Entitlement.MaxBranches ||
              entitlement.MaxLanTerminals != previous.Entitlement.MaxLanTerminals)) ||
             entitlement.AllocationId != previous.Entitlement.AllocationId)))
            throw new CryptographicException("Invalid standalone entitlement transition.");
        return Persist(entitlement, trustedTime, previous, previous?.Denied == true && !onlineVerified);
    }

    // Record time even after expiration so winding back the wall clock cannot
    // revive a lease merely by restarting the app. A denial survives restart.
    public State Observe(State previous, long observedTime, bool denied = false) =>
        Persist(previous.Entitlement, Math.Max(previous.LastTrustedTime, observedTime), previous, previous.Denied || denied);

    private State Persist(StandaloneEntitlement entitlement, long trustedTime, State? previous, bool denied)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Persisted(entitlement.Token, trustedTime, entitlement.SetupGrantId!, entitlement.SetupConfirmation, denied));
        try
        {
            var digest = previous is null ? _store.Initialize(bytes) : _store.ReplaceExpected(previous.EnvelopeDigest, bytes);
            return new State(digest, entitlement, trustedTime, denied);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private sealed record Persisted(string Token, long LastTrustedTime, string GrantId, string? Confirmation, bool Denied = false);

    private sealed class DeviceBoundDpapi : IProtectedAggregateCodec
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Darmaltoon.Standalone.Entitlement.V2");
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
