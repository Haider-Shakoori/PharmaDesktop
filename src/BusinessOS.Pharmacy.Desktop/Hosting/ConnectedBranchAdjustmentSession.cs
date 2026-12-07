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
    IClock clock, Func<Guid> verifiedDatabase, string signingPublicKey)
{
    private readonly ConnectedBranchAdjustmentAuthority _authority = new(signedSessions,
        new DesktopOfflineBranchGrantVerifier(signingPublicKey), clock, verifiedDatabase);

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

    public async Task<BranchInventoryAdjustmentResult> ProcessAsync(
        BranchInventoryPendingAdjustment pending, CancellationToken ct = default)
    {
        var metadata = new MetadataAuthority(_authority);
        var links = new BranchProductBatchLinkageLedger(factory, metadata, linkProof, enabled: true);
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
