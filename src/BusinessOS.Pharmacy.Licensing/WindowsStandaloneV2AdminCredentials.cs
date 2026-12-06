using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Local credentials for the verified v2 enrollment. Only the activation
/// coordinator may call the initializer after checking a current signed grant.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsStandaloneV2AdminCredentials(IStandaloneAdminBootstrapStore store)
{
    private const int Work = 600_000;

    internal async Task ProvisionAsync(StandaloneEntitlement authorized, string username, string password,
        CancellationToken cancellationToken)
    {
        var name = Normalize(username);
        if (name is null || !ValidPassword(password))
            throw new ArgumentException("Choose a valid local administrator username and password.");
        if (authorized.SetupGrantId is null || authorized.SetupGrant is null || authorized.DatabaseId is not null)
            throw new CryptographicException("A verified initial setup grant is required.");
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Work, HashAlgorithmName.SHA256, 32);
        try
        {
            await store.InitializeNewDatabaseAsync(authorized.TenantId, databaseId =>
            {
                var record = new Credential(databaseId, authorized.SetupGrantId, authorized.TenantId,
                    authorized.SubscriptionId, authorized.LicenseId, authorized.LicenseVersion, authorized.ActivationId,
                    authorized.DeviceId, name, salt, hash);
                var plain = JsonSerializer.SerializeToUtf8Bytes(record);
                try { return ProtectedData.Protect(plain, Entropy(databaseId), DataProtectionScope.CurrentUser); }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(salt);
            CryptographicOperations.ZeroMemory(hash);
        }
    }

    internal async Task<Guid?> ReadIdentityAsync(StandaloneEntitlement entitlement, CancellationToken cancellationToken)
    {
        var saved = await store.ReadAsync(entitlement.TenantId, cancellationToken);
        if (saved is null) return null;
        var record = Read(saved, entitlement);
        try { return record.DatabaseId; }
        finally { Clear(record); }
    }

    internal async Task<string> OwnerNameAsync(StandaloneEntitlement entitlement, CancellationToken cancellationToken)
    {
        var saved = await store.ReadAsync(entitlement.TenantId, cancellationToken)
            ?? throw new CryptographicException("The confirmed administrator record is missing.");
        var record = Read(saved, entitlement);
        try
        {
            if (record.DatabaseId != entitlement.DatabaseId)
                throw new CryptographicException("The administrator database does not match the confirmed installation.");
            return record.Username;
        }
        finally { Clear(record); }
    }

    internal async Task<string?> VerifyAsync(StandaloneEntitlement entitlement, string username, string password,
        CancellationToken cancellationToken)
    {
        var name = Normalize(username);
        if (name is null || !ValidPassword(password) || entitlement.DatabaseId is null || entitlement.SetupConfirmation is null)
            return null;
        var saved = await store.ReadAsync(entitlement.TenantId, cancellationToken);
        if (saved is null) return null;
        var record = Read(saved, entitlement);
        try
        {
            if (record.DatabaseId != entitlement.DatabaseId || record.Username != name) return null;
            var computed = Rfc2898DeriveBytes.Pbkdf2(password, record.Salt, Work, HashAlgorithmName.SHA256, 32);
            try { return CryptographicOperations.FixedTimeEquals(record.Hash, computed) ? record.Username : null; }
            finally { CryptographicOperations.ZeroMemory(computed); }
        }
        finally { Clear(record); }
    }

    private static Credential Read(ProtectedStandaloneAdminRecord saved, StandaloneEntitlement entitlement)
    {
        var plain = ProtectedData.Unprotect(saved.Envelope, Entropy(saved.DatabaseInstanceId), DataProtectionScope.CurrentUser);
        Credential? record = null;
        try
        {
            record = JsonSerializer.Deserialize<Credential>(plain);
            if (record is null || record.DatabaseId != saved.DatabaseInstanceId || record.TenantId != saved.TenantId ||
                record.TenantId != entitlement.TenantId || record.SubscriptionId != entitlement.SubscriptionId ||
                record.LicenseId != entitlement.LicenseId || record.LicenseVersion != entitlement.LicenseVersion ||
                record.ActivationId != entitlement.ActivationId || record.DeviceId != entitlement.DeviceId ||
                record.GrantId != entitlement.SetupGrantId || record.Salt is not { Length: 16 } ||
                record.Hash is not { Length: 32 } || Normalize(record.Username) != record.Username)
                throw new CryptographicException("The protected administrator identity does not match the enrollment.");
            return record;
        }
        catch
        {
            if (record is not null) Clear(record);
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static string? Normalize(string name)
    {
        var value = name.Trim().ToLowerInvariant();
        return value.Length is >= 3 and <= 48 && value[0] is >= 'a' and <= 'z' &&
            value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-' or '.')
            ? value : null;
    }

    private static bool ValidPassword(string password) =>
        password.Length is >= 12 and <= 128 && !string.IsNullOrWhiteSpace(password) && !password.Any(char.IsControl);

    private static byte[] Entropy(Guid databaseId) => Encoding.UTF8.GetBytes("Darmaltoon.Standalone.Admin.v2:" + databaseId.ToString("N"));

    private static void Clear(Credential record)
    {
        if (record.Salt is not null) CryptographicOperations.ZeroMemory(record.Salt);
        if (record.Hash is not null) CryptographicOperations.ZeroMemory(record.Hash);
    }

    private sealed record Credential(Guid DatabaseId, string GrantId, string TenantId, string SubscriptionId,
        string LicenseId, int LicenseVersion, string ActivationId, string DeviceId, string Username, byte[] Salt, byte[] Hash);
}
