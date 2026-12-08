using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Persistence;
using BusinessOS.Pharmacy.Persistence.Branches;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class BranchProductBatchLinkageLedgerTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("original-lineage")]
    [InlineData("unverified")]
    [InlineData("false-local")]
    [InlineData("local-remap")]
    [InlineData("server-collision")]
    [InlineData("scope-generation")]
    [InlineData("guard-commit")]
    [InlineData("default-off")]
    [InlineData("scoped-import")]
    [InlineData("scoped-import-positive-balance")]
    [InlineData("scoped-import-positive-clean")]
    [InlineData("scoped-import-positive-pending")]
    [InlineData("scoped-import-existing-unlinked")]
    [InlineData("new-batch-origin")]
    [InlineData("new-batch-origin-rollback")]
    [InlineData("new-batch-origin-collision")]
    [InlineData("new-batch-origin-unverified")]
    public async Task Immutable_linkage_requires_independent_evidence_and_preserves_stock_and_outbox(string scenario)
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
                        VALUES ('batch','med','branch-a','stock-a','fixture','active','11','7','1',$now,$now),
                               ('other','med','branch-a','stock-a','other','active','11','9','1',$now,$now);
                    INSERT INTO cloud_sync_outbox (id, tenant_id, actor_user_id, event_type, idempotency_key, payload_json,
                        status, attempt_count, created_at, updated_at)
                        VALUES ('event','tenant','7','sale.completed','original-key','{"local":true}','pending',2,$now,$now);
                    """;
                cmd.Parameters.AddWithValue("$instance", instance);
                cmd.Parameters.AddWithValue("$now", initial);
                cmd.Parameters.AddWithValue("$newer", initial.AddDays(3));
                await cmd.ExecuteNonQueryAsync();
            }

            var guard = new FixtureWriteGuard(scenario);
            var interceptorType = typeof(PharmacyDbContext).Assembly.GetType(
                "BusinessOS.Pharmacy.Persistence.StandaloneMutationInterceptor", throwOnError: true)!;
            var interceptor = (IInterceptor)Activator.CreateInstance(interceptorType,
                new Func<IStandaloneWriteGuard>(() => guard))!;
            var guarded = new DbContextOptionsBuilder<PharmacyDbContext>().UseSqlite(connectionString)
                .AddInterceptors(interceptor).Options;
            var authority = new FixtureAuthority(grant, scenario is "scope-generation" or "new-batch-origin-rollback");
            var evidenceVerifier = new FixtureVerifier(scenario != "unverified");
            var ledger = new BranchProductBatchLinkageLedger(new FixtureDbFactory(guarded), authority, evidenceVerifier,
                enabled: scenario != "default-off");
            var local = new LocalProductBatchReference("tenant", instance, "branch-a",
                scenario == "false-local" ? "stock-a2" : "stock-a", "batch");
            var mapping = new BranchProductBatchMapping(local, "01arz3ndektsv4rrffq69g5fav", "audit-123");
            var proof = new BranchProductBatchEvidence(
                scenario == "original-lineage" ? BranchProductBatchEvidenceKind.VerifiedOriginalLineage :
                BranchProductBatchEvidenceKind.AuditedExplicitReconciliation, "backend-456", "audit-123");

            if (scenario.StartsWith("scoped-import", StringComparison.Ordinal))
            {
                if (scenario == "scoped-import-positive-clean")
                {
                    await using var clean = new SqliteConnection(connectionString);
                    await clean.OpenAsync();
                    await using var command = clean.CreateCommand();
                    command.CommandText = "UPDATE cloud_sync_outbox SET status='synced'";
                    await command.ExecuteNonQueryAsync();
                }
                var expected = scenario switch
                {
                    "scoped-import-positive-balance" or "scoped-import-positive-pending" => ScopedBranchBatchImportOutcome.RequiresStockReconciliation,
                    "scoped-import-existing-unlinked" => ScopedBranchBatchImportOutcome.RequiresStockReconciliation,
                    _ => ScopedBranchBatchImportOutcome.Imported,
                };
                var created = expected == ScopedBranchBatchImportOutcome.Imported;
                var positive = scenario.Contains("positive", StringComparison.Ordinal);
                var id = scenario == "scoped-import-existing-unlinked" ? "batch" : "scoped-import";
                var candidate = new ScopedBranchBatchImport(
                    mapping with { Local = local with { LocalBatchId = id } },
                    proof with { Kind = BranchProductBatchEvidenceKind.VerifiedOriginalLineage },
                    "med", "scoped-new", null, null, null, "active",
                    positive ? 5m : 0m, positive ? 5m : 0m, 1m, null, initial, initial);
                var importer = new ScopedBranchBatchImporter(new FixtureDbFactory(guarded), ledger,
                    new FixtureImportSource(candidate), enabled: true,
                    reconcileNewBalances: scenario is "scoped-import-positive-clean" or "scoped-import-positive-pending");

                Assert.Equal(expected, await importer.ImportInactiveBalanceAsync(grant, mapping.ServerProductBatchId));
                if (created)
                    Assert.Equal(ScopedBranchBatchImportOutcome.AlreadyPresent,
                        await importer.ImportInactiveBalanceAsync(grant, mapping.ServerProductBatchId));

                await using var verifyDb = new SqliteConnection(connectionString);
                await verifyDb.OpenAsync();
                await using var checkImport = verifyDb.CreateCommand();
                checkImport.CommandText = "SELECT COUNT(*) FROM product_batches WHERE id='scoped-import'";
                Assert.Equal(created ? 1L : 0L, Assert.IsType<long>(await checkImport.ExecuteScalarAsync()));
                checkImport.CommandText = "SELECT available_quantity FROM product_batches WHERE id='batch'";
                Assert.Equal("7", (await checkImport.ExecuteScalarAsync())?.ToString());
                checkImport.CommandText = "SELECT status || ':' || idempotency_key FROM cloud_sync_outbox";
                Assert.Equal(scenario == "scoped-import-positive-clean" ? "synced:original-key" : "pending:original-key",
                    await checkImport.ExecuteScalarAsync());
                if (created)
                {
                    checkImport.CommandText = "SELECT available_quantity FROM product_batches WHERE id='scoped-import'";
                    Assert.Equal(positive ? 5m : 0m, Convert.ToDecimal(await checkImport.ExecuteScalarAsync()));
                    checkImport.CommandText = "SELECT available_quantity FROM branch_batch_import_baselines WHERE local_batch_id='scoped-import'";
                    Assert.Equal(positive ? 5m : 0m, Convert.ToDecimal(await checkImport.ExecuteScalarAsync()));
                    checkImport.CommandText = "SELECT COUNT(*) FROM stock_movements";
                    Assert.Equal(0L, await checkImport.ExecuteScalarAsync());
                }
                return;
            }

            if (scenario.StartsWith("new-batch-origin", StringComparison.Ordinal))
            {
                var created = scenario == "new-batch-origin";
                await using (var import = new PharmacyDbContext(guarded))
                {
                    var type = typeof(PharmacyDbContext).Assembly.GetType(
                        "BusinessOS.Pharmacy.Persistence.Entities.ProductBatchEntity", throwOnError: true)!;
                    var batch = Activator.CreateInstance(type, nonPublic: true)!;
                    void Set(string key, object value) => type.GetProperty(key)!.SetValue(batch, value);
                    Set("Id", "new-batch");
                    Set("MedicineId", "med");
                    Set("BranchId", "branch-a");
                    Set("StockLocationId", "stock-a");
                    Set("BatchKey", scenario == "new-batch-origin-collision" ? "fixture" : "new-distinct-batch");
                    Set("CreatedAt", initial);
                    Set("UpdatedAt", initial);
                    import.Add(batch);
                    var newLink = mapping with { Local = local with { LocalBatchId = "new-batch" } };
                    evidenceVerifier.Revoked = scenario == "new-batch-origin-unverified";
                    var originalProof = proof with { Kind = BranchProductBatchEvidenceKind.VerifiedOriginalLineage };
                    if (created)
                        await ledger.CommitNewTrackedBatchAsync(import, grant, newLink, originalProof);
                    else
                        await Assert.ThrowsAsync<InvalidOperationException>(() =>
                            ledger.CommitNewTrackedBatchAsync(import, grant, newLink, originalProof));
                }
                await using var db = new SqliteConnection(connectionString);
                await db.OpenAsync();
                await using var query = db.CreateCommand();
                query.CommandText = "SELECT count(*) FROM product_batches WHERE id='new-batch'";
                Assert.Equal(created ? 1L : 0L, Assert.IsType<long>(await query.ExecuteScalarAsync()));
                query.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='branch_product_batch_linkage'";
                Assert.Equal(created ? 1L : 0L, Assert.IsType<long>(await query.ExecuteScalarAsync()));
                if (created)
                {
                    query.CommandText = "SELECT server_batch_ulid FROM branch_product_batch_linkage WHERE local_batch_id='new-batch'";
                    Assert.Equal(mapping.ServerProductBatchId, await query.ExecuteScalarAsync());
                    Assert.Equal(2, evidenceVerifier.OriginChecks);
                }
                query.CommandText = "SELECT available_quantity FROM product_batches WHERE id='batch'";
                Assert.Equal("7", (await query.ExecuteScalarAsync())?.ToString());
                return;
            }

            var accepted = scenario is "valid" or "original-lineage" or "local-remap" or "server-collision";
            if (accepted)
            {
                Assert.Null(await ledger.ResolveAsync(grant, local));
                Assert.True(await ledger.RecordAsync(grant, mapping, proof));
                Assert.Equal(mapping, await ledger.ResolveAsync(grant, local));
                evidenceVerifier.Revoked = true;
                await Assert.ThrowsAsync<InvalidOperationException>(() => ledger.ResolveAsync(grant, local));
                evidenceVerifier.Revoked = false;
                await Assert.ThrowsAsync<InvalidOperationException>(() => ledger.ResolveAsync(grant,
                    local with { DatabaseInstanceId = Guid.NewGuid() }));
                await Assert.ThrowsAsync<InvalidOperationException>(() => ledger.RecordAsync(grant, mapping,
                    proof with { Kind = proof.Kind == BranchProductBatchEvidenceKind.VerifiedOriginalLineage
                        ? BranchProductBatchEvidenceKind.AuditedExplicitReconciliation
                        : BranchProductBatchEvidenceKind.VerifiedOriginalLineage }));
                Assert.False(await ledger.RecordAsync(grant, mapping, proof));
                if (scenario == "local-remap")
                    await Assert.ThrowsAsync<InvalidOperationException>(() => ledger.RecordAsync(grant,
                        mapping with { ServerProductBatchId = "01arz3ndektsv4rrffq69g5faw" }, proof));
                if (scenario == "server-collision")
                    await Assert.ThrowsAsync<InvalidOperationException>(() => ledger.RecordAsync(grant,
                        mapping with { Local = local with { LocalBatchId = "other" },
                            ServerProductBatchId = mapping.ServerProductBatchId.ToUpperInvariant() }, proof));
            }
            else await Assert.ThrowsAsync<InvalidOperationException>(() => ledger.RecordAsync(grant, mapping, proof));

            await using var read = new SqliteConnection(connectionString);
            await read.OpenAsync();
            await using var check = read.CreateCommand();
            async Task<string?> Scalar(string sql)
            {
                check.CommandText = sql;
                return (await check.ExecuteScalarAsync())?.ToString();
            }

            Assert.Equal(accepted ? "1" : "0", await Scalar(
                "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='branch_product_batch_linkage'"));
            if (accepted) Assert.Equal("1", await Scalar("SELECT count(*) FROM branch_product_batch_linkage"));
            if (accepted)
                Assert.Equal("batch:01arz3ndektsv4rrffq69g5fav:audit-123",
                    await Scalar("SELECT local_batch_id || ':' || server_batch_ulid || ':' || audit_reference FROM branch_product_batch_linkage"));
            Assert.Equal("7", await Scalar("SELECT available_quantity FROM product_batches WHERE id='batch'"));
            Assert.Equal("pending:original-key:2",
                await Scalar("SELECT status || ':' || idempotency_key || ':' || attempt_count FROM cloud_sync_outbox"));
            Assert.Equal("""{"local":true}""", await Scalar("SELECT payload_json FROM cloud_sync_outbox"));
        }
        finally { dir.Delete(recursive: true); }
    }

    private sealed class FixtureVerifier(bool authorized) : IBranchProductBatchOriginVerifier
    {
        public bool Revoked { get; set; }
        public int OriginChecks { get; private set; }
        private string? _originalDigest;

        public void DemandVerifiedOrigin(BranchStockMetadataGrant grant, BranchProductBatchMapping mapping,
            BranchProductBatchEvidence evidence, string batchContentSha256)
        {
            DemandVerified(grant, mapping, evidence);
            Assert.Matches("[0-9A-F]{64}", batchContentSha256);
            _originalDigest ??= batchContentSha256;
            Assert.Equal(_originalDigest, batchContentSha256);
            OriginChecks++;
        }
        public void DemandVerified(BranchStockMetadataGrant grant, BranchProductBatchMapping mapping, BranchProductBatchEvidence evidence)
        {
            if (!authorized || Revoked || evidence.BackendIdentityReference != "backend-456" || evidence.LocalAuditReference != "audit-123")
                throw new InvalidOperationException("Fixture evidence denied.");
        }
    }

    private sealed class FixtureImportSource(ScopedBranchBatchImport candidate) : IScopedBranchBatchImportSource
    {
        public Task<ScopedBranchBatchImport?> ReadVerifiedAsync(BranchStockMetadataGrant grant, string serverBatchId,
            CancellationToken ct) => Task.FromResult<ScopedBranchBatchImport?>(
                candidate.Mapping.ServerProductBatchId == serverBatchId ? candidate : null);
    }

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
