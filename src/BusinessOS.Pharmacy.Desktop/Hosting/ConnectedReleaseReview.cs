using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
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

    private static string CreatePrivateSpool(string root)
    {
        var full = Path.GetFullPath(root);
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            throw new CryptographicException("A local release workspace is required.");
        for (DirectoryInfo? directory = new(full); directory is not null; directory = directory.Parent)
        {
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new CryptographicException("The release workspace path must be a regular local directory.");
        }
        var path = Path.Combine(full, "download-" + Guid.NewGuid().ToString("N"));
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new CryptographicException("Windows user identity unavailable.");
        var security = new DirectorySecurity();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        if (Directory.Exists(path) || File.Exists(path)) throw new CryptographicException("Download workspace must be new.");
        new DirectoryInfo(path).Create(security);
        return path;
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
        var configured = Version.Parse(Pin("DarmaltoonReleaseMinimumVersion")!);
        var installed = typeof(ConnectedReleaseReview).Assembly.GetName().Version ?? throw new CryptographicException("Installed version unavailable.");
        var installedFloor = new Version(installed.Major, installed.Minor, Math.Max(0, installed.Build));
        var minimum = (configured > installedFloor ? configured : installedFloor).ToString(3);
        var verifier = new SignedReleaseArtifactVerifier(Pin("DarmaltoonReleasePublicKey")!, "connected_online");
        var state = new WindowsReleaseVerificationState(Path.Combine(licensingDirectory, "release-integrity"), verifier);

        var source = MessageBox.Show(owner, t(
            "Yes: check the signed online release feed. No: select local signed metadata. Cancel: close.",
            "بلی: بررسی منبع آنلاین امضاشده. نخیر: انتخاب مشخصات محلی امضاشده. لغو: بستن.",
            "هو: آنلاین لاسلیک شوې سرچینه وګورئ. نه: ځايي لاسلیک شوي معلومات وټاکئ. لغوه: تړل."),
            owner.Title, MessageBoxButton.YesNoCancel, MessageBoxImage.Information);
        if (source == MessageBoxResult.Cancel || source == MessageBoxResult.None) return null;
        byte[] manifest, signature;
        string version;
        if (source == MessageBoxResult.Yes)
        {
            await reauthorize();
            var discovery = new WindowsReleaseDiscovery(verifier);
            var release = await discovery.CheckAsync(installedFloor.ToString(3), minimum);
            if (release is null)
            {
                MessageBox.Show(owner, t("The signed feed contains no newer eligible version.", "منبع امضاشده نسخه جدیدتر مجاز ندارد.", "لاسلیک شوې سرچینه نوې مجازه نسخه نه لري."),
                    owner.Title, MessageBoxButton.OK, MessageBoxImage.Information);
                return null;
            }
            (version, manifest, signature) = (release.Version, release.Manifest, release.Signature);
        }
        else
        {
            var manifestPicker = new Microsoft.Win32.OpenFileDialog { Filter = "Release manifest (*.json)|*.json", CheckFileExists = true };
            if (manifestPicker.ShowDialog(owner) != true) return null;
            var signaturePicker = new Microsoft.Win32.OpenFileDialog { Filter = "Detached signature (*.sig)|*.sig", CheckFileExists = true };
            if (signaturePicker.ShowDialog(owner) != true) return null;
            manifest = await ReadMetadataAsync(manifestPicker.FileName, 16384);
            signature = await ReadMetadataAsync(signaturePicker.FileName, 64);
            using var document = JsonDocument.Parse(manifest, new JsonDocumentOptions { MaxDepth = 8 });
            version = document.RootElement.GetProperty("version").GetString() ?? throw new CryptographicException("Release version unavailable.");
        }
        await reauthorize();
        _ = state.ReviewMetadata(manifest, signature, "stable", version, minimum);

        var choice = MessageBox.Show(owner, t(
            $"Connected edition {version} has signed metadata. Yes: download from the signed release origin. No: select a local installer. Cancel: close. Nothing will be installed.",
            $"نسخه آنلاین {version} دارای مشخصات امضاشده است. بلی: دانلود از منبع امضاشده. نخیر: انتخاب نصب‌کننده محلی. لغو: بستن. چیزی نصب نمی‌شود.",
            $"آنلاین نسخه {version} لاسلیک شوي معلومات لري. هو: له لاسلیک شوې سرچینې ښکته کول. نه: ځايي نصبوونکی ټاکل. لغوه: تړل. هېڅ شی نه نصبېږي."),
            owner.Title, MessageBoxButton.YesNoCancel, MessageBoxImage.Information);
        if (choice == MessageBoxResult.Cancel || choice == MessageBoxResult.None) return null;

        await reauthorize();
        var staging = Path.Combine(licensingDirectory, "verified-connected-installers");
        string? spool = null;
        try
        {
            string file;
            if (choice == MessageBoxResult.Yes)
            {
                spool = CreatePrivateSpool(licensingDirectory);
                var downloader = new WindowsReleaseDownload(verifier, state);
                file = await downloader.DownloadForReviewAsync(manifest, signature, "stable", version, minimum, spool);
            }
            else
            {
                var installerPicker = new Microsoft.Win32.OpenFileDialog { Filter = "Windows installer (*.exe;*.msi)|*.exe;*.msi", CheckFileExists = true };
                if (installerPicker.ShowDialog(owner) != true) return null;
                file = installerPicker.FileName;
            }
            await reauthorize();
            await using var artifact = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            var handoff = new WindowsInstallerHandoff(verifier, state);
            var prepared = await handoff.PrepareAsync(manifest, signature, artifact, "stable", version, minimum,
                Pin("DarmaltoonPublisherSha256")!, staging);
            return prepared.Directory;
        }
        finally
        {
            if (spool is not null) Directory.Delete(spool, recursive: true);
        }
    }
}
