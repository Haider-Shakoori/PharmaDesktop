using System.Net;
using System.Security.Cryptography;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Domain.Licensing;
using Microsoft.Extensions.Options;

namespace BusinessOS.Pharmacy.Licensing;

public sealed record LanLicenseCheck(EntitlementSnapshot Entitlement, bool VerifiedOnline, DateTimeOffset TrustedNow);

/// <summary>Optional authority fence; no released configuration registers a consumer yet.</summary>
public interface ILanRefreshDenialFence
{
    void DemandAdmission(ActivationState cached, string device, DateTimeOffset trustedNow, string? candidateLease = null);
    void RecordDenial(string signedEvidence, ActivationState cached, string device, DateTimeOffset trustedNow);
}

public sealed class LanSignedDenialException(string signedEvidence)
    : LicenseApiException("Signed licensing authority denial.", false, HttpStatusCode.Unauthorized)
{
    public string SignedEvidence { get; } = signedEvidence;
}

/// <summary>Read-only activation check for the independent LAN executable.</summary>
public sealed class LanStartupLicense(
    IApplicationPaths paths,
    IActivationStore activation,
    ISignedLeaseVerifier verifier,
    ILicenseActivationClient client,
    IClock clock,
    IOptions<LicenseApiOptions> options,
    ILanRefreshDenialFence? denialFence = null)
{
    public async Task<LanLicenseCheck?> CheckAsync(CancellationToken cancellationToken = default)
    {
        var state = await activation.LoadAsync(cancellationToken);
        if (state is null || string.IsNullOrWhiteSpace(state.LeaseToken) || !File.Exists(paths.InstallationIdPath))
            return null;

        var deviceOnDisk = (await File.ReadAllTextAsync(paths.InstallationIdPath, cancellationToken)).Trim();
        if (!Guid.TryParse(deviceOnDisk, out var parsedDevice))
            return null;

        var device = parsedDevice.ToString("D");
        if (!string.Equals(device, state.DeviceId, StringComparison.OrdinalIgnoreCase))
            return null;

        var cached = verifier.Verify(state.LeaseToken);
        if (!string.Equals(device, cached.DeviceId, StringComparison.OrdinalIgnoreCase) ||
            cached.LicenseVersion < 1 || string.IsNullOrWhiteSpace(cached.ActivationId) || string.IsNullOrWhiteSpace(cached.TenantId) ||
            !TryGetTrustedTime(state, out var beforeRefresh))
            return null;

        denialFence?.DemandAdmission(state, device, beforeRefresh);
        EntitlementSnapshot candidate;
        var candidateLease = state.LeaseToken;
        var serverTime = DateTimeOffset.MinValue;
        var verifiedOnline = true;
        try
        {
            var envelope = await client.RefreshAsync(
                state.LeaseToken, new LicenseRefreshRequest(device, Environment.MachineName, null), cancellationToken);
            candidateLease = envelope.Data.LeaseToken;
            candidate = verifier.Verify(candidateLease);
            serverTime = envelope.ServerTime;
            if (!string.Equals(candidate.ActivationId, envelope.Data.ActivationId, StringComparison.Ordinal) ||
                !string.Equals(candidate.ActivationId, cached.ActivationId, StringComparison.Ordinal) ||
                !string.Equals(candidate.LicenseId, cached.LicenseId, StringComparison.Ordinal) ||
                !string.Equals(candidate.SubscriptionId, cached.SubscriptionId, StringComparison.Ordinal) ||
                !string.Equals(candidate.TenantId, cached.TenantId, StringComparison.Ordinal) ||
                !string.Equals(candidate.DeviceId, cached.DeviceId, StringComparison.OrdinalIgnoreCase) ||
                candidate.LicenseVersion < cached.LicenseVersion || candidate.IssuedAt < cached.IssuedAt)
                throw new CryptographicException("The LAN refresh did not match the protected installation.");
        }
        catch (LanSignedDenialException exception) when (denialFence is not null && !cancellationToken.IsCancellationRequested)
        {
            if (!TryGetTrustedTime(state, out var observation))
                throw new CryptographicException("Trusted time for the signed denial could not be established.");
            denialFence.RecordDenial(exception.SignedEvidence, state, device, observation);
            throw new LicenseApiException("The licensing authority rejected this activation.", false, HttpStatusCode.Unauthorized);
        }
        catch (LicenseApiException exception)
            when (!cancellationToken.IsCancellationRequested && StartupLicenseRefresh.IsTransportUnavailable(exception))
        {
            // Only DNS/connection loss or HTTP client timeout permits offline startup.
            candidate = cached;
            verifiedOnline = false;
        }

        // No SaveAsync: the desktop remains the writer of activation state.
        // Do not use a decision computed against a different activation revision.
        var current = await activation.LoadAsync(cancellationToken);
        var currentDeviceOnDisk = (await File.ReadAllTextAsync(paths.InstallationIdPath, cancellationToken)).Trim();
        if (current is null || current.LeaseToken != state.LeaseToken || current.DeviceId != state.DeviceId ||
            current.LastServerTime != state.LastServerTime || current.LastTrustedLocalTime != state.LastTrustedLocalTime ||
            !string.Equals(currentDeviceOnDisk, deviceOnDisk, StringComparison.Ordinal) ||
            !TryGetTrustedTime(current, out var now))
            return null;

        // Unsigned envelope metadata may make the check stricter, never older.
        var trustedNow = serverTime > now ? serverTime : now;
        denialFence?.DemandAdmission(current, device, trustedNow, candidateLease);
        if (!candidate.IsOfflineLeaseValidAt(trustedNow) ||
            candidate.SubscriptionState is not (SubscriptionState.Active or SubscriptionState.Trial or SubscriptionState.GracePeriod) ||
            candidate.SubscriptionExpiresAt is { } end && trustedNow >= end ||
            candidate.SubscriptionState == SubscriptionState.Trial && candidate.TrialExpiresAt is { } trialEnd && trustedNow >= trialEnd)
            return null;

        return new LanLicenseCheck(candidate, verifiedOnline, trustedNow);
    }

    private bool TryGetTrustedTime(ActivationState state, out DateTimeOffset trustedNow)
    {
        var utcNow = clock.UtcNow;
        trustedNow = utcNow > state.LastServerTime ? utcNow : state.LastServerTime;
        return utcNow + TimeSpan.FromMinutes(options.Value.ClockRollbackToleranceMinutes) >= state.LastTrustedLocalTime;
    }
}
