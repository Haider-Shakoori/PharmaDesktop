using System.Runtime.Versioning;
using System.Security.Cryptography;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Application.Abstractions.Time;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>
/// Explicit standalone activation coordinator. No legacy fallback, no cloud
/// operational traffic, and no persistence of the entered activation key.
/// The WPF composition must select it only for the approved v2 setup flow.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class StandaloneActivationCoordinator(
    IApplicationPaths paths,
    IInstallationIdentityProvider identity,
    StandaloneActivationClient client,
    WindowsStandaloneEntitlementStore store,
    IClock clock)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<StandaloneEntitlement> ActivateAsync(string licenseKey, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var id = await identity.GetOrCreateAsync(cancellationToken);
            using var key = WindowsStandaloneDeviceKey.OpenOrCreate(paths, id);
            ProveLocalKey(key);
            var previous = store.Load(key);
            if (previous is not null)
                throw new InvalidOperationException("This installation already has a standalone entitlement. Use verification instead.");
            var received = await client.ActivateAsync(licenseKey, key, cancellationToken);
            return store.Save(received, key, Math.Max(clock.UtcNow.ToUnixTimeSeconds(), received.IssuedAt), null).Entitlement;
        }
        finally { _gate.Release(); }
    }

    public async Task<StandaloneEntitlement> VerifyOnlineAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var key = await OpenExistingAsync(cancellationToken);
            var previous = store.Load(key) ?? throw new InvalidOperationException("No standalone activation exists.");
            return (await RefreshLockedAsync(previous, key, cancellationToken)).Entitlement;
        }
        finally { _gate.Release(); }
    }

    public async Task<StandaloneEntitlement?> ReadValidOfflineAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var key = await OpenExistingAsync(cancellationToken);
            var saved = store.Load(key) ?? throw new InvalidOperationException("No standalone activation exists.");
            var now = clock.UtcNow.ToUnixTimeSeconds();
            // A local clock moving backwards cannot extend a cached lease.
            if (now < saved.LastTrustedTime) return null;
            if (now > saved.LastTrustedTime) saved = store.Observe(saved, now);
            if (saved.Denied || saved.Entitlement.DatabaseId is null || saved.Entitlement.SetupConfirmation is null ||
                now >= saved.Entitlement.ExpiresAt) return null;
            return saved.Entitlement;
        }
        finally { _gate.Release(); }
    }

    public async Task<StandaloneEntitlement> ConfirmSetupAsync(Guid databaseId, string grantId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var key = await OpenExistingAsync(cancellationToken);
            var previous = store.Load(key) ?? throw new InvalidOperationException("No standalone activation exists.");
            if (previous.Entitlement.SetupGrantId != grantId ||
                previous.Entitlement.DatabaseId is { } priorDatabase && priorDatabase != databaseId)
                throw new CryptographicException("The local database does not match the authorized setup.");
            var now = clock.UtcNow.ToUnixTimeSeconds();
            if (now < previous.LastTrustedTime || now >= previous.Entitlement.ExpiresAt)
                throw new CryptographicException("Verify the license online before confirming setup.");
            var confirmed = await client.ConfirmSetupAsync(previous.Entitlement, key, databaseId, grantId, cancellationToken);
            return store.Save(confirmed, key, Math.Max(now, confirmed.IssuedAt), previous).Entitlement;
        }
        finally { _gate.Release(); }
    }

    public async Task<StandaloneEntitlement> ProvisionAdministratorAsync(
        IStandaloneAdminBootstrapStore administrators, string username, string password, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var key = await OpenExistingAsync(cancellationToken);
            var previous = store.Load(key) ?? throw new InvalidOperationException("No standalone activation exists.");
            // Obtain a fresh short-lived setup grant without asking for the license key again.
            var current = await RefreshLockedAsync(previous, key, cancellationToken);
            var now = current.LastTrustedTime;
            if (current.Entitlement.SetupGrant is null || current.Entitlement.SetupGrantId is null ||
                current.Entitlement.DatabaseId is not null)
                throw new CryptographicException("Initial administrator enrollment is no longer available.");
            client.VerifySetup(current.Entitlement.SetupGrant, current.Entitlement, key, current.Entitlement.SetupGrantId, false, now);
            var bootstrap = new WindowsStandaloneV2AdminCredentials(administrators);
            await bootstrap.ProvisionAsync(current.Entitlement, username, password, cancellationToken);
            var committed = await bootstrap.ReadIdentityAsync(current.Entitlement, cancellationToken)
                ?? throw new CryptographicException("The administrator database did not commit.");
            // The database identity and credentials must be durable before
            // asking the authority to confirm. An interrupted confirmation
            // must resume against this exact database, not create a new one.
            var confirmed = await client.ConfirmSetupAsync(current.Entitlement, key, committed, current.Entitlement.SetupGrantId, cancellationToken);
            return store.Save(confirmed, key, Math.Max(now, clock.UtcNow.ToUnixTimeSeconds()), current).Entitlement;
        }
        finally { _gate.Release(); }
    }

    public async Task<StandaloneEntitlement> ResumeAdministratorConfirmationAsync(
        IStandaloneAdminBootstrapStore administrators, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var key = await OpenExistingAsync(cancellationToken);
            var previous = store.Load(key) ?? throw new InvalidOperationException("No standalone activation exists.");
            var current = await RefreshLockedAsync(previous, key, cancellationToken);
            var now = current.LastTrustedTime;
            var bootstrap = new WindowsStandaloneV2AdminCredentials(administrators);
            var committed = await bootstrap.ReadIdentityAsync(current.Entitlement, cancellationToken)
                ?? throw new CryptographicException("The existing database has no matching local administrator enrollment.");
            if (current.Entitlement.DatabaseId is { } confirmed)
            {
                if (confirmed != committed) throw new CryptographicException("The confirmed database identity changed.");
                return current.Entitlement;
            }
            var result = await client.ConfirmSetupAsync(current.Entitlement, key, committed,
                current.Entitlement.SetupGrantId!, cancellationToken);
            return store.Save(result, key, Math.Max(now, clock.UtcNow.ToUnixTimeSeconds()), current).Entitlement;
        }
        finally { _gate.Release(); }
    }

    // This is identity evidence for read-only archive access, never operational
    // authority. It still requires the registered key and committed confirmation.
    public async Task<StandaloneEntitlement?> ReadConfirmedIdentityAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var key = await OpenExistingAsync(cancellationToken);
            var saved = store.Load(key);
            return saved?.Entitlement.DatabaseId is not null && saved.Entitlement.SetupConfirmation is not null
                ? saved.Entitlement : null;
        }
        finally { _gate.Release(); }
    }

    private async Task<WindowsStandaloneEntitlementStore.State> RefreshLockedAsync(
        WindowsStandaloneEntitlementStore.State previous, IStandaloneDeviceKey key, CancellationToken ct)
    {
        try
        {
            var received = await client.RefreshAsync(previous.Entitlement, key, ct);
            var trusted = Math.Max(previous.LastTrustedTime, Math.Max(clock.UtcNow.ToUnixTimeSeconds(), received.IssuedAt));
            return store.Save(received, key, trusted, previous, onlineVerified: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (!StandaloneVerificationFailure.IsTemporary(error, ct))
        {
            // Never fall back to the former entitlement after an explicit denial
            // or invalid authority response. Persist the fence before returning.
            store.Observe(previous, clock.UtcNow.ToUnixTimeSeconds(), denied: true);
            throw;
        }
    }

    /// <summary>Sign only a local migration-decision assertion with the
    /// confirmed installation key. This does not request or authorize a transfer.</summary>
    internal async Task<byte[]> SignMigrationDecisionAsync(
        StandaloneEntitlement expected, string payload, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            using var key = await OpenExistingAsync(ct);
            var saved = store.Load(key) ?? throw new CryptographicException("No confirmed standalone activation exists.");
            var current = saved.Entitlement;
            var now = clock.UtcNow.ToUnixTimeSeconds();
            if (saved.Denied || current.SetupConfirmation is null || current.DatabaseId is null ||
                current.TenantId != expected.TenantId || current.SubscriptionId != expected.SubscriptionId ||
                current.LicenseId != expected.LicenseId || current.LicenseVersion != expected.LicenseVersion ||
                current.ActivationId != expected.ActivationId || current.DeviceId != expected.DeviceId ||
                current.DatabaseId != expected.DatabaseId || current.Revision != expected.Revision ||
                current.Token != expected.Token || now < saved.LastTrustedTime || now >= current.ExpiresAt ||
                !payload.StartsWith("darmaltoon.standalone.migration-decision.v1\n", StringComparison.Ordinal) ||
                payload.Length > 2048)
                throw new CryptographicException("A current matching confirmed standalone activation is required.");
            return key.Sign(payload);
        }
        finally { _gate.Release(); }
    }

    private async Task<WindowsStandaloneDeviceKey> OpenExistingAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(paths.InstallationIdPath) ||
            !File.Exists(Path.Combine(paths.LicensingDirectory, DetachedProtectedAggregateStore.StandaloneStateName)) ||
            !File.Exists(Path.Combine(paths.LicensingDirectory, "device-key-v2.provider")))
            throw new CryptographicException("Standalone identity or entitlement is missing. Authorized recovery is required.");
        var id = await identity.GetOrCreateAsync(cancellationToken);
        var key = WindowsStandaloneDeviceKey.OpenOrCreate(paths, id);
        try { ProveLocalKey(key); return key; }
        catch { key.Dispose(); throw; }
    }

    private static void ProveLocalKey(IStandaloneDeviceKey key)
    {
        var challenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var publicKey = ECDsa.Create();
        publicKey.ImportFromPem(key.PublicKeyPem);
        if (!publicKey.VerifyData(System.Text.Encoding.UTF8.GetBytes(challenge), key.Sign(challenge),
            HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            throw new CryptographicException("The installed device key cannot prove possession.");
    }
}
