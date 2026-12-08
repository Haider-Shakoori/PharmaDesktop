using System.Net;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Sync;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Sync;

public sealed class BranchBatchApprovalTransportTests
{
    private const string Id = "01arz3ndektsv4rrffq69g5fav";

    [Theory]
    [InlineData("valid")]
    [InlineData("tenant_id")]
    [InlineData("user_id")]
    [InlineData("activation_id")]
    [InlineData("device_id")]
    [InlineData("database_instance_id")]
    [InlineData("branch_id")]
    [InlineData("stock_location_id")]
    [InlineData("server_batch_id")]
    [InlineData("scope_revision")]
    [InlineData("source_record")]
    [InlineData("duplicate")]
    [InlineData("oversized")]
    [InlineData("revoked")]
    public async Task Current_approval_response_requires_every_exact_authenticated_binding(string sample)
    {
        var expected = new BranchBatchApprovalExpectation(new BranchSyncScope("tenant", "actor", "activation", Id,
            new string('a', 64), [Id], false), Guid.NewGuid(), "device", Id, Id);
        var fields = new Dictionary<string, string>
        {
            ["protocol"] = "desktop_batch_approval_response_v1", ["tenant_id"] = "tenant", ["user_id"] = "actor",
            ["activation_id"] = "activation", ["device_id"] = "device", ["database_instance_id"] = expected.DatabaseInstanceId.ToString("D"),
            ["branch_id"] = Id, ["stock_location_id"] = Id, ["server_batch_id"] = Id, ["scope_revision"] = new string('a', 64),
            ["source_record"] = Id, ["approval_token"] = "opaque-signature-checked-by-store",
        };
        if (fields.ContainsKey(sample)) fields[sample] = "other";
        if (sample == "oversized") fields["approval_token"] = new string('x', 32769);
        var json = JsonSerializer.Serialize(new { data = fields });
        if (sample == "duplicate") json = json.Replace("\"source_record\":", $"\"source_record\":\"{Id}\",\"source_record\":");
        using var client = new CloudSyncClient(new CloudSyncOptions("https://darmaltoon.com"), new Handler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"/api/v1/desktop/branches/{Id}/batch-import-approvals/{Id}", request.RequestUri!.AbsolutePath);
            Assert.Equal(expected.Scope.Revision, Assert.Single(request.Headers.GetValues("X-Darmaltoon-Branch-Scope")));
            Assert.Equal("synthetic", request.Headers.Authorization!.Parameter);
            return new HttpResponseMessage(sample == "revoked" ? HttpStatusCode.Forbidden : HttpStatusCode.OK)
                { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }));
        if (sample == "valid") Assert.Equal(Id, (await client.ReadBatchApprovalAsync("synthetic", expected, Id)).SourceRecord);
        else await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => client.ReadBatchApprovalAsync("synthetic", expected, Id));
    }

    [Fact]
    public async Task Administrator_approval_post_preserves_original_reviewed_request_and_idempotency_key()
    {
        var expected = new BranchBatchApprovalExpectation(new BranchSyncScope("tenant", "actor", "activation", Id,
            new string('a', 64), [Id], false), Guid.NewGuid(), "device", Id, Id);
        var proposal = new BranchBatchApprovalProposal(Guid.NewGuid().ToString("D"), "local-batch", "local-medicine", Id,
            "{\"exact\":true}", "{\"approved\":true}", "opaque-cursor");
        var attempts = new List<string>();
        using var client = new CloudSyncClient(new CloudSyncOptions("https://darmaltoon.com"), new Handler(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            attempts.Add(body);
            using var document = JsonDocument.Parse(body);
            Assert.Equal("approve_exact_batch_mapping", document.RootElement.GetProperty("confirmation").GetString());
            Assert.Equal(proposal.RequestKey, document.RootElement.GetProperty("request_key").GetString());
            Assert.Equal(proposal.RemotePayloadJson, document.RootElement.GetProperty("remote_payload_json").GetString());
            Assert.Equal("opaque-cursor", document.RootElement.GetProperty("cursor_before").GetString());
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
        }));
        await Assert.ThrowsAsync<CloudSyncTransportException>(() => client.ApproveBatchImportAsync("synthetic", expected, proposal));
        await Assert.ThrowsAsync<CloudSyncTransportException>(() => client.ApproveBatchImportAsync("synthetic", expected, proposal));
        Assert.Equal(attempts[0], attempts[1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Revocation_is_duplicate_safe_and_requires_the_exact_receipt(bool valid)
    {
        var scope = new BranchSyncScope("tenant", "actor", "activation", Id, new string('a', 64), [Id], false);
        var calls = 0;
        using var client = new CloudSyncClient(new CloudSyncOptions("https://darmaltoon.com"), new Handler(request =>
        {
            calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.EndsWith($"/{Id}/revoke", request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { data = new { source_record = valid ? Id : "other", revoked = true } })),
            };
        }));
        if (valid)
        {
            await client.RevokeBatchImportApprovalAsync("synthetic", scope, Id);
            await client.RevokeBatchImportApprovalAsync("synthetic", scope, Id);
            Assert.Equal(2, calls);
        }
        else await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => client.RevokeBatchImportApprovalAsync("synthetic", scope, Id));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(response(request));
    }
}
