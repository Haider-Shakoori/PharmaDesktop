namespace BusinessOS.Pharmacy.Application.Abstractions.Licensing;

/// <summary>Required by standalone operational stores; absent only in legacy composition.
/// Archive access must not call these mutation entry points.</summary>
public interface IStandaloneWriteGuard
{
    void DemandWrite();
    void DemandRestore(string tenantId, Guid databaseId);
    // Default denies expansion for test or alternate guards without signed allocation evidence.
    int BranchLimit => 0;
    int LanTerminalLimit => 0;
    void Commit(Action commit, CancellationToken cancellationToken = default);
}
