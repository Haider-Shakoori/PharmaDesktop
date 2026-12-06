using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Independent protected intent files, never registered by normal or standalone hosting.</summary>
public sealed class BranchTransferAttemptStore
{
    private readonly string _root;
    private readonly Func<Guid, IProtectedAggregateCodec> _protector;

    [SupportedOSPlatform("windows")]
    public BranchTransferAttemptStore(IApplicationPaths paths)
        : this(WindowsDirectory(paths), id => new TransferDpapi(id))
    {
    }

    private static string WindowsDirectory(IApplicationPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Transfer storage requires Windows DPAPI.");
        return paths.LicensingDirectory;
    }

    // Explicit authenticated-ciphertext seam for disposable tests. No plaintext fallback.
    internal BranchTransferAttemptStore(string trustedLicensingDirectory, Func<Guid, IProtectedAggregateCodec> protector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trustedLicensingDirectory);
        ArgumentNullException.ThrowIfNull(protector);
        var directory = OrdinaryDirectory(Path.GetFullPath(trustedLicensingDirectory));
        _root = Path.Combine(directory, "branch-transfer-intents.v1");
        Directory.CreateDirectory(_root);
        OrdinaryDirectory(_root);
        _protector = protector;
    }

    internal IEnumerable<Guid> Discover()
    {
        OrdinaryDirectory(_root);
        // All directory names come from local intent IDs, never from a server
        // or path text supplied by the user. Skip unrelated filenames.
        foreach (var path in Directory.EnumerateDirectories(_root))
            if (Guid.TryParseExact(Path.GetFileName(path), "N", out var id) && id != Guid.Empty)
                yield return id;
    }

    internal Stored? Read(Guid id)
    {
        var aggregate = Open(id, create: false);
        var snapshot = aggregate?.Read();
        if (snapshot is null) return null;
        try
        {
            var intent = JsonSerializer.Deserialize<TransferIntent>(snapshot.Plaintext);
            if (intent is null || intent.Version != 1 || intent.IntentId != id || intent.Scope is null ||
                intent.Command is null || intent.ActionKey != BranchTransferAttemptCoordinator.ActionKey(id) ||
                (intent.Result is not null && !BranchTransferAttemptCoordinator.ValidResult(intent.Command, intent.Result)))
                throw new CryptographicException("The protected transfer intent is invalid.");
            return new Stored(intent, snapshot.EnvelopeSha256);
        }
        catch (JsonException error) { throw new CryptographicException("The protected transfer intent is invalid.", error); }
        finally { CryptographicOperations.ZeroMemory(snapshot.Plaintext); }
    }

    internal void Create(TransferIntent intent) => Write(intent, null);

    internal void Complete(Stored previous, DesktopBranchTransferStatus result) =>
        Write(previous.Intent with { Result = result }, previous.Digest);

    private void Write(TransferIntent intent, string? expected)
    {
        var aggregate = Open(intent.IntentId, create: expected is null) ??
            throw new IOException("The original transfer intent is no longer available.");
        var body = JsonSerializer.SerializeToUtf8Bytes(intent);
        try
        {
            if (expected is null) aggregate.Initialize(body);
            else aggregate.ReplaceExpected(expected, body);
        }
        finally { CryptographicOperations.ZeroMemory(body); }
    }

    private DetachedProtectedAggregateStore? Open(Guid id, bool create)
    {
        if (id == Guid.Empty) throw new ArgumentException("A nonempty durable transfer intent ID is required.", nameof(id));
        OrdinaryDirectory(_root);
        var path = Path.Combine(_root, id.ToString("N"));
        if (create) Directory.CreateDirectory(path);
        else if (!Directory.Exists(path))
        {
            if (Directory.EnumerateFileSystemEntries(_root).Any(entry => string.Equals(entry, path, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("The protected transfer intent cannot be read.");
            return null;
        }

        return new DetachedProtectedAggregateStore(OrdinaryDirectory(path), _protector(id));
    }

    private static string OrdinaryDirectory(string path)
    {
        var flags = File.GetAttributes(path);
        if ((flags & FileAttributes.Directory) == 0 || (flags & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Transfer intents require an ordinary trusted licensing directory.");
        return path;
    }

    internal sealed record Stored(TransferIntent Intent, string Digest);

    [SupportedOSPlatform("windows")]
    private sealed class TransferDpapi(Guid id) : IProtectedAggregateCodec
    {
        private readonly byte[] _entropy = Encoding.UTF8.GetBytes("Darmaltoon.Branch.Transfer.Intent.v1." + id.ToString("N"));

        public byte[] Protect(ReadOnlySpan<byte> plaintext)
        {
            var buffer = plaintext.ToArray();
            try { return ProtectedData.Protect(buffer, _entropy, DataProtectionScope.CurrentUser); }
            finally { CryptographicOperations.ZeroMemory(buffer); }
        }

        public byte[] Unprotect(ReadOnlySpan<byte> envelope) =>
            ProtectedData.Unprotect(envelope.ToArray(), _entropy, DataProtectionScope.CurrentUser);
    }
}

internal sealed record TransferScope(string TenantId, string UserId, string ActivationId, string DeviceId,
    string BranchId, string ScopeRevision);

internal sealed record TransferIntent(int Version, Guid IntentId, string ActionKey, TransferScope Scope,
    BranchTransferCommand Command, DesktopBranchTransferStatus? Result);
