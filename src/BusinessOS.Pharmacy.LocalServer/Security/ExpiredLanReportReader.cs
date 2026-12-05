using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;
using Microsoft.Data.Sqlite;

namespace BusinessOS.Pharmacy.LocalServer.Security;

internal sealed record ArchivedSale(string SaleNumber, string BusinessDate, string Currency, decimal Total);

/// <summary>Single read-only SQLite snapshot for authorization, report and export.</summary>
internal sealed class ExpiredLanReportReader(IApplicationPaths paths)
{
    public async Task<IReadOnlyList<ArchivedSale>?> ReadAsync(string tenant, string server, string terminal,
        string terminalSecret, string user, string role, CancellationToken cancellationToken)
    {
        if (terminalSecret.Length is < 22 or > 128 || !File.Exists(paths.DatabasePath) ||
            (File.GetAttributes(paths.DatabasePath) & FileAttributes.ReparsePoint) != 0)
            return null;

        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 3,
        }.ToString());
        await db.OpenAsync(cancellationToken);
        await using (var mode = db.CreateCommand())
        {
            mode.CommandText = "PRAGMA query_only=ON";
            await mode.ExecuteNonQueryAsync(cancellationToken);
        }

        // Deferred read transaction: no BEGIN IMMEDIATE and no writer lock.
        await using var tx = db.BeginTransaction(deferred: true);
        await using (var access = db.CreateCommand())
        {
            access.Transaction = tx;
            access.CommandText = """
                SELECT t.secret_hash, t.allowed_permissions_json, u.roles_json, u.permissions_json
                FROM registered_terminals t
                JOIN local_lan_user_credentials u ON u.user_id = $user AND u.tenant_id = $tenant AND u.is_active = 1
                WHERE t.id = $terminal AND t.is_active = 1 AND t.revoked_at IS NULL
                  AND EXISTS (SELECT 1 FROM local_database_identity WHERE Id = 1 AND TenantId = $tenant)
                  AND EXISTS (SELECT 1 FROM local_server_identity WHERE id = 1 AND tenant_id = $tenant AND server_id = $server)
                """;
            access.Parameters.AddWithValue("$tenant", tenant);
            access.Parameters.AddWithValue("$server", server);
            access.Parameters.AddWithValue("$terminal", terminal);
            access.Parameters.AddWithValue("$user", user);

            await using var row = await access.ExecuteReaderAsync(cancellationToken);
            if (!await row.ReadAsync(cancellationToken) ||
                !MatchesSecret(row.GetString(0), terminalSecret) ||
                !Contains(row.GetString(1), "reports.view") ||
                !Contains(row.GetString(2), role) ||
                !Contains(row.GetString(3), "reports.view"))
                return null;
        }

        await using var sales = db.CreateCommand();
        sales.Transaction = tx;
        sales.CommandText = """
            SELECT sale_number, business_date, currency, grand_total
            FROM sales WHERE status = 'completed'
            ORDER BY business_date DESC, id DESC LIMIT 100
            """;
        var results = new List<ArchivedSale>();
        await using var reader = await sales.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new ArchivedSale(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetDecimal(3)));

        return results;
    }

    private static bool MatchesSecret(string savedHash, string candidate)
    {
        try
        {
            var expected = Convert.FromHexString(savedHash);
            var actual = SHA256.HashData(Encoding.UTF8.GetBytes(candidate));
            return expected.Length == 32 && CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch (FormatException) { return false; }
    }

    private static bool Contains(string json, string permission)
    {
        if (json.Length > 16000) return false;
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2 });
        return doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.EnumerateArray()
            .Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == permission);
    }
}
