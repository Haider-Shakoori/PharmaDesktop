using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Persistence.Branches;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class LiveScopedBatchApprovalAuthorityTests
{
    [Fact]
    public void Revocation_offline_and_scope_switch_never_reuse_a_previously_successful_read()
    {
        var grant = new BranchStockMetadataGrant(new BranchSyncScope("tenant", "actor", "activation", "branch",
            new string('a', 64), ["location"], false), Guid.NewGuid(), Guid.NewGuid());
        var gate = new Gate(grant);
        var calls = 0;
        var read = new LiveScopedBatchApprovalAuthority(gate, expected =>
        {
            calls++;
            if (calls == 2) throw new UnauthorizedAccessException("Revoked or disconnected.");
            if (calls == 3) gate.Current = grant with { AuthorityGeneration = Guid.NewGuid() };
            return new("device", DateTimeOffset.UtcNow, new HashSet<string> { "approved" });
        });
        var consumed = 0;
        Assert.Equal(1, read.WithCurrent(grant, _ => ++consumed));
        Assert.Throws<UnauthorizedAccessException>(() => read.WithCurrent(grant, _ => ++consumed));
        Assert.Throws<UnauthorizedAccessException>(() => read.WithCurrent(grant, _ => ++consumed));
        Assert.Equal(1, consumed);
        Assert.Equal(3, calls);
        Assert.Throws<UnauthorizedAccessException>(() => read.WithCurrent(grant, _ => ++consumed));
        Assert.Equal(3, calls);
    }

    private sealed class Gate(BranchStockMetadataGrant grant) : IBranchStockMetadataAuthority
    {
        public BranchStockMetadataGrant Current { get; set; } = grant;
        public void CommitMetadata(BranchStockMetadataGrant expected, Action commit, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Current != expected) throw new UnauthorizedAccessException();
            commit();
        }
    }
}
