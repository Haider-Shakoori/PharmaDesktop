using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NSec.Cryptography;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Separate v2 transport; never falls back to a legacy activation.</summary>
public sealed partial class StandaloneActivationClient
{
    private const string ProductionDesktopOrigin = "https://darmaltoon.com";
    private const string ActivationPath = "/api/v2/desktop/activation";
    private const int MaxResponseBytes = 32768;
    private readonly HttpClient _http;
    private readonly string _signingPublicKey;
    private readonly string _desktopOrigin;

    // Production composition must use the non-redirecting factory below.
    public StandaloneActivationClient(HttpClient http, string signingPublicKey)
        : this(http, signingPublicKey, ProductionDesktopOrigin)
    {
    }

    private StandaloneActivationClient(HttpClient http, string signingPublicKey, string desktopOrigin)
    {
        _http = http;
        _signingPublicKey = signingPublicKey;
        _desktopOrigin = desktopOrigin;
    }

    public static HttpClient CreateLicensingHttpClient() => new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    /// <summary>Disposable preview transport: local IPv4 HTTPS only, with an explicit fixture certificate pin.</summary>
    public static (StandaloneActivationClient Client, HttpClient Transport) CreateLoopbackPreview(
        int port, string certificateSha256, string signingPublicKey)
    {
        if (port is < 1024 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));
        ArgumentException.ThrowIfNullOrWhiteSpace(certificateSha256);
        ArgumentException.ThrowIfNullOrWhiteSpace(signingPublicKey);
        if (certificateSha256.Length != 64 || Convert.FromBase64String(signingPublicKey).Length != 32)
            throw new FormatException("A SHA-256 certificate pin and test signing key are required.");
        var pin = Convert.FromHexString(certificateSha256);

        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
            {
                var now = DateTime.UtcNow;
                return request.RequestUri is { Scheme: "https", Host: "127.0.0.1" } endpoint &&
                    endpoint.Port == port && certificate is not null &&
                    (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None &&
                    now >= certificate.NotBefore.ToUniversalTime() && now <= certificate.NotAfter.ToUniversalTime() &&
                    CryptographicOperations.FixedTimeEquals(pin, SHA256.HashData(certificate.RawData));
            },
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        var origin = FormattableString.Invariant($"https://127.0.0.1:{port}");
        return (new StandaloneActivationClient(http, signingPublicKey, origin), http);
    }

    public async Task<StandaloneEntitlement> ActivateAsync(
        string licenseKey, IStandaloneDeviceKey key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(licenseKey);
        var request = new
        {
            license_key = licenseKey.Trim(),
            device_id = key.DeviceId,
            key_algorithm = "ecdsa-p256-sha256",
            public_key = key.PublicKeyPem,
        };
        using var challenge = await PostAsync("/challenge", request, cancellationToken);
        var (challengeToken, signature) = ReadProof(challenge.RootElement.GetProperty("data"), key, "register_device_key", null);
        using var response = await PostAsync("/complete", new
        {
            request.license_key, request.device_id, request.key_algorithm, request.public_key,
            challenge_token = challengeToken, signature,
        }, cancellationToken);
        return ReadEntitlement(response.RootElement.GetProperty("data"), key, null);
    }

    public async Task<StandaloneEntitlement> RefreshAsync(
        StandaloneEntitlement current, IStandaloneDeviceKey key, CancellationToken cancellationToken = default)
    {
        var verified = VerifyEntitlement(current.Token, key);
        if (verified.ActivationId != current.ActivationId)
            throw new CryptographicException("The cached entitlement identity changed.");
        using var challenge = await PostAsync("/refresh/challenge", new
        {
            entitlement_token = current.Token, device_id = key.DeviceId,
        }, cancellationToken);
        var (challengeToken, signature) = ReadProof(challenge.RootElement.GetProperty("data"), key, "refresh_entitlement", verified);
        using var signedChallenge = VerifyEnvelope(challengeToken);
        var releasedRevision = signedChallenge.RootElement.GetProperty("entitlement_version").GetInt32();
        using var response = await PostAsync("/refresh/complete", new
        {
            entitlement_token = current.Token, device_id = key.DeviceId, challenge_token = challengeToken, signature,
        }, cancellationToken);
        return ReadEntitlement(response.RootElement.GetProperty("data"), key, verified, releasedRevision);
    }

    private (string Token, string Signature) ReadProof(JsonElement response, IStandaloneDeviceKey key, string intent, StandaloneEntitlement? current, string? activationMode = null)
    {
        var token = Text(response, "challenge_token");
        using var signed = VerifyEnvelope(token);
        var root = signed.RootElement;
        var expectedPurpose = intent == "register_device_key" ? "standalone_device_activation_challenge" : "standalone_device_refresh_challenge";
        var challenge = root.GetProperty("challenge");
        var payload = Text(response, "signing_payload");
        var issued = root.GetProperty("issued_at").GetInt64();
        var expires = root.GetProperty("expires_at").GetInt64();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var fingerprint = Fingerprint(key);
        // PHP OpenSSL canonicalizes SPKI PEM with a trailing newline.
        if (Text(root, "purpose") != expectedPurpose || root.GetProperty("v").GetInt32() != 1 ||
            (activationMode is not null && Text(root, "activation_mode") != activationMode) ||
            Text(challenge, "domain") != "darmaltoon.device-proof" || challenge.GetProperty("v").GetInt32() != 1 ||
            Text(challenge, "intent") != intent || Text(challenge, "platform") != "windows" ||
            Text(challenge, "device_id") != key.DeviceId ||
            Text(challenge, "key_algorithm") != "ecdsa-p256-sha256" || Text(challenge, "key_fingerprint") != fingerprint ||
            challenge.GetProperty("issued_at").GetInt64() != issued || challenge.GetProperty("expires_at").GetInt64() != expires ||
            issued > now + 300 || expires <= now || expires - issued is < 1 or > 180 ||
            response.GetProperty("expires_at").GetInt64() != expires ||
            !string.Equals(challenge.GetRawText(), payload, StringComparison.Ordinal))
            throw new CryptographicException("The device proof challenge is invalid.");
        if (current is not null &&
            (Text(challenge, "activation_id") != current.ActivationId || Text(challenge, "tenant_id") != current.TenantId ||
             Text(root, "license_id") != current.LicenseId || root.GetProperty("license_version").GetInt32() != current.LicenseVersion ||
             root.GetProperty("entitlement_version").GetInt32() < current.Revision ||
             (root.GetProperty("entitlement_version").GetInt32() > current.Revision &&
              Text(challenge, "request_digest") != Digest("darmaltoon.standalone-refresh.v1\0" + current.Token))))
            throw new CryptographicException("The device proof scope changed.");
        return (token, Convert.ToBase64String(key.Sign(payload)));
    }

    private StandaloneEntitlement ReadEntitlement(JsonElement data, IStandaloneDeviceKey key, StandaloneEntitlement? current, int? releaseRevision = null)
    {
        var verified = VerifyEntitlement(Text(data, "entitlement_token"), key);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (verified.ActivationId != Text(data, "activation_id") || verified.ExpiresAt != data.GetProperty("expires_at").GetInt64() ||
            verified.IssuedAt > now + 300 || verified.ExpiresAt <= now ||
            (current is not null && (verified.ActivationId != current.ActivationId || verified.TenantId != current.TenantId ||
             verified.SubscriptionId != current.SubscriptionId || verified.LicenseId != current.LicenseId ||
             verified.LicenseVersion != current.LicenseVersion || verified.Revision != (releaseRevision ?? current.Revision) ||
             verified.Revision < current.Revision || verified.MaxActiveUsers != current.MaxActiveUsers ||
             verified.MaxBranches != current.MaxBranches || verified.MaxLanTerminals != current.MaxLanTerminals ||
             verified.AllocationId != current.AllocationId ||
             verified.IssuedAt < current.IssuedAt)))
            throw new CryptographicException("The returned entitlement does not match this installation.");
        return AttachSetup(data, verified, key);
    }

    public StandaloneEntitlement VerifyEntitlement(string token, IStandaloneDeviceKey key)
    {
        var deviceId = key.DeviceId;
        using var signed = VerifyEnvelope(token);
        var root = signed.RootElement;
        var policy = root.GetProperty("policy");
        var schema = policy.GetProperty("schema_version").GetInt32();
        if (schema == 2)
        {
            // Existing standalone provisioning still requires a dedicated
            // desktop-only contract and signed installation allocation.
            NativeModeSessionGuard.Require(policy, root, "windows", NativeOperation.LocalTransaction);
            if (NativeOperatingPolicy.FromVerifiedClaims(policy).Desktop != NativeOperatingMode.StandaloneOffline)
                throw new CryptographicException("The signed mode is not standalone offline.");
        }
        else if (root.TryGetProperty("native_mode", out _) || root.TryGetProperty("policy_schema_version", out _))
            throw new CryptographicException("Unexpected native mode claims.");
        var revision = root.GetProperty("entitlement_version").GetInt32();
        var version = root.GetProperty("license_version").GetInt32();
        var issued = root.GetProperty("issued_at").GetInt64();
        var expires = root.GetProperty("expires_at").GetInt64();
        var end = root.GetProperty("subscription_expires_at").GetInt64();
        var published = root.GetProperty("published_at").GetInt64();
        var status = Text(root, "subscription_status");
        var cap = status == "trial" ? 86400 : status == "active" ? 604800 : 0;
        var allowance = policy.GetProperty("offline_verification_seconds").GetInt32();
        if (Text(root, "purpose") != "license_entitlements" || root.GetProperty("v").GetInt32() != 1 ||
            Text(root, "platform") != "windows" || Text(root, "device_id") != deviceId ||
            Text(root, "device_key_fingerprint") != Fingerprint(key) ||
            Text(policy, "edition") != "desktop_only" || schema is not (1 or 2) ||
            policy.GetProperty("entitlement_version").GetInt32() != revision || revision < 1 || version < 1 ||
            !policy.GetProperty("desktop").GetBoolean() || policy.GetProperty("web").GetBoolean() ||
            policy.GetProperty("mobile").GetBoolean() || policy.GetProperty("desktop_cloud_sync").GetBoolean() ||
            policy.GetProperty("max_windows_devices").GetInt32() < 1 ||
            policy.GetProperty("max_android_devices").GetInt32() != 0 || policy.GetProperty("max_ios_devices").GetInt32() != 0 ||
            policy.GetProperty("max_active_users").GetInt32() < 1 || policy.GetProperty("max_branches").GetInt32() < 0 ||
            policy.GetProperty("max_lan_terminals").GetInt32() < 0 || cap == 0 ||
            published <= 0 || issued < published || expires <= issued || expires > end ||
            allowance is < 1 or > 604800 || expires - issued > Math.Min(cap, allowance))
            throw new CryptographicException("The standalone entitlement policy is invalid.");
        var allocation = root.GetProperty("offline_allocation");
        var allocationId = Text(allocation, "id");
        if (allocationId.Length != 26 || allocationId.Any(c => !"0123456789ABCDEFGHJKMNPQRSTVWXYZ".Contains(char.ToUpperInvariant(c))))
            throw new CryptographicException("The offline allocation identifier is invalid.");
        foreach (var field in new[] { "max_active_users", "max_branches", "max_lan_terminals" })
        {
            var amount = allocation.GetProperty(field).GetInt32();
            if (amount < (field == "max_active_users" ? 1 : 0) || amount > policy.GetProperty(field).GetInt32())
                throw new CryptographicException("The offline allocation exceeds the signed contract.");
        }
        return new StandaloneEntitlement(token, Text(root, "tenant_id"), Text(root, "subscription_id"),
            Text(root, "license_id"), version, Text(root, "activation_id"), deviceId, revision, issued, expires, end)
        {
            Status = status,
            AllocationId = allocationId,
            MaxActiveUsers = allocation.GetProperty("max_active_users").GetInt32(),
            MaxBranches = allocation.GetProperty("max_branches").GetInt32(),
            MaxLanTerminals = allocation.GetProperty("max_lan_terminals").GetInt32(),
            Features = policy.GetProperty("features").EnumerateArray()
                .Select(x => x.GetString() ?? throw new CryptographicException("Invalid signed feature."))
                .ToHashSet(StringComparer.Ordinal),
        };
    }

    public async Task<StandaloneEntitlement> ConfirmSetupAsync(
        StandaloneEntitlement current, IStandaloneDeviceKey key, Guid databaseId, string grantId,
        CancellationToken cancellationToken = default)
    {
        var verified = VerifyEntitlement(current.Token, key);
        var id = databaseId.ToString("D");
        var payload = "darmaltoon.standalone.setup.confirm.v1\n" + grantId + "\n" + id + "\n" + Digest(current.Token);
        using var response = await PostAsync("/setup/confirm", new
        {
            entitlement_token = current.Token,
            device_id = key.DeviceId,
            grant_id = grantId,
            database_id = id,
            signature = Convert.ToBase64String(key.Sign(payload)),
        }, cancellationToken);
        var confirmed = AttachSetup(response.RootElement.GetProperty("data"), verified, key);
        if (confirmed.SetupGrantId != grantId || confirmed.DatabaseId != databaseId || confirmed.SetupConfirmation is null)
            throw new CryptographicException("The setup confirmation does not match the committed database.");
        return confirmed;
    }

    private StandaloneEntitlement AttachSetup(JsonElement data, StandaloneEntitlement entitlement, IStandaloneDeviceKey key)
    {
        var id = Text(data, "setup_grant_id");
        var grant = data.GetProperty("setup_grant");
        var confirmation = data.GetProperty("setup_confirmation");
        var isConfirmed = confirmation.ValueKind == JsonValueKind.String;
        if (isConfirmed ? grant.ValueKind != JsonValueKind.Null : grant.ValueKind != JsonValueKind.String || confirmation.ValueKind != JsonValueKind.Null)
            throw new CryptographicException("Invalid standalone setup state.");
        var token = (isConfirmed ? confirmation : grant).GetString()!;
        var databaseId = VerifySetup(token, entitlement, key, id, isConfirmed, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        return entitlement with
        {
            SetupGrantId = id,
            SetupGrant = isConfirmed ? null : token,
            SetupConfirmation = isConfirmed ? token : null,
            DatabaseId = databaseId,
        };
    }

    public Guid? VerifySetup(string token, StandaloneEntitlement entitlement, IStandaloneDeviceKey key,
        string grantId, bool confirmed, long trustedNow)
    {
        using var signed = VerifyEnvelope(token);
        var value = signed.RootElement;
        var issued = value.GetProperty("issued_at").GetInt64();
        var expires = value.GetProperty("expires_at").GetInt64();
        if (value.GetProperty("v").GetInt32() != 1 ||
            Text(value, "purpose") != (confirmed ? "standalone_setup_confirmation_v2" : "standalone_admin_bootstrap_v2") ||
            Text(value, "grant_id") != grantId || Text(value, "tenant_id") != entitlement.TenantId ||
            Text(value, "subscription_id") != entitlement.SubscriptionId || Text(value, "license_id") != entitlement.LicenseId ||
            value.GetProperty("license_version").GetInt32() != entitlement.LicenseVersion ||
            value.GetProperty("entitlement_version").GetInt32() != entitlement.Revision ||
            Text(value, "activation_id") != entitlement.ActivationId || Text(value, "device_id") != key.DeviceId ||
            Text(value, "device_key_fingerprint") != Fingerprint(key) || Text(value, "entitlement_sha256") != Digest(entitlement.Token) ||
            issued < entitlement.IssuedAt || issued > trustedNow || expires <= trustedNow || expires > entitlement.ExpiresAt ||
            expires <= issued || (!confirmed && expires - issued > 600))
            throw new CryptographicException("The standalone setup authorization is invalid.");
        if (!confirmed) return null;
        if (!Guid.TryParseExact(Text(value, "database_id"), "D", out var id) ||
            value.GetProperty("confirmed_at").GetInt64() > issued || value.GetProperty("confirmed_at").GetInt64() <= 0)
            throw new CryptographicException("The confirmed database identity is invalid.");
        return id;
    }

    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Fingerprint(IStandaloneDeviceKey key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        "ecdsa-p256-sha256\0" + key.PublicKeyPem.Replace("\r\n", "\n", StringComparison.Ordinal).Trim() + "\n"))).ToLowerInvariant();

    private JsonDocument VerifyEnvelope(string token)
    {
        if (token.Length > 8192) throw new CryptographicException("Signed envelope is too large.");
        var parts = token.Split('.');
        if (parts.Length != 3 || parts[0] != "v1")
            throw new CryptographicException("Invalid signed envelope.");
        var body = Decode(parts[1]);
        var signature = Decode(parts[2]);
        var algorithm = SignatureAlgorithm.Ed25519;
        var publicKey = PublicKey.Import(algorithm, Convert.FromBase64String(_signingPublicKey), KeyBlobFormat.RawPublicKey);
        if (signature.Length != algorithm.SignatureSize || !algorithm.Verify(publicKey, body, signature))
            throw new CryptographicException("Invalid server signature.");
        return JsonDocument.Parse(body);
    }

    private Task<JsonDocument> PostAsync(string suffix, object request, CancellationToken cancellationToken) =>
        PostAtAsync(_desktopOrigin + ActivationPath + suffix, request, cancellationToken);

    private async Task<JsonDocument> PostAtAsync(string endpoint, object request, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(request) };
        message.Headers.Accept.ParseAdd("application/json");
        using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.RequestMessage?.RequestUri?.AbsoluteUri != endpoint)
            throw new CryptographicException("Unexpected licensing endpoint.");
        if (!response.IsSuccessStatusCode)
            throw new StandaloneAuthorityException(response.StatusCode);
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
            throw new CryptographicException("Licensing response is too large.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var bytes = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(bytes.AsMemory(), cancellationToken)) != 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
                throw new CryptographicException("Licensing response is too large.");
            buffer.Write(bytes, 0, read);
        }
        return JsonDocument.Parse(buffer.ToArray());
    }

    private static string Text(JsonElement root, string name) =>
        root.GetProperty(name).GetString() is { Length: > 0 } value ? value : throw new CryptographicException("Missing signed claim.");

    private static byte[] Decode(string value)
    {
        var bytes = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));
        if (Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') != value)
            throw new CryptographicException("Invalid signed encoding.");
        return bytes;
    }
}

public sealed record StandaloneEntitlement(string Token, string TenantId, string SubscriptionId,
    string LicenseId, int LicenseVersion, string ActivationId, string DeviceId, int Revision,
    long IssuedAt, long ExpiresAt, long SubscriptionExpiresAt)
{
    public string AllocationId { get; init; } = "";
    public string Status { get; init; } = "active";
    public int MaxActiveUsers { get; init; }
    public int MaxBranches { get; init; }
    public int MaxLanTerminals { get; init; }
    public IReadOnlySet<string> Features { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public string? SetupGrantId { get; init; }
    public string? SetupGrant { get; init; }
    public string? SetupConfirmation { get; init; }
    public Guid? DatabaseId { get; init; }
}
