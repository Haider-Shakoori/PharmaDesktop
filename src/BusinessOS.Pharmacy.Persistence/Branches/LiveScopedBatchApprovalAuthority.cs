namespace BusinessOS.Pharmacy.Persistence.Branches;

// A network read is required on each use; there is no cached-success fallback.
// The reader must validate the authenticated response against the exact expected
// tenant/actor/device/database/branch/revision and the requested source record.
public sealed class LiveScopedBatchApprovalAuthority(IBranchStockMetadataAuthority selection,
    Func<BranchStockMetadataGrant, ScopedBatchApprovalContext> readCurrent, CancellationToken cancellationToken = default)
    : IScopedBatchApprovalAuthority
{
    public T WithCurrent<T>(BranchStockMetadataGrant grant, Func<ScopedBatchApprovalContext, T> consume)
    {
        cancellationToken.ThrowIfCancellationRequested();
        selection.CommitMetadata(grant, () => { }, cancellationToken);
        var current = readCurrent(grant);
        T result = default!;
        var consumed = false;
        selection.CommitMetadata(grant, () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (consumed) throw new UnauthorizedAccessException("The approval callback was repeated.");
            result = consume(current);
            consumed = true;
        }, cancellationToken);
        return consumed ? result : throw new UnauthorizedAccessException("The approval was not consumed under current selection.");
    }
}
