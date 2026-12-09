using System.Net;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using NSec.Cryptography;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Sync;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Sync;

public sealed class ConnectedWindowsSyncTransportTests
{
    private static readonly string Revision = new('a', 64);
    private const string Token = "synthetic-verified-session";

    // Synthetic transport fixture only. Real sessions are produced by the
    // proof-verifying connected login client, not by an unsigned JSON profile.
    private static ConnectedWindowsSession Session(DateTimeOffset? expiry = null)
    {
        var session = new ConnectedWindowsSession(Token, "tenant-a", 7, expiry ?? DateTimeOffset.UtcNow.AddMinutes(5));
        typeof(ConnectedWindowsSession).GetProperty(nameof(ConnectedWindowsSession.ActivationId))!.SetValue(session, "activation-a");
        return session;
    }

    [Fact]
    public async Task Connected_transport_uses_only_v2_routes_and_mandatory_revision()
    {
        var paths = new List<string>();
        using var transport = new ConnectedWindowsSyncTransport(Session(), new Handler(request =>
        {
            Assert.Equal(Token, request.Headers.Authorization!.Parameter);
            var path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            if (path.EndsWith("/branch-scope"))
                return Scope();
            if (path.EndsWith("/status"))
                return """{"data":{"enabled":true,"managed_by":"platform","message":"enabled"},"server_time":"2026-12-09T00:00:00Z"}""";
            Assert.Equal(Revision, Assert.Single(request.Headers.GetValues("X-Darmaltoon-Branch-Scope")));
            return $$"""{"data":{"stream":"inventory","data":[],"next_cursor":null,"has_more":false,"scope_revision":"{{Revision}}","protocol":"branch_sync_v1"},"server_time":"2026-12-09T00:00:00Z"}""";
        }));
        Assert.True((await transport.GetPolicyAsync()).Enabled);
        var scope = await transport.SelectScopeAsync();
        Assert.Equal("activation-a", scope.ActivationId);
        Assert.Equal("branch-a", scope.BranchId);
        Assert.True(scope.IncludesLocation("stock-a"));
        Assert.False(scope.IncludesLocation("stock-b"));
        Assert.True(scope.CanPostSales);
        await transport.PullBranchAsync(Token, scope.Revision, "inventory", null, 20);
        Assert.Equal(new[] { "/api/v2/desktop/sync/status", "/api/v2/desktop/access/branch-scope", "/api/v2/desktop/sync/pull/inventory" }, paths);
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(async () => await transport.PullBranchAsync("other-token", Revision, "inventory", null, 20));
        await Assert.ThrowsAsync<ArgumentException>(async () => await transport.PullBranchAsync(Token, "", "inventory", null, 20));
        Assert.Equal(3, paths.Count);
    }

    [Fact]
    public async Task Read_only_transport_never_sends_unsigned_sales()
    {
        using var transport = new ConnectedWindowsSyncTransport(Session(), new Handler(_ =>
            throw new InvalidOperationException("Read-only transport must not submit sales.")));
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => transport.PushBranchAsync(Token, Revision, [Sale()]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Push_signs_exact_body_and_rejects_tampered_challenge(bool tampered)
    {
        using var server = Key.Create(SignatureAlgorithm.Ed25519);
        using var device = new FixtureDevice();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var fingerprint = Hash("ecdsa-p256-sha256\0" + device.PublicKeyPem.Trim() + "\n");
        var token = Sign(server, new
        {
            v = 1, purpose = "connected_windows_session", tenant_id = "tenant-a", activation_id = "activation-a",
            device_id = device.DeviceId, device_key_fingerprint = fingerprint, session_version = 1, user_id = 7,
            issued_at = now - 1, expires_at = now + 300,
        });
        var session = new ConnectedWindowsSession(token, "tenant-a", 7, DateTimeOffset.FromUnixTimeSeconds(now + 300));
        typeof(ConnectedWindowsSession).GetProperty(nameof(ConnectedWindowsSession.ActivationId))!.SetValue(session, "activation-a");
        using var verifierHttp = new HttpClient();
        var verifier = new StandaloneActivationClient(verifierHttp, Convert.ToBase64String(server.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
        string? digest = null, challengeToken = null, payload = null;
        var calls = 0;
        using var transport = new ConnectedWindowsSyncTransport(session, verifier, device, new Handler(request =>
        {
            calls++;
            Assert.Equal(token, request.Headers.Authorization!.Parameter);
            Assert.Equal(Revision, Assert.Single(request.Headers.GetValues("X-Darmaltoon-Branch-Scope")));
            var body = request.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            if (request.RequestUri!.AbsolutePath.EndsWith("/challenge"))
            {
                using var json = JsonDocument.Parse(body);
                digest = json.RootElement.GetProperty("body_sha256").GetString();
                var proof = new
                {
                    domain = "darmaltoon.device-proof", v = 1, challenge_id = "fixture", nonce = "fixture",
                    intent = "desktop_operation_push", tenant_id = "tenant-a", activation_id = "activation-a",
                    platform = "windows", device_id = device.DeviceId, key_algorithm = "ecdsa-p256-sha256",
                    key_fingerprint = fingerprint,
                    request_digest = Hash("darmaltoon.connected-push.v1\0" + Hash(token) + "\0" + Revision + "\0" +
                        (tampered ? new string('b', 64) : digest)),
                    issued_at = now, expires_at = now + 90,
                };
                payload = JsonSerializer.Serialize(proof);
                challengeToken = Sign(server, new
                {
                    v = 1, purpose = "connected_windows_operation_challenge", challenge = proof,
                    issued_at = now, expires_at = now + 90,
                });
                return JsonSerializer.Serialize(new { data = new { challenge_token = challengeToken, signing_payload = payload, expires_at = now + 90 } });
            }
            Assert.Equal("/api/v2/desktop/sync/push", request.RequestUri.AbsolutePath);
            Assert.Equal(digest, Convert.ToHexStringLower(SHA256.HashData(body)));
            Assert.Equal(challengeToken, Assert.Single(request.Headers.GetValues("X-Darmaltoon-Operation-Challenge")));
            Assert.True(device.Verify(payload!, Convert.FromBase64String(Assert.Single(request.Headers.GetValues("X-Darmaltoon-Operation-Signature")))));
            return """{"data":{"results":[{"idempotency_key":"key-a","status":"accepted","server_id":"sale-a"}]},"server_time":"2026-12-09T00:00:00Z"}""";
        }));
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => transport.PushBranchAsync(token, Revision, [Sale() with { ActorUserId = "8" }]));
        Assert.Equal(0, calls);
        if (tampered)
        {
            await Assert.ThrowsAsync<CryptographicException>(() => transport.PushBranchAsync(token, Revision, [Sale()]));
            Assert.Equal(1, calls);
        }
        else
        {
            Assert.Equal("sale-a", Assert.Single(await transport.PushBranchAsync(token, Revision, [Sale()])).ServerId);
            Assert.Equal(2, calls);
        }
    }

    private static CloudSyncOutboxItem Sale() => new("outbox-a", "tenant-a", "7", "sale.completed", "key-a",
        """{"idempotency_key":"key-a","stock_location_id":"stock-a","cashier_user_id":7}""", 0, DateTimeOffset.UtcNow);

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string Sign(Key server, object claims)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(claims);
        static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return "v1." + Encode(body) + "." + Encode(SignatureAlgorithm.Ed25519.Sign(server, body));
    }

    private sealed class FixtureDevice : IStandaloneDeviceKey
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public string DeviceId => "fixture-device";
        public string ProviderName => "fixture";
        public string PublicKeyPem => _key.ExportSubjectPublicKeyInfoPem();
        public byte[] Sign(string payload) => _key.SignData(Encoding.UTF8.GetBytes(payload), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        public bool Verify(string payload, byte[] signature) => _key.VerifyData(Encoding.UTF8.GetBytes(payload), signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        public void Dispose() => _key.Dispose();
    }

    [Fact]
    public async Task Wrong_identity_and_unassigned_branch_are_denied()
    {
        using var wrong = new ConnectedWindowsSyncTransport(Session(), new Handler(_ => Scope().Replace("tenant-a", "tenant-b")));
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => wrong.SelectScopeAsync());
        using var valid = new ConnectedWindowsSyncTransport(Session(), new Handler(_ => Scope()));
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => valid.SelectScopeAsync("branch-b"));
    }

    [Fact]
    public async Task Catalog_lists_multiple_assignments_without_automatic_selection()
    {
        var catalog = Scope()
            .Replace("\"branch_ids\":[\"branch-a\"]", "\"branch_ids\":[\"branch-a\",\"branch-b\"]")
            .Replace("\"branches\":[{\"id\":\"branch-a\"}]", "\"branches\":[{\"id\":\"branch-a\",\"name\":\"Main\"},{\"id\":\"branch-b\",\"name\":\"Second\"}]");
        using var transport = new ConnectedWindowsSyncTransport(Session(), new Handler(_ => catalog));
        var choices = await transport.ListBranchesAsync();
        Assert.Equal(new[] { "Main", "Second" }, choices.Select(x => x.Name));
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => transport.SelectScopeAsync());
        Assert.Equal("branch-b", (await transport.SelectScopeAsync("branch-b")).BranchId);
    }

    [Fact]
    public async Task Workspace_requires_positive_branch_confirmation_and_invalidates_changed_scope()
    {
        var currentRevision = Revision;
        var session = Session();
        using var transport = new ConnectedWindowsSyncTransport(session, new Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/status"))
                return """{"data":{"enabled":true,"managed_by":"platform","message":"enabled"},"server_time":"2026-12-09T00:00:00Z"}""";
            if (path.EndsWith("/branch-scope"))
                return Scope().Replace(Revision, currentRevision);
            Assert.EndsWith("/branches", path);
            return JsonSerializer.Serialize(new
            {
                data = new
                {
                    stream = "branches", scope_revision = currentRevision, protocol = "branch_sync_v1",
                    data = new[] { new { id = "branch-a", name = "Main" } }, next_cursor = (string?)null, has_more = false,
                },
                server_time = "2026-12-09T00:00:00Z",
            });
        }));
        var workspace = new ConnectedWindowsWorkspace(session, transport);
        var selected = await workspace.SelectAsync("branch-a");
        Assert.Equal(selected.ActiveScopeKey, (await workspace.VerifyCurrentAsync()).ActiveScopeKey);
        currentRevision = new string('b', 64);
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => workspace.VerifyCurrentAsync());
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => workspace.VerifyCurrentAsync());
        workspace.Close();
        Assert.False(workspace.HasLiveSession);
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => workspace.SelectAsync("branch-a"));
    }

    [Fact]
    public async Task Read_only_workspace_cannot_send_extended_transactions()
    {
        var session = Session();
        using var transport = new ConnectedWindowsSyncTransport(session, new Handler(_ =>
            throw new InvalidOperationException("Extended writes require an enrolled signer.")));
        var scope = new BranchSyncScope("tenant-a", "7", "activation-a", "branch-a", Revision,
            ["stock-a"], true, Guid.NewGuid());
        var key = Guid.NewGuid().ToString();
        var command = NativePurchaseCommand.Restore(new CloudSyncOutboxItem(key, "tenant-a", "7", "purchase.return.v1", key,
            JsonSerializer.Serialize(new { scope_revision = Revision, actor_id = "7", idempotency_key = key, location_id = "stock-a" }),
            0, DateTimeOffset.UtcNow));
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => transport.PushPurchaseAsync(scope, command));
        await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => transport.PushAdjustmentAsync(scope, Sale()));
    }

    [Theory]
    [InlineData("purchase.return.v1", false, false)]
    [InlineData("purchase.correction.v1", false, false)]
    [InlineData("purchase.correction.complete.v1", false, false)]
    [InlineData("inventory.adjusted", false, false)]
    [InlineData("inventory.adjusted", true, false)]
    [InlineData("inventory.adjusted", false, true)]
    [InlineData("inventory.adjusted", true, true)]
    public async Task Extended_write_requires_exact_proof_and_matching_receipt(string type, bool wrongReceipt, bool online)
    {
        using var server = Key.Create(SignatureAlgorithm.Ed25519);
        using var device = new FixtureDevice();
        using var http = new HttpClient();
        var verifier = new StandaloneActivationClient(http, Convert.ToBase64String(server.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var fingerprint = Hash("ecdsa-p256-sha256\0" + device.PublicKeyPem.Trim() + "\n");
        var token = Sign(server, new
        {
            v = 1, purpose = "connected_windows_session", tenant_id = "tenant-a", activation_id = "activation-a",
            device_id = device.DeviceId, device_key_fingerprint = fingerprint, session_version = 1, user_id = 7,
            issued_at = now - 1, expires_at = now + 300,
        });
        var session = new ConnectedWindowsSession(token, "tenant-a", 7, DateTimeOffset.FromUnixTimeSeconds(now + 300));
        typeof(ConnectedWindowsSession).GetProperty(nameof(ConnectedWindowsSession.ActivationId))!.SetValue(session, "activation-a");
        var adjustment = type == "inventory.adjusted";
        var local = Guid.NewGuid().ToString("D");
        var operation = adjustment ? $"{(online ? "connected-adjustment" : "inventory-adjustment")}:{local}:posted" : local;
        var database = Guid.NewGuid().ToString("D");
        var payloadHash = new string('a', 64);
        var acceptance = new string('c', 64);
        var item = new CloudSyncOutboxItem(local, "tenant-a", "7", type, operation,
            adjustment ? JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["protocol"] = online ? "connected_online_adjustment_v1" : "branch_inventory_adjustment_v1",
                ["tenant_id"] = "tenant-a", ["actor_user_id"] = "7",
                ["branch_id"] = "branch-a", ["stock_location_id"] = "stock-a", ["server_product_batch_id"] = "batch-a",
                ["local_id"] = local, [online ? "journal_instance_id" : "database_instance_id"] = database,
                ["original_payload_sha256"] = payloadHash, ["idempotency_key"] = operation,
                ["quantity_delta"] = "-1", ["reason_code"] = "damage", ["reason"] = "fixture",
                ["scope_revision"] = Revision, ["expected_available"] = "7.0000",
            }) : JsonSerializer.Serialize(new
            {
                actor_id = "7", scope_revision = Revision, idempotency_key = operation,
                location_id = "stock-a", stock_location_id = "stock-a",
            }), 0, DateTimeOffset.UtcNow);
        string? digest = null, challengeToken = null, proofPayload = null;
        var sent = 0;
        using var transport = new ConnectedWindowsSyncTransport(session, verifier, device, new Handler(request =>
        {
            Assert.Equal(token, request.Headers.Authorization!.Parameter);
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/branch-scope")) return Scope();
            Assert.Equal(Revision, Assert.Single(request.Headers.GetValues("X-Darmaltoon-Branch-Scope")));
            var body = request.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            if (path.EndsWith("/challenge"))
            {
                using var json = JsonDocument.Parse(body);
                digest = json.RootElement.GetProperty("body_sha256").GetString();
                var proof = new
                {
                    domain = "darmaltoon.device-proof", v = 1, challenge_id = "fixture", nonce = "fixture",
                    intent = "desktop_operation_push", tenant_id = "tenant-a", activation_id = "activation-a",
                    platform = "windows", device_id = device.DeviceId, key_algorithm = "ecdsa-p256-sha256",
                    key_fingerprint = fingerprint,
                    request_digest = Hash("darmaltoon.connected-push.v1\0" + Hash(token) + "\0" + Revision + "\0" + digest),
                    issued_at = now, expires_at = now + 90,
                };
                proofPayload = JsonSerializer.Serialize(proof);
                challengeToken = Sign(server, new { v = 1, purpose = "connected_windows_operation_challenge",
                    challenge = proof, issued_at = now, expires_at = now + 90 });
                return JsonSerializer.Serialize(new { data = new { challenge_token = challengeToken, signing_payload = proofPayload, expires_at = now + 90 } });
            }
            Assert.Equal("/api/v2/desktop/sync/push", path);
            sent++;
            Assert.Equal(digest, Convert.ToHexStringLower(SHA256.HashData(body)));
            Assert.Equal(challengeToken, Assert.Single(request.Headers.GetValues("X-Darmaltoon-Operation-Challenge")));
            Assert.True(device.Verify(proofPayload!, Convert.FromBase64String(Assert.Single(request.Headers.GetValues("X-Darmaltoon-Operation-Signature")))));
            using var actual = JsonDocument.Parse(body);
            var evt = actual.RootElement.GetProperty("events")[0];
            Assert.Equal(type, evt.GetProperty("event_type").GetString());
            Assert.Equal(operation, evt.GetProperty("idempotency_key").GetString());
            var result = new Dictionary<string, object?>
            {
                ["idempotency_key"] = operation, ["status"] = "accepted", ["server_id"] = "server-a",
            };
            if (adjustment)
            {
                result["aggregate_type"] = "inventory_adjustment";
                result["local_id"] = local;
                result["acceptance_id"] = acceptance;
                result["acceptance_receipt"] = Sign(server, new Dictionary<string, object?>
                {
                    ["v"] = 1, ["purpose"] = online ? "connected_online_adjustment_acceptance" : "desktop_branch_adjustment_acceptance",
                    ["schema_version"] = 1, ["acceptance_id"] = acceptance, ["tenant_id"] = "tenant-a", ["user_id"] = "7",
                    ["activation_id"] = "activation-a", ["device_id"] = device.DeviceId, ["platform"] = "windows",
                    [online ? "journal_instance_id" : "database_instance_id"] = database, ["branch_id"] = "branch-a", ["stock_location_id"] = "stock-a",
                    ["server_product_batch_id"] = wrongReceipt ? "other-batch" : "batch-a",
                    ["idempotency_key"] = operation, ["local_id"] = local, ["original_payload_sha256"] = payloadHash.ToUpperInvariant(),
                    ["scope_revision"] = Revision, ["server_id"] = "server-a", ["issued_at"] = now, ["expires_at"] = now + 60,
                });
            }
            return JsonSerializer.Serialize(new { data = new { results = new[] { result } }, server_time = DateTimeOffset.UtcNow });
        }));
        var scope = await transport.SelectScopeAsync("branch-a");
        if (wrongReceipt)
            await Assert.ThrowsAsync<CryptographicException>(() => transport.PushAdjustmentAsync(scope, item));
        else
        {
            var result = adjustment ? await transport.PushAdjustmentAsync(scope, item)
                : await transport.PushPurchaseAsync(scope, NativePurchaseCommand.Restore(item));
            Assert.Equal("server-a", result.ServerId);
            if (adjustment) Assert.NotNull(result.BranchAdjustmentReceipt);
        }
        Assert.Equal(1, sent);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(false, null)]
    [InlineData(true, true)]
    public async Task Dashboard_only_returns_current_branch_and_never_invents_denied_counts(bool wrongBranch, bool? shiftsEnabled)
    {
        var session = Session();
        using var transport = new ConnectedWindowsSyncTransport(session, new Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/status"))
                return """{"data":{"enabled":true,"managed_by":"platform","message":"enabled"},"server_time":"2026-12-09T00:00:00Z"}""";
            if (path.EndsWith("/branch-scope")) return Scope();
            if (path.EndsWith("/branches"))
                return JsonSerializer.Serialize(new { data = new { stream = "branches", scope_revision = Revision, protocol = "branch_sync_v1",
                    data = new[] { new { id = "branch-a" } }, next_cursor = (string?)null, has_more = false }, server_time = DateTimeOffset.UtcNow });
            Assert.Equal("/api/v2/desktop/dashboard", path);
            Assert.Equal("?branch_id=branch-a", request.RequestUri.Query);
            Assert.Equal(Revision, Assert.Single(request.Headers.GetValues("X-Darmaltoon-Branch-Scope")));
            var data = new Dictionary<string, object?>
            {
                ["schema_version"] = 1, ["tenant_id"] = "tenant-a", ["user_id"] = "7",
                ["branch_id"] = wrongBranch ? "branch-b" : "branch-a", ["scope_revision"] = Revision,
                ["business_date"] = "2026-12-09", ["inventory"] = new { stocked_batches = 10, expired_batches = 2 },
                ["sales"] = null,
            };
            if (shiftsEnabled.HasValue) data["cashier_shifts_enabled"] = shiftsEnabled.Value;
            return JsonSerializer.Serialize(new { data });
        }));
        var workspace = new ConnectedWindowsWorkspace(session, transport);
        await workspace.SelectAsync("branch-a");
        if (wrongBranch)
            await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => workspace.ReadDashboardAsync());
        else
        {
            var snapshot = await workspace.ReadDashboardAsync();
            Assert.Equal("branch-a", snapshot.BranchId);
            Assert.Equal(10, snapshot.StockedBatches);
            Assert.Equal(2, snapshot.ExpiredBatches);
            Assert.Null(snapshot.CompletedToday);
            Assert.Equal(shiftsEnabled, snapshot.CashierShiftsEnabled);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pos_catalog_checks_location_and_revision_before_returning_stock(bool wrongLocation)
    {
        var session = Session();
        using var transport = new ConnectedWindowsSyncTransport(session, new Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/status"))
                return """{"data":{"enabled":true,"managed_by":"platform","message":"enabled"},"server_time":"2026-12-09T00:00:00Z"}""";
            if (path.EndsWith("/branch-scope")) return Scope();
            if (path.EndsWith("/branches"))
                return JsonSerializer.Serialize(new { data = new { stream = "branches", scope_revision = Revision, protocol = "branch_sync_v1",
                    data = new[] { new { id = "branch-a" } }, next_cursor = (string?)null, has_more = false }, server_time = DateTimeOffset.UtcNow });
            Assert.Equal("/api/v2/desktop/pos/catalog", path);
            return JsonSerializer.Serialize(new { data = new { schema_version = 1, tenant_id = "tenant-a", user_id = "7",
                branch_id = "branch-a", stock_location_id = wrongLocation ? "stock-b" : "stock-a", scope_revision = Revision,
                checkout_protocol = "connected_checkout_v2", prescription_review_allowed = false, has_more = false, items = new[] { new { id = "medicine-a", code = "MED", name = "Fixture", sale_unit = "tablet", prescription_required = false,
                    available = "10.0000", price_min = "5.0000", price_max = "5.0000" } } } });
        }));
        var workspace = new ConnectedWindowsWorkspace(session, transport);
        await workspace.SelectAsync("branch-a");
        if (wrongLocation)
            await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => workspace.SearchPosAsync("stock-a", "MED"));
        else
            Assert.Equal(5m, (await workspace.SearchPosAsync("stock-a", "MED")).Items.Single().PriceMin);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stock_workspace_rejects_records_from_another_location(bool wrongLocation)
    {
        var session = Session();
        using var transport = new ConnectedWindowsSyncTransport(session, new Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/status"))
                return """{"data":{"enabled":true,"managed_by":"platform","message":"enabled"},"server_time":"2026-12-09T00:00:00Z"}""";
            if (path.EndsWith("/branch-scope")) return Scope();
            if (path.EndsWith("/branches"))
                return JsonSerializer.Serialize(new { data = new { stream = "branches", scope_revision = Revision, protocol = "branch_sync_v1",
                    data = new[] { new { id = "branch-a" } }, next_cursor = (string?)null, has_more = false }, server_time = DateTimeOffset.UtcNow });
            Assert.Equal("/api/v2/desktop/stock/workspace", path);
            return JsonSerializer.Serialize(new { data = new { schema_version = 1, tenant_id = "tenant-a", user_id = "7",
                branch_id = "branch-a", stock_location_id = wrongLocation ? "stock-b" : "stock-a", scope_revision = Revision,
                business_date = "2026-12-09", can_adjust = true, can_manage_purchases = false, adjustment_write_enabled = false,
                purchase_write_enabled = false, batches_has_more = false, invoices_has_more = false,
                batches = new[] { new { id = "batch-a", medicine = "Fixture", batch_number = "LOT", status = "active", available = "8.0000", expires_at = "2027-01-01" } },
                invoices = Array.Empty<object>() } });
        }));
        var workspace = new ConnectedWindowsWorkspace(session, transport);
        await workspace.SelectAsync("branch-a");
        if (wrongLocation)
            await Assert.ThrowsAsync<CloudSyncAuthorizationException>(() => workspace.ReadStockWorkspaceAsync("stock-a", ""));
        else
        {
            var result = await workspace.ReadStockWorkspaceAsync("stock-a", "");
            Assert.Equal(8m, Assert.Single(result.Batches).Available);
            Assert.Empty(result.Invoices);
            Assert.False(result.CanManagePurchases);
        }
    }

    [Fact]
    public void Expired_session_cannot_create_transport()
    {
        Assert.Throws<CloudSyncAuthorizationException>(() => new ConnectedWindowsSyncTransport(Session(DateTimeOffset.UtcNow.AddSeconds(-1))));
    }

    private static string Scope() => $$"""
        {"data":{"schema_version":1,"tenant_id":"tenant-a","user_id":"7","mode":"assigned",
        "branch_ids":["branch-a"],"location_ids":["stock-a"],"permissions":["pos.sell"],
        "revision":"{{Revision}}","branches":[{"id":"branch-a"}],"locations":[{"id":"stock-a","branch_id":"branch-a"}],
        "enforcement":"preview_only","offline_authorized":false} }
        """;

    private sealed class Handler(Func<HttpRequestMessage, string> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(response(request), Encoding.UTF8, "application/json")
            });
    }
}
