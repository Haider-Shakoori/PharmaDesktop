using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BusinessOS.Pharmacy.Licensing;

public sealed record StandaloneMigrationReview(
    StandaloneMigrationSnapshot Snapshot, string SourceDigest, string ScopeDigest,
    string ChallengeId, long ExpiresAt, JsonElement Current, JsonElement Proposed);

public sealed partial class StandaloneActivationClient
{
    private const string MigrationPath = "/api/v2/desktop/migration";

    internal async Task<StandaloneMigrationReview> ReviewMigrationAsync(
        StandaloneEntitlement current, StandaloneMigrationSnapshot snapshot,
        string sourceDigest, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await PostAtAsync(_desktopOrigin + MigrationPath + "/challenge", new
        {
            entitlement_token = current.Token, device_id = current.DeviceId,
            database_id = snapshot.DatabaseId.ToString("D"),
            backup_digest = snapshot.BackupSha256, source_digest = sourceDigest,
        }, deadline.Token);
        var data = response.RootElement.GetProperty("data");
        var challenge = Text(data, "challenge_id");
        var scope = Text(data, "scope_digest");
        var expiry = data.GetProperty("expires_at").GetInt64();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var before = data.GetProperty("current");
        var after = data.GetProperty("proposed");
        if (!IsMigrationDigest(challenge) || !IsMigrationDigest(scope) ||
            Text(data, "source_digest") != sourceDigest || expiry <= now ||
            expiry > now + 600 || expiry > current.ExpiresAt ||
            before.GetProperty("entitlement_version").GetInt32() != current.Revision ||
            after.GetProperty("entitlement_version").GetInt32() != checked(current.Revision + 1) ||
            Text(before, "edition") != "desktop_only" ||
            before.GetProperty("desktop_cloud_sync").GetBoolean() ||
            data.GetProperty("transfer_authorized").GetBoolean() ||
            data.GetProperty("publication_authorized").GetBoolean())
            throw new CryptographicException("The migration review does not match the current installation.");
        return new(snapshot, sourceDigest, scope, challenge, expiry, before.Clone(), after.Clone());
    }

    internal async Task<string> SubmitMigrationDecisionAsync(StandaloneEntitlement current,
        StandaloneMigrationReview review, StandaloneMigrationConsentReceipt receipt,
        bool consent, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await PostAtAsync(_desktopOrigin + MigrationPath + "/decision", new
        {
            entitlement_token = current.Token, device_id = current.DeviceId,
            database_id = review.Snapshot.DatabaseId.ToString("D"),
            backup_digest = review.Snapshot.BackupSha256, source_digest = review.SourceDigest,
            challenge_id = review.ChallengeId, decision = consent ? "consent" : "withdraw",
            payload = receipt.SigningPayload, signature = receipt.SignatureBase64,
        }, deadline.Token);
        var data = response.RootElement.GetProperty("data");
        if (Text(data, "scope_digest") != review.ScopeDigest ||
            Text(data, "decision_status") != (consent ? "device_asserted_consent" : "device_asserted_withdrawal") ||
            Text(data, "receipt_digest") != Digest(receipt.SigningPayload + "\0" + receipt.SignatureBase64) ||
            data.GetProperty("transfer_authorized").GetBoolean() ||
            data.GetProperty("publication_authorized").GetBoolean())
            throw new CryptographicException("Unexpected migration decision response.");
        return Text(data, "receipt_digest");
    }

    private static bool IsMigrationDigest(string value) => Regex.IsMatch(value, @"\A[0-9a-f]{64}\z");
}
