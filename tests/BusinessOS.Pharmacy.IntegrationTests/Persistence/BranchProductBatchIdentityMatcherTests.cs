using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Persistence.Branches;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class BranchProductBatchIdentityMatcherTests
{
    private const string Server = "01arz3ndektsv4rrffq69g5fav";
    private const string OtherServer = "01arz3ndektsv4rrffq69g5faw";

    [Theory]
    [InlineData("valid")]
    [InlineData("recorded")]
    [InlineData("uppercase")]
    [InlineData("disabled")]
    [InlineData("same-id-without-proof")]
    [InlineData("wrong-db")]
    [InlineData("wrong-tenant")]
    [InlineData("other-location")]
    [InlineData("wrong-branch-payload")]
    [InlineData("body-id-mismatch")]
    [InlineData("duplicate-json-id")]
    [InlineData("bad-json")]
    [InlineData("bad-server-ulid")]
    [InlineData("stale-generation")]
    [InlineData("wrong-revision")]
    [InlineData("wrong-stream")]
    [InlineData("wrong-protocol")]
    [InlineData("tombstone")]
    [InlineData("server-remap")]
    [InlineData("local-remap")]
    [InlineData("duplicate-ledger")]
    public void Only_exact_authorized_immutable_inventory_linkage_can_match(string scenario)
    {
        var database = Guid.NewGuid();
        var scope = new BranchSyncScope("tenant", "7", "activation", "branch-a", new string('a', 64),
            ["location-a", "location-b"], false);
        var grant = new BranchStockMetadataGrant(scope, database, Guid.NewGuid());
        var local = new LocalProductBatchReference("tenant", database, "branch-a", "location-a", "local-batch-uuid");
        if (scenario == "same-id-without-proof") local = local with { LocalBatchId = Server };
        if (scenario == "wrong-db") local = local with { DatabaseInstanceId = Guid.NewGuid() };
        if (scenario == "wrong-tenant") local = local with { TenantId = "tenant-other" };

        var id = scenario == "uppercase" ? Server.ToUpperInvariant() : scenario == "bad-server-ulid" ? "display-number" : Server;
        var verified = new BranchProductBatchMapping(local, id, "reconciliation-receipt-123");
        BranchProductBatchMapping[] prior = scenario switch
        {
            "recorded" => [verified],
            "local-remap" => [verified with { ServerProductBatchId = OtherServer }],
            "server-remap" => [verified with { Local = local with { LocalBatchId = "foreign", BranchId = "branch-b" },
                ServerProductBatchId = Server.ToUpperInvariant() }],
            "duplicate-ledger" => [verified, verified],
            _ => []
        };
        var linkage = new FixtureLinkage(scenario == "same-id-without-proof" ? null : verified, prior);
        var matcher = scenario == "disabled" ? new BranchProductBatchIdentityMatcher(linkage)
            : new BranchProductBatchIdentityMatcher(linkage, enabled: true);
        var current = scenario == "stale-generation" ? grant with { AuthorityGeneration = Guid.NewGuid() } : grant;
        var rowJson = JsonSerializer.Serialize(new
        {
            id = scenario == "body-id-mismatch" ? OtherServer : id,
            branch_id = scenario == "wrong-branch-payload" ? "branch-b" : "branch-a",
            stock_location_id = scenario == "other-location" ? "location-b" : "location-a",
            is_deleted = scenario == "tombstone", medicine_id = "ignored", batch_number = "ignored", available_quantity = "9"
        });
        if (scenario == "duplicate-json-id") rowJson = "{\"id\":\"" + OtherServer + "\"," + rowJson[1..];
        if (scenario == "bad-json") rowJson = "{\"id\":";
        BranchProductBatchMapping Match() => matcher.Match(grant, current, local,
            scenario == "wrong-stream" ? "sales" : "inventory",
            scenario == "wrong-protocol" ? "legacy" : "branch_sync_v1",
            scenario == "wrong-revision" ? new string('b', 64) : scope.Revision,
            new CloudSyncRemoteRecord(id, rowJson, null));

        if (scenario is "valid" or "recorded" or "uppercase") Assert.Same(verified, Match());
        else Assert.Throws<InvalidOperationException>(() => { Match(); });
    }

    private sealed class FixtureLinkage(BranchProductBatchMapping? verified, IReadOnlyList<BranchProductBatchMapping> recorded)
        : IBranchProductBatchLinkage
    {
        public BranchProductBatchMapping? ReadVerifiedLocalLink(LocalProductBatchReference local) => verified;
        public IReadOnlyList<BranchProductBatchMapping> ReadRecordedMappings(Guid databaseInstanceId) => recorded;
    }
}
