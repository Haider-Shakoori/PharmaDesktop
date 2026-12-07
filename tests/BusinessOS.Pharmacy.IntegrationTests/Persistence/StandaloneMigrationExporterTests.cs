using System.Security.Cryptography;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Backup;
using BusinessOS.Pharmacy.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class StandaloneMigrationExporterTests
{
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

    [Fact]
    public async Task ExportsSourceTypesAndExcludesCredentialTablesWithoutChangingBackup()
    {
        var folder = Path.Combine(Path.GetTempPath(), "darmaltoon-migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "fixture.db");
        var databaseId = Guid.NewGuid();
        try
        {
            await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Pooling = false,
            }.ToString()))
            {
                await db.OpenAsync();
                await using var cmd = db.CreateCommand();
                cmd.CommandText = "CREATE TABLE local_database_identity (Id INTEGER PRIMARY KEY, DatabaseInstanceId TEXT, TenantId TEXT);"
                    + "CREATE TABLE local_credentials (password TEXT); INSERT INTO local_credentials VALUES ('never-export');";
                await cmd.ExecuteNonQueryAsync();
                cmd.CommandText = "INSERT INTO local_database_identity VALUES (1, $id, 'tenant-a')";
                cmd.Parameters.AddWithValue("$id", databaseId.ToString("D"));
                await cmd.ExecuteNonQueryAsync();
                cmd.Parameters.Clear();
                foreach (var table in Tables)
                {
                    cmd.CommandText = "CREATE TABLE " + table + " (id TEXT PRIMARY KEY, amount TEXT, enabled INTEGER, note TEXT)";
                    await cmd.ExecuteNonQueryAsync();
                }
                cmd.CommandText = "INSERT INTO medicines VALUES ('med-1', '12.3400', 1, NULL)";
                await cmd.ExecuteNonQueryAsync();
            }

            var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))).ToLowerInvariant();
            var backup = new LocalBackupSnapshot("fixture.db", path, "tenant-a", databaseId, DateTimeOffset.UtcNow,
                new FileInfo(path).Length, hash, "fixture-migration", "manual", true);
            var exporter = new StandaloneMigrationExporter();
            using var document = JsonDocument.Parse(await exporter.ExportAsync(backup, "subscription-a", 1));
            var tables = document.RootElement.GetProperty("tables");
            Assert.Equal(Tables.Length, tables.EnumerateObject().Count());
            Assert.False(tables.TryGetProperty("local_credentials", out _));
            var row = tables.GetProperty("medicines")[0];
            using var payload = JsonDocument.Parse(row.GetProperty("payload").GetString()!);
            Assert.Equal("12.3400", payload.RootElement.GetProperty("amount")[1].GetString());
            Assert.Equal("integer", payload.RootElement.GetProperty("enabled")[0].GetString());
            Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("note")[1].ValueKind);
            Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path))).ToLowerInvariant());
            await Assert.ThrowsAsync<InvalidOperationException>(() => exporter.ExportAsync(
                backup with { Sha256 = new string('0', 64) }, "subscription-a", 1));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
