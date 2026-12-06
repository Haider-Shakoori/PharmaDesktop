namespace BusinessOS.Pharmacy.Application.Abstractions.Persistence;

public sealed record ProtectedAccessRecord(string Key, string Envelope);

/// <summary>Records are protected by the licensing layer. Every mutation must
/// validate the confirmed database identity and use the same serialized write.</summary>
public interface IStandaloneAccessStore
{
    Task<IReadOnlyList<ProtectedAccessRecord>> ReadAsync(string tenantId, Guid databaseId, CancellationToken ct = default);
    Task<IReadOnlyList<ProtectedAccessRecord>> ChangeAsync(string tenantId, Guid databaseId,
        Func<IReadOnlyList<ProtectedAccessRecord>, IReadOnlyList<ProtectedAccessRecord>> change,
        Action validateCurrentPolicy, CancellationToken ct = default);
}
