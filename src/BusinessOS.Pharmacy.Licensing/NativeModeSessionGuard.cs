using System.Text.Json;

namespace BusinessOS.Pharmacy.Licensing;

public enum NativeOperation
{
    LicenseVerification,
    LocalTransaction,
    CloudOperation,
    Synchronization
}

/// <summary>Additional restriction after signature, identity, expiry and device proof verification.
/// Does not grant operational access by itself.</summary>
public static class NativeModeSessionGuard
{
    public static void Require(JsonElement verifiedPolicy, JsonElement verifiedSession,
        string platform, NativeOperation operation)
    {
        var policy = NativeOperatingPolicy.FromVerifiedClaims(verifiedPolicy);
        var mode = platform switch
        {
            "windows" => policy.Desktop,
            "android" or "ios" => policy.Mobile,
            _ => throw new FormatException("Unsupported native platform.")
        };
        var expectedMode = mode switch
        {
            NativeOperatingMode.StandaloneOffline => "standalone_offline",
            NativeOperatingMode.OnlineOnly => "online_only",
            NativeOperatingMode.Hybrid => "hybrid",
            _ => throw new FormatException("Disabled native channel.")
        };

        if (verifiedSession.ValueKind != JsonValueKind.Object ||
            Integer(verifiedPolicy, $"max_{platform}_devices") < 1 ||
            Integer(verifiedPolicy, "entitlement_version") < 1 ||
            Integer(verifiedSession, "policy_schema_version") != 2 ||
            Integer(verifiedSession, "entitlement_version") != Integer(verifiedPolicy, "entitlement_version") ||
            Text(verifiedSession, "platform") != platform ||
            Text(verifiedSession, "native_mode") != expectedMode)
            throw new FormatException("Native mode session mismatch.");

        var allowed = operation switch
        {
            NativeOperation.LicenseVerification => true,
            NativeOperation.LocalTransaction => NativeOperatingPolicy.AllowsLocalTransactions(mode),
            NativeOperation.CloudOperation => NativeOperatingPolicy.AllowsCloudOperations(mode),
            NativeOperation.Synchronization => NativeOperatingPolicy.AllowsSynchronization(mode),
            _ => false
        };
        if (!allowed)
            throw new FormatException("Operation not allowed in this mode.");
    }

    private static int Integer(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number &&
        field.TryGetInt32(out var number) ? number : throw new FormatException("Missing or invalid integer.");

    private static string Text(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString()! : throw new FormatException("Missing or invalid text.");
}
