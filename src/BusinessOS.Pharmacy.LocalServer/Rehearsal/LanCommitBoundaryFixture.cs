using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.LocalServer.Runtime;
using Microsoft.Data.Sqlite;

namespace BusinessOS.Pharmacy.LocalServer.Rehearsal;

/// <summary>Explicit transactions on disposable data; no operational paths call this guard.</summary>
internal static class LanCommitBoundaryFixture
{
    public static async Task VerifyAsync(string directory, LanAccessGate gate, LanBootFixture.FixtureTimeline timeline,
        TimeSpan untilExpiry, Action simulateWallClockRollback, CancellationToken token)
    {
        var path = Path.Combine(directory, "commit-boundary-fixture.sqlite");
        Require(!File.Exists(path) && untilExpiry > TimeSpan.FromSeconds(1));
        await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString());
        await db.OpenAsync(token);
        await using (var schema = db.CreateCommand())
        {
            schema.CommandText = "CREATE TABLE entries (id TEXT PRIMARY KEY); CREATE TABLE balances (id TEXT PRIMARY KEY);";
            await schema.ExecuteNonQueryAsync(token);
        }

        var writeGate = new LanOperationalWriteGate(gate);
        timeline.Advance(untilExpiry - TimeSpan.FromSeconds(1));

        async Task Stage(SqliteTransaction transaction, string id)
        {
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO entries VALUES ($id); INSERT INTO balances VALUES ($id);";
            command.Parameters.AddWithValue("$id", id);
            Require(await command.ExecuteNonQueryAsync(token) == 2);
        }

        async Task ExpectOnlyCommitted()
        {
            foreach (var table in new[] { "entries", "balances" })
            {
                using var query = db.CreateCommand();
                query.CommandText = $"SELECT id FROM {table}";
                await using var rows = await query.ExecuteReaderAsync(token);
                Require(await rows.ReadAsync(token) && rows.GetString(0) == "before-expiry" && !await rows.ReadAsync(token));
            }
        }

        using (var timely = db.BeginTransaction())
        {
            await Stage(timely, "before-expiry");
            writeGate.DemandAdmission();
            writeGate.Commit(timely.Commit, token);
        }
        await ExpectOnlyCommitted();

        using (var canceled = db.BeginTransaction())
        {
            await Stage(canceled, "canceled");
            try
            {
                writeGate.Commit(canceled.Commit, new CancellationToken(canceled: true));
                throw new InvalidOperationException("A canceled commit ran.");
            }
            catch (OperationCanceledException)
            {
                canceled.Rollback();
            }
        }
        await ExpectOnlyCommitted();

        using (var crossing = db.BeginTransaction())
        {
            writeGate.DemandAdmission();
            await Stage(crossing, "crossed-expiry");
            simulateWallClockRollback();
            timeline.Advance(TimeSpan.FromSeconds(1));
            try
            {
                writeGate.Commit(crossing.Commit, token);
                throw new InvalidOperationException("An expired commit ran.");
            }
            catch (OperationalWriteBlockedException e) when (e.Reason == OperationalWriteBlock.Expired)
            {
                crossing.Rollback();
            }
        }
        await ExpectOnlyCommitted();

        // Verify using a distinct connection rather than a transaction-local view.
        await using var persisted = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadOnly,
        }.ToString());
        await persisted.OpenAsync(token);
        using var audit = persisted.CreateCommand();
        audit.CommandText = "SELECT COUNT(*) FROM entries JOIN balances ON entries.id=balances.id WHERE entries.id='before-expiry'";
        Require(Convert.ToInt64(await audit.ExecuteScalarAsync(token)) == 1);
        Console.WriteLine("Commit-boundary test: both pre-expiry writes committed; cancellation and exact-expiry crossing rolled back both tables.");
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("The isolated commit-boundary invariant failed.");
    }
}
