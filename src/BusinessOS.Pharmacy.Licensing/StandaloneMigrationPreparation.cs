using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Backup;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Application.Abstractions.Time;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>
/// Local preparation only. A verified SQLite backup is not a normalized
/// cloud import, customer consent receipt, or authorization to change edition.
/// Only explicit review operations use the metadata-only licensing transport.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class StandaloneMigrationPreparation(
    StandaloneRuntimeLicense runtime,
    IStandaloneAdminBootstrapStore administrators,
    IUserSessionService sessions,
    ILocalBackupService backups,
    IStandaloneMigrationExporter exporter,
    StandaloneActivationCoordinator coordinator,
    IClock clock,
    StandaloneActivationClient client)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _failures;
    private long _lastFailure;
    private (StandaloneMigrationSnapshot Snapshot, string Digest, long PreparedStamp)? _pending;
    private StandaloneMigrationReview? _review;

    public async Task<StandaloneMigrationSnapshot> PrepareAsync(
        string username, string password, CancellationToken ct = default) =>
        (await PrepareCoreAsync(username, password, false, ct)).Snapshot;

    /// <summary>Explicit local export. The returned data is sensitive and must
    /// not be logged, automatically persisted or sent to a remote endpoint.</summary>
    public async Task<(StandaloneMigrationSnapshot Snapshot, byte[] Source)> PrepareExportAsync(
        string username, string password, CancellationToken ct = default)
    {
        var result = await PrepareCoreAsync(username, password, true, ct);
        return (result.Snapshot, result.Source!);
    }

    private async Task<(StandaloneMigrationSnapshot Snapshot, byte[]? Source)> PrepareCoreAsync(
        string username, string password, bool export, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _pending = null;
            _review = null;
            var identity = runtime.Identity
                ?? throw new InvalidOperationException("A confirmed standalone installation is required.");
            RequireOwner(identity);
            runtime.DemandWrite();
            if (_failures >= 5 && Stopwatch.GetElapsedTime(_lastFailure) < TimeSpan.FromSeconds(30))
                throw new InvalidOperationException("Try again in 30 seconds.");
            var owner = await new WindowsStandaloneV2AdminCredentials(administrators)
                .VerifyAsync(identity, username, password, ct);
            if (owner is null)
            {
                _lastFailure = Stopwatch.GetTimestamp();
                _failures = Math.Min(5, _failures + 1);
                throw new UnauthorizedAccessException("Reconfirm the locally enrolled owner credentials.");
            }
            _failures = 0;

            RequireCurrent(identity);
            var created = await backups.CreateAsync(identity.TenantId, ct);
            var checkedBackup = await backups.VerifyAsync(created.FullPath, identity.TenantId, ct);
            if (!checkedBackup.IsValid || checkedBackup.Backup is not { } verified)
                throw new InvalidOperationException("The migration preparation backup could not be verified.");

            RequireCurrent(identity);
            if (!StringComparer.OrdinalIgnoreCase.Equals(created.Sha256, verified.Sha256) ||
                created.DatabaseInstanceId != verified.DatabaseInstanceId || created.Length != verified.Length)
                throw new InvalidOperationException("The prepared backup changed during verification.");

            var snapshot = StandaloneMigrationSnapshot.FromVerified(identity, verified, clock.UtcNow);
            var source = export ? await exporter.ExportAsync(verified, identity.SubscriptionId, identity.Revision, ct) : null;
            RequireCurrent(identity);
            if (source is not null)
                _pending = (snapshot, Convert.ToHexStringLower(SHA256.HashData(source)), Stopwatch.GetTimestamp());
            return (snapshot, source);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Sign a local owner decision for an explicitly reviewed, exact
    /// export. Challenge and scope are provided by the review workflow; this
    /// receipt alone cannot authorize transfer or change the subscription.</summary>
    public async Task<StandaloneMigrationConsentReceipt> SignDecisionAsync(
        string username, string password, string scopeDigest, string sourceDigest,
        string challengeId, bool consent, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var identity = runtime.Identity
                ?? throw new InvalidOperationException("A confirmed standalone installation is required.");
            RequireCurrent(identity);
            if (_pending is not { } pending ||
                Stopwatch.GetElapsedTime(pending.PreparedStamp) >= TimeSpan.FromMinutes(10) ||
                pending.Digest != sourceDigest ||
                pending.Snapshot.TenantId != identity.TenantId ||
                pending.Snapshot.SubscriptionId != identity.SubscriptionId ||
                pending.Snapshot.ActivationId != identity.ActivationId ||
                pending.Snapshot.DatabaseId != identity.DatabaseId ||
                pending.Snapshot.Revision != identity.Revision)
                throw new InvalidOperationException("Prepare and review a fresh exact migration export.");
            if (_failures >= 5 && Stopwatch.GetElapsedTime(_lastFailure) < TimeSpan.FromSeconds(30))
                throw new InvalidOperationException("Try again in 30 seconds.");
            var owner = await new WindowsStandaloneV2AdminCredentials(administrators)
                .VerifyAsync(identity, username, password, ct);
            if (owner is null)
            {
                _lastFailure = Stopwatch.GetTimestamp();
                _failures = Math.Min(5, _failures + 1);
                throw new UnauthorizedAccessException("Reconfirm the locally enrolled owner credentials.");
            }
            _failures = 0;
            RequireCurrent(identity);
            var payload = StandaloneMigrationConsentReceipt.Payload(
                pending.Snapshot, identity.DeviceId, scopeDigest, sourceDigest, challengeId,
                consent, clock.UtcNow.ToUnixTimeSeconds());
            var signature = await coordinator.SignMigrationDecisionAsync(identity, payload, ct);
            RequireCurrent(identity);
            _pending = null;
            return new StandaloneMigrationConsentReceipt(payload, Convert.ToBase64String(signature));
        }
        finally { _gate.Release(); }
    }

    public async Task<StandaloneMigrationReview> PrepareReviewAsync(
        string username, string password, CancellationToken ct = default)
    {
        var (snapshot, source) = await PrepareExportAsync(username, password, ct);
        string digest;
        try { digest = Convert.ToHexStringLower(SHA256.HashData(source)); }
        finally { CryptographicOperations.ZeroMemory(source); }
        await _gate.WaitAsync(ct);
        try
        {
            var identity = runtime.Identity ?? throw new InvalidOperationException("No confirmed installation.");
            RequireCurrent(identity);
            if (_pending is not { } pending || pending.Snapshot != snapshot || pending.Digest != digest ||
                snapshot.TenantId != identity.TenantId || snapshot.SubscriptionId != identity.SubscriptionId ||
                snapshot.ActivationId != identity.ActivationId || snapshot.DatabaseId != identity.DatabaseId ||
                snapshot.Revision != identity.Revision)
                throw new InvalidOperationException("The prepared export changed.");
            var review = await client.ReviewMigrationAsync(identity, snapshot, digest, ct);
            RequireCurrent(identity);
            _review = review;
            return review;
        }
        finally { _gate.Release(); }
    }

    public async Task<string> SubmitReviewAsync(string username, string password,
        StandaloneMigrationReview review, bool consent, CancellationToken ct = default)
    {
        // The only review eligible for the explicit submit operation is the
        // exact server response obtained for this local preparation.
        if (!ReferenceEquals(_review, review) || review.ExpiresAt <= clock.UtcNow.ToUnixTimeSeconds())
            throw new InvalidOperationException("Prepare a new migration review.");
        var receipt = await SignDecisionAsync(username, password, review.ScopeDigest,
            review.SourceDigest, review.ChallengeId, consent, ct);
        await _gate.WaitAsync(ct);
        try
        {
            var identity = runtime.Identity ?? throw new InvalidOperationException("No confirmed installation.");
            RequireCurrent(identity);
            if (!ReferenceEquals(_review, review) || review.ExpiresAt <= clock.UtcNow.ToUnixTimeSeconds() ||
                identity.TenantId != review.Snapshot.TenantId || identity.SubscriptionId != review.Snapshot.SubscriptionId ||
                identity.ActivationId != review.Snapshot.ActivationId || identity.DatabaseId != review.Snapshot.DatabaseId ||
                identity.Revision != review.Snapshot.Revision)
                throw new InvalidOperationException("The migration review changed.");
            _review = null;
            return await client.SubmitMigrationDecisionAsync(identity, review, receipt, consent, ct);
        }
        finally { _gate.Release(); }
    }

    private void RequireOwner(StandaloneEntitlement identity)
    {
        var session = sessions.Current;
        if (session is null || session.UserId != "standalone-owner" ||
            !session.Roles.Contains("owner") || session.TenantId != identity.TenantId ||
            session.ActivationId != identity.ActivationId || session.DeviceId != identity.DeviceId)
            throw new UnauthorizedAccessException("The confirmed standalone owner must be signed in.");
    }

    private void RequireCurrent(StandaloneEntitlement identity)
    {
        RequireOwner(identity);
        runtime.DemandWrite();
        var current = runtime.Identity;
        if (current is null || current.TenantId != identity.TenantId ||
            current.SubscriptionId != identity.SubscriptionId || current.LicenseId != identity.LicenseId ||
            current.LicenseVersion != identity.LicenseVersion || current.Revision != identity.Revision ||
            current.ActivationId != identity.ActivationId || current.DeviceId != identity.DeviceId ||
            current.DatabaseId != identity.DatabaseId)
            throw new InvalidOperationException("The installation changed during migration preparation.");
    }
}

/// <summary>
/// Local backup evidence only. BackupSha256 is a file checksum, not the
/// normalized cross-platform source manifest digest. Do not upload this
/// snapshot or treat it as proof of completed reconciliation.
/// </summary>
public sealed record StandaloneMigrationSnapshot(
    string TenantId, string SubscriptionId, int Revision, string ActivationId,
    Guid DatabaseId, string BackupSha256, long BackupLength,
    string LatestMigration, DateTimeOffset PreparedAt)
{
    public static StandaloneMigrationSnapshot FromVerified(
        StandaloneEntitlement identity, LocalBackupSnapshot backup, DateTimeOffset now)
    {
        if (identity.DatabaseId is not { } databaseId || databaseId == Guid.Empty ||
            !backup.IsVerified || backup.TenantId != identity.TenantId ||
            backup.DatabaseInstanceId != databaseId || backup.Length <= 0 ||
            backup.Sha256.Length != 64 || !backup.Sha256.All(Uri.IsHexDigit) ||
            string.IsNullOrWhiteSpace(backup.LatestMigration) ||
            now.ToUnixTimeSeconds() < identity.IssuedAt || now.ToUnixTimeSeconds() >= identity.ExpiresAt)
            throw new InvalidOperationException("Backup evidence does not match the current confirmed installation.");

        return new(identity.TenantId, identity.SubscriptionId, identity.Revision, identity.ActivationId,
            databaseId, backup.Sha256.ToLowerInvariant(), backup.Length, backup.LatestMigration, now);
    }
}
