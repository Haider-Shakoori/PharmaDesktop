using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using Microsoft.Data.Sqlite;

namespace BusinessOS.Pharmacy.Persistence;

/// <summary>
/// Optional sidecar for scoped envelopes only. It does not update pharmacy tables or
/// acknowledge operational pushes. The host must coordinate every scope transition
/// through this same database and may not expose staged records as operational data.
/// </summary>
public sealed class BranchSyncStagingStore : IBranchCloudSyncStore
{
    private readonly string _connectionString;

    public BranchSyncStagingStore(string stagingDatabasePath)
    {
        if (!Path.IsPathFullyQualified(stagingDatabasePath))
            throw new ArgumentException("A dedicated staging path is required.", nameof(stagingDatabasePath));
        var path = Path.GetFullPath(stagingDatabasePath);
        if (!Path.GetFileName(path).Equals("branch-sync-staging-v1.sqlite", StringComparison.Ordinal))
            throw new ArgumentException("Use the dedicated branch staging database filename.", nameof(stagingDatabasePath));
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
    }

    // The same immediate SQLite transaction serializes authorization changes
    // and page commits, including calls from separate processes.
    public Task ChangeScopeAsync(BranchSyncScope? expected, BranchSyncScope? next, CancellationToken ct = default) =>
        ExecuteAsync<object?>(async (db, tx) =>
        {
            await RequireScopeAsync(db, tx, expected?.ActiveScopeKey, ct);
            using var cmd = Command(db, tx, "UPDATE current_scope SET scope_key=$key WHERE id=1", ("$key", next?.ActiveScopeKey));
            await cmd.ExecuteNonQueryAsync(ct);
            return null;
        }, ct);

    public Task<string?> ReadCheckpointAsync(BranchSyncScope scope, string stream, CancellationToken ct) =>
        ExecuteAsync(async (db, tx) =>
        {
            await RequireScopeAsync(db, tx, scope.ActiveScopeKey, ct);
            return await CursorAsync(db, tx, scope.ScopeKey, stream, ct);
        }, ct);

    public Task ApplyPageAsync(BranchSyncScope scope, string stream, string? expectedCursor, string? nextCursor,
        IReadOnlyList<CloudSyncRemoteRecord> records, CancellationToken ct) =>
        ExecuteAsync<object?>(async (db, tx) =>
        {
            await RequireScopeAsync(db, tx, scope.ActiveScopeKey, ct);
            if (await CursorAsync(db, tx, scope.ScopeKey, stream, ct) != expectedCursor)
                throw new InvalidOperationException("The scoped checkpoint moved before this page committed.");
            foreach (var record in records)
            {
                using var row = Command(db, tx,
                    """
                    INSERT INTO scoped_records(scope_key, stream, server_id, payload) VALUES($key,$stream,$id,$body)
                    ON CONFLICT(scope_key, stream, server_id) DO UPDATE SET payload=excluded.payload
                    """, ("$key", scope.ScopeKey), ("$stream", stream), ("$id", record.ServerId), ("$body", record.PayloadJson));
                await row.ExecuteNonQueryAsync(ct);
            }
            using var cursor = Command(db, tx,
                """
                INSERT INTO scoped_checkpoints(scope_key, stream, cursor) VALUES($key,$stream,$cursor)
                ON CONFLICT(scope_key, stream) DO UPDATE SET cursor=excluded.cursor
                """, ("$key", scope.ScopeKey), ("$stream", stream), ("$cursor", nextCursor));
            await cursor.ExecuteNonQueryAsync(ct);
            return null;
        }, ct);

    public Task AcceptOriginalAsync(BranchSyncScope scope, CloudSyncOutboxItem original, string? serverId,
        DateTimeOffset? serverUpdatedAt, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Staging cannot modify or acknowledge the operational outbox.");

    private async Task<T> ExecuteAsync<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> operation, CancellationToken ct)
    {
        await using var db = new SqliteConnection(_connectionString);
        await db.OpenAsync(ct);
        await using var tx = db.BeginTransaction(deferred: false);
        using var schema = Command(db, tx, """
            CREATE TABLE IF NOT EXISTS current_scope(id INTEGER PRIMARY KEY CHECK(id=1), scope_key TEXT NULL);
            INSERT OR IGNORE INTO current_scope(id, scope_key) VALUES(1,NULL);
            CREATE TABLE IF NOT EXISTS scoped_checkpoints(
              scope_key TEXT NOT NULL, stream TEXT NOT NULL, cursor TEXT NULL, PRIMARY KEY(scope_key,stream));
            CREATE TABLE IF NOT EXISTS scoped_records(
              scope_key TEXT NOT NULL, stream TEXT NOT NULL, server_id TEXT NOT NULL, payload TEXT NOT NULL,
              PRIMARY KEY(scope_key,stream,server_id));
            """);
        await schema.ExecuteNonQueryAsync(ct);
        var result = await operation(db, tx);
        await tx.CommitAsync(ct);
        return result;
    }

    private static async Task RequireScopeAsync(SqliteConnection db, SqliteTransaction tx, string? expected, CancellationToken ct)
    {
        using var cmd = Command(db, tx, "SELECT scope_key FROM current_scope WHERE id=1");
        if (await cmd.ExecuteScalarAsync(ct) as string != expected)
            throw new InvalidOperationException("The branch staging scope changed.");
    }

    private static async Task<string?> CursorAsync(SqliteConnection db, SqliteTransaction tx,
        string key, string stream, CancellationToken ct)
    {
        using var cmd = Command(db, tx, "SELECT cursor FROM scoped_checkpoints WHERE scope_key=$key AND stream=$stream",
            ("$key", key), ("$stream", stream));
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction tx, string sql,
        params (string Key, string? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (key, value) in parameters)
            command.Parameters.AddWithValue(key, (object?)value ?? DBNull.Value);
        return command;
    }
}
