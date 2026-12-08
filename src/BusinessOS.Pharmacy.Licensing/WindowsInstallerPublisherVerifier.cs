using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Explicit Windows publisher verification; never executes the artifact.
/// Caller keeps the original file open with FileShare.Read throughout signature
/// and digest checks. No trust pin can be supplied by the artifact.</summary>
public static class WindowsInstallerPublisherVerifier
{
    public static bool IsValidPin(string? value) =>
        value is not null && Regex.IsMatch(value, @"\A[0-9a-f]{64}\z");

    [SupportedOSPlatform("windows")]
    public static async Task VerifyAsync(FileStream artifact, string publisherSha256, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows() || !IsValidPin(publisherSha256) || !artifact.CanRead || artifact.CanWrite)
            throw new CryptographicException("Trusted Windows publisher verification is unavailable.");

        var path = Path.GetFullPath(artifact.Name);
        if (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
            Path.GetExtension(path).ToLowerInvariant() is not (".exe" or ".msi"))
            throw new CryptographicException("Expected a regular local Windows installer.");

        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var powershell = Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell))
            throw new CryptographicException("Windows signature provider is unavailable.");

        // The command is fixed, not assembled from file names or user metadata.
        // Restrict module lookup and pass the literal path as a child environment value.
        const string command = """
            $ErrorActionPreference = 'Stop'
            try {
                $s = Microsoft.PowerShell.Security\Get-AuthenticodeSignature -LiteralPath $env:DARMALTOON_VERIFY_ARTIFACT
                if ($s.Status -ne 'Valid' -or $null -eq $s.SignerCertificate -or $null -eq $s.TimeStamperCertificate) { exit 1 }
                $sha = [Security.Cryptography.SHA256]::Create()
                try { $actual = [BitConverter]::ToString($sha.ComputeHash($s.SignerCertificate.RawData)).Replace('-', '').ToLowerInvariant() }
                finally { $sha.Dispose() }
                if ($actual -cne $env:DARMALTOON_VERIFY_PUBLISHER) { exit 1 }
                exit 0
            } catch { exit 1 }
            """;
        var start = new ProcessStartInfo(powershell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = system,
        };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", command })
            start.ArgumentList.Add(arg);
        start.Environment["PSModulePath"] = Path.Combine(system, "WindowsPowerShell", "v1.0", "Modules");
        start.Environment["DARMALTOON_VERIFY_ARTIFACT"] = path;
        start.Environment["DARMALTOON_VERIFY_PUBLISHER"] = publisherSha256;
        using var process = Process.Start(start) ?? throw new CryptographicException("Windows signature provider could not start.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        if (process.ExitCode != 0)
            throw new CryptographicException("Installer lacks the trusted timestamped Windows publisher signature.");
    }
}
