using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Persistence;
using BusinessOS.Pharmacy.Persistence.Branches;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class BackendBatchApprovalContractTests
{
    [Fact]
    public async Task Real_Laravel_signed_approval_imports_once_with_exact_content_provenance_and_balance()
    {
        using var fixture = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "backend-batch-approval.v1.json")));
        var root = fixture.RootElement;
        var approval = root.GetProperty("expected").Deserialize<SignedScopedBatchApproval>()!;
        var local = approval.Ticket.Mapping.Local;
        var grant = new BranchStockMetadataGrant(new BranchSyncScope(local.TenantId, approval.UserId, approval.ActivationId,
            local.BranchId, approval.ScopeRevision, [local.StockLocationId], false), local.DatabaseInstanceId, Guid.NewGuid());
        var folder = Directory.CreateTempSubdirectory("backend-batch-approval-");
        try
        {
            var operational = new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(folder.FullName, "stock.sqlite"), Pooling = false, ForeignKeys = true }.ToString();
            var approvals = new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(folder.FullName, "approvals.sqlite"), Pooling = false }.ToString();
            var options = new DbContextOptionsBuilder<PharmacyDbContext>().UseSqlite(operational).Options;
            await using (var db = new PharmacyDbContext(options)) await db.Database.EnsureCreatedAsync();
            await using (var seed = new SqliteConnection(operational))
            {
                await seed.OpenAsync();
                await using var command = seed.CreateCommand();
                command.CommandText = """
                    INSERT INTO local_database_identity (Id,DatabaseInstanceId,TenantId,CreatedAt,LastOpenedAt)
                        VALUES (1,$database,$tenant,$now,$now);
                    INSERT INTO branches (id,code,name,is_default,is_active,created_at,updated_at)
                        VALUES ($branch,'synthetic','Synthetic branch',1,1,$now,$now);
                    INSERT INTO stock_locations (id,branch_id,code,name,kind,is_default,is_active,created_at,updated_at)
                        VALUES ($location,$branch,'synthetic','Synthetic location','store',1,1,$now,$now);
                    INSERT INTO medicines (id,medicine_code,brand_name,purchase_unit,sale_unit,units_per_purchase_unit,
                        reorder_level,prescription_required,batch_tracking_required,expiry_tracking_required,is_active,created_at,updated_at)
                        VALUES ($medicine,'fixture','Synthetic medicine','box','unit','1','0',0,1,1,1,$now,$now);
                    """;
                command.Parameters.AddWithValue("$database", local.DatabaseInstanceId);
                command.Parameters.AddWithValue("$tenant", local.TenantId);
                command.Parameters.AddWithValue("$branch", local.BranchId);
                command.Parameters.AddWithValue("$location", local.StockLocationId);
                command.Parameters.AddWithValue("$medicine", approval.Ticket.LocalMedicineId);
                command.Parameters.AddWithValue("$now", approval.IssuedAt);
                await command.ExecuteNonQueryAsync();
            }
            var authority = new FixtureAuthority(grant, approval);
            var store = new SignedScopedBatchApprovalStore(approvals,
                new DesktopBatchApprovalSignatureVerifier(root.GetProperty("public_key").GetString()!), authority, enabled: true);
            store.SaveToken(grant, root.GetProperty("token").GetString()!);
            var source = new AuthenticatedScopedBatchImportSource(store, (expected, cursor, ct) =>
            {
                Assert.Equal(grant, expected);
                Assert.Equal(approval.Ticket.CursorBefore, cursor);
                return Task.FromResult<IReadOnlyList<CloudSyncRemoteRecord>>([
                    new(approval.Ticket.Mapping.ServerProductBatchId, root.GetProperty("remote_payload_json").GetString()!, null)]);
            });
            var decoded = Assert.IsType<ScopedBranchBatchImport>(await source.ReadVerifiedAsync(grant,
                approval.Ticket.Mapping.ServerProductBatchId, CancellationToken.None));
            Assert.Equal(root.GetProperty("batch_content_json").GetString(), BranchProductBatchLinkageLedger.DescribeImport(decoded));
            var factory = new Factory(options);
            var ledger = new BranchProductBatchLinkageLedger(factory, authority, store, enabled: true);
            var importer = new ScopedBranchBatchImporter(factory, ledger, source, enabled: true, reconcileNewBalances: true);
            Assert.Equal(ScopedBranchBatchImportOutcome.Imported,
                await importer.ImportInactiveBalanceAsync(grant, approval.Ticket.Mapping.ServerProductBatchId));
            Assert.Equal(ScopedBranchBatchImportOutcome.AlreadyPresent,
                await importer.ImportInactiveBalanceAsync(grant, approval.Ticket.Mapping.ServerProductBatchId));
            Assert.Equal(approval.Ticket.Mapping, await ledger.ResolveAsync(grant, local));
            await using var verify = new SqliteConnection(operational);
            await verify.OpenAsync();
            await using var query = verify.CreateCommand();
            query.CommandText = "SELECT available_quantity FROM product_batches";
            Assert.Equal(10m, Convert.ToDecimal(await query.ExecuteScalarAsync()));
            query.CommandText = "SELECT count(*) FROM branch_batch_import_baselines";
            Assert.Equal(1L, await query.ExecuteScalarAsync());
            query.CommandText = "SELECT count(*) FROM stock_movements";
            Assert.Equal(0L, await query.ExecuteScalarAsync());
            query.CommandText = "SELECT count(*) FROM cloud_sync_outbox";
            Assert.Equal(0L, await query.ExecuteScalarAsync());
            authority.Revoked = true;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ledger.ResolveAsync(grant, local));
        }
        finally { folder.Delete(true); }
    }

    private sealed class Factory(DbContextOptions<PharmacyDbContext> options) : IDbContextFactory<PharmacyDbContext>
    {
        public PharmacyDbContext CreateDbContext() => new(options);
    }

    private sealed class FixtureAuthority(BranchStockMetadataGrant expected, SignedScopedBatchApproval approval)
        : IScopedBatchApprovalAuthority, IBranchStockMetadataAuthority
    {
        public bool Revoked { get; set; }
        public T WithCurrent<T>(BranchStockMetadataGrant grant, Func<ScopedBatchApprovalContext, T> consume)
        {
            if (grant != expected || Revoked) throw new UnauthorizedAccessException();
            return consume(new(approval.DeviceId, approval.IssuedAt.AddSeconds(1), new HashSet<string> { approval.SourceRecord }));
        }
        public void CommitMetadata(BranchStockMetadataGrant grant, Action commit, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (grant != expected || Revoked) throw new UnauthorizedAccessException();
            commit();
        }
    }
}
