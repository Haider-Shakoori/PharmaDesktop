using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class BranchSyncStagingStoreTests
{
    [Fact]
    public async Task Sidecar_persists_checkpoints_and_fences_stale_pages_without_acknowledging_outbox()
    {
        var dir = Directory.CreateTempSubdirectory("darmaltoon-branch-sync-");
        try
        {
            var path = Path.Combine(dir.FullName, "branch-sync-staging-v1.sqlite");
            var one = new BranchSyncStagingStore(path);
            var two = new BranchSyncStagingStore(path);
            var a = new BranchSyncScope("tenant", "7", "activation", "branch-a", new string('a', 64), ["stock-a"], true);
            var b = new BranchSyncScope("tenant", "7", "activation", "branch-b", new string('b', 64), ["stock-b"], true);
            var ct = CancellationToken.None;
            Assert.False(((IBranchCloudSyncStore)one).CanAcceptOperationalPushes);
            await Assert.ThrowsAsync<InvalidOperationException>(() => one.ReadCheckpointAsync(a, "sales", ct));
            await one.ChangeScopeAsync(null, a, ct);
            await one.ApplyPageAsync(a, "sales", null, "page-a", [new("sale-id", "{}", null)], ct);
            Assert.Equal("page-a", await two.ReadCheckpointAsync(a, "sales", ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => two.ApplyPageAsync(a, "sales", null, "stale",
                [new("sale-id", """{"overwritten":true}""", null)], ct));
            Assert.Equal("page-a", await one.ReadCheckpointAsync(a, "sales", ct));
            await two.ChangeScopeAsync(a, b, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => one.ApplyPageAsync(a, "sales", "page-a", "later-a", [], ct));
            Assert.Null(await two.ReadCheckpointAsync(b, "sales", ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => one.ChangeScopeAsync(a, a, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => one.AcceptOriginalAsync(b,
                new CloudSyncOutboxItem("event", "tenant", "7", "sale.completed", "key", "{}", 0, DateTimeOffset.UtcNow),
                "server", null, ct));

            await using var inspect = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            await inspect.OpenAsync(ct);
            await using var read = inspect.CreateCommand();
            read.CommandText = "SELECT payload FROM scoped_records WHERE scope_key=$scope AND stream='sales' AND server_id='sale-id'";
            read.Parameters.AddWithValue("$scope", a.ScopeKey);
            Assert.Equal("{}", (string?)await read.ExecuteScalarAsync(ct));
            read.Parameters["$scope"].Value = b.ScopeKey;
            Assert.Null(await read.ExecuteScalarAsync(ct));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Reselecting_same_branch_keeps_checkpoint_but_rejects_old_generation()
    {
        var dir = Directory.CreateTempSubdirectory("darmaltoon-branch-generation-");
        try
        {
            var path = Path.Combine(dir.FullName, "branch-sync-staging-v1.sqlite");
            var one = new BranchSyncStagingStore(path);
            var two = new BranchSyncStagingStore(path);
            BranchSyncScope Scope(string branch) => new("tenant", "7", "activation", branch,
                new string('a', 64), ["stock-a"], true, Guid.NewGuid());
            var old = Scope("branch-a");
            var other = Scope("branch-b");
            var fresh = Scope("branch-a");
            Assert.Equal(old.ScopeKey, fresh.ScopeKey);
            Assert.False(old.Matches(fresh));
            await one.ChangeScopeAsync(null, old);
            await one.ApplyPageAsync(old, "sales", null, "first", [], default);
            await two.ChangeScopeAsync(old, other);
            await two.ChangeScopeAsync(other, fresh);
            await Assert.ThrowsAsync<InvalidOperationException>(() => one.ApplyPageAsync(old, "sales", "first", "stale", [], default));
            Assert.Equal("first", await two.ReadCheckpointAsync(fresh, "sales", default));
            await two.ApplyPageAsync(fresh, "sales", "first", "second", [], default);
            Assert.Equal("second", await two.ReadCheckpointAsync(fresh, "sales", default));
        }
        finally { dir.Delete(recursive: true); }
    }
}
