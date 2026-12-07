using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Backup;
using Microsoft.Data.Sqlite;

namespace BusinessOS.Pharmacy.Persistence;

/// <summary>Reads only a verified backup, never the live database. Source-format
/// values retain SQLite types and original IDs; this is not a cloud mapping.</summary>
public sealed class StandaloneMigrationExporter : IStandaloneMigrationExporter
{
    private const int MaxRows = 100_000;
    private const int MaxBytes = 32 * 1024 * 1024;
    private static readonly string[] Tables =
    [
        "batch_status_events", "branches", "cashier_shifts", "customers",
        "daily_closing_events", "daily_closings", "expense_categories", "expenses",
        "goods_receipt_lines", "goods_receipts", "inventory_adjustment_lines", "inventory_adjustments",
        "journal_entries", "journal_lines", "ledger_accounts", "manufacturers",
        "medicine_categories", "medicines", "product_batches", "purchase_invoices",
        "purchase_order_lines", "purchase_orders", "sale_batch_allocations", "sale_lines",
        "sale_payments", "sale_return_allocations", "sale_return_lines", "sale_return_refunds",
        "sale_returns", "sales", "stock_locations", "stock_movements", "supplier_payments", "suppliers",
    ];

    public async Task<byte[]> ExportAsync(LocalBackupSnapshot backup, string subscriptionId, int revision,
        CancellationToken ct = default)
    {
        if (!backup.IsVerified || backup.Kind != "manual" || backup.DatabaseInstanceId == Guid.Empty ||
            string.IsNullOrWhiteSpace(backup.TenantId) || string.IsNullOrWhiteSpace(subscriptionId) || revision < 1 ||
            string.IsNullOrWhiteSpace(backup.LatestMigration) || backup.Length <= 0)
            throw new InvalidOperationException("A verified manual migration backup is required.");

        var path = Path.GetFullPath(backup.FullPath);
        if (File.Exists(path + "-wal") || File.Exists(path + "-journal") || File.Exists(path + "-shm"))
            throw new InvalidOperationException("The migration snapshot must be a self-contained backup.");

        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous);
        if (file.Length != backup.Length ||
            !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(file, ct)), backup.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The migration backup checksum changed.");

        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        await db.OpenAsync(ct);
        await using var transaction = db.BeginTransaction(deferred: true);
        await using (var command = db.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT DatabaseInstanceId, TenantId FROM local_database_identity WHERE Id = 1";
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct) || !Guid.TryParse(reader.GetString(0), out var id) ||
                id != backup.DatabaseInstanceId || reader.GetString(1) != backup.TenantId)
                throw new InvalidOperationException("Migration source identity does not match the verified backup.");
        }
        await using (var command = db.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "PRAGMA foreign_key_check";
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
                throw new InvalidOperationException("The source snapshot contains unresolved foreign-key violations.");
        }

        var records = new SortedDictionary<string, List<SourceRow>>(StringComparer.Ordinal);
        int rows = 0, payloadBytes = 0;
        foreach (var table in Tables)
        {
            ct.ThrowIfCancellationRequested();
            await using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT * FROM \"" + table + "\" ORDER BY id COLLATE BINARY";
            await using var reader = await command.ExecuteReaderAsync(ct);
            var columns = Enumerable.Range(0, reader.FieldCount)
                .OrderBy(i => reader.GetName(i), StringComparer.Ordinal).ToArray();
            var identities = new HashSet<string>(StringComparer.Ordinal);
            var items = new List<SourceRow>();
            var idIndex = reader.GetOrdinal("id");
            while (await reader.ReadAsync(ct))
            {
                if (++rows > MaxRows)
                    throw new InvalidOperationException("The migration source exceeds the supported rehearsal size.");
                var id = reader.GetString(idIndex);
                if (string.IsNullOrWhiteSpace(id) || id.Length > 64 || !identities.Add(id))
                    throw new InvalidOperationException("Invalid or repeated source record identity.");
                var fields = new SortedDictionary<string, string?[]>(StringComparer.Ordinal);
                foreach (var index in columns)
                {
                    var name = reader.GetName(index);
                    if (name.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("token", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("credential", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("An unsupported sensitive source column requires mapping review.");
                    fields.Add(name, Value(reader.GetValue(index)));
                }
                var payload = JsonSerializer.Serialize(fields);
                payloadBytes += Encoding.UTF8.GetByteCount(payload);
                if (payloadBytes > MaxBytes)
                    throw new InvalidOperationException("The migration source exceeds the supported rehearsal size.");
                items.Add(new SourceRow(Digest(id), Digest(payload), payload));
            }
            records.Add(table, items);
        }
        transaction.Commit();
        file.Position = 0;
        if (!string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(file, ct)), backup.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The migration backup changed while reading.");
        var artifact = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "darmaltoon.standalone-source.v1",
            tenant_id = backup.TenantId,
            subscription_id = subscriptionId,
            revision,
            database_id = backup.DatabaseInstanceId.ToString("D"),
            backup_sha256 = backup.Sha256.ToLowerInvariant(),
            source_migration = backup.LatestMigration,
            tables = records,
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        if (artifact.Length > MaxBytes)
            throw new InvalidOperationException("The encoded migration source exceeds the supported rehearsal size.");
        return artifact;
    }

    private static string?[] Value(object value) => value switch
    {
        DBNull => ["null", null],
        long number => ["integer", number.ToString(CultureInfo.InvariantCulture)],
        double number when double.IsFinite(number) => ["real", number.ToString("R", CultureInfo.InvariantCulture)],
        string text => ["text", text],
        _ => throw new InvalidOperationException("An unsupported source storage type requires explicit mapping."),
    };

    private static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record SourceRow(string Identity, string Content, string Payload);
}
