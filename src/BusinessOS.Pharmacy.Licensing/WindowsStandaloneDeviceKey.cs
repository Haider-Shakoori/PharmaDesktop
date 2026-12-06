using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;

namespace BusinessOS.Pharmacy.Licensing;

public interface IStandaloneDeviceKey : IDisposable
{
    string DeviceId { get; }
    string PublicKeyPem { get; }
    string ProviderName { get; }
    byte[] Sign(string payload);
}

/// <summary>
/// Persistent Windows CNG device key. TPM preferred; software fallback is
/// nonexportable and permitted only when creating a new identity, not after
/// a previously enrolled key becomes inaccessible.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsStandaloneDeviceKey : IStandaloneDeviceKey
{
    private static readonly CngProvider Tpm = new("Microsoft Platform Crypto Provider");
    private static readonly CngProvider Software = CngProvider.MicrosoftSoftwareKeyStorageProvider;
    private readonly CngKey _key;
    private readonly ECDsaCng _signer;
    public string DeviceId { get; }
    public string PublicKeyPem { get; }
    public string ProviderName { get; }

    private WindowsStandaloneDeviceKey(string deviceId, CngKey key, string providerName)
    {
        DeviceId = deviceId;
        _key = key;
        ProviderName = providerName;
        try
        {
            if (key.Algorithm != CngAlgorithm.ECDsaP256 || key.ExportPolicy != CngExportPolicies.None)
                throw new CryptographicException("The enrolled device key is not an eligible nonexportable P-256 key.");
            _signer = new ECDsaCng(key);
            PublicKeyPem = _signer.ExportSubjectPublicKeyInfoPem();
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    public static WindowsStandaloneDeviceKey OpenOrCreate(IApplicationPaths paths, string installationId)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        if (!Guid.TryParseExact(installationId, "D", out var id))
            throw new CryptographicException("Invalid installation identity.");
        var deviceId = id.ToString("D");
        Directory.CreateDirectory(paths.LicensingDirectory);
        var name = "Darmaltoon.Licensing.V2." + deviceId;
        var marker = Path.Combine(paths.LicensingDirectory, "device-key-v2.provider");
        using var gate = new FileStream(marker + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (File.Exists(marker))
        {
            var text = File.ReadAllText(marker);
            var provider = text switch
            {
                "tpm" => Tpm,
                "software" => Software,
                _ => throw new CryptographicException("Invalid enrolled key provider."),
            };
            // No replacement or provider downgrade on failure.
            return new WindowsStandaloneDeviceKey(deviceId, CngKey.Open(name, provider), text);
        }

        // Recover an interrupted first registration without creating a second key.
        var tpmExists = ExistsTpm(name);
        var softwareExists = CngKey.Exists(name, Software);
        if (tpmExists && softwareExists)
            throw new CryptographicException("Ambiguous enrolled device key.");
        CngKey key;
        string selected;
        if (softwareExists)
        {
            key = CngKey.Open(name, Software);
            selected = "software";
        }
        else if (tpmExists)
        {
            key = CngKey.Open(name, Tpm);
            selected = "tpm";
        }
        else
        {
            // An existing activation must not silently acquire a replacement.
            if (File.Exists(paths.ActivationStatePath) ||
                File.Exists(Path.Combine(paths.LicensingDirectory, DetachedProtectedAggregateStore.StandaloneStateName)) ||
                File.Exists(Path.Combine(paths.LicensingDirectory, DetachedProtectedAggregateStore.ConnectedStateName)))
                throw new CryptographicException("Existing activation requires authorized device recovery.");
            try
            {
                key = Create(name, Tpm);
                selected = "tpm";
            }
            catch (CryptographicException error) when (TpmUnavailable(error))
            {
                key = Create(name, Software);
                selected = "software";
            }
        }

        var identity = new WindowsStandaloneDeviceKey(deviceId, key, selected);
        try
        {
            using var output = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            output.Write(Encoding.UTF8.GetBytes(selected));
            output.Flush(flushToDisk: true);
            return identity;
        }
        catch
        {
            identity.Dispose();
            throw;
        }
    }

    private static CngKey Create(string name, CngProvider provider) => CngKey.Create(
        CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters
        {
            Provider = provider,
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.Signing,
        });

    private static bool ExistsTpm(string name)
    {
        try { return CngKey.Exists(name, Tpm); }
        catch (CryptographicException error) when (TpmUnavailable(error)) { return false; }
    }

    private static bool TpmUnavailable(CryptographicException error) =>
        error.HResult is unchecked((int)0x80090029) or unchecked((int)0x80090030);

    public byte[] Sign(string payload) => _signer.SignData(
        Encoding.UTF8.GetBytes(payload), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

    public void Dispose()
    {
        _signer.Dispose();
        _key.Dispose();
    }
}
