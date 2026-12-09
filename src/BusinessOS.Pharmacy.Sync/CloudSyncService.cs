using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Domain.Authentication;

namespace BusinessOS.Pharmacy.Sync;

public sealed class CloudSyncService : ICloudSyncService
{
    private static readonly string[] PullStreams =
        ["branches", "stock_locations", "medicines", "inventory", "purchase_orders", "suppliers", "customers", "permissions", "roles", "users", "sales", "purchase_invoices", "supplier_payments", "inventory_adjustments", "expenses", "cashier_shifts", "daily_closings"];

    private readonly ICloudSyncStore _store;
    private readonly ICloudSyncTransport _transport;
    private readonly ILicenseService _licenses;
    private readonly IUserSessionService _sessions;
    private readonly IUserSessionStore _sessionStore;
    private readonly IClock _clock;
    private readonly NetworkConfiguration _network;
    private readonly CloudSyncOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _historyGate = new();
    private UserSessionSnapshot? _historySession;
    private readonly List<CloudSyncHistoryEntry> _history = [];

    public CloudSyncService(
        ICloudSyncStore store,
        ICloudSyncTransport transport,
        ILicenseService licenses,
        IUserSessionService sessions,
        IUserSessionStore sessionStore,
        IClock clock,
        NetworkConfiguration network,
        CloudSyncOptions options)
    {
        _store = store;
        _transport = transport;
        _licenses = licenses;
        _sessions = sessions;
        _sessionStore = sessionStore;
        _clock = clock;
        _network = network;
        _options = options;
    }

    public CloudSyncRunResult LastResult { get; private set; } =
        CloudSyncRunResult.Initial;

    public event Action<CloudSyncRunResult>? ResultUpdated;

    private UserSessionSnapshot? CurrentHistorySession()
    {
        var current = _sessions.Current;
        return _network.Mode != DeploymentMode.Client && current is not null && current.IsValidAt(_clock.UtcNow) ? current : null;
    }

    public IReadOnlyList<CloudSyncHistoryEntry> GetCurrentSessionHistory()
    {
        lock (_historyGate)
        {
            var current = CurrentHistorySession();
            if (current is null || !ReferenceEquals(current, _historySession))
            {
                _history.Clear();
                _historySession = current;
            }
            return _history.ToArray();
        }
    }

    private void RecordHistory(UserSessionSnapshot? started, CloudSyncRunResult result)
    {
        lock (_historyGate)
        {
            var current = CurrentHistorySession();
            if (!ReferenceEquals(current, _historySession))
            {
                _history.Clear();
                _historySession = current;
            }
            if (current is null || !ReferenceEquals(started, current) || result.AttemptedAt is not { } at) return;
            _history.Insert(0, new(at, result.State, result.Pushed, result.Pulled, result.Conflicts));
            if (_history.Count > 20) _history.RemoveRange(20, _history.Count - 20);
        }
    }

    public async Task<CloudSyncRunResult> SyncOnceAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var started = CurrentHistorySession();
            try
            {
                LastResult = await RunCoreAsync(started, cancellationToken);
            }
            catch (Exception exception)
            {
                LastResult = new(
                    CloudSyncRunState.Failed,
                    "Darmaltoon cloud sync failed. Open Details for diagnostic information.",
                    AttemptedAt: _clock.UtcNow,
                    Details: exception.ToString());
            }
            RecordHistory(started, LastResult);
            ResultUpdated?.Invoke(LastResult);
            return LastResult;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<CloudSyncRunResult> RunCoreAsync(
        UserSessionSnapshot? started, CancellationToken cancellationToken)
    {
        var now = _clock.UtcNow;

        if (_network.Mode == DeploymentMode.Client)
        {
            return new(
                CloudSyncRunState.DisabledForClientTerminal,
                "Client Terminals synchronize through the Main Pharmacy Server, not directly with Darmaltoon cloud.",
                AttemptedAt: now);
        }

        var user = _sessions.Current;
        if (user is not null && user.IsValidAt(now) && !ReferenceEquals(user, started))
            return new(CloudSyncRunState.WaitingForSignIn, "The cashier session changed. Retry synchronization.", AttemptedAt: now);
        if (user is null)
        {
            return new(
                CloudSyncRunState.WaitingForSignIn,
                "Cloud synchronization is waiting for a pharmacy user to sign in.",
                AttemptedAt: now);
        }

        if (!user.IsValidAt(now))
        {
            return new(
                CloudSyncRunState.WaitingForSignIn,
                "The desktop user session has expired. Sign in online to resume cloud synchronization.",
                AttemptedAt: now);
        }

        var entitlement = await GetEntitlementAsync(cancellationToken);
        if (entitlement is null)
        {
            return new(
                CloudSyncRunState.LicenseRejected,
                "The signed pharmacy subscription lease must be verified before cloud synchronization can continue.",
                AttemptedAt: now);
        }

        if (!string.Equals(
                user.TenantId,
                entitlement.TenantId,
                StringComparison.Ordinal) ||
            !string.Equals(
                user.ActivationId,
                entitlement.ActivationId,
                StringComparison.Ordinal) ||
            !string.Equals(
                user.DeviceId,
                entitlement.DeviceId,
                StringComparison.OrdinalIgnoreCase))
        {
            return new(
                CloudSyncRunState.Failed,
                "Cloud synchronization was blocked because the signed user and pharmacy activation identities do not match.",
                AttemptedAt: now);
        }

        DesktopSessionState? protectedSession;
        try
        {
            protectedSession =
                await _sessionStore.LoadAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            return new(
                CloudSyncRunState.Failed,
                $"The protected desktop cloud session could not be read: {exception.Message}",
                AttemptedAt: now);
        }

        if (protectedSession is null ||
            string.IsNullOrWhiteSpace(protectedSession.AccessToken))
        {
            return new(
                CloudSyncRunState.WaitingForSignIn,
                "Cloud synchronization is waiting for an online desktop sign-in.",
                AttemptedAt: now);
        }

        if (!string.Equals(
                protectedSession.User.TenantId,
                entitlement.TenantId,
                StringComparison.Ordinal) ||
            !string.Equals(
                protectedSession.User.UserId,
                user.UserId,
                StringComparison.Ordinal) ||
            !string.Equals(
                protectedSession.User.ActivationId,
                entitlement.ActivationId,
                StringComparison.Ordinal))
        {
            return new(
                CloudSyncRunState.Failed,
                "The protected desktop cloud session belongs to a different pharmacy identity.",
                AttemptedAt: now);
        }

        var accessToken = protectedSession.AccessToken;
        CloudSyncPlatformPolicy policy;
        try
        {
            policy = await _transport.GetPolicyAsync(accessToken, cancellationToken);
        }
        catch (CloudSyncAuthorizationException exception)
        {
            return new(CloudSyncRunState.LicenseRejected, exception.Message, AttemptedAt: now);
        }
        catch (CloudSyncTransportException exception)
        {
            return new(
                exception.Retryable ? CloudSyncRunState.Offline : CloudSyncRunState.Failed,
                exception.Message,
                AttemptedAt: now);
        }

        if (!policy.Enabled)
        {
            return new(CloudSyncRunState.DisabledByPlatform, policy.Message, AttemptedAt: now);
        }

        var pushed = 0;
        var pulled = 0;
        var runConflicts = 0;
        var referenceRepairsQueued = 0;

        await _store.RepairReferenceConflictsAsync(
            entitlement.TenantId,
            user.UserId,
            cancellationToken);

        // Reconcile the stock foundation before pushing local sale events. A sale
        // created while this desktop was offline must be validated against the
        // cloud's latest medicines, locations and eligible batch quantities.
        try
        {
            foreach (var stream in new[] { "branches", "stock_locations", "medicines", "inventory" })
            {
                pulled += await PullStreamBeforePushAsync(
                    accessToken,
                    entitlement.TenantId,
                    stream,
                    cancellationToken);
            }
        }
        catch (CloudSyncAuthorizationException exception)
        {
            return new(CloudSyncRunState.LicenseRejected, exception.Message, AttemptedAt: now);
        }
        catch (CloudSyncTransportException exception)
        {
            return new(
                exception.Retryable ? CloudSyncRunState.Offline : CloudSyncRunState.Failed,
                exception.Message,
                AttemptedAt: now);
        }

        var pending = await _store.GetPendingAsync(
            entitlement.TenantId,
            user.UserId,
            _options.BatchSize,
            now,
            cancellationToken);

        if (pending.Count > 0)
        {
            IReadOnlyList<CloudSyncPushAcknowledgement> acknowledgements;
            try
            {
                acknowledgements = await _transport.PushAsync(
                    accessToken,
                    pending,
                    cancellationToken);
            }
            catch (CloudSyncAuthorizationException exception)
            {
                return new(
                    CloudSyncRunState.LicenseRejected,
                    exception.Message,
                    AttemptedAt: now);
            }
            catch (CloudSyncTransportException exception)
            {
                if (exception.Retryable)
                {
                    await _store.DeferAsync(
                        entitlement.TenantId,
                        pending.Select(x => x.IdempotencyKey).ToList(),
                        exception.Message,
                        now + RetryDelay(pending),
                        cancellationToken);
                }

                return new(
                    exception.Retryable
                        ? CloudSyncRunState.Offline
                        : CloudSyncRunState.Failed,
                    exception.Message,
                    AttemptedAt: now);
            }

            var acknowledgementsByKey = acknowledgements
                .GroupBy(x => x.IdempotencyKey, StringComparer.Ordinal)
                .ToDictionary(
                    x => x.Key,
                    x => x.First(),
                    StringComparer.Ordinal);

            foreach (var item in pending)
            {
                if (!acknowledgementsByKey.TryGetValue(
                        item.IdempotencyKey,
                        out var acknowledgement))
                {
                    await _store.MarkRejectedAsync(
                        entitlement.TenantId,
                        item.IdempotencyKey,
                        "missing_ack",
                        "Darmaltoon cloud did not acknowledge this synchronization event.",
                        retryable: true,
                        nextAttemptAt: now + RetryDelay(item.AttemptCount + 1),
                        cancellationToken);
                    continue;
                }

                if (string.Equals(
                        acknowledgement.Status,
                        "accepted",
                        StringComparison.OrdinalIgnoreCase))
                {
                    await _store.MarkAcceptedAsync(
                        entitlement.TenantId,
                        item.IdempotencyKey,
                        acknowledgement.ServerId,
                        acknowledgement.ServerUpdatedAt,
                        cancellationToken);
                    pushed++;
                    continue;
                }

                var rejectionCode = acknowledgement.Code ?? "rejected";
                var canAutoRepairReference =
                    !acknowledgement.Retryable &&
                    string.Equals(rejectionCode, "reference_missing", StringComparison.OrdinalIgnoreCase) &&
                    item.AttemptCount < 2;
                // A sale can be rejected while this desktop still has stale inventory.
                // Pulling inventory later in the same sync run may make the event valid;
                // keep a bounded retry window instead of parking it permanently on the
                // first stock_conflict response.
                var canAutoRepairStockConflict =
                    string.Equals(rejectionCode, "stock_conflict", StringComparison.OrdinalIgnoreCase) &&
                    item.AttemptCount < 3;
                var retryable = acknowledgement.Retryable || canAutoRepairReference || canAutoRepairStockConflict;

                if (!retryable)
                    runConflicts++;
                else if (canAutoRepairReference)
                    referenceRepairsQueued++;

                await _store.MarkRejectedAsync(
                    entitlement.TenantId,
                    item.IdempotencyKey,
                    rejectionCode,
                    acknowledgement.Message ??
                    "Darmaltoon cloud rejected this synchronization event.",
                    retryable,
                    retryable
                        ? now + RetryDelay(item.AttemptCount + 1)
                        : null,
                    cancellationToken);
            }
        }

        if (referenceRepairsQueued > 0)
        {
            await _store.RepairReferenceConflictsAsync(
                entitlement.TenantId,
                user.UserId,
                cancellationToken);
        }

        foreach (var stream in PullStreams)
        {
            var cursor = await _store.GetCursorAsync(
                entitlement.TenantId,
                stream,
                cancellationToken);

            for (var pageNumber = 0;
                 pageNumber < _options.MaxPullPagesPerRun;
                 pageNumber++)
            {
                CloudSyncPullPage page;
                try
                {
                    page = await _transport.PullAsync(
                        accessToken,
                        stream,
                        cursor,
                        _options.PullPageSize,
                        cancellationToken);
                }
                catch (CloudSyncAuthorizationException exception)
                {
                    return new(
                        CloudSyncRunState.LicenseRejected,
                        exception.Message,
                        AttemptedAt: now,
                        Pushed: pushed,
                        Pulled: pulled,
                        Conflicts: runConflicts);
                }
                catch (CloudSyncTransportException exception)
                {
                    return new(
                        exception.Retryable
                            ? CloudSyncRunState.Offline
                            : CloudSyncRunState.Failed,
                        exception.Message,
                        AttemptedAt: now,
                        Pushed: pushed,
                        Pulled: pulled,
                        Conflicts: runConflicts);
                }

                await _store.SaveRemotePageAsync(
                    entitlement.TenantId,
                    stream,
                    page.NextCursor,
                    page.Records,
                    cancellationToken);

                pulled += page.Records.Count;

                if (!page.HasMore ||
                    string.Equals(
                        cursor,
                        page.NextCursor,
                        StringComparison.Ordinal))
                    break;

                cursor = page.NextCursor;
            }
        }

        // Inventory is pulled after local events are pushed. If the cloud rejected
        // a sale only because this desktop had stale eligible stock, requeue that
        // event now that the inventory stream has been refreshed. The next sync
        // attempt can then apply the same idempotent sale against current stock.
        var refreshedConflicts = await _store.GetConflictsAsync(
            entitlement.TenantId,
            200,
            cancellationToken);
        foreach (var conflict in refreshedConflicts.Where(x =>
                     string.Equals(x.ErrorCode, "stock_conflict", StringComparison.OrdinalIgnoreCase)))
        {
            await _store.RetryConflictAsync(
                entitlement.TenantId,
                conflict.IdempotencyKey,
                cancellationToken);
        }

        var queue = await _store.GetQueueSnapshotAsync(
            entitlement.TenantId,
            user.UserId,
            cancellationToken);
        var totalConflicts = Math.Max(runConflicts, queue.Conflicts);

        return new(
            totalConflicts > 0
                ? CloudSyncRunState.Conflicts
                : CloudSyncRunState.Synced,
            totalConflicts > 0
                ? $"{totalConflicts} cloud synchronization conflict(s) require review; local pharmacy data was not changed."
                : referenceRepairsQueued > 0
                    ? $"Darmaltoon cloud synchronization completed; {referenceRepairsQueued} reference issue(s) were queued for automatic repair and retry."
                    : "Darmaltoon cloud synchronization completed.",
            AttemptedAt: now,
            SucceededAt: _clock.UtcNow,
            Pushed: pushed,
            Pulled: pulled,
            Conflicts: totalConflicts);
    }

    public async Task<CloudSyncPlatformPolicySnapshot> GetPlatformPolicyAsync(
        CancellationToken cancellationToken = default)
    {
        var protectedSession = await _sessionStore.LoadAsync(cancellationToken)
            ?? throw new InvalidOperationException(
                "Sign in online to read the platform-managed cloud synchronization policy.");

        if (string.IsNullOrWhiteSpace(protectedSession.AccessToken))
        {
            throw new InvalidOperationException(
                "The protected desktop cloud session does not contain an access token.");
        }

        var policy = await _transport.GetPolicyAsync(
            protectedSession.AccessToken,
            cancellationToken);

        return new CloudSyncPlatformPolicySnapshot(
            policy.Enabled,
            policy.ManagedBy,
            policy.Message,
            policy.ServerTime);
    }

    public async Task<CloudSyncConflictReview> GetConflictReviewAsync(
        CancellationToken cancellationToken = default)
    {
        var tenantId = ResolveConflictTenantId();
        if (tenantId is null)
        {
            return CloudSyncConflictReview.Unavailable(
                "Sign in as a pharmacy user to review cloud synchronization conflicts.");
        }

        var conflicts = await _store.GetConflictsAsync(
            tenantId,
            _options.ConflictReviewLimit,
            cancellationToken);

        return new CloudSyncConflictReview(
            conflicts,
            conflicts.Count == 0
                ? "No cloud synchronization conflicts require review."
                : $"{conflicts.Count} cloud synchronization conflict(s) require review. Local pharmacy data was not changed.");
    }

    public Task<CloudSyncConflictReview> RetryConflictAsync(
        string idempotencyKey, CancellationToken cancellationToken = default) =>
        ResolveOwnedConflictAsync(idempotencyKey, dismiss: false, cancellationToken);

    public Task<CloudSyncConflictReview> DismissConflictAsync(
        string idempotencyKey, CancellationToken cancellationToken = default) =>
        ResolveOwnedConflictAsync(idempotencyKey, dismiss: true, cancellationToken);

    private async Task<CloudSyncConflictReview> ResolveOwnedConflictAsync(
        string idempotencyKey, bool dismiss, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var user = _sessions.Current;
            var tenantId = ResolveConflictTenantId();
            if (user is null || tenantId is null || _network.Mode == DeploymentMode.Client)
                return CloudSyncConflictReview.Unavailable("Sign in as a pharmacy user on the synchronizing device to resolve conflicts.");
            var entitlement = await GetEntitlementAsync(cancellationToken);
            var protectedSession = await _sessionStore.LoadAsync(cancellationToken);
            bool CurrentIdentity() => _sessions.Current is { } current && current.IsValidAt(_clock.UtcNow) &&
                current.UserId == user.UserId && current.TenantId == tenantId &&
                current.ActivationId == user.ActivationId && current.DeviceId == user.DeviceId;
            if (entitlement is null || entitlement.TenantId != tenantId || entitlement.ActivationId != user.ActivationId ||
                !string.Equals(entitlement.DeviceId, user.DeviceId, StringComparison.OrdinalIgnoreCase) ||
                protectedSession is null || string.IsNullOrWhiteSpace(protectedSession.AccessToken) ||
                protectedSession.User.UserId != user.UserId || protectedSession.User.TenantId != tenantId ||
                protectedSession.User.ActivationId != user.ActivationId || !CurrentIdentity())
                return CloudSyncConflictReview.Unavailable("The current pharmacy identity could not be verified.");
            var conflicts = await _store.GetConflictsAsync(tenantId, _options.ConflictReviewLimit, cancellationToken);
            if (!CurrentIdentity())
                return CloudSyncConflictReview.Unavailable("The current cashier changed. Review conflicts again.");
            var target = conflicts.FirstOrDefault(x => string.Equals(x.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            if (target is null)
                return new CloudSyncConflictReview(conflicts, "This conflict no longer requires review.");
            if (!string.Equals(target.ActorUserId, user.UserId, StringComparison.Ordinal))
                return new CloudSyncConflictReview(conflicts, "This conflict belongs to another cashier and can only be resolved when they are signed in.");
            if (dismiss)
                await _store.DismissConflictAsync(tenantId, idempotencyKey, cancellationToken);
            else
                await _store.RetryConflictAsync(tenantId, idempotencyKey, cancellationToken);
            if (!CurrentIdentity())
                return CloudSyncConflictReview.Unavailable("The current cashier changed. Review conflicts again.");
            return await GetConflictReviewAsync(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    private string? ResolveConflictTenantId()
    {
        var user = _sessions.Current;
        if (user is null || !user.IsValidAt(_clock.UtcNow))
            return null;

        return user.TenantId;
    }

    private async Task<BusinessOS.Pharmacy.Domain.Licensing.EntitlementSnapshot?>
        GetEntitlementAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _licenses.GetCachedEntitlementAsync(
                cancellationToken);
        }
        catch
        {
            return null;
        }
    }

    private async Task<int> PullStreamBeforePushAsync(
        string accessToken,
        string tenantId,
        string stream,
        CancellationToken cancellationToken)
    {
        var cursor = await _store.GetCursorAsync(
            tenantId,
            stream,
            cancellationToken);
        var pulled = 0;

        for (var pageNumber = 0;
             pageNumber < _options.MaxPullPagesPerRun;
             pageNumber++)
        {
            var page = await _transport.PullAsync(
                accessToken,
                stream,
                cursor,
                _options.PullPageSize,
                cancellationToken);

            await _store.SaveRemotePageAsync(
                tenantId,
                stream,
                page.NextCursor,
                page.Records,
                cancellationToken);

            pulled += page.Records.Count;
            if (!page.HasMore || string.Equals(cursor, page.NextCursor, StringComparison.Ordinal))
                break;

            cursor = page.NextCursor;
        }

        return pulled;
    }

    private static TimeSpan RetryDelay(
        IReadOnlyList<CloudSyncOutboxItem> items)
    {
        var attempt = items.Count == 0
            ? 1
            : items.Max(x => x.AttemptCount) + 1;
        return RetryDelay(attempt);
    }

    private static TimeSpan RetryDelay(int attempt)
    {
        var exponent = Math.Clamp(attempt - 1, 0, 6);
        var seconds = Math.Min(900, 15 * (1 << exponent));
        return TimeSpan.FromSeconds(seconds);
    }
}
