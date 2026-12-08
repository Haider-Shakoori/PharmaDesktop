using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Prepare a private verification bundle; never execute an installer.
/// The result must be independently reverified before an approved manual install.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsInstallerHandoff(
    SignedReleaseArtifactVerifier verifier, WindowsReleaseVerificationState state)
{
    public async Task<PreparedInstallerHandoff> PrepareAsync(
        byte[] manifest, byte[] signature, FileStream source, string channel,
        string expectedVersion, string minimumVersion, string publisherSha256,
        string stagingRoot, CancellationToken ct = default)
    {
        if (!WindowsInstallerPublisherVerifier.IsValidPin(publisherSha256) || source.CanWrite)
            throw new CryptographicException("Trusted publisher and read-only source are required.");

        // Snapshot mutable metadata before asynchronous verification.
        manifest = (byte[])manifest.Clone();
        signature = (byte[])signature.Clone();
        var metadata = verifier.VerifyMetadata(manifest, signature, channel, expectedVersion, minimumVersion);
        await verifier.VerifyAsync(manifest, signature, source, channel, expectedVersion, minimumVersion, ct: ct);

        var root = Path.GetFullPath(stagingRoot);
        AssertLocalDirectoryChain(root);
        Directory.CreateDirectory(root);
        AssertLocalDirectoryChain(root);
        var workspace = Path.Combine(root, "release-" + Guid.NewGuid().ToString("N"));
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new CryptographicException("Windows user identity is unavailable.");
        var security = new DirectorySecurity();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        if (Directory.Exists(workspace) || File.Exists(workspace))
            throw new CryptographicException("Installer workspace must be new.");
        new DirectoryInfo(workspace).Create(security);
        try
        {
            AssertLocalDirectoryChain(workspace);
            var artifactPath = Path.Combine(workspace, metadata.Name);
            source.Position = 0;
            await using (var target = new FileStream(artifactPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                var buffer = new byte[81920];
                long copied = 0;
                while (true)
                {
                    var count = await source.ReadAsync(buffer, ct);
                    if (count == 0) break;
                    copied += count;
                    if (copied > metadata.Size)
                        throw new CryptographicException("Installer exceeded signed size.");
                    await target.WriteAsync(buffer.AsMemory(0, count), ct);
                }
                if (copied != metadata.Size)
                    throw new CryptographicException("Installer copy was incomplete.");
                target.Flush(flushToDisk: true);
            }

            await using var artifact = new FileStream(artifactPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            await verifier.VerifyAsync(manifest, signature, artifact, channel, expectedVersion, minimumVersion, ct: ct);
            await WindowsInstallerPublisherVerifier.VerifyAsync(artifact, publisherSha256, ct);
            await WriteNewAsync(Path.Combine(workspace, "manifest.json"), manifest, ct);
            await WriteNewAsync(Path.Combine(workspace, "manifest.sig"), signature, ct);
            var accepted = await state.VerifyAndRememberAsync(manifest, signature, artifact, channel, expectedVersion, minimumVersion, ct);
            return new PreparedInstallerHandoff(workspace, accepted);
        }
        catch
        {
            Directory.Delete(workspace, recursive: true);
            throw;
        }
    }

    private static void AssertLocalDirectoryChain(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new CryptographicException("Installer workspace must be local.");
        for (DirectoryInfo? directory = new(path); directory is not null; directory = directory.Parent)
        {
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new CryptographicException("Installer workspace cannot traverse a reparse point.");
        }
    }

    private static async Task WriteNewAsync(string path, byte[] content, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await file.WriteAsync(content, ct);
        file.Flush(flushToDisk: true);
    }
}

public sealed record PreparedInstallerHandoff(string Directory, VerifiedReleaseIdentity Identity);
