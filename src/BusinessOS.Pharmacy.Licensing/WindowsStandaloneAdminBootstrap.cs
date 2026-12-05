using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Domain.Licensing;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Unregistered first-owner credential setup; does not issue roles or sessions.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsStandaloneAdminBootstrap(
    StandaloneAdminGrantVerifier grants,
    ISignedLeaseVerifier leases,
    IStandaloneAdminBootstrapStore store)
{
    private const int Work = 600_000;
    private const int MinPasswordLength = 12;
    private const int MaxPasswordLength = 128;

    public async Task ProvisionAsync(
        string grantToken, string exactLease, string installationDeviceId, DateTimeOffset trustedNow,
        string username, string password, CancellationToken cancellationToken = default)
    {
        var grant = grants.Verify(grantToken, exactLease, installationDeviceId, trustedNow);
        var identity = NormalizeUsername(username) ?? throw new ArgumentException("Choose a valid local administrator name.", nameof(username));
        if (!ValidPassword(password))
            throw new ArgumentException("Use a local administrator password between 12 and 128 characters.", nameof(password));

        cancellationToken.ThrowIfCancellationRequested();
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Work, HashAlgorithmName.SHA256, 32);
        try
        {
            await store.InitializeNewDatabaseAsync(grant.Lease.TenantId, databaseId =>
            {
                var state = new CredentialState(databaseId, grant.Id, grant.Lease.TenantId, grant.Lease.SubscriptionId,
                    grant.Lease.LicenseId, grant.Lease.LicenseVersion, grant.Lease.ActivationId,
                    installationDeviceId, identity, salt, hash);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(state);
                try
                {
                    return ProtectedData.Protect(bytes, Entropy(databaseId), DataProtectionScope.CurrentUser);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(bytes);
                }
            }, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hash);
            CryptographicOperations.ZeroMemory(salt);
        }
    }

    // Credential check only. The future standalone session host must still
    // establish trusted current licensing/revocation and enforce app permissions.
    public async Task<bool> VerifyPasswordAsync(
        string exactLease, string installationDeviceId, DateTimeOffset trustedNow, string username, string password,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeUsername(username);
        if (normalized is null || !ValidPassword(password) || exactLease is not { Length: > 0 and <= 8192 })
            return false;

        try
        {
            var lease = leases.Verify(exactLease);
            if (!lease.IsOfflineLeaseValidAt(trustedNow) || lease.DeviceId != installationDeviceId ||
                lease.SubscriptionState is not (SubscriptionState.Active or SubscriptionState.Trial) ||
                lease.SubscriptionExpiresAt is { } endsAt && endsAt <= trustedNow ||
                lease.SubscriptionState == SubscriptionState.Trial && lease.TrialExpiresAt is { } trialEnd && trialEnd <= trustedNow)
                return false;

            var saved = await store.ReadAsync(lease.TenantId, cancellationToken);
            if (saved is null) return false;
            var clear = ProtectedData.Unprotect(saved.Envelope, Entropy(saved.DatabaseInstanceId), DataProtectionScope.CurrentUser);
            CredentialState? state = null;
            try
            {
                state = JsonSerializer.Deserialize<CredentialState>(clear);
                if (state is null || state.DatabaseId != saved.DatabaseInstanceId || state.TenantId != saved.TenantId ||
                    state.TenantId != lease.TenantId || state.SubscriptionId != lease.SubscriptionId || state.LicenseId != lease.LicenseId ||
                    state.LicenseVersion != lease.LicenseVersion || state.ActivationId != lease.ActivationId ||
                    state.DeviceId != lease.DeviceId || state.Username != normalized ||
                    state.Salt is not { Length: 16 } || state.Hash is not { Length: 32 } ||
                    string.IsNullOrWhiteSpace(state.GrantId))
                    return false;

                var computed = Rfc2898DeriveBytes.Pbkdf2(password, state.Salt, Work, HashAlgorithmName.SHA256, 32);
                try { return CryptographicOperations.FixedTimeEquals(computed, state.Hash); }
                finally { CryptographicOperations.ZeroMemory(computed); }
            }
            finally
            {
                if (state?.Salt is { } salt) CryptographicOperations.ZeroMemory(salt);
                if (state?.Hash is { } hash) CryptographicOperations.ZeroMemory(hash);
                CryptographicOperations.ZeroMemory(clear);
            }
        }
        catch (Exception error) when (error is CryptographicException or JsonException or FormatException or ArgumentException or InvalidOperationException or OverflowException)
        {
            return false;
        }
    }

    private static string? NormalizeUsername(string name)
    {
        var value = name.Trim().ToLowerInvariant();
        return value.Length is >= 3 and <= 48 &&
            value[0] is >= 'a' and <= 'z' &&
            value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-' or '.')
            ? value : null;
    }

    private static bool ValidPassword(string password) =>
        password.Length is >= MinPasswordLength and <= MaxPasswordLength &&
        !string.IsNullOrWhiteSpace(password) && !password.Any(char.IsControl);

    private static byte[] Entropy(Guid databaseId) => Encoding.UTF8.GetBytes("Darmaltoon.Standalone.Admin.v1:" + databaseId.ToString("N"));

    private sealed record CredentialState(Guid DatabaseId, string GrantId, string TenantId, string SubscriptionId,
        string LicenseId, int LicenseVersion, string ActivationId, string DeviceId, string Username, byte[] Salt, byte[] Hash);
}
