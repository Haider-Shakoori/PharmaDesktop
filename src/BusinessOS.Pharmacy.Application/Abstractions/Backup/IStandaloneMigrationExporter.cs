namespace BusinessOS.Pharmacy.Application.Abstractions.Backup;

/// <summary>Local source-format export only; callers must not upload this
/// sensitive operational data without a separately authorized migration.</summary>
public interface IStandaloneMigrationExporter
{
    Task<byte[]> ExportAsync(LocalBackupSnapshot backup, string subscriptionId, int revision,
        CancellationToken ct = default);
}
