namespace BusinessOS.Pharmacy.Updater;

/// <summary>Legacy unsigned-edition schema cannot authorize a connected-only package.
/// Existing markerless legacy installs remain supported; any present marker must match.</summary>
internal static class LegacyUpdateEdition
{
    internal static bool IsSupported(string mode) => mode is "Standalone" or "Server" or "Client";

    internal static void DemandCompatible(string mode, string install, string staging)
    {
        if (!IsSupported(mode))
            throw new InvalidOperationException("Legacy updates are not authorized for this edition.");
        foreach (var root in new[] { install, staging })
        {
            var marker = Path.Combine(root, "deployment-default.txt");
            if (!File.Exists(marker)) continue;
            var info = new FileInfo(marker);
            if (info.Length > 64 || (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                !string.Equals(File.ReadAllText(marker).Trim(), mode, StringComparison.Ordinal))
                throw new InvalidOperationException("Update deployment edition does not match the current installation.");
        }
    }
}
