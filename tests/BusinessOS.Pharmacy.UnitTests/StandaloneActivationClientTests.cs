using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Licensing;
using NSec.Cryptography;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests;

public sealed class StandaloneActivationClientTests
{
    [Fact]
    public async Task Signed_challenge_and_entitlement_are_bound_to_the_device_and_no_legacy_request_is_sent()
    {
        using var server = Key.Create(SignatureAlgorithm.Ed25519);
        using var device = new FixtureDevice();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "ecdsa-p256-sha256\0" + device.PublicKeyPem.Trim() + "\n"))).ToLowerInvariant();
        var challenge = new
        {
            domain = "darmaltoon.device-proof", v = 1, challenge_id = "fixture-challenge", nonce = "fixture-nonce",
            intent = "register_device_key", tenant_id = "tenant-a", activation_id = "activation-a",
            device_id = device.DeviceId, platform = "windows", key_algorithm = "ecdsa-p256-sha256",
            key_fingerprint = fingerprint, issued_at = now, expires_at = now + 90,
        };
        var payload = JsonSerializer.Serialize(challenge);
        var challengeToken = Sign(server, new
        {
            v = 1, purpose = "standalone_device_activation_challenge", license_id = "license-a",
            license_version = 1, windows_key_version = 1, entitlement_version = 1,
            challenge, issued_at = now, expires_at = now + 90,
        });
        var policy = new
        {
            schema_version = 1, entitlement_version = 1, edition = "desktop_only",
            web = false, desktop = true, mobile = false, desktop_cloud_sync = false,
            max_active_users = 5, max_branches = 2, max_windows_devices = 2, max_lan_terminals = 2,
            max_android_devices = 0, max_ios_devices = 0, offline_verification_seconds = 3600,
            features = Array.Empty<string>(),
        };
        var token = Sign(server, new
        {
            v = 1, purpose = "license_entitlements", license_id = "license-a", license_version = 1,
            subscription_id = "subscription-a", tenant_id = "tenant-a", activation_id = "activation-a",
            device_id = device.DeviceId, device_key_fingerprint = fingerprint, platform = "windows",
            subscription_status = "active", entitlement_version = 1, published_at = now - 60,
            issued_at = now, subscription_expires_at = now + 7200, expires_at = now + 3600, policy,
            offline_allocation = new { id = "01J00000000000000000000002", max_active_users = 2, max_branches = 1, max_lan_terminals = 0 },
        });
        const string grantId = "01J00000000000000000000001";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        var grant = Sign(server, new
        {
            v = 1, purpose = "standalone_admin_bootstrap_v2", grant_id = grantId,
            tenant_id = "tenant-a", subscription_id = "subscription-a", license_id = "license-a",
            license_version = 1, entitlement_version = 1, activation_id = "activation-a", device_id = device.DeviceId,
            device_key_fingerprint = fingerprint, entitlement_sha256 = hash, issued_at = now, expires_at = now + 600,
        });
        var databaseId = Guid.Parse("33333333-3333-4333-8333-333333333333");
        var confirmation = Sign(server, new
        {
            v = 1, purpose = "standalone_setup_confirmation_v2", grant_id = grantId,
            tenant_id = "tenant-a", subscription_id = "subscription-a", license_id = "license-a",
            license_version = 1, entitlement_version = 1, activation_id = "activation-a", device_id = device.DeviceId,
            device_key_fingerprint = fingerprint, entitlement_sha256 = hash, database_id = databaseId.ToString("D"),
            confirmed_at = now, issued_at = now, expires_at = now + 3600,
        });
        var calls = 0;
        using var http = new HttpClient(new Handler(async request =>
        {
            calls++;
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var root = document.RootElement;
            if (calls == 3)
            {
                Assert.Equal("https://darmaltoon.com/api/v2/desktop/activation/setup/confirm", request.RequestUri!.AbsoluteUri);
                Assert.Equal(grantId, root.GetProperty("grant_id").GetString());
                Assert.Equal(databaseId.ToString("D"), root.GetProperty("database_id").GetString());
                Assert.True(device.Verify("darmaltoon.standalone.setup.confirm.v1\n" + grantId + "\n" + databaseId.ToString("D") + "\n" + hash,
                    Convert.FromBase64String(root.GetProperty("signature").GetString()!)));
                return new { data = new { setup_grant_id = grantId, setup_grant = (string?)null, setup_confirmation = confirmation } };
            }
            Assert.Equal("fixture-license", root.GetProperty("license_key").GetString());
            Assert.Equal(device.DeviceId, root.GetProperty("device_id").GetString());
            if (calls == 1)
            {
                Assert.Equal("https://darmaltoon.com/api/v2/desktop/activation/challenge", request.RequestUri!.AbsoluteUri);
                return new { data = new { challenge_token = challengeToken, signing_payload = payload, expires_at = now + 90 } };
            }
            Assert.Equal("https://darmaltoon.com/api/v2/desktop/activation/complete", request.RequestUri!.AbsoluteUri);
            Assert.Equal(challengeToken, root.GetProperty("challenge_token").GetString());
            Assert.True(device.Verify(payload, Convert.FromBase64String(root.GetProperty("signature").GetString()!)));
            return new { data = new { activation_id = "activation-a", entitlement_token = token, expires_at = now + 3600,
                setup_grant_id = grantId, setup_grant = grant, setup_confirmation = (string?)null } };
        }));
        var client = new StandaloneActivationClient(http, Convert.ToBase64String(server.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
        var activated = await client.ActivateAsync("fixture-license", device);
        Assert.Equal("activation-a", activated.ActivationId);
        Assert.Equal("01J00000000000000000000002", activated.AllocationId);
        Assert.Equal(2, activated.MaxActiveUsers);
        Assert.Equal(1, activated.MaxBranches);
        Assert.Equal(0, activated.MaxLanTerminals);
        Assert.Equal(2, calls);
        Assert.Equal(grantId, activated.SetupGrantId);
        Assert.Null(activated.DatabaseId);
        var confirmed = await client.ConfirmSetupAsync(activated, device, databaseId, grantId);
        Assert.Equal(databaseId, confirmed.DatabaseId);
        Assert.Equal(3, calls);
        Assert.Null(confirmed.SetupGrant);
        Assert.Throws<CryptographicException>(() => client.VerifySetup(grant, activated, device, grantId, true, now));
        using var other = new FixtureDevice();
        Assert.Throws<CryptographicException>(() => client.VerifyEntitlement(token, other));
    }

    [Theory]
    [InlineData("valid", 2)]
    [InlineData("wrong_request", 1)]
    [InlineData("standalone", 0)]
    [InlineData("wrong_session", 2)]
    public async Task Connected_sign_in_verifies_scope_before_sending_credentials_or_accepting_session(string mode, int expectedCalls)
    {
        using var server = Key.Create(SignatureAlgorithm.Ed25519);
        using var device = new FixtureDevice();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var fingerprint = Hash("ecdsa-p256-sha256\0" + device.PublicKeyPem.Trim() + "\n");
        var policy = new
        {
            schema_version = 1, entitlement_version = 1,
            edition = mode == "standalone" ? "desktop_only" : "all_in_one",
            desktop = true, web = true, mobile = true, desktop_cloud_sync = true,
            max_windows_devices = 1, offline_verification_seconds = 3600,
        };
        var lease = Sign(server, new
        {
            v = 1, purpose = "license_entitlements", tenant_id = "tenant-a", subscription_id = "subscription-a",
            activation_id = "activation-a", device_id = device.DeviceId, license_id = "license-a",
            device_key_fingerprint = fingerprint, platform = "windows", license_version = 1, entitlement_version = 1,
            subscription_status = "active", policy, published_at = now - 60, issued_at = now - 30,
            expires_at = now + 360, subscription_expires_at = now + 3600,
        });
        var email = mode == "wrong_request" ? "different@example.test" : "owner@example.test";
        var proof = new
        {
            domain = "darmaltoon.device-proof", v = 1, challenge_id = "synthetic", nonce = "synthetic",
            intent = "desktop_session_login", platform = "windows", tenant_id = "tenant-a", activation_id = "activation-a",
            device_id = device.DeviceId, key_algorithm = "ecdsa-p256-sha256", key_fingerprint = fingerprint,
            request_digest = Hash("darmaltoon.connected-session.v1\0" + Hash(lease) + "\0" + email),
            issued_at = now, expires_at = now + 90,
        };
        var payload = JsonSerializer.Serialize(proof);
        var challenge = Sign(server, new
        {
            v = 1, purpose = "connected_windows_session_challenge", challenge = proof,
            issued_at = now, expires_at = now + 90,
        });
        var access = Sign(server, new
        {
            v = 1, purpose = "connected_windows_session", tenant_id = "tenant-a", subscription_id = "subscription-a",
            activation_id = mode == "wrong_session" ? "activation-b" : "activation-a",
            device_id = device.DeviceId, license_id = "license-a", device_key_fingerprint = fingerprint,
            license_version = 1, entitlement_version = 1, session_version = 1, user_id = 7,
            issued_at = now, expires_at = now + 300,
        });

        var calls = 0;
        using var http = new HttpClient(new Handler(async request =>
        {
            calls++;
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var data = doc.RootElement;
            Assert.Equal(lease, data.GetProperty("entitlement_token").GetString());
            if (calls == 1)
            {
                Assert.Equal("https://darmaltoon.com/api/v2/desktop/session/challenge", request.RequestUri!.AbsoluteUri);
                Assert.False(data.TryGetProperty("password", out _));
                return new { data = new { challenge_token = challenge, signing_payload = payload, expires_at = now + 90 } };
            }
            Assert.Equal("https://darmaltoon.com/api/v2/desktop/session/login", request.RequestUri!.AbsoluteUri);
            Assert.Equal("fixture-password", data.GetProperty("password").GetString());
            Assert.Equal(challenge, data.GetProperty("challenge_token").GetString());
            Assert.True(device.Verify(payload, Convert.FromBase64String(data.GetProperty("signature").GetString()!)));
            return new { data = new { access_token = access, access_expires_at = DateTimeOffset.FromUnixTimeSeconds(now + 300), user = new { id = 7 } } };
        }));

        var client = new StandaloneActivationClient(http, Convert.ToBase64String(server.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
        if (mode == "valid")
        {
            var session = await client.SignInConnectedAsync(lease, device, "owner@example.test", "fixture-password");
            Assert.Equal(7L, session.UserId);
            Assert.Equal("tenant-a", session.TenantId);
            Assert.DoesNotContain(access, session.ToString());
        }
        else
        {
            await Assert.ThrowsAsync<CryptographicException>(() =>
                client.SignInConnectedAsync(lease, device, "owner@example.test", "fixture-password"));
        }
        Assert.Equal(expectedCalls, calls);
    }

    [Theory]
    [InlineData("valid", 2)]
    [InlineData("wrong_mode", 1)]
    [InlineData("wrong_scope", 2)]
    public async Task Connected_activation_requires_a_signed_connected_mode_and_matching_scope(string scenario, int expectedCalls)
    {
        using var server = Key.Create(SignatureAlgorithm.Ed25519);
        using var device = new FixtureDevice();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var fingerprint = Hash("ecdsa-p256-sha256\0" + device.PublicKeyPem.Trim() + "\n");
        var proof = new
        {
            domain = "darmaltoon.device-proof", v = 1, challenge_id = "synthetic", nonce = "synthetic",
            intent = "register_device_key", platform = "windows", tenant_id = "tenant-a", activation_id = "activation-a",
            device_id = device.DeviceId, key_algorithm = "ecdsa-p256-sha256", key_fingerprint = fingerprint,
            issued_at = now, expires_at = now + 90,
        };
        var payload = JsonSerializer.Serialize(proof);
        var challenge = Sign(server, new
        {
            v = 1, purpose = "standalone_device_activation_challenge", challenge = proof,
            activation_mode = scenario == "wrong_mode" ? "standalone" : "connected",
            license_id = "license-a", license_version = 1, entitlement_version = 1,
            issued_at = now, expires_at = now + 90,
        });
        var lease = Sign(server, new
        {
            v = 1, purpose = "license_entitlements", tenant_id = "tenant-a", subscription_id = "subscription-a",
            activation_id = "activation-a", device_id = device.DeviceId,
            license_id = scenario == "wrong_scope" ? "license-b" : "license-a",
            device_key_fingerprint = fingerprint, platform = "windows", license_version = 1, entitlement_version = 1,
            subscription_status = "active", published_at = now - 60, issued_at = now,
            expires_at = now + 360, subscription_expires_at = now + 3600,
            policy = new { schema_version = 1, entitlement_version = 1, edition = "all_in_one", desktop = true,
                web = true, mobile = true, desktop_cloud_sync = true, max_windows_devices = 1, offline_verification_seconds = 3600 },
        });
        var calls = 0;
        using var http = new HttpClient(new Handler(async request =>
        {
            calls++;
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var data = doc.RootElement;
            Assert.Equal("connected", data.GetProperty("mode").GetString());
            if (calls == 1)
            {
                Assert.Equal("https://darmaltoon.com/api/v2/desktop/activation/challenge", request.RequestUri!.AbsoluteUri);
                return new { data = new { challenge_token = challenge, signing_payload = payload, expires_at = now + 90 } };
            }
            Assert.Equal("https://darmaltoon.com/api/v2/desktop/activation/complete", request.RequestUri!.AbsoluteUri);
            Assert.True(device.Verify(payload, Convert.FromBase64String(data.GetProperty("signature").GetString()!)));
            return new { data = new { activation_id = "activation-a", entitlement_token = lease, expires_at = now + 360 } };
        }));
        var client = new StandaloneActivationClient(http, Convert.ToBase64String(server.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
        if (scenario == "valid")
            Assert.Equal(lease, await client.ActivateConnectedAsync("fixture-license", device));
        else
            await Assert.ThrowsAsync<CryptographicException>(() => client.ActivateConnectedAsync("fixture-license", device));
        Assert.Equal(expectedCalls, calls);
    }

    [Fact]
    public void Connected_windows_store_preserves_other_modes_and_rejects_wrong_scope_rollback_and_tampering()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var server = Key.Create(SignatureAlgorithm.Ed25519);
        using var device = new FixtureDevice();
        using var otherKey = new FixtureDevice();
        using var http = StandaloneActivationClient.CreateLicensingHttpClient();
        var client = new StandaloneActivationClient(http, Convert.ToBase64String(server.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
        using var paths = new Licensing.ProtectedWindowsStateStoreTests.TestPaths();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var fingerprint = Hash("ecdsa-p256-sha256\0" + device.PublicKeyPem.Trim() + "\n");

        string Token(long issued, string tenant = "tenant-a", string edition = "all_in_one") => Sign(server, new
        {
            v = 1, purpose = "license_entitlements", tenant_id = tenant, subscription_id = "subscription-a",
            activation_id = "activation-a", device_id = device.DeviceId, license_id = "license-a",
            device_key_fingerprint = fingerprint, platform = "windows", license_version = 1, entitlement_version = 1,
            subscription_status = "active", published_at = now - 120, issued_at = issued,
            expires_at = now + 360, subscription_expires_at = now + 3600,
            policy = new { schema_version = 1, entitlement_version = 1, edition, desktop = true,
                web = true, mobile = true, desktop_cloud_sync = true, max_windows_devices = 1, offline_verification_seconds = 3600 },
        });

        try
        {
            paths.EnsureCreated();
            var standalone = Path.Combine(paths.LicensingDirectory, DetachedProtectedAggregateStore.StandaloneStateName);
            var connected = Path.Combine(paths.LicensingDirectory, DetachedProtectedAggregateStore.ConnectedStateName);
            File.WriteAllText(paths.ActivationStatePath, "legacy fixture");
            File.WriteAllText(standalone, "standalone fixture");
            var store = new WindowsConnectedActivationStore(paths, client);
            Assert.Null(store.ReadForOnlineSignIn(device));
            Assert.Throws<CryptographicException>(() => store.SaveOnlineEntitlement(Token(now - 20, edition: "desktop_only"), device));

            var lease = Token(now - 20);
            store.SaveOnlineEntitlement(lease, device);
            store.SaveOnlineEntitlement(lease, device);
            Assert.Equal(lease, new WindowsConnectedActivationStore(paths, client).ReadForOnlineSignIn(device));
            Assert.Throws<CryptographicException>(() => store.ReadForOnlineSignIn(otherKey));
            Assert.Throws<CryptographicException>(() => store.SaveOnlineEntitlement(Token(now - 5, "tenant-b"), device));
            Assert.Throws<CryptographicException>(() => store.SaveOnlineEntitlement(Token(now - 30), device));

            var renewal = Token(now - 5);
            store.SaveOnlineEntitlement(renewal, device);
            Assert.Equal(renewal, store.ReadForOnlineSignIn(device));
            var bytes = File.ReadAllBytes(connected);
            Assert.DoesNotContain(renewal, Encoding.UTF8.GetString(bytes));
            bytes[bytes.Length / 2] ^= 0x01;
            File.WriteAllBytes(connected, bytes);
            Assert.ThrowsAny<CryptographicException>(() => store.ReadForOnlineSignIn(device));
            Assert.ThrowsAny<CryptographicException>(() => store.SaveOnlineEntitlement(renewal, device));
            Assert.Equal("legacy fixture", File.ReadAllText(paths.ActivationStatePath));
            Assert.Equal("standalone fixture", File.ReadAllText(standalone));
        }
        finally
        {
            if (Directory.Exists(paths.RootDirectory))
                Directory.Delete(paths.RootDirectory, recursive: true);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(443)]
    [InlineData(65536)]
    public void Connected_preview_refuses_ports_outside_test_range(int port)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            StandaloneActivationClient.CreateLoopbackPreview(port, new string('A', 64), Convert.ToBase64String(new byte[32])));
    }

    [Theory]
    [InlineData("not-a-certificate-pin")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAZ")]
    public void Connected_preview_requires_an_exact_hex_certificate_pin(string pin)
    {
        Assert.Throws<FormatException>(() =>
            StandaloneActivationClient.CreateLoopbackPreview(18443, pin, Convert.ToBase64String(new byte[32])));
    }

    [Fact]
    public void Connected_preview_requires_a_test_signing_key()
    {
        Assert.Throws<FormatException>(() =>
            StandaloneActivationClient.CreateLoopbackPreview(18443, new string('A', 64), Convert.ToBase64String(new byte[31])));
    }

    [Theory]
    [InlineData("valid", 2)]
    [InlineData("wrong_prior_token", 1)]
    [InlineData("wrong_revision", 2)]
    public async Task Connected_refresh_accepts_only_the_exact_proof_bound_successor(string scenario, int expectedCalls)
    {
        using var server = Key.Create(SignatureAlgorithm.Ed25519);
        using var device = new FixtureDevice();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var fp = Hash("ecdsa-p256-sha256\0" + device.PublicKeyPem.Trim() + "\n");
        string Lease(int rev, long issued, long expires) => Sign(server, new
        {
            v = 1, purpose = "license_entitlements", tenant_id = "tenant-a", subscription_id = "sub-a",
            activation_id = "activation-a", license_id = "license-a", license_version = 1, entitlement_version = rev,
            device_id = device.DeviceId, device_key_fingerprint = fp, platform = "windows", subscription_status = "active",
            issued_at = issued, published_at = issued - 1, expires_at = expires, subscription_expires_at = now + 3600,
            policy = new { schema_version = 1, entitlement_version = rev, edition = "all_in_one",
                desktop = true, desktop_cloud_sync = true, web = true, mobile = true, max_windows_devices = 3,
                offline_verification_seconds = 3600 },
        });
        var prior = Lease(1, now - 180, now - 60);
        var successor = Lease(scenario == "wrong_revision" ? 3 : 2, now, now + 360);
        var proof = new
        {
            domain = "darmaltoon.device-proof", v = 1, challenge_id = "fixture", nonce = "fixture",
            intent = "refresh_connected_entitlement", tenant_id = "tenant-a", activation_id = "activation-a",
            device_id = device.DeviceId, platform = "windows", key_algorithm = "ecdsa-p256-sha256", key_fingerprint = fp,
            request_digest = Hash("darmaltoon.connected-refresh.v1\0" + (scenario == "wrong_prior_token" ? "another-token" : prior)),
            issued_at = now, expires_at = now + 90,
        };
        var payload = JsonSerializer.Serialize(proof);
        var challenge = Sign(server, new
        {
            v = 1, purpose = "standalone_device_refresh_challenge", challenge = proof, license_id = "license-a",
            license_version = 1, entitlement_version = 2, issued_at = now, expires_at = now + 90,
        });
        var calls = 0;
        using var http = new HttpClient(new Handler(async request =>
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal(prior, doc.RootElement.GetProperty("entitlement_token").GetString());
            if (++calls == 1)
                return new { data = new { challenge_token = challenge, signing_payload = payload, expires_at = now + 90 } };
            Assert.True(device.Verify(payload, Convert.FromBase64String(doc.RootElement.GetProperty("signature").GetString()!)));
            return new { data = new { activation_id = "activation-a", entitlement_token = successor, expires_at = now + 360 } };
        }));
        var client = new StandaloneActivationClient(http, Convert.ToBase64String(server.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
        if (scenario == "valid")
            Assert.Equal(successor, await client.RefreshConnectedAsync(prior, device));
        else
            await Assert.ThrowsAsync<CryptographicException>(() => client.RefreshConnectedAsync(prior, device));
        Assert.Equal(expectedCalls, calls);
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Sign(Key server, object claims)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(claims);
        return "v1." + Encode(body) + "." + Encode(SignatureAlgorithm.Ed25519.Sign(server, body));
    }

    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class FixtureDevice : IStandaloneDeviceKey
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public string DeviceId => "11111111-1111-4111-8111-111111111111";
        public string PublicKeyPem => _key.ExportSubjectPublicKeyInfoPem();
        public string ProviderName => "fixture";
        public byte[] Sign(string payload) => _key.SignData(Encoding.UTF8.GetBytes(payload), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        public bool Verify(string payload, byte[] signature) => _key.VerifyData(Encoding.UTF8.GetBytes(payload), signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        public void Dispose() => _key.Dispose();
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<object>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            new(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(JsonSerializer.Serialize(await respond(request)), Encoding.UTF8, "application/json"),
            };
    }
}
