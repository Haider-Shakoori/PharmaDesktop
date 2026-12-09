using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Protected original online sales, separate from local pharmacy databases and legacy outboxes.
/// One unresolved operation per tenant/user/activation/branch; a scope revision change never rebinds it.</summary>
public sealed class ConnectedWindowsSaleStore
{
    private readonly string _root;
    private readonly Func<string, IProtectedAggregateCodec> _codec;

    [SupportedOSPlatform("windows")]
    public ConnectedWindowsSaleStore(IApplicationPaths paths)
        : this(paths.LicensingDirectory, identity => new SaleDpapi(identity)) {}

    // Explicit authenticated codec for disposable tests. Never a plaintext fallback.
    public ConnectedWindowsSaleStore(string trustedDirectory, Func<string, IProtectedAggregateCodec> codec)
    {
        ArgumentNullException.ThrowIfNull(codec);
        _root = Path.Combine(OrdinaryDirectory(Path.GetFullPath(trustedDirectory)), "connected-sale-intents.v1");
        Directory.CreateDirectory(_root);
        OrdinaryDirectory(_root);
        _codec = codec;
    }

    public ConnectedSaleIntent? Read(BranchSyncScope scope) => ReadStored(scope)?.Intent;

    public ConnectedSaleIntent Retain(BranchSyncScope scope, CloudSyncOutboxItem original)
    {
        DemandOriginal(scope, original);
        var previous = ReadStored(scope);
        if (previous is not null)
        {
            if (previous.Intent.Original.IdempotencyKey == original.IdempotencyKey)
            {
                if (previous.Intent.Original != original || previous.Intent.ScopeRevision != scope.Revision)
                    throw new InvalidOperationException("The original sale cannot be changed or rebound.");
                return previous.Intent;
            }
            if (previous.Intent.ServerId is null)
                throw new InvalidOperationException("Resolve the original pending sale before starting another.");
        }

        var next = new ConnectedSaleIntent(1, scope.TenantId, scope.UserId, scope.ActivationId,
            scope.BranchId, scope.Revision, original, null);
        Write(scope, next, previous?.Digest);
        return next;
    }

    public void Accept(BranchSyncScope scope, CloudSyncOutboxItem original, ConnectedSaleAcceptance reply)
    {
        DemandOriginal(scope, original);
        var previous = ReadStored(scope) ?? throw new InvalidOperationException("No original sale was retained.");
        if (previous.Intent.ScopeRevision != scope.Revision || previous.Intent.Original != original ||
            reply.IdempotencyKey != original.IdempotencyKey || reply.Status != "accepted" || reply.Retryable ||
            reply.RequiresReconciliation || string.IsNullOrWhiteSpace(reply.ServerId))
            throw new InvalidOperationException("The acknowledgement cannot resolve the original sale.");
        if (previous.Intent.ServerId is not null)
        {
            if (previous.Intent.ServerId != reply.ServerId)
                throw new InvalidOperationException("Conflicting acknowledgement for an accepted sale.");
            return;
        }
        Write(scope, previous.Intent with { ServerId = reply.ServerId }, previous.Digest);
    }

    private Stored? ReadStored(BranchSyncScope scope)
    {
        var snapshot = Open(scope).Read();
        if (snapshot is null) return null;
        try
        {
            var value = JsonSerializer.Deserialize<ConnectedSaleIntent>(snapshot.Plaintext);
            if (value is null || value.Version != 1 || value.TenantId != scope.TenantId ||
                value.UserId != scope.UserId || value.ActivationId != scope.ActivationId ||
                value.BranchId != scope.BranchId || value.Original is null ||
                (value.ServerId is not null && string.IsNullOrWhiteSpace(value.ServerId)))
                throw new CryptographicException("Invalid protected connected sale identity.");
            BranchSyncScope.RequireRevision(value.ScopeRevision);
            // A formerly assigned location may be absent now. Keep the original
            // discoverable, but do not allow retention or acceptance under new authority.
            if (value.Original.TenantId != scope.TenantId || value.Original.ActorUserId != scope.UserId ||
                value.Original.EventType != "sale.completed")
                throw new CryptographicException("Invalid protected connected sale original.");
            return new Stored(value, snapshot.EnvelopeSha256);
        }
        finally { CryptographicOperations.ZeroMemory(snapshot.Plaintext); }
    }

    private void Write(BranchSyncScope scope, ConnectedSaleIntent intent, string? expected)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(intent);
        try
        {
            var store = Open(scope);
            if (expected is null) store.Initialize(bytes);
            else store.ReplaceExpected(expected, bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private DetachedProtectedAggregateStore Open(BranchSyncScope scope)
    {
        OrdinaryDirectory(_root);
        var identity = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { scope.TenantId, scope.UserId, scope.ActivationId, scope.BranchId })));
        var path = Path.Combine(_root, identity);
        Directory.CreateDirectory(path);
        return new DetachedProtectedAggregateStore(OrdinaryDirectory(path), _codec(identity));
    }

    private static void DemandOriginal(BranchSyncScope scope, CloudSyncOutboxItem item)
    {
        if (scope.AccessStamp == Guid.Empty || !scope.CanPostSales || item.TenantId != scope.TenantId ||
            item.ActorUserId != scope.UserId || item.EventType != "sale.completed" ||
            string.IsNullOrWhiteSpace(item.IdempotencyKey) || item.IdempotencyKey.Length > 191 ||
            item.PayloadJson.Length > 48 * 1024)
            throw new InvalidOperationException("The original sale is outside current connected authority.");
        using var json = JsonDocument.Parse(item.PayloadJson);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            root.EnumerateObject().Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != root.EnumerateObject().Count() ||
            root.GetProperty("idempotency_key").GetString() != item.IdempotencyKey ||
            !scope.IncludesLocation(root.GetProperty("stock_location_id").GetString() ?? "") ||
            root.TryGetProperty("walk_in_adjustment_v1", out _))
            throw new InvalidOperationException("The original sale is outside current connected authority.");
    }

    private static string OrdinaryDirectory(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Connected sale intents require an ordinary trusted directory.");
        return path;
    }

    private sealed record Stored(ConnectedSaleIntent Intent, string Digest);

    [SupportedOSPlatform("windows")]
    private sealed class SaleDpapi(string identity) : IProtectedAggregateCodec
    {
        private readonly byte[] _entropy = Encoding.UTF8.GetBytes("Darmaltoon.Connected.Sale.v1." + identity);
        public byte[] Protect(ReadOnlySpan<byte> plaintext)
        {
            var bytes = plaintext.ToArray();
            try { return ProtectedData.Protect(bytes, _entropy, DataProtectionScope.CurrentUser); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        public byte[] Unprotect(ReadOnlySpan<byte> envelope) =>
            ProtectedData.Unprotect(envelope.ToArray(), _entropy, DataProtectionScope.CurrentUser);
    }
}

public sealed record ConnectedSaleIntent(int Version, string TenantId, string UserId, string ActivationId,
    string BranchId, string ScopeRevision, CloudSyncOutboxItem Original, string? ServerId);

// Transport-independent acceptance evidence. The sync layer validates the actual server reply.
public sealed record ConnectedSaleAcceptance(string IdempotencyKey, string Status, bool Retryable, string? ServerId, bool RequiresReconciliation = false);
