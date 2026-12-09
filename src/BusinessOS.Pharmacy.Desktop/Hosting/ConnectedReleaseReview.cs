using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

/// <summary>Explicit preparation of a signed connected installer. No discovery
/// from an untrusted feed, execution, or change to installed application files.</summary>
internal static class ConnectedReleaseReview
{
    private static string? Pin(string name) =>
        typeof(ConnectedReleaseReview).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(x => x.Key == name)?.Value;

    private static bool CanonicalKey(string? value)
    {
        if (value is null) return false;
        try
        {
            var raw = Convert.FromBase64String(value);
            return raw.Length == 32 && Convert.ToBase64String(raw) == value;
        }
        catch (FormatException) { return false; }
    }

    private static bool CanonicalVersion(string? value) => value is not null &&
        Regex.IsMatch(value, @"\A(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\z");

    internal static bool HasTrust
    {
        get
        {
            var release = Pin("DarmaltoonReleasePublicKey");
            var licensing = Pin("DarmaltoonConnectedSigningPublicKey");
            return CanonicalKey(release) && CanonicalKey(licensing) && release != licensing &&
                CanonicalVersion(Pin("DarmaltoonReleaseMinimumVersion")) &&
                WindowsInstallerPublisherVerifier.IsValidPin(Pin("DarmaltoonPublisherSha256"));
        }
    }

    private static async Task<byte[]> ReadMetadataAsync(string path, int limit)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length < 1 || stream.Length > limit) throw new CryptographicException("Invalid release metadata size.");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes);
        if (stream.ReadByte() != -1) throw new CryptographicException("Release metadata changed.");
        return bytes;
    }

    internal static async Task<string?> PrepareAsync(Window owner, string licensingDirectory, Func<Task> reauthorize,
        Func<string, string, string, string> t)
    {
        if (!HasTrust) throw new CryptographicException("Independent build-pinned release trust is required.");
        var manifestPicker = new Microsoft.Win32.OpenFileDialog { Filter = "Release manifest (*.json)|*.json", CheckFileExists = true };
        if (manifestPicker.ShowDialog(owner) != true) return null;
        var signaturePicker = new Microsoft.Win32.OpenFileDialog { Filter = "Detached signature (*.sig)|*.sig", CheckFileExists = true };
        if (signaturePicker.ShowDialog(owner) != true) return null;
        var installerPicker = new Microsoft.Win32.OpenFileDialog { Filter = "Windows installer (*.exe;*.msi)|*.exe;*.msi", CheckFileExists = true };
        if (installerPicker.ShowDialog(owner) != true) return null;

        var manifest = await ReadMetadataAsync(manifestPicker.FileName, 16384);
        var signature = await ReadMetadataAsync(signaturePicker.FileName, 64);
        var configured = Version.Parse(Pin("DarmaltoonReleaseMinimumVersion")!);
        var installed = typeof(ConnectedReleaseReview).Assembly.GetName().Version ?? throw new CryptographicException("Installed version unavailable.");
        var installedFloor = new Version(installed.Major, installed.Minor, Math.Max(0, installed.Build));
        var minimum = (configured > installedFloor ? configured : installedFloor).ToString(3);
        using var document = JsonDocument.Parse(manifest, new JsonDocumentOptions { MaxDepth = 8 });
        var version = document.RootElement.GetProperty("version").GetString() ?? throw new CryptographicException("Release version unavailable.");
        var verifier = new SignedReleaseArtifactVerifier(Pin("DarmaltoonReleasePublicKey")!, "connected_online");
        _ = verifier.VerifyMetadata(manifest, signature, "stable", version, minimum);

        if (MessageBox.Show(owner, t($"Verify connected edition {version}? Nothing will be installed.",
            $"نسخه آنلاین {version} بررسی شود؟ چیزی نصب نمی‌شود.",
            $"آنلاین نسخه {version} تایید کړئ؟ هېڅ شی نه نصبېږي."),
            owner.Title, MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes) return null;

        await reauthorize();
        var state = new WindowsReleaseVerificationState(Path.Combine(licensingDirectory, "release-integrity"), verifier);
        var staging = Path.Combine(licensingDirectory, "verified-connected-installers");
        await using var artifact = new FileStream(installerPicker.FileName, FileMode.Open, FileAccess.Read, FileShare.Read);
        var handoff = new WindowsInstallerHandoff(verifier, state);
        var prepared = await handoff.PrepareAsync(manifest, signature, artifact, "stable", version, minimum,
            Pin("DarmaltoonPublisherSha256")!, staging);
        return prepared.Directory;
    }
}
