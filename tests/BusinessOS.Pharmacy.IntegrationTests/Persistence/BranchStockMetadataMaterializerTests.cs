using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Persistence;
using BusinessOS.Pharmacy.Persistence.Branches;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class BranchStockMetadataMaterializerTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("first-page")]
    [InlineData("unknown")]
    [InlineData("cross-branch")]
    [InlineData("newer-local")]
    [InlineData("generation")]
    [InlineData("cursor")]
    [InlineData("guard-begin")]
    [InlineData("guard-commit")]
    [InlineData("default-off")]
    public async Task Operational_metadata_and_cursor_are_atomic_and_never_change_stock_or_outbox(string scenario)
    {
        var dir = Directory.CreateTempSubdirectory("darmaltoon-branch-materializer-");
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(dir.FullName, "operational.sqlite"),
                Pooling = false,
                ForeignKeys = true
            }.ToString();
            var options = new DbContextOptionsBuilder<PharmacyDbContext>().UseSqlite(connectionString).Options;
            var instance = Guid.NewGuid();
            var initial = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
            var scope = new BranchSyncScope("tenant", "7", "activation", "branch-a", new string('a', 64),
                ["stock-a", "stock-a2", "stock-b", "missing-stock"], true);
            var grant = new BranchStockMetadataGrant(scope, instance, Guid.NewGuid());
            await using (var init = new PharmacyDbContext(options))
                await init.Database.EnsureCreatedAsync();

            await using (var seed = new SqliteConnection(connectionString))
            {
                await seed.OpenAsync();
                await using var cmd = seed.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE branch_stock_metadata_checkpoints (scope_key TEXT PRIMARY KEY NOT NULL, cursor TEXT NULL);
                    INSERT INTO branch_stock_metadata_checkpoints VALUES ($scope, 'base');
                    INSERT INTO local_database_identity (Id, DatabaseInstanceId, TenantId, CreatedAt, LastOpenedAt)
                        VALUES (1, $instance, 'tenant', $now, $now);
                    INSERT INTO branches (id, code, name, is_default, is_active, created_at, updated_at)
                        VALUES ('branch-a','a','A',1,1,$now,$now), ('branch-b','b','B',0,1,$now,$now);
                    INSERT INTO stock_locations (id, branch_id, code, name, kind, is_default, is_active, created_at, updated_at)
                        VALUES ('stock-a','branch-a','a','First local','store',1,1,$now,$now),
                               ('stock-a2','branch-a','a2','Second local','store',0,1,$now,$newer),
                               ('stock-b','branch-b','b','Other branch','store',0,1,$now,$now);
                    INSERT INTO medicines (id, medicine_code, brand_name, purchase_unit, sale_unit, units_per_purchase_unit,
                        reorder_level, prescription_required, batch_tracking_required, expiry_tracking_required, is_active, created_at, updated_at)
                        VALUES ('med','fixture','Synthetic','box','unit','1','0',0,1,1,1,$now,$now);
                    INSERT INTO product_batches (id, medicine_id, branch_id, stock_location_id, batch_key, status, received_quantity,
                        available_quantity, purchase_cost, created_at, updated_at)
                        VALUES ('batch','med','branch-a','stock-a','fixture','active','11','7','1',$now,$now);
                    INSERT INTO cloud_sync_outbox (id, tenant_id, actor_user_id, event_type, idempotency_key, payload_json,
                        status, attempt_count, created_at, updated_at)
                        VALUES ('event','tenant','7','sale.completed','original-key','{"local":true}','pending',2,$now,$now);
                    """;
                cmd.Parameters.AddWithValue("$instance", instance);
                cmd.Parameters.AddWithValue("$now", initial);
                cmd.Parameters.AddWithValue("$newer", initial.AddDays(3));
                cmd.Parameters.AddWithValue("$scope", scope.ScopeKey);
                await cmd.ExecuteNonQueryAsync();
            }

            if (scenario == "first-page")
            {
                await using var reset = new SqliteConnection(connectionString);
                await reset.OpenAsync();
                await using var drop = reset.CreateCommand();
                drop.CommandText = "DROP TABLE branch_stock_metadata_checkpoints";
                await drop.ExecuteNonQueryAsync();
            }
            var guard = new FixtureWriteGuard(scenario);
            var interceptorType = typeof(PharmacyDbContext).Assembly.GetType(
                "BusinessOS.Pharmacy.Persistence.StandaloneMutationInterceptor", throwOnError: true)!;
            var interceptor = (IInterceptor)Activator.CreateInstance(interceptorType,
                new Func<IStandaloneWriteGuard>(() => guard))!;
            var guarded = new DbContextOptionsBuilder<PharmacyDbContext>().UseSqlite(connectionString)
                .AddInterceptors(interceptor).Options;
            var authority = new FixtureAuthority(grant, scenario == "generation");
            var writer = new BranchStockMetadataMaterializer(new FixtureDbFactory(guarded), authority, enabled: scenario != "default-off");
            var rows = new List<CloudSyncRemoteRecord> { Row("stock-a", "branch-a", "Approved remote", initial.AddDays(1)) };
            if (scenario == "unknown") rows.Add(Row("missing-stock", "branch-a", "Unknown", initial.AddDays(1)));
            if (scenario == "cross-branch") rows.Add(Row("stock-b", "branch-a", "Wrong branch", initial.AddDays(1)));
            if (scenario == "newer-local") rows.Add(Row("stock-a2", "branch-a", "Older remote", initial.AddDays(1)));
            Task Apply() => writer.ApplyAsync(grant, scenario == "first-page" ? null : scenario == "cursor" ? "wrong" : "base", "next", rows);

            if (scenario is "valid" or "first-page")
            {
                await Apply();
                Assert.Equal(1, guard.CommitCount);
            }
            else await Assert.ThrowsAsync<InvalidOperationException>(Apply);
            if (scenario == "guard-begin") Assert.Equal(0, guard.CommitCount);
            if (scenario == "guard-commit") Assert.Equal(1, guard.CommitCount);

            await using var read = new SqliteConnection(connectionString);
            await read.OpenAsync();
            await using var check = read.CreateCommand();
            async Task<string?> Scalar(string sql)
            {
                check.CommandText = sql;
                return (await check.ExecuteScalarAsync())?.ToString();
            }

            Assert.Equal(scenario is "valid" or "first-page" ? "Approved remote" : "First local",
                await Scalar("SELECT name FROM stock_locations WHERE id='stock-a'"));
            Assert.Equal("Second local", await Scalar("SELECT name FROM stock_locations WHERE id='stock-a2'"));
            Assert.Equal("Other branch", await Scalar("SELECT name FROM stock_locations WHERE id='stock-b'"));
            Assert.Equal(scenario is "valid" or "first-page" ? "next" : "base",
                await Scalar("SELECT cursor FROM branch_stock_metadata_checkpoints"));
            Assert.Equal("1", await Scalar("SELECT count(*) FROM branch_stock_metadata_checkpoints"));
            Assert.Equal("7", await Scalar("SELECT available_quantity FROM product_batches WHERE id='batch'"));
            Assert.Equal("pending:original-key:2",
                await Scalar("SELECT status || ':' || idempotency_key || ':' || attempt_count FROM cloud_sync_outbox"));
            Assert.Equal("""{"local":true}""", await Scalar("SELECT payload_json FROM cloud_sync_outbox"));
        }
        finally { dir.Delete(recursive: true); }
    }

    private static CloudSyncRemoteRecord Row(string id, string branch, string name, DateTimeOffset updated)
        => new(id, JsonSerializer.Serialize(new { id, branch_id = branch, name }), updated);

    private sealed class FixtureDbFactory(DbContextOptions<PharmacyDbContext> options) : IDbContextFactory<PharmacyDbContext>
    {
        public PharmacyDbContext CreateDbContext() => new(options);
    }

    private sealed class FixtureAuthority(BranchStockMetadataGrant current, bool invalidate) : IBranchStockMetadataAuthority
    {
        private readonly object _gate = new();

        public void CommitMetadata(BranchStockMetadataGrant expected, Action commit, CancellationToken ct)
        {
            lock (_gate)
            {
                if (invalidate) current = current with { AuthorityGeneration = Guid.NewGuid() };
                if (current != expected) throw new InvalidOperationException("Test authority changed.");
                commit();
            }
        }
    }

    private sealed class FixtureWriteGuard(string scenario) : IStandaloneWriteGuard
    {
        public int CommitCount { get; private set; }

        public void DemandWrite()
        {
            if (scenario == "guard-begin") throw new InvalidOperationException("Fixture write denied.");
        }

        public void DemandRestore(string tenantId, Guid databaseId) => throw new NotSupportedException();

        public void Commit(Action commit, CancellationToken cancellationToken = default)
        {
            CommitCount++;
            if (scenario == "guard-commit") throw new InvalidOperationException("Fixture commit denied.");
            cancellationToken.ThrowIfCancellationRequested();
            commit();
        }
    }
}
