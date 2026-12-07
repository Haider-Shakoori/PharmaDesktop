using System.Globalization;
using System.Text.RegularExpressions;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Device-signed local owner assertion. No private key, credentials,
/// or pharmacy rows are contained in the receipt. Not transfer authorization.</summary>
public sealed record StandaloneMigrationConsentReceipt(string SigningPayload, string SignatureBase64)
{
    public static string Payload(StandaloneMigrationSnapshot snapshot, string deviceId,
        string scopeDigest, string sourceDigest, string challengeId, bool consent, long issuedAt)
    {
        static bool Id(string value) => Regex.IsMatch(value, @"\A[A-Za-z0-9_-]{1,128}\z");
        static bool Hash(string value) => Regex.IsMatch(value, @"\A[0-9a-f]{64}\z");

        if (!Id(snapshot.TenantId) || !Id(snapshot.SubscriptionId) ||
            !Id(snapshot.ActivationId) || !Id(deviceId) ||
            snapshot.DatabaseId == Guid.Empty || snapshot.Revision < 1 ||
            snapshot.Revision == int.MaxValue || !Hash(snapshot.BackupSha256) ||
            !Hash(scopeDigest) || !Hash(sourceDigest) || !Hash(challengeId) ||
            issuedAt < snapshot.PreparedAt.ToUnixTimeSeconds() ||
            issuedAt - snapshot.PreparedAt.ToUnixTimeSeconds() >= 600)
            throw new InvalidOperationException("Invalid exact migration consent scope.");

        return string.Join("\n", new[]
        {
            "darmaltoon.standalone.migration-decision.v1",
            snapshot.TenantId, snapshot.SubscriptionId,
            snapshot.Revision.ToString(CultureInfo.InvariantCulture),
            (snapshot.Revision + 1).ToString(CultureInfo.InvariantCulture),
            snapshot.ActivationId, deviceId, snapshot.DatabaseId.ToString("D"),
            snapshot.BackupSha256, scopeDigest, sourceDigest, challengeId,
            consent ? "consent" : "withdraw",
            issuedAt.ToString(CultureInfo.InvariantCulture),
        });
    }
}
