using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>
/// Per-channel DPAPI-protected high-water state. The caller supplies a trusted
/// local application state directory and a build-pinned release verification key.
/// This is not hardware anti-rollback: restoring an older profile/DPAPI blob or
/// deleting state is not detected. The independently pinned minimum still applies.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsReleaseVerificationState(string trustedStateDirectory, SignedReleaseArtifactVerifier verifier)
{
    private readonly string _root = Path.GetFullPath(trustedStateDirectory);

    /// <summary>Validate discovery against existing accepted state without changing its version.</summary>
    public (string Name, long Size, string Sha256) ReviewMetadata(
        byte[] manifest, byte[] signature, string channel, string version, string minimumVersion)
    {
        var (state, entropy) = StateTarget(channel);
        using var gate = new FileStream(state + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var known = ReadKnown(state, entropy);
        return verifier.VerifyMetadata(manifest, signature, channel, version, minimumVersion, known);
    }

    private (string State, byte[] Entropy) StateTarget(string channel)
    {
        if (channel is not ("stable" or "beta" or "internal"))
            throw new CryptographicException("Unsupported release channel.");
        Directory.CreateDirectory(_root);
        var edition = verifier.Edition;
        if (edition is not (null or "legacy_offline" or "connected_online"))
            throw new CryptographicException("Unsupported release edition.");
        var state = Path.Combine(_root, "release-" + (edition is null ? "" : edition + "-") + channel + ".dpapi");
        var entropy = Encoding.UTF8.GetBytes(edition is null ? "darmaltoon.release.accepted.v1.windows." + channel :
            "darmaltoon.release.accepted.v2.windows." + edition + "." + channel);
        return (state, entropy);
    }

    private static VerifiedReleaseIdentity? ReadKnown(string state, byte[] entropy)
    {
        if (!File.Exists(state)) return null;
        using var input = new FileStream(state, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 1 or > 8192)
            throw new CryptographicException("Invalid stored release identity.");
        var encrypted = new byte[(int)input.Length];
        input.ReadExactly(encrypted);
        var plaintext = ProtectedData.Unprotect(encrypted, entropy, DataProtectionScope.CurrentUser);
        try
        {
            return JsonSerializer.Deserialize<VerifiedReleaseIdentity>(plaintext)
                ?? throw new CryptographicException("Missing stored release identity.");
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public async Task<VerifiedReleaseIdentity> VerifyAndRememberAsync(
        byte[] manifest, byte[] signature, FileStream artifact, string channel,
        string expectedVersion, string minimumVersion, CancellationToken ct = default)
    {
        var (state, entropy) = StateTarget(channel);
        // Serialize verification and the accepted-state write across processes.
        using var gate = new FileStream(state + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var known = ReadKnown(state, entropy);

        var accepted = await verifier.VerifyAsync(manifest, signature, artifact, channel, expectedVersion, minimumVersion, known, ct);
        var document = JsonSerializer.SerializeToUtf8Bytes(accepted);
        var protectedState = ProtectedData.Protect(document, entropy, DataProtectionScope.CurrentUser);
        CryptographicOperations.ZeroMemory(document);
        var temporary = state + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await output.WriteAsync(protectedState, ct);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, state, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }

        return accepted;
    }
}
