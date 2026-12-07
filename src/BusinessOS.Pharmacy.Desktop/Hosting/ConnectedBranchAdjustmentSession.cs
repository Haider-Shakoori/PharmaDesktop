using System.Runtime.Versioning;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Persistence;
using BusinessOS.Pharmacy.Persistence.Branches;
using BusinessOS.Pharmacy.Sync;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

// A named, opt-in connected session. No dependency is substituted in Standalone or legacy mode.
// The caller provides the authenticated link-evidence resolver and the authoritative database binding.
[SupportedOSPlatform("windows")]
internal sealed class ConnectedBranchAdjustmentSession(
    IDbContextFactory<PharmacyDbContext> factory, IBranchCloudSyncTransport transport,
    IBranchBatchIdentitySource serverIdentity, IBranchProductBatchEvidenceVerifier linkProof, ISignedDesktopSessionVerifier signedSessions,
    IScopedBatchOriginTicketStore originTickets,
    IClock clock, Func<Guid> verifiedDatabase, string signingPublicKey,
    IBranchBatchApprovalTransport? batchApprovals = null, string? approvalStoreConnectionString = null,
    bool enableApprovedImports = false, bool reconcileNewBalances = false)
{
    private readonly ConnectedBranchAdjustmentAuthority _authority = new(signedSessions,
        new DesktopOfflineBranchGrantVerifier(signingPublicKey), clock, verifiedDatabase);

    internal static ConnectedBranchAdjustmentSession WithLiveApprovals(
        IDbContextFactory<PharmacyDbContext> database, CloudSyncClient cloud, ISignedDesktopSessionVerifier sessions,
        IClock trustedClock, Func<Guid> databaseIdentity, string publicKey, string approvalConnectionString,
        bool enabled = false, bool reconcileBalances = false) =>
        new(database, cloud, cloud, new NoImplicitApproval(), sessions, new NoImplicitApproval(), trustedClock,
            databaseIdentity, publicKey, cloud, approvalConnectionString, enabled, reconcileBalances);

    private sealed class NoImplicitApproval : IBranchProductBatchEvidenceVerifier, IScopedBatchOriginTicketStore
    {
        public ScopedBatchOriginTicket? ReadAuthorized(BranchStockMetadataGrant grant, string exactServerBatchId) => null;
        public void DemandVerified(BranchStockMetadataGrant grant, BranchProductBatchMapping mapping, BranchProductBatchEvidence evidence) =>
            throw new UnauthorizedAccessException("Use the explicitly selected current administrator approval.");
    }

    public IBranchInventoryWriteAuthority InventoryAuthority => _authority;

    public IBranchInventoryAdjustmentStagingProtection BuildStagingProtection() =>
        BranchAdjustmentStagingProtection.ForWindows(new DesktopOfflineBranchGrantVerifier(signingPublicKey), _authority);

    public void Select(string branchId, string signedGrant, string activationLease, string accessToken) =>
        _authority.Select(branchId, signedGrant, activationLease, accessToken);

    public void Clear() => _authority.Clear();

    public async Task<ScopedBranchBatchImportOutcome> ImportBranchBatchAsync(
        string exactServerBatchId, CancellationToken ct = default)
    {
        var metadata = new MetadataAuthority(_authority);
        var ledger = new BranchProductBatchLinkageLedger(factory, metadata, linkProof, enabled: true);
        var source = new AuthenticatedScopedBatchImportSource(originTickets, ReadInventoryPageAsync);
        var importer = new ScopedBranchBatchImporter(factory, ledger, source, enabled: true);
        try
        {
            return await importer.ImportInactiveBalanceAsync(metadata.Capture(), exactServerBatchId, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CloudSyncAuthorizationException or CloudSyncTransportException or UnauthorizedAccessException)
        { return ScopedBranchBatchImportOutcome.Unavailable; }
    }

    public async Task<ScopedBranchBatchImportOutcome> ImportApprovedBranchBatchAsync(
        string sourceRecord, string locationId, string serverBatchId, CancellationToken ct = default)
    {
        if (!enableApprovedImports) return ScopedBranchBatchImportOutcome.Unavailable;
        try
        {
            var (grant, store) = await LoadApprovalAsync(sourceRecord, locationId, serverBatchId, ct).ConfigureAwait(false);
            // The synchronous verification boundary can perform bounded HTTP reads. Keep it
            // off the WPF dispatcher, and never cache a successful live approval read.
            return await Task.Run(async () =>
            {
                var ledger = new BranchProductBatchLinkageLedger(factory, new MetadataAuthority(_authority), store, enabled: true);
                var source = new AuthenticatedScopedBatchImportSource(store, ReadInventoryPageAsync);
                return await new ScopedBranchBatchImporter(factory, ledger, source, enabled: true,
                    reconcileNewBalances: reconcileNewBalances).ImportInactiveBalanceAsync(grant, serverBatchId, ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or CloudSyncAuthorizationException or CloudSyncTransportException)
        { return ScopedBranchBatchImportOutcome.Unavailable; }
    }

    public async Task<BranchInventoryAdjustmentResult> ProcessApprovedAsync(BranchInventoryPendingAdjustment pending,
        string sourceRecord, string serverBatchId, CancellationToken ct = default)
    {
        if (!enableApprovedImports) return BranchInventoryAdjustmentResult.Deferred;
        try
        {
            var (_, store) = await LoadApprovalAsync(sourceRecord, pending.StockLocationId, serverBatchId, ct).ConfigureAwait(false);
            return await Task.Run(() => ProcessWithProofAsync(pending, store, ct), ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or CloudSyncAuthorizationException or CloudSyncTransportException)
        { return BranchInventoryAdjustmentResult.Deferred; }
    }

    private async Task<(BranchStockMetadataGrant Grant, SignedScopedBatchApprovalStore Store)> LoadApprovalAsync(
        string sourceRecord, string locationId, string serverBatchId, CancellationToken ct)
    {
        if (!enableApprovedImports || batchApprovals is null || string.IsNullOrWhiteSpace(approvalStoreConnectionString))
            throw new UnauthorizedAccessException("Connected batch approvals are not enabled.");
        var metadata = new MetadataAuthority(_authority);
        var grant = metadata.Capture();
        (string Bearer, BranchBatchApprovalExpectation Expected) Capture(BranchStockMetadataGrant expected) =>
            _authority.WithCurrent(context =>
            {
                var current = metadata.Capture();
                if (current.DatabaseInstanceId != expected.DatabaseInstanceId || current.AuthorityGeneration != expected.AuthorityGeneration ||
                    !current.Scope.Matches(expected.Scope)) throw new UnauthorizedAccessException("The approval selection changed.");
                return (_authority.DemandTransientBearer(context),
                    new BranchBatchApprovalExpectation(expected.Scope, expected.DatabaseInstanceId, context.Session.DeviceId, locationId, serverBatchId));
            });

        var initial = Capture(grant);
        var envelope = await batchApprovals.ReadBatchApprovalAsync(initial.Bearer, initial.Expected, sourceRecord, ct).ConfigureAwait(false);
        var authority = new LiveScopedBatchApprovalAuthority(metadata, expected =>
        {
            var binding = Capture(expected);
            // Capture authorization on the calling thread, then run only the HTTP transport
            // on the pool. This remains safe when the ledger already holds the reentrant authority lock.
            var current = Task.Run(() => batchApprovals.ReadBatchApprovalAsync(binding.Bearer, binding.Expected, sourceRecord, ct), ct)
                .GetAwaiter().GetResult();
            Capture(expected);
            return _authority.WithCurrent(context => new ScopedBatchApprovalContext(context.Session.DeviceId,
                context.TrustedNow, new HashSet<string>(StringComparer.Ordinal) { current.SourceRecord }));
        }, ct);
        var store = new SignedScopedBatchApprovalStore(approvalStoreConnectionString,
            new DesktopBatchApprovalSignatureVerifier(signingPublicKey), authority, enabled: true);
        await Task.Run(() => store.SaveToken(grant, envelope.ApprovalToken), ct).ConfigureAwait(false);
        return (grant, store);
    }

    public Task<BranchInventoryAdjustmentResult> ProcessAsync(
        BranchInventoryPendingAdjustment pending, CancellationToken ct = default) => ProcessWithProofAsync(pending, linkProof, ct);

    private async Task<BranchInventoryAdjustmentResult> ProcessWithProofAsync(
        BranchInventoryPendingAdjustment pending, IBranchProductBatchEvidenceVerifier proof, CancellationToken ct)
    {
        var metadata = new MetadataAuthority(_authority);
        var links = new BranchProductBatchLinkageLedger(factory, metadata, proof, enabled: true);
        var runner = new ConnectedBranchAdjustmentRunner(factory, _authority, _authority,
            BranchAdjustmentStagingProtection.ForWindows(new DesktopOfflineBranchGrantVerifier(signingPublicKey), _authority),
            links, serverIdentity, new BranchInventoryAdjustmentScopedTransport(transport),
            new DesktopBranchAdjustmentAcceptanceVerifier(signingPublicKey), _authority.DemandTransientBearer);
        try
        {
            var grant = metadata.Capture();
            return await runner.ProcessAsync(pending, grant, ct).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException) { return BranchInventoryAdjustmentResult.Deferred; }
    }

    private async Task<IReadOnlyList<CloudSyncRemoteRecord>> ReadInventoryPageAsync(BranchStockMetadataGrant expected,
        string? cursor, CancellationToken ct)
    {
        var metadata = new MetadataAuthority(_authority);
        void ConfirmCurrent()
        {
            var current = metadata.Capture();
            if (current.DatabaseInstanceId != expected.DatabaseInstanceId ||
                current.AuthorityGeneration != expected.AuthorityGeneration || !current.Scope.Matches(expected.Scope))
                throw new UnauthorizedAccessException("The scoped inventory import authority changed.");
        }

        var fetching = _authority.WithCurrent(context =>
        {
            ct.ThrowIfCancellationRequested();
            ConfirmCurrent();
            return transport.PullBranchAsync(_authority.DemandTransientBearer(context), expected.Scope.Revision,
                "inventory", cursor, AuthenticatedScopedBatchImportSource.PageSize, ct);
        });
        var page = await fetching.ConfigureAwait(false);
        ConfirmCurrent();
        if (page.Stream != "inventory" || page.Records.Count > AuthenticatedScopedBatchImportSource.PageSize)
            throw new UnauthorizedAccessException("The server did not return a bounded scoped inventory page.");
        return page.Records;
    }

    private sealed class MetadataAuthority(ConnectedBranchAdjustmentAuthority authority) : IBranchStockMetadataAuthority
    {
        public BranchStockMetadataGrant Capture() => authority.WithCurrent(context =>
        {
            var active = authority.DemandCurrent(BranchInventoryWriteOperation.Adjustment).Branch;
            var syncScope = new BranchSyncScope(context.Session.TenantId, context.Session.UserId, context.Session.ActivationId,
                active.BranchId, context.FreshGrant.Revision, active.AllowedLocationIds, canPostSales: false);
            return new BranchStockMetadataGrant(syncScope, active.DatabaseInstanceId, active.AccessStamp);
        });

        public void CommitMetadata(BranchStockMetadataGrant expected, Action commit, CancellationToken ct)
        {
            authority.WithCurrent(_ =>
            {
                ct.ThrowIfCancellationRequested();
                var actual = Capture();
                if (actual.DatabaseInstanceId != expected.DatabaseInstanceId ||
                    actual.AuthorityGeneration != expected.AuthorityGeneration || !expected.Scope.Matches(actual.Scope))
                    throw new UnauthorizedAccessException("The selected stock linkage scope changed.");
                commit();
                return true;
            });
        }
    }
}
