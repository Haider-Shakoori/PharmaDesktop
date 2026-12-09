using System.Security.Cryptography;
using System.Text.Json;

namespace BusinessOS.Pharmacy.Licensing;

public sealed partial class StandaloneActivationClient
{
    private const string ConnectedSessionPath = "/api/v2/desktop/session";

    // This is not a standalone activation or a legacy desktop session. The
    // caller must supply an already enrolled key and retain the exact signed
    // connected entitlement separately from any standalone database authority.
    public async Task<string> ActivateConnectedAsync(
        string licenseKey, IStandaloneDeviceKey key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(licenseKey);
        const string mode = "connected";
        var request = new
        {
            license_key = licenseKey.Trim(),
            device_id = key.DeviceId,
            key_algorithm = "ecdsa-p256-sha256",
            public_key = key.PublicKeyPem,
            mode,
        };
        using var challenge = await PostAsync("/challenge", request, cancellationToken);
        var (challengeToken, signature) = ReadProof(
            challenge.RootElement.GetProperty("data"), key, "register_device_key", null, activationMode: mode);
        using var envelope = VerifyEnvelope(challengeToken);
        var signed = envelope.RootElement;
        var scope = signed.GetProperty("challenge");

        using var response = await PostAsync("/complete", new
        {
            request.license_key, request.device_id, request.key_algorithm, request.public_key, mode,
            challenge_token = challengeToken, signature,
        }, cancellationToken);
        var data = response.RootElement.GetProperty("data");
        var token = Text(data, "entitlement_token");
        var lease = ReadConnectedLease(token, key);
        if (data.TryGetProperty("setup_grant_id", out _) || data.TryGetProperty("setup_grant", out _) ||
            data.TryGetProperty("setup_confirmation", out _) || Text(data, "activation_id") != lease.ActivationId ||
            data.GetProperty("expires_at").GetInt64() != lease.ExpiresAt ||
            Text(scope, "tenant_id") != lease.TenantId || Text(scope, "activation_id") != lease.ActivationId ||
            Text(signed, "license_id") != lease.LicenseId ||
            signed.GetProperty("license_version").GetInt32() != lease.LicenseVersion ||
            signed.GetProperty("entitlement_version").GetInt32() != lease.Revision)
            throw new CryptographicException("The connected entitlement response does not match its signed activation scope.");

        return token;
    }

    public async Task<string> RefreshConnectedAsync(
        string currentToken, IStandaloneDeviceKey key, CancellationToken cancellationToken = default)
    {
        // A prior signed lease identifies the installation but grants no
        // operational right. Only live server verification renews it.
        var prior = ReadConnectedLease(currentToken, key, allowExpiredForIdentity: true);
        using var challenge = await PostAsync("/refresh/challenge", new
        {
            entitlement_token = currentToken, device_id = key.DeviceId,
        }, cancellationToken);
        var data = challenge.RootElement.GetProperty("data");
        var challengeToken = Text(data, "challenge_token");
        var payload = Text(data, "signing_payload");
        using var envelope = VerifyEnvelope(challengeToken);
        var signed = envelope.RootElement;
        var proof = signed.GetProperty("challenge");
        var issued = signed.GetProperty("issued_at").GetInt64();
        var expires = signed.GetProperty("expires_at").GetInt64();
        var revision = signed.GetProperty("entitlement_version").GetInt32();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Text(signed, "purpose") != "standalone_device_refresh_challenge" || signed.GetProperty("v").GetInt32() != 1 ||
            Text(signed, "license_id") != prior.LicenseId || signed.GetProperty("license_version").GetInt32() != prior.LicenseVersion ||
            revision < prior.Revision || Text(proof, "domain") != "darmaltoon.device-proof" || proof.GetProperty("v").GetInt32() != 1 ||
            Text(proof, "intent") != "refresh_connected_entitlement" || Text(proof, "platform") != "windows" ||
            Text(proof, "tenant_id") != prior.TenantId || Text(proof, "activation_id") != prior.ActivationId ||
            Text(proof, "device_id") != key.DeviceId || Text(proof, "key_fingerprint") != prior.Fingerprint ||
            Text(proof, "key_algorithm") != "ecdsa-p256-sha256" ||
            Text(proof, "request_digest") != Digest("darmaltoon.connected-refresh.v1\0" + currentToken) ||
            issued <= 0 || issued > now + 300 || expires <= now || expires - issued is < 1 or > 180 ||
            proof.GetProperty("issued_at").GetInt64() != issued || proof.GetProperty("expires_at").GetInt64() != expires ||
            data.GetProperty("expires_at").GetInt64() != expires ||
            !string.Equals(proof.GetRawText(), payload, StringComparison.Ordinal))
            throw new CryptographicException("The connected verification challenge is invalid.");

        using var response = await PostAsync("/refresh/complete", new
        {
            entitlement_token = currentToken, device_id = key.DeviceId, challenge_token = challengeToken,
            signature = Convert.ToBase64String(key.Sign(payload)),
        }, cancellationToken);
        var refreshed = response.RootElement.GetProperty("data");
        var token = Text(refreshed, "entitlement_token");
        var next = ReadConnectedLease(token, key);
        if (next.ExplicitOnline != prior.ExplicitOnline || next.Revision != revision || next.TenantId != prior.TenantId || next.SubscriptionId != prior.SubscriptionId ||
            next.LicenseId != prior.LicenseId || next.LicenseVersion != prior.LicenseVersion ||
            next.ActivationId != prior.ActivationId || next.Edition != prior.Edition || next.Fingerprint != prior.Fingerprint ||
            next.IssuedAt < issued || next.IssuedAt < prior.IssuedAt ||
            Text(refreshed, "activation_id") != next.ActivationId || refreshed.GetProperty("expires_at").GetInt64() != next.ExpiresAt ||
            refreshed.TryGetProperty("setup_grant_id", out _) || refreshed.TryGetProperty("setup_grant", out _) ||
            refreshed.TryGetProperty("setup_confirmation", out _))
            throw new CryptographicException("Connected online verification returned a different entitlement scope.");

        return token;
    }

    public async Task<ConnectedWindowsSession> SignInConnectedAsync(
        string entitlementToken, IStandaloneDeviceKey key, string email, string password,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        ArgumentException.ThrowIfNullOrEmpty(password);
        email = email.Trim();
        var lease = ReadConnectedLease(entitlementToken, key);
        using var challenge = await PostAtAsync(_desktopOrigin + ConnectedSessionPath + "/challenge", new
        {
            entitlement_token = entitlementToken, device_id = key.DeviceId, email,
        }, cancellationToken);

        var data = challenge.RootElement.GetProperty("data");
        var challengeToken = Text(data, "challenge_token");
        var payload = Text(data, "signing_payload");
        using var signed = VerifyEnvelope(challengeToken);
        var root = signed.RootElement;
        var proof = root.GetProperty("challenge");
        var issued = root.GetProperty("issued_at").GetInt64();
        var expires = root.GetProperty("expires_at").GetInt64();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expectedDigest = Digest("darmaltoon.connected-session.v1\0" + Digest(entitlementToken) + "\0" + email.ToLowerInvariant());
        if (Text(root, "purpose") != "connected_windows_session_challenge" || root.GetProperty("v").GetInt32() != 1 ||
            Text(proof, "domain") != "darmaltoon.device-proof" || proof.GetProperty("v").GetInt32() != 1 ||
            Text(proof, "intent") != "desktop_session_login" || Text(proof, "platform") != "windows" ||
            Text(proof, "tenant_id") != lease.TenantId || Text(proof, "activation_id") != lease.ActivationId ||
            Text(proof, "device_id") != key.DeviceId || Text(proof, "key_fingerprint") != lease.Fingerprint ||
            Text(proof, "key_algorithm") != "ecdsa-p256-sha256" || Text(proof, "request_digest") != expectedDigest ||
            issued <= 0 || issued > now + 300 || lease.ExpiresAt <= now || expires <= now || expires - issued is < 1 or > 180 ||
            proof.GetProperty("issued_at").GetInt64() != issued || proof.GetProperty("expires_at").GetInt64() != expires ||
            data.GetProperty("expires_at").GetInt64() != expires ||
            !string.Equals(proof.GetRawText(), payload, StringComparison.Ordinal))
            throw new CryptographicException("The connected sign-in challenge is invalid.");

        using var response = await PostAtAsync(_desktopOrigin + ConnectedSessionPath + "/login", new
        {
            entitlement_token = entitlementToken, device_id = key.DeviceId, email, password,
            challenge_token = challengeToken, signature = Convert.ToBase64String(key.Sign(payload)),
        }, cancellationToken);
        var login = response.RootElement.GetProperty("data");
        var accessToken = Text(login, "access_token");
        using var session = VerifyEnvelope(accessToken);
        var claims = session.RootElement;
        var sessionIssued = claims.GetProperty("issued_at").GetInt64();
        var sessionExpires = claims.GetProperty("expires_at").GetInt64();
        now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var userId = claims.GetProperty("user_id").GetInt64();
        if (Text(claims, "purpose") != "connected_windows_session" || claims.GetProperty("v").GetInt32() != 1 ||
            Text(claims, "tenant_id") != lease.TenantId || Text(claims, "subscription_id") != lease.SubscriptionId ||
            Text(claims, "license_id") != lease.LicenseId || claims.GetProperty("license_version").GetInt32() != lease.LicenseVersion ||
            claims.GetProperty("entitlement_version").GetInt32() != lease.Revision || Text(claims, "activation_id") != lease.ActivationId ||
            Text(claims, "device_id") != key.DeviceId || Text(claims, "device_key_fingerprint") != lease.Fingerprint ||
            claims.GetProperty("session_version").GetInt32() < 1 || userId < 1 ||
            sessionIssued < issued || sessionIssued > now + 300 || sessionExpires <= now ||
            sessionExpires - sessionIssued is < 1 or > 900 || sessionExpires > lease.ExpiresAt ||
            login.GetProperty("user").GetProperty("id").GetInt64() != userId ||
            login.GetProperty("access_expires_at").GetDateTimeOffset().ToUnixTimeSeconds() != sessionExpires)
            throw new CryptographicException("The connected sign-in response does not match this installation.");

        if (lease.ExplicitOnline)
        {
            var policy = claims.GetProperty("native_policy");
            if (policy.GetRawText() != lease.PolicyJson || NativeOperatingPolicy.FromVerifiedClaims(policy).Desktop != NativeOperatingMode.OnlineOnly)
                throw new CryptographicException("Connected session operating mode changed.");
            NativeModeSessionGuard.Require(policy, claims, "windows", NativeOperation.CloudOperation);
        }
        else if (claims.TryGetProperty("native_mode", out _) || claims.TryGetProperty("native_policy", out _) || claims.TryGetProperty("policy_schema_version", out _))
            throw new CryptographicException("Unexpected explicit operating mode claims.");

        // The unsigned user profile is never used as authorization.
        return new ConnectedWindowsSession(accessToken, lease.TenantId, userId, DateTimeOffset.FromUnixTimeSeconds(sessionExpires))
        {
            ActivationId = lease.ActivationId,
        };
    }

    /// <summary>Validate the server's signed operation challenge before signing with the enrolled key.</summary>
    public (string Token, string Signature) SignConnectedPushChallenge(ConnectedWindowsSession session,
        IStandaloneDeviceKey key, string revision, string bodyDigest, JsonElement data)
    {
        static bool IsDigest(string value) => value is { Length: 64 } &&
            value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
        if (!IsDigest(revision) || !IsDigest(bodyDigest))
            throw new CryptographicException("Invalid connected operation binding.");
        using var access = VerifyEnvelope(session.AccessToken);
        var claims = access.RootElement;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sessionIssued = claims.GetProperty("issued_at").GetInt64();
        var sessionExpires = claims.GetProperty("expires_at").GetInt64();
        var fingerprint = Fingerprint(key);
        if (Text(claims, "purpose") != "connected_windows_session" || claims.GetProperty("v").GetInt32() != 1 ||
            Text(claims, "tenant_id") != session.TenantId || Text(claims, "activation_id") != session.ActivationId ||
            Text(claims, "device_id") != key.DeviceId || Text(claims, "device_key_fingerprint") != fingerprint ||
            claims.GetProperty("user_id").GetInt64() != session.UserId || session.UserId <= 0 ||
            claims.GetProperty("session_version").GetInt32() < 1 ||
            sessionIssued <= 0 || sessionIssued > now || sessionExpires <= now ||
            sessionExpires - sessionIssued is < 1 or > 900 || sessionExpires != session.ExpiresAt.ToUnixTimeSeconds())
            throw new CryptographicException("Invalid connected operation session.");
        RequireOnlineSessionMode(claims);
        var token = Text(data, "challenge_token");
        var payload = Text(data, "signing_payload");
        using var signed = VerifyEnvelope(token);
        var root = signed.RootElement;
        var proof = root.GetProperty("challenge");
        var issued = root.GetProperty("issued_at").GetInt64();
        var expires = root.GetProperty("expires_at").GetInt64();
        var expectedDigest = Digest("darmaltoon.connected-push.v1\0" + Digest(session.AccessToken) + "\0" + revision + "\0" + bodyDigest);
        if (Text(root, "purpose") != "connected_windows_operation_challenge" || root.GetProperty("v").GetInt32() != 1 ||
            Text(proof, "domain") != "darmaltoon.device-proof" || proof.GetProperty("v").GetInt32() != 1 ||
            Text(proof, "intent") != "desktop_operation_push" || Text(proof, "platform") != "windows" ||
            Text(proof, "tenant_id") != session.TenantId || Text(proof, "activation_id") != session.ActivationId ||
            Text(proof, "device_id") != key.DeviceId || Text(proof, "key_fingerprint") != fingerprint ||
            Text(proof, "key_algorithm") != "ecdsa-p256-sha256" || Text(proof, "request_digest") != expectedDigest ||
            issued < sessionIssued || issued > now || expires <= now || expires - issued is < 1 or > 180 ||
            proof.GetProperty("issued_at").GetInt64() != issued || proof.GetProperty("expires_at").GetInt64() != expires ||
            data.GetProperty("expires_at").GetInt64() != expires || !string.Equals(proof.GetRawText(), payload, StringComparison.Ordinal))
            throw new CryptographicException("Invalid connected operation challenge.");
        return (token, Convert.ToBase64String(key.Sign(payload)));
    }

    /// <summary>Verify an online receipt against the original wire request, not an offline grant.</summary>
    public void VerifyConnectedAdjustmentReceipt(ConnectedWindowsSession session, IStandaloneDeviceKey key,
        string revision, JsonElement original, string token, string acceptanceId, string serverId)
    {
        using var signedSession = VerifyEnvelope(session.AccessToken);
        var s = signedSession.RootElement;
        using var signed = VerifyEnvelope(token);
        var r = signed.RootElement;
        var online = Text(original, "protocol") == "connected_online_adjustment_v1";
        var binding = online ? "journal_instance_id" : "database_instance_id";
        var purpose = online ? "connected_online_adjustment_acceptance" : "desktop_branch_adjustment_acceptance";
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var issued = r.GetProperty("issued_at").GetInt64();
        var expires = r.GetProperty("expires_at").GetInt64();
        var sessionIssued = s.GetProperty("issued_at").GetInt64();
        var sessionExpires = s.GetProperty("expires_at").GetInt64();
        if (Text(s, "purpose") != "connected_windows_session" || Text(s, "tenant_id") != session.TenantId ||
            Text(s, "activation_id") != session.ActivationId || Text(s, "device_id") != key.DeviceId ||
            Text(s, "device_key_fingerprint") != Fingerprint(key) || s.GetProperty("user_id").GetInt64() != session.UserId ||
            sessionExpires != session.ExpiresAt.ToUnixTimeSeconds() || now >= sessionExpires ||
            r.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != r.EnumerateObject().Count() ||
            r.GetProperty("v").GetInt32() != 1 || r.GetProperty("schema_version").GetInt32() != 1 ||
            Text(r, "purpose") != purpose || (online && r.TryGetProperty("database_instance_id", out _)) || Text(r, "platform") != "windows" ||
            Text(r, "tenant_id") != session.TenantId || Text(r, "user_id") != session.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
            Text(r, "activation_id") != session.ActivationId || Text(r, "device_id") != key.DeviceId ||
            Text(r, "scope_revision") != revision || Text(r, "acceptance_id") != acceptanceId || Text(r, "server_id") != serverId ||
            Text(r, "original_payload_sha256") != Text(original, "original_payload_sha256").ToUpperInvariant() ||
            !Guid.TryParseExact(Text(r, binding), "D", out var db) ||
            !Guid.TryParseExact(Text(original, binding), "D", out var expectedDb) || db == Guid.Empty || db != expectedDb ||
            issued < sessionIssued || issued > now || expires <= now || expires - issued is < 1 or > 300 || expires > sessionExpires)
            throw new CryptographicException("The connected adjustment receipt does not match the current operation.");
        RequireOnlineSessionMode(s);
        foreach (var field in new[] { "branch_id", "stock_location_id", "server_product_batch_id", "idempotency_key", "local_id" })
            if (Text(r, field) != Text(original, field))
                throw new CryptographicException("The connected adjustment receipt does not match the original operation.");
    }

    internal ConnectedLease ReadConnectedLease(string token, IStandaloneDeviceKey key, bool allowExpiredForIdentity = false)
    {
        using var signed = VerifyEnvelope(token);
        var root = signed.RootElement;
        var policy = root.GetProperty("policy");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var issued = root.GetProperty("issued_at").GetInt64();
        var expires = root.GetProperty("expires_at").GetInt64();
        var revision = root.GetProperty("entitlement_version").GetInt32();
        var licenseVersion = root.GetProperty("license_version").GetInt32();
        var fingerprint = Fingerprint(key);
        var status = Text(root, "subscription_status");
        var schema = policy.GetProperty("schema_version").GetInt32();
        var explicitOnline = schema == 2;
        if (explicitOnline)
        {
            NativeModeSessionGuard.Require(policy, root, "windows", NativeOperation.CloudOperation);
            if (NativeOperatingPolicy.FromVerifiedClaims(policy).Desktop != NativeOperatingMode.OnlineOnly)
                throw new CryptographicException("The connected workspace requires online-only mode.");
        }
        else if (root.TryGetProperty("native_mode", out _) || root.TryGetProperty("policy_schema_version", out _))
            throw new CryptographicException("Unexpected explicit operating mode claims.");
        if (root.GetProperty("v").GetInt32() != 1 || Text(root, "purpose") != "license_entitlements" ||
            Text(root, "platform") != "windows" || Text(root, "device_id") != key.DeviceId ||
            Text(root, "device_key_fingerprint") != fingerprint || root.TryGetProperty("offline_allocation", out _) ||
            Text(policy, "edition") is not ("all_in_one" or "custom") || schema is not (1 or 2) ||
            !policy.GetProperty("desktop").GetBoolean() || policy.GetProperty("desktop_cloud_sync").GetBoolean() == explicitOnline ||
            (!policy.GetProperty("web").GetBoolean() && !policy.GetProperty("mobile").GetBoolean()) ||
            policy.GetProperty("max_windows_devices").GetInt32() < 1 ||
            revision < 1 || licenseVersion < 1 || policy.GetProperty("entitlement_version").GetInt32() != revision ||
            status is not ("active" or "trial") || issued <= 0 || issued > now + 300 ||
            root.GetProperty("published_at").GetInt64() > issued || (!allowExpiredForIdentity && expires <= now) || expires <= issued ||
            expires > root.GetProperty("subscription_expires_at").GetInt64() ||
            expires - issued > Math.Min(status == "trial" ? 86400 : 604800, policy.GetProperty("offline_verification_seconds").GetInt32()))
            throw new CryptographicException("The connected entitlement is not current or authorized for this installation.");
        return new ConnectedLease(Text(root, "tenant_id"), Text(root, "subscription_id"), Text(root, "license_id"),
            Text(root, "activation_id"), fingerprint, Text(policy, "edition"), licenseVersion, revision, issued, expires)
        {
            ExplicitOnline = explicitOnline,
            PolicyJson = explicitOnline ? policy.GetRawText() : null,
        };
    }

    private static void RequireOnlineSessionMode(JsonElement session)
    {
        if (!session.TryGetProperty("native_policy", out var policy))
        {
            if (session.TryGetProperty("native_mode", out _) || session.TryGetProperty("policy_schema_version", out _))
                throw new CryptographicException("Incomplete explicit mode authority.");
            return;
        }
        if (NativeOperatingPolicy.FromVerifiedClaims(policy).Desktop != NativeOperatingMode.OnlineOnly)
            throw new CryptographicException("The connected workspace requires online-only mode.");
        NativeModeSessionGuard.Require(policy, session, "windows", NativeOperation.CloudOperation);
    }

    internal sealed record ConnectedLease(string TenantId, string SubscriptionId, string LicenseId,
        string ActivationId, string Fingerprint, string Edition, int LicenseVersion, int Revision, long IssuedAt, long ExpiresAt)
    {
        internal bool ExplicitOnline { get; init; }
        internal string? PolicyJson { get; init; }
    }
}

public sealed record ConnectedWindowsSession(string AccessToken, string TenantId, long UserId, DateTimeOffset ExpiresAt)
{
    public string ActivationId { get; internal init; } = string.Empty;
    public override string ToString() => nameof(ConnectedWindowsSession);
}
