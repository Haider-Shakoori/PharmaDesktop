using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Domain.Licensing;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Sync;
using NSec.Cryptography;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class DesktopOfflineBranchGrantVerifierTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("expired")]
    [InlineData("location_outside")]
    [InlineData("mismatched_user")]
    [InlineData("ungranted_permission")]
    [InlineData("mismatched_lease")]
    public void Offline_grant_requires_exact_session_lease_mapping_permissions_and_time(string scenario)
    {
        using var server = Key.Create(SignatureAlgorithm.Ed25519);
        var now = DateTimeOffset.FromUnixTimeSeconds(1796568000);
        var epoch = now.ToUnixTimeSeconds();
        var lease = Sign(server, new
        {
            v = 1, purpose = "offline_lease", tenant_id = "tenant-a", activation_id = "activation-a", device_id = "device-a",
            platform = "windows", license_id = "license-a", license_version = 1, subscription_id = "sub-a",
            issued_at = epoch - 120, expires_at = epoch + 720,
        });
        var access = Sign(server, new
        {
            v = 1, purpose = "desktop_access", tenant_id = "tenant-a", activation_id = "activation-a", device_id = "device-a",
            user_id = 12, session_version = 2, permissions = new[] { "inventory.view" },
            issued_at = epoch - 120, expires_at = epoch + 600,
        });
        var grant = Sign(server, new
        {
            v = 1, purpose = "desktop_branch_offline", schema_version = 1, tenant_id = "tenant-a",
            user_id = scenario == "mismatched_user" ? "13" : "12", activation_id = "activation-a", device_id = "device-a",
            platform = "windows", license_id = "license-a", license_version = 1, subscription_id = "sub-a", session_version = 2,
            mode = "assigned", revision = new string('a', 64), branch_ids = new[] { "branch-a" }, location_ids = new[] { "location-a" },
            locations = new[] { new { id = "location-a", branch_id = scenario == "location_outside" ? "branch-b" : "branch-a" } },
            permissions = new[] { scenario == "ungranted_permission" ? "inventory.write" : "inventory.view" },
            issued_at = epoch - 90, expires_at = scenario == "expired" ? epoch : epoch + 300,
            session_sha256 = Digest(access), activation_lease_sha256 = Digest(scenario == "mismatched_lease" ? "other" : lease),
        });
        var verifier = new DesktopOfflineBranchGrantVerifier(Convert.ToBase64String(server.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
        if (scenario == "valid")
        {
            var decoded = verifier.Verify(grant, lease, access, now);
            Assert.Equal("branch-a", decoded.LocationBranches["location-a"]);
            Assert.Equal(12L, decoded.UserId);
        }
        else
        {
            Assert.Throws<CryptographicException>(() => verifier.Verify(grant, lease, access, now));
        }
    }

    [Fact]
    public void Historical_branch_adjustment_requires_signed_grant_and_exact_original_binding()
    {
        using var server = Key.Create(SignatureAlgorithm.Ed25519);
        var now = DateTimeOffset.FromUnixTimeSeconds(1796568000);
        var epoch = now.ToUnixTimeSeconds();
        var lease = Sign(server, new
        {
            v = 1, purpose = "offline_lease", tenant_id = "tenant-a", activation_id = "activation-a", device_id = "device-a",
            platform = "windows", license_id = "license-a", license_version = 1, subscription_id = "sub-a",
            issued_at = epoch - 120, expires_at = epoch + 720,
        });
        var access = Sign(server, new
        {
            v = 1, purpose = "desktop_access", tenant_id = "tenant-a", activation_id = "activation-a", device_id = "device-a",
            user_id = 12, session_version = 2, permissions = new[] { "inventory.adjust" },
            issued_at = epoch - 120, expires_at = epoch + 600,
        });
        var revision = new string('a', 64);
        var grant = Sign(server, new
        {
            v = 1, purpose = "desktop_branch_offline", schema_version = 1, tenant_id = "tenant-a",
            user_id = "12", activation_id = "activation-a", device_id = "device-a",
            platform = "windows", license_id = "license-a", license_version = 1, subscription_id = "sub-a", session_version = 2,
            mode = "assigned", revision, branch_ids = new[] { "branch-a" }, location_ids = new[] { "location-a" },
            locations = new[] { new { id = "location-a", branch_id = "branch-a" } },
            permissions = new[] { "inventory.adjust" }, issued_at = epoch - 90, expires_at = epoch + 300,
            session_sha256 = Digest(access), activation_lease_sha256 = Digest(lease),
        });
        var verifier = new DesktopOfflineBranchGrantVerifier(Convert.ToBase64String(server.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
        var source = new AdjustmentWitness(grant, lease, access, now);
        var code = new BranchAdjustmentStagingProtection(verifier, source, new FixtureAdjustmentCodec());
        var binding = new InventoryAdjustmentStagingBinding("tenant-a", "12", "activation-a", "device-a", Guid.NewGuid(),
            "branch-a", "location-a", "batch-a", "adjustment-a", new string('A', 64), Guid.NewGuid());
        var stage = code.DemandCurrent(binding);
        Assert.Throws<CryptographicException>(() => code.Protect(stage with { Revision = revision }));
        var envelope = code.Protect(stage);
        Assert.Throws<CryptographicException>(() => code.Protect(stage));
        var raw = Encoding.UTF8.GetString(envelope);
        Assert.DoesNotContain(access, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(lease, raw, StringComparison.Ordinal);
        var reopened = code.Unprotect(envelope, binding with { AccessStamp = Guid.NewGuid() });
        Assert.Equal(stage, reopened.Stage);
        Assert.Equal("branch-a", reopened.Grant.LocationBranches["location-a"]);
        Assert.Throws<CryptographicException>(() => code.Unprotect(envelope, binding with { DatabaseInstanceId = Guid.NewGuid() }));
        Assert.Throws<CryptographicException>(() => code.Unprotect(envelope,
            binding with { OriginalPayloadSha256 = new string('B', 64) }));
        Assert.Throws<CryptographicException>(() => code.Unprotect(
            Encoding.UTF8.GetBytes(raw.Replace(grant, lease, StringComparison.Ordinal)), binding));

        var db = binding.DatabaseInstanceId;
        var clock = new TestClock(now);
        var signedSession = new UserSessionSnapshot("12", "tenant-a", "activation-a", "device-a", "Fixture",
            "fixture@example.test", new HashSet<string>(), new HashSet<string> { "inventory.adjust" },
            now.AddSeconds(-120), now.AddSeconds(600));
        var authority = new ConnectedBranchAdjustmentAuthority(new FixedVerifier(signedSession), verifier, clock, () => db);
        authority.Select("branch-a", grant, lease, access);
        var context = authority.WithCurrent(x => x);
        Assert.Equal(access, authority.DemandTransientBearer(context));
        var capturedScope = authority.DemandCurrent(BranchInventoryWriteOperation.Adjustment);
        var exact = binding with { AccessStamp = capturedScope.Branch.AccessStamp };
        Assert.Equal(grant, authority.ReadCurrent(exact).SignedGrant);
        Assert.Throws<UnauthorizedAccessException>(() => authority.DemandCurrent(BranchInventoryWriteOperation.OpeningStock));
        Assert.Throws<UnauthorizedAccessException>(() => authority.ReadCurrent(exact with { StockLocationId = "other" }));

        authority.Select("branch-a", grant, lease, access);
        Assert.Throws<UnauthorizedAccessException>(() => authority.DemandTransientBearer(context));
        Assert.Throws<UnauthorizedAccessException>(() => authority.Commit(BranchInventoryWriteOperation.Adjustment,
            capturedScope, () => throw new InvalidOperationException("Stale commit executed."), CancellationToken.None));
        db = Guid.NewGuid();
        Assert.Throws<UnauthorizedAccessException>(() => authority.WithCurrent(x => x));
        db = binding.DatabaseInstanceId;
        Assert.Throws<UnauthorizedAccessException>(() => authority.WithCurrent(x => x));

        authority.Select("branch-a", grant, lease, access);
        Assert.Throws<UnauthorizedAccessException>(() => authority.Select("branch-b", grant, lease, access));
        Assert.Throws<UnauthorizedAccessException>(() => authority.WithCurrent(x => x));
        authority.Select("branch-a", grant, lease, access);
        clock.UtcNow = now.AddSeconds(-1);
        Assert.Throws<UnauthorizedAccessException>(() => authority.WithCurrent(x => x));
        clock.UtcNow = now.AddMinutes(5);
        Assert.Throws<CryptographicException>(() => authority.Select("branch-a", grant, lease, access));

        if (OperatingSystem.IsWindows())
        {
            var native = BranchAdjustmentStagingProtection.ForWindows(verifier, source);
            var sealedBytes = native.Protect(native.DemandCurrent(binding));
            Assert.Equal(reopened.Stage, native.Unprotect(sealedBytes, binding).Stage);
            sealedBytes[^1] ^= 1;
            Assert.Throws<CryptographicException>(() => native.Unprotect(sealedBytes, binding));
        }
    }

    private sealed class AdjustmentWitness(string grant, string lease, string access, DateTimeOffset now)
        : IBranchAdjustmentStagingWitnessSource
    {
        public (string SignedGrant, string ActivationLease, string AccessToken, DateTimeOffset TrustedNow)
            ReadCurrent(InventoryAdjustmentStagingBinding exact) => (grant, lease, access, now);
    }

    private sealed class FixtureAdjustmentCodec : IProtectedAggregateCodec
    {
        public byte[] Protect(ReadOnlySpan<byte> plaintext) => plaintext.ToArray();
        public byte[] Unprotect(ReadOnlySpan<byte> envelope) => envelope.ToArray();
    }

    [Fact]
    public void Branch_selection_auto_selects_single_and_rejects_unassigned_switch()
    {
        var first = new DesktopBranchChoice("branch-a", "A", "Main");
        var second = new DesktopBranchChoice("branch-b", "B", "Second");
        var one = new DesktopBranchSelection(new DesktopBranchCatalog("tenant", "1", "rev",
            new[] { first }, Array.Empty<DesktopBranchLocation>()));
        Assert.Equal(first, one.Selected);
        Assert.Throws<InvalidOperationException>(() => one.Select("branch-b"));
        Assert.Equal(first, one.Selected);
        var many = new DesktopBranchSelection(new DesktopBranchCatalog("tenant", "1", "rev",
            new[] { first, second }, Array.Empty<DesktopBranchLocation>()));
        Assert.Null(many.Selected);
        many.Select("branch-b");
        Assert.Equal(second, many.Selected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Branch_catalog_fetch_is_authenticated_and_rejects_a_response_for_another_user(bool wrongUser)
    {
        var now = DateTimeOffset.UtcNow;
        var signed = new UserSessionSnapshot("12", "tenant-a", "activation-a", "device-a", "Fixture",
            "fixture@example.test", new HashSet<string>(), new HashSet<string>(), now.AddMinutes(-1), now.AddMinutes(10));
        var session = new DesktopSessionState("fixture-access", signed, now, now, null);
        using var http = new HttpClient(new CatalogHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://darmaltoon.com/api/v1/desktop/access/branch-scope", request.RequestUri!.AbsoluteUri);
            Assert.Equal("fixture-access", request.Headers.Authorization?.Parameter);
            return new
            {
                data = new
                {
                    schema_version = 1, tenant_id = "tenant-a", user_id = wrongUser ? "13" : "12",
                    mode = "assigned", revision = new string('a', 64), enforcement = "preview_only",
                    branch_ids = new[] { "branch-a" }, location_ids = new[] { "location-a" },
                    branches = new[] { new { id = "branch-a", code = "A", name = "Main" } },
                    locations = new[] { new { id = "location-a", branch_id = "branch-a" } },
                },
            };
        }));
        var reader = new DesktopBranchCatalogClient(http, new FixedSessionStore(session), new FixedVerifier(signed));
        if (wrongUser)
            await Assert.ThrowsAsync<CryptographicException>(() => reader.ReadAsync());
        else
            Assert.Equal("branch-a", new DesktopBranchSelection(await reader.ReadAsync()).Selected?.Id);
    }

    private sealed class FixedSessionStore(DesktopSessionState session) : IUserSessionStore
    {
        public Task<DesktopSessionState?> LoadAsync(CancellationToken ct = default) =>
            Task.FromResult<DesktopSessionState?>(session);
        public Task SaveAsync(DesktopSessionState state, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ClearAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FixedVerifier(UserSessionSnapshot snapshot) : ISignedDesktopSessionVerifier
    {
        public UserSessionSnapshot Verify(string token) => snapshot;
    }

    private sealed class CatalogHandler(Func<HttpRequestMessage, object> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(JsonSerializer.Serialize(handle(request))),
            });
    }

    [Fact]
    public void Protected_storage_does_not_revive_an_expired_grant_on_clock_rollback()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var server = Key.Create(SignatureAlgorithm.Ed25519);
        using var paths = new ProtectedWindowsStateStoreTests.TestPaths();
        var clock = new TestClock(DateTimeOffset.FromUnixTimeSeconds(1796568000));
        var epoch = clock.UtcNow.ToUnixTimeSeconds();
        var lease = Sign(server, new
        {
            v = 1, purpose = "offline_lease", tenant_id = "tenant-a", activation_id = "activation-a", device_id = "device-a",
            platform = "windows", license_id = "license-a", license_version = 1, subscription_id = "sub-a",
            issued_at = epoch - 120, expires_at = epoch + 600,
        });
        var access = Sign(server, new
        {
            v = 1, purpose = "desktop_access", tenant_id = "tenant-a", activation_id = "activation-a", device_id = "device-a",
            user_id = 12, session_version = 2, permissions = new[] { "inventory.status" },
            issued_at = epoch - 120, expires_at = epoch + 600,
        });
        var grant = Sign(server, new
        {
            v = 1, purpose = "desktop_branch_offline", schema_version = 1, tenant_id = "tenant-a", user_id = "12",
            activation_id = "activation-a", device_id = "device-a", platform = "windows", license_id = "license-a",
            license_version = 1, subscription_id = "sub-a", session_version = 2, mode = "assigned", revision = new string('a', 64),
            branch_ids = new[] { "branch-a" }, location_ids = new[] { "location-a" },
            locations = new[] { new { id = "location-a", branch_id = "branch-a" } }, permissions = new[] { "inventory.status" },
            issued_at = epoch - 1, expires_at = epoch + 120,
            session_sha256 = Digest(access), activation_lease_sha256 = Digest(lease),
        });
        var verifier = new DesktopOfflineBranchGrantVerifier(Convert.ToBase64String(server.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
        var store = new WindowsOfflineBranchGrantStore(paths, verifier, clock);
        File.WriteAllText(paths.ActivationStatePath, "original activation fixture");
        Assert.Null(store.ReadCurrent(lease, access));
        store.SaveOnlineGrant(grant, lease, access);
        Assert.Equal("branch-a", Assert.Single(store.ReadCurrent(lease, access)!.BranchIds));
        var database = Guid.NewGuid();
        var workspace = new WindowsBranchReadWorkspace(store);
        workspace.Start(lease, access, database);
        var selection = workspace.DemandCurrent(BranchReadResource.Inventory);
        Assert.Equal("branch-a", selection.BranchId);
        Assert.Equal(database, selection.DatabaseInstanceId);
        Assert.Contains("location-a", selection.AllowedLocationIds);
        Assert.Throws<UnauthorizedAccessException>(() => workspace.SelectBranch("branch-b"));
        Assert.Throws<UnauthorizedAccessException>(() => workspace.DemandCurrent(BranchReadResource.Sales));
        var ciphertext = File.ReadAllBytes(Path.Combine(paths.LicensingDirectory, DetachedProtectedAggregateStore.OfflineBranchGrantStateName));
        Assert.DoesNotContain(grant, Encoding.UTF8.GetString(ciphertext));
        clock.UtcNow = DateTimeOffset.FromUnixTimeSeconds(epoch + 121);
        Assert.Throws<CryptographicException>(() => store.ReadCurrent(lease, access));

        // A new process/store instance cannot undo the protected expired observation.
        clock.UtcNow = DateTimeOffset.FromUnixTimeSeconds(epoch + 60);
        var restarted = new WindowsOfflineBranchGrantStore(paths, verifier, clock);
        Assert.Throws<CryptographicException>(() => restarted.ReadCurrent(lease, access));
        Assert.Throws<CryptographicException>(() => restarted.SaveOnlineGrant(grant, lease, access));
        Assert.Throws<CryptographicException>(() => workspace.DemandCurrent(BranchReadResource.Inventory));
        workspace.Close();
        Assert.Throws<UnauthorizedAccessException>(() => workspace.DemandCurrent(BranchReadResource.Inventory));
        Assert.Equal("original activation fixture", File.ReadAllText(paths.ActivationStatePath));

        using var denialPaths = new ProtectedWindowsStateStoreTests.TestPaths();
        clock.UtcNow = DateTimeOffset.FromUnixTimeSeconds(epoch);
        var denial = new WindowsOfflineBranchGrantStore(denialPaths, verifier, clock);
        denial.SaveOnlineGrant(grant, lease, access);
        denial.DenyOnlineGrant("tenant-a", "activation-a", "device-a");
        Assert.Throws<CryptographicException>(() => denial.ReadCurrent(lease, access));
        Assert.Throws<CryptographicException>(() => denial.SaveOnlineGrant(grant, lease, access));
    }

    private sealed class TestClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Financial_read_checks_dates_and_discards_in_flight_selection_change(bool switchBranch, bool wrongDates)
    {
        var now = DateTimeOffset.UtcNow;
        var signed = new UserSessionSnapshot("12", "tenant-a", "activation-a", "device-a", "Fixture",
            "fixture@example.test", new HashSet<string>(), new HashSet<string>(), now.AddMinutes(-1), now.AddMinutes(10));
        var revision = new string('a', 64);
        var selection = new DesktopBranchSelection(AuthenticatedBranchCatalogFixture.Bind(new DesktopBranchCatalog("tenant-a", "12", revision,
            new[] { new DesktopBranchChoice("branch-a", "A", "Main"), new DesktopBranchChoice("branch-b", "B", "Second") },
            Array.Empty<DesktopBranchLocation>()),
            new DesktopSessionState("fixture-access", signed, now, now, null)));
        selection.Select("branch-a");
        using var http = new HttpClient(new CatalogHandler(request =>
        {
            Assert.Equal("https://darmaltoon.com/api/v1/desktop/branches/branch-a/financial-report?from=2026-12-01&to=2026-12-02",
                request.RequestUri!.AbsoluteUri);
            Assert.Equal(revision, Assert.Single(request.Headers.GetValues("X-Darmaltoon-Branch-Scope")));
            if (switchBranch)
            {
                selection.Select("branch-b");
                selection.Select("branch-a");
            }
            return new { data = new { branch_id = "branch-a", scope_revision = revision, from = wrongDates ? "2026-12-02" : "2026-12-01",
                to = "2026-12-02", total = new { revenue = "12.00", net_income = "-2.0000", unposted_sales = 3, payables = "999.00" } } };
        }));
        var reader = new DesktopBranchCatalogClient(http,
            new FixedSessionStore(new DesktopSessionState("fixture-access", signed, now, now, null)), new FixedVerifier(signed));
        var from = new DateOnly(2026, 12, 1);
        var to = new DateOnly(2026, 12, 2);
        if (switchBranch || wrongDates)
        {
            await Assert.ThrowsAsync<CryptographicException>(() => reader.ReadFinancialAsync(selection, from, to));
        }
        else
        {
            var totals = (await reader.ReadFinancialAsync(selection, from, to)).Totals;
            Assert.Equal("12.00", totals["revenue"]);
            Assert.Equal("-2.0000", totals["net_income"]);
            Assert.Equal("3", totals["unposted_sales"]);
            Assert.False(totals.ContainsKey("payables"));
        }
    }

    [Theory]
    [InlineData("ok")]
    [InlineData("other-id")]
    [InlineData("other-branch")]
    [InlineData("over-received")]
    public async Task Branch_transfer_detail_verifies_record_scope_and_quantity(string outcome)
    {
        var now = DateTimeOffset.UtcNow;
        var signed = new UserSessionSnapshot("12", "tenant-a", "activation-a", "device-a", "Fixture",
            "fixture@example.test", new HashSet<string>(), new HashSet<string>(), now.AddMinutes(-1), now.AddMinutes(10));
        var revision = new string('a', 64);
        var selection = new DesktopBranchSelection(AuthenticatedBranchCatalogFixture.Bind(new DesktopBranchCatalog("tenant-a", "12", revision,
            new[] { new DesktopBranchChoice("branch-a", "A", "Main") }, Array.Empty<DesktopBranchLocation>()),
            new DesktopSessionState("fixture-access", signed, now, now, null)));
        using var http = new HttpClient(new CatalogHandler(request =>
        {
            Assert.Equal("https://darmaltoon.com/api/v1/desktop/branches/branch-a/transfers/transfer-a", request.RequestUri!.AbsoluteUri);
            Assert.Equal(revision, Assert.Single(request.Headers.GetValues("X-Darmaltoon-Branch-Scope")));
            return new { data = new { id = outcome == "other-id" ? "transfer-b" : "transfer-a",
                branch_id = outcome == "other-branch" ? "branch-b" : "branch-a", scope_revision = revision,
                side = "inbound", status = "in_transit", lines = new[] { new { id = "line-a", medicine_name = "Fixture medicine",
                    quantity = "2.0000", received_quantity = outcome == "over-received" ? "3.0000" : "1.0000" } } } };
        }));
        var reader = new DesktopBranchCatalogClient(http,
            new FixedSessionStore(new DesktopSessionState("fixture-access", signed, now, now, null)), new FixedVerifier(signed));
        if (outcome == "ok")
        {
            var detail = await reader.ReadTransferAsync(selection, "transfer-a");
            Assert.Equal("Fixture medicine", Assert.Single(detail.Lines).MedicineName);
            Assert.Equal(1m, Assert.Single(detail.Lines).ReceivedQuantity);
        }
        else
            await Assert.ThrowsAsync<CryptographicException>(() => reader.ReadTransferAsync(selection, "transfer-a"));
    }

    [Fact]
    public async Task Transfer_command_keeps_original_action_key_and_refuses_unassigned_source()
    {
        var now = DateTimeOffset.UtcNow;
        var signed = new UserSessionSnapshot("12", "tenant-a", "activation-a", "device-a", "Fixture",
            "fixture@example.test", new HashSet<string>(), new HashSet<string>(), now.AddMinutes(-1), now.AddMinutes(10));
        var revision = new string('a', 64);
        var selection = new DesktopBranchSelection(AuthenticatedBranchCatalogFixture.Bind(new DesktopBranchCatalog("tenant-a", "12", revision,
            new[] { new DesktopBranchChoice("branch-a", "A", "Main"), new DesktopBranchChoice("branch-b", "B", "Second") },
            new[] { new DesktopBranchLocation("loc-a", "branch-a"), new DesktopBranchLocation("loc-b", "branch-b") }),
            new DesktopSessionState("fixture-access", signed, now, now, null)));
        selection.Select("branch-a");
        var calls = 0;
        using var http = new HttpClient(new AsyncCatalogHandler(async request =>
        {
            calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(revision, Assert.Single(request.Headers.GetValues("X-Darmaltoon-Branch-Scope")));
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("original-transfer-key", json.RootElement.GetProperty("action_key").GetString());
            Assert.Equal("1.25", json.RootElement.GetProperty("lines")[0].GetProperty("quantity").GetString());
            return new { data = new { id = "transfer-a", status = "requested" } };
        }));
        var client = new DesktopBranchCatalogClient(http,
            new FixedSessionStore(new DesktopSessionState("fixture-access", signed, now, now, null)), new FixedVerifier(signed));
        var lines = new[] { new DesktopBranchTransferLine("batch-a", 1.25m) };
        Assert.Throws<UnauthorizedAccessException>(() =>
        {
            _ = client.RequestTransferAsync(selection, "original-transfer-key", "loc-b", "loc-a", lines);
        });
        Assert.Equal(0, calls);
        Assert.Equal("transfer-a", (await client.RequestTransferAsync(selection, "original-transfer-key", "loc-a", "loc-b", lines)).Id);
        Assert.Equal("transfer-a", (await client.RequestTransferAsync(selection, "original-transfer-key", "loc-a", "loc-b", lines)).Id);
        Assert.Equal(2, calls);
    }

    private sealed class AsyncCatalogHandler(Func<HttpRequestMessage, Task<object>> handle) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            new(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(JsonSerializer.Serialize(await handle(request))),
            };
    }

    [Theory]
    [InlineData("grant")]
    [InlineData("denied")]
    [InlineData("activation_changed")]
    public async Task Offline_grant_acquisition_uses_exact_current_device_and_does_not_store_a_stale_reply(string scenario)
    {
        var now = DateTimeOffset.UtcNow;
        var user = new UserSessionSnapshot("12", "tenant-a", "activation-a", "device-a", "Fixture",
            "fixture@example.test", new HashSet<string>(), new HashSet<string>(), now.AddMinutes(-1), now.AddMinutes(5));
        var lease = new EntitlementSnapshot("tenant-a", "subscription-a", "license-a", 1, "activation-a", "device-a",
            "standard", SubscriptionState.Active, now.AddMinutes(-1), now.AddMinutes(5), new HashSet<string>());
        var activations = new MutableActivationStore(new ActivationState("fixture-lease", "device-a", now, now, lease));
        var sink = new RecordingGrantSink();
        using var http = new HttpClient(new CatalogHandler(request =>
        {
            Assert.Equal("fixture-access", request.Headers.Authorization?.Parameter);
            Assert.Equal("fixture-lease", Assert.Single(request.Headers.GetValues("X-Darmaltoon-Activation-Lease")));
            if (scenario == "activation_changed")
                activations.State = activations.State with { LeaseToken = "replacement-lease" };
            return new
            {
                data = new
                {
                    schema_version = 1, tenant_id = "tenant-a", user_id = "12",
                    mode = "assigned", revision = new string('a', 64), enforcement = "preview_only",
                    branch_ids = new[] { "branch-a" }, location_ids = new[] { "location-a" },
                    branches = new[] { new { id = "branch-a", code = "A", name = "Main" } },
                    locations = new[] { new { id = "location-a", branch_id = "branch-a" } },
                    offline_authorized = scenario != "denied", offline_grant = scenario == "denied" ? null : "fixture-grant",
                },
            };
        }));
        var client = new DesktopBranchCatalogClient(http,
            new FixedSessionStore(new DesktopSessionState("fixture-access", user, now, now, null)), new FixedVerifier(user));
        if (scenario == "activation_changed")
        {
            await Assert.ThrowsAsync<CryptographicException>(() => client.RefreshOfflineGrantAsync(activations, sink));
            Assert.Null(sink.StoredGrant);
            Assert.False(sink.Denied);
            return;
        }

        var catalog = await client.RefreshOfflineGrantAsync(activations, sink);
        Assert.Equal("branch-a", Assert.Single(catalog.Branches).Id);
        Assert.Equal(scenario == "grant" ? "fixture-grant" : null, sink.StoredGrant);
        Assert.Equal(scenario == "denied", sink.Denied);
    }

    private sealed class MutableActivationStore(ActivationState state) : IActivationStore
    {
        public ActivationState State { get; set; } = state;
        public Task<ActivationState?> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<ActivationState?>(State);
        public Task SaveAsync(ActivationState value, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ClearAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RecordingGrantSink : IOnlineBranchGrantSink
    {
        public string? StoredGrant { get; private set; }
        public bool Denied { get; private set; }
        public void SaveOnlineCatalogGrant(string signedGrant, string activationLease, string accessToken, DesktopBranchCatalog catalog)
        {
            Assert.Equal("fixture-lease", activationLease);
            Assert.Equal("fixture-access", accessToken);
            Assert.Equal("12", catalog.UserId);
            StoredGrant = signedGrant;
        }

        public void DenyOnlineGrant(string tenantId, string activationId, string deviceId)
        {
            Assert.Equal(("tenant-a", "activation-a", "device-a"), (tenantId, activationId, deviceId));
            Denied = true;
        }
    }

    private static string Sign(Key server, object claims)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(claims);
        return "v1." + Encode(bytes) + "." + Encode(SignatureAlgorithm.Ed25519.Sign(server, bytes));
    }

    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
