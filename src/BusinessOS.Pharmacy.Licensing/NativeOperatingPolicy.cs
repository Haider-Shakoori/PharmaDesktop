using System.Text.Json;

namespace BusinessOS.Pharmacy.Licensing;

public enum NativeOperatingMode
{
    Disabled,
    StandaloneOffline,
    OnlineOnly,
    Hybrid
}

/// <summary>
/// Reads only an already signature-verified version-2 policy.
/// It does not grant authority or replace existing signature verification.
/// </summary>
public sealed record NativeOperatingPolicy
{
    private NativeOperatingPolicy(NativeOperatingMode desktop, NativeOperatingMode mobile)
    {
        Desktop = desktop;
        Mobile = mobile;
    }

    public NativeOperatingMode Desktop { get; }
    public NativeOperatingMode Mobile { get; }

    public static bool AllowsLocalTransactions(NativeOperatingMode mode) =>
        mode is NativeOperatingMode.StandaloneOffline or NativeOperatingMode.Hybrid;

    public static bool AllowsCloudOperations(NativeOperatingMode mode) =>
        mode is NativeOperatingMode.OnlineOnly or NativeOperatingMode.Hybrid;

    public static bool AllowsSynchronization(NativeOperatingMode mode) =>
        mode == NativeOperatingMode.Hybrid;

    private static NativeOperatingMode Parse(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() switch
        {
            "disabled" => NativeOperatingMode.Disabled,
            "standalone_offline" => NativeOperatingMode.StandaloneOffline,
            "online_only" => NativeOperatingMode.OnlineOnly,
            "hybrid" => NativeOperatingMode.Hybrid,
            _ => throw new FormatException("Unsupported native operating mode.")
        } : throw new FormatException("Invalid operating mode.");

    public static NativeOperatingPolicy FromVerifiedClaims(JsonElement claims)
    {
        if (claims.ValueKind != JsonValueKind.Object ||
            !claims.TryGetProperty("schema_version", out var version) ||
            version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var schema) || schema != 2)
            throw new FormatException("Explicit operating mode policy required.");

        // Duplicate members cannot choose a different mode depending on parser.
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in claims.EnumerateObject())
            if (!names.Add(property.Name))
                throw new FormatException("Duplicate operating policy member.");

        var desktop = Parse(Required("desktop_mode"));
        var mobile = Parse(Required("mobile_mode"));
        var offline = Integer("offline_verification_seconds");
        var lan = Integer("max_lan_terminals");
        if (Boolean("desktop") != (desktop != NativeOperatingMode.Disabled) ||
            Boolean("mobile") != (mobile != NativeOperatingMode.Disabled) ||
            Boolean("desktop_cloud_sync") != AllowsSynchronization(desktop) ||
            offline < 0 || offline > 604800 ||
            ((AllowsLocalTransactions(desktop) || AllowsLocalTransactions(mobile)) && offline == 0) ||
            lan < 0 || (lan > 0 && !AllowsLocalTransactions(desktop)))
            throw new FormatException("Inconsistent native operating mode policy.");
        return new NativeOperatingPolicy(desktop, mobile);

        JsonElement Required(string name) =>
            claims.TryGetProperty(name, out var property) ? property
                : throw new FormatException("Missing operating policy member.");

        bool Boolean(string name) => Required(name).ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new FormatException("Invalid operating policy boolean.")
        };

        int Integer(string name)
        {
            var property = Required(name);
            return property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var value)
                ? value : throw new FormatException("Invalid operating policy integer.");
        }
    }
}
