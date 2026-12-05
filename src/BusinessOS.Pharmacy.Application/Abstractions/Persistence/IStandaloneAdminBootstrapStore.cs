namespace BusinessOS.Pharmacy.Application.Abstractions.Persistence;

public sealed record ProtectedStandaloneAdminRecord(Guid DatabaseInstanceId, string TenantId, byte[] Envelope);

/// <summary>Unregistered component for a fresh owner database. It never creates a user session.</summary>
public interface IStandaloneAdminBootstrapStore
{
    Task InitializeNewDatabaseAsync(
        string tenantId, Func<Guid, byte[]> protectForDatabase, CancellationToken cancellationToken = default);

    Task<ProtectedStandaloneAdminRecord?> ReadAsync(string tenantId, CancellationToken cancellationToken = default);
}
