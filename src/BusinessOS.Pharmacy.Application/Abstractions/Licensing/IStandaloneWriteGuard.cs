namespace BusinessOS.Pharmacy.Application.Abstractions.Licensing;

/// <summary>Required by standalone operational stores; absent only in legacy composition.
/// Archive access must not call these mutation entry points.</summary>
public interface IStandaloneWriteGuard
{
    void DemandWrite();
    void DemandRestore(string tenantId, Guid databaseId);
    void Commit(Action commit, CancellationToken cancellationToken = default);
}
