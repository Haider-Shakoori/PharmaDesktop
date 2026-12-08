using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Persistence.Branches;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class AuthenticatedScopedBranchBatchImportSourceTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("audited")]
    [InlineData("missing-ticket")]
    [InlineData("wrong-location")]
    [InlineData("changed-bytes")]
    [InlineData("duplicate")]
    [InlineData("revoked-ticket")]
    public async Task Scoped_branch_inventory_import_requires_the_exact_audited_page(string scenario)
    {
        const string server = "01arz3ndektsv4rrffq69g5fav";
        var db = Guid.NewGuid();
        var grant = new BranchStockMetadataGrant(
            new BranchSyncScope("tenant", "7", "activation", "branch", new string('a', 64), ["location"], false),
            db, Guid.NewGuid());
        var mapping = new BranchProductBatchMapping(new("tenant", db, "branch", "location", "local-batch"), server, "audit");
        var value = JsonSerializer.Serialize(new
        {
            id = server, medicine_id = "server-medicine", branch_id = "branch",
            stock_location_id = scenario == "wrong-location" ? "other" : "location",
            supplier_id = (string?)null, purchase_order_id = (string?)null, goods_receipt_id = (string?)null,
            last_movement_at = (string?)null, manufactured_at = (string?)null, expires_at = (string?)null,
            batch_key = "new-batch", batch_number = "", status = "active", is_deleted = false,
            received_quantity = "0.0000", available_quantity = "0.0000", purchase_cost = "0.0000", sale_price = (string?)null,
            server_created_at = "2026-12-01T00:00:00Z", server_updated_at = "2026-12-01T00:00:00Z"
        });
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        var tickets = new Tickets(scenario == "missing-ticket" ? null : new(mapping,
            new(scenario == "audited" ? BranchProductBatchEvidenceKind.AuditedExplicitReconciliation : BranchProductBatchEvidenceKind.VerifiedOriginalLineage, "backend", "audit"),
            "server-medicine", "local-medicine", hash, "opaque-cursor"));
        var read = 0;
        var source = new AuthenticatedScopedBatchImportSource(tickets, (scope, cursor, ct) =>
        {
            Assert.Equal(grant, scope);
            Assert.Equal("opaque-cursor", cursor);
            ct.ThrowIfCancellationRequested();
            read++;
            if (scenario == "revoked-ticket") tickets.Current = null;
            var row = new CloudSyncRemoteRecord(server, scenario == "changed-bytes" ? value + " " : value, null);
            IReadOnlyList<CloudSyncRemoteRecord> rows = scenario == "duplicate" ? [row, row] : [row];
            return Task.FromResult(rows);
        });

        var actual = await source.ReadVerifiedAsync(grant, server, CancellationToken.None);
        Assert.Equal(scenario == "missing-ticket" ? 0 : 1, read);
        if (scenario is not ("valid" or "audited")) Assert.Null(actual);
        else
        {
            var verified = Assert.IsType<ScopedBranchBatchImport>(actual);
            Assert.Equal(mapping, verified.Mapping);
            Assert.Equal("local-medicine", verified.LocalMedicineId);
            Assert.Equal(0m, verified.AvailableQuantity);
        }
    }

    private sealed class Tickets(ScopedBatchOriginTicket? initial) : IScopedBatchOriginTicketStore
    {
        public ScopedBatchOriginTicket? Current { get; set; } = initial;
        public ScopedBatchOriginTicket? ReadAuthorized(BranchStockMetadataGrant grant, string exactServerBatchId) => Current;
    }
}
