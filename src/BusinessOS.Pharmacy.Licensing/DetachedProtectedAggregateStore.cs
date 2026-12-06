using System.Security.Cryptography;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>
/// Trusted injection seam for authenticated encryption. Implementations must
/// authenticate the complete envelope and throw on any invalid ciphertext.
/// This rehearsal supplies no default or plaintext fallback.
/// </summary>
public interface IProtectedAggregateCodec
{
    byte[] Protect(ReadOnlySpan<byte> plaintext);
    byte[] Unprotect(ReadOnlySpan<byte> envelope);
}

public sealed record ProtectedAggregateSnapshot(string EnvelopeSha256, byte[] Plaintext);

public sealed class ProtectedAggregateConflictException : InvalidOperationException
{
    public ProtectedAggregateConflictException() : base("The expected protected aggregate state is no longer current.")
    {
    }
}

/// <summary>
/// Unregistered rehearsal store. Its dedicated filenames never address the
/// existing activation file. The caller must supply a trusted existing
/// directory, codec, and a single aggregate incorporating scope and evidence.
/// All cooperating processes must acquire this same OS-backed lock. This is
/// not protection against direct file replacement, whole-store rollback,
/// untrusted directory/ACL changes or a compromised encryption boundary.
/// </summary>
public sealed class DetachedProtectedAggregateStore
{
    private const string RehearsalStateName = "licensing-v2-aggregate.rehearsal.bin";
    public const string LanAuthorityStateName = "lan-license-authority.v1.bin";
    public const string StandaloneStateName = "standalone-v2.activation.bin";
    public const string OfflineBranchGrantStateName = "offline-branch-grant.v1.bin";
    public const string ConnectedStateName = "connected-v2.activation.bin";
    private const int DigestLength = 64;
    private const int MaximumPlaintext = 64 * 1024;
    private const int MaximumEnvelope = 96 * 1024;

    private readonly IProtectedAggregateCodec _codec;
    private readonly string _directory;
    private readonly string _statePath;
    private readonly string _stateName;

    public DetachedProtectedAggregateStore(string trustedDirectory, IProtectedAggregateCodec codec)
        : this(trustedDirectory, codec, RehearsalStateName)
    {
    }

    public static DetachedProtectedAggregateStore ForLanAuthority(string trustedDirectory, IProtectedAggregateCodec codec) =>
        new(trustedDirectory, codec, LanAuthorityStateName);

    public static DetachedProtectedAggregateStore ForStandaloneActivation(string trustedDirectory, IProtectedAggregateCodec codec) =>
        new(trustedDirectory, codec, StandaloneStateName);

    public static DetachedProtectedAggregateStore ForConnectedActivation(string trustedDirectory, IProtectedAggregateCodec codec) =>
        new(trustedDirectory, codec, ConnectedStateName);

    public static DetachedProtectedAggregateStore ForOfflineBranchGrant(string trustedDirectory, IProtectedAggregateCodec codec) =>
        new(trustedDirectory, codec, OfflineBranchGrantStateName);

    private DetachedProtectedAggregateStore(string trustedDirectory, IProtectedAggregateCodec codec, string stateName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trustedDirectory);
        ArgumentNullException.ThrowIfNull(codec);
        _directory = Path.GetFullPath(trustedDirectory);
        _stateName = stateName;
        _statePath = Path.Combine(_directory, _stateName);
        _codec = codec;
    }

    public ProtectedAggregateSnapshot? Read()
    {
        using var lease = AcquireLock();
        var current = ReadEnvelope();
        return current is null
            ? null
            : new ProtectedAggregateSnapshot(Digest(current), Unprotect(current));
    }

    public string Initialize(ReadOnlySpan<byte> plaintext) => Commit(plaintext, null);

    public string ReplaceExpected(string expectedEnvelopeSha256, ReadOnlySpan<byte> plaintext)
    {
        ArgumentNullException.ThrowIfNull(expectedEnvelopeSha256);
        if (expectedEnvelopeSha256.Length != DigestLength ||
            expectedEnvelopeSha256.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
        {
            throw new ArgumentException("An exact lowercase envelope digest is required.", nameof(expectedEnvelopeSha256));
        }

        return Commit(plaintext, expectedEnvelopeSha256);
    }

    private string Commit(ReadOnlySpan<byte> plaintext, string? expectedDigest)
    {
        if (plaintext.Length is 0 or > MaximumPlaintext)
        {
            throw new ArgumentOutOfRangeException(nameof(plaintext), "Invalid aggregate payload size.");
        }

        using var lease = AcquireLock();
        var previous = ReadEnvelope();
        if (expectedDigest is null ? previous is not null : previous is null || Digest(previous) != expectedDigest)
        {
            throw new ProtectedAggregateConflictException();
        }

        if (previous is not null)
        {
            // An attacker-supplied matching digest cannot turn corrupt
            // ciphertext into a valid predecessor.
            var previousPlaintext = Unprotect(previous);
            CryptographicOperations.ZeroMemory(previousPlaintext);
        }

        var envelope = _codec.Protect(plaintext);
        if (envelope is null || envelope.Length is 0 or > MaximumEnvelope || plaintext.SequenceEqual(envelope))
        {
            throw new CryptographicException("The protector did not produce a bounded protected envelope.");
        }

        var protectedDigest = Digest(envelope);
        var temporaryPath = Path.Combine(_directory, $".{_stateName}.{Guid.NewGuid():N}.tmp");
        var ownsTemporary = false;
        try
        {
            using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemporary = true;
                output.Write(envelope);
                output.Flush(flushToDisk: true);
            }

            // Both names are in the same directory; never truncate the prior
            // file. There is no claim of directory durability after power loss.
            if (previous is null)
            {
                File.Move(temporaryPath, _statePath, overwrite: false);
            }
            else
            {
                File.Replace(temporaryPath, _statePath, destinationBackupFileName: null);
            }

            ownsTemporary = false;
            return protectedDigest;
        }
        finally
        {
            if (ownsTemporary)
            {
                TryRemoveOwnedTemporary(temporaryPath);
            }
        }
    }

    private FileStream AcquireLock()
    {
        var directory = File.GetAttributes(_directory);
        if ((directory & FileAttributes.Directory) == 0 || (directory & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("The rehearsal aggregate requires a trusted ordinary directory.");
        }

        var lockPath = Path.Combine(_directory, _stateName + ".lock");
        RejectNonRegularEntry(lockPath);
        // The operating system holds this lock across processes. Never remove
        // the lock file, which would allow another process to lock another inode.
        return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private byte[]? ReadEnvelope()
    {
        if (!RejectNonRegularEntry(_statePath))
        {
            return null;
        }

        using var input = new FileStream(_statePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = input.Length;
        if (length is <= 0 or > MaximumEnvelope)
        {
            throw new IOException("The existing protected envelope has an invalid length.");
        }

        var bytes = new byte[(int)length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1)
        {
            throw new IOException("The existing protected envelope changed during the read.");
        }

        return bytes;
    }

    private bool RejectNonRegularEntry(string path)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            // Only a positively absent directory entry is empty. A dangling
            // link or unreadable directory must never permit initialization.
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (Directory.EnumerateFileSystemEntries(_directory)
                .Any(entry => string.Equals(entry, path, comparison)))
            {
                throw new IOException("The existing protected aggregate entry cannot be read.");
            }

            return false;
        }

        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
        {
            throw new IOException("The rehearsal aggregate refuses a directory, device or reparse-point entry.");
        }

        return true;
    }

    private byte[] Unprotect(byte[] envelope)
    {
        var plaintext = _codec.Unprotect(envelope);
        if (plaintext is null || plaintext.Length is 0 or > MaximumPlaintext)
        {
            if (plaintext is not null)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }

            throw new CryptographicException("The protected aggregate decrypted to an invalid payload size.");
        }

        return plaintext;
    }

    private static string Digest(ReadOnlySpan<byte> envelope) =>
        Convert.ToHexStringLower(SHA256.HashData(envelope));

    private static void TryRemoveOwnedTemporary(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The only removable file here is our owned, ciphertext-only temporary.
        }
    }
}
