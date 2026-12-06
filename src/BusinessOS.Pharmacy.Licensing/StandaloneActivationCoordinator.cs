using System.Runtime.Versioning;
using System.Security.Cryptography;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;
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
            var received = await client.RefreshAsync(previous.Entitlement, key, cancellationToken);
            var trusted = Math.Max(previous.LastTrustedTime, Math.Max(clock.UtcNow.ToUnixTimeSeconds(), received.IssuedAt));
            return store.Save(received, key, trusted, previous).Entitlement;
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
            if (now < saved.LastTrustedTime || now >= saved.Entitlement.ExpiresAt)
                return null;
            if (now > saved.LastTrustedTime)
                saved = store.Save(saved.Entitlement, key, now, saved);
            return saved.Entitlement;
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
