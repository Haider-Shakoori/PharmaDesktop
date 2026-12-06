using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;

namespace BusinessOS.Pharmacy.Licensing;

// Supplied by the host while the selected branch, trusted time, and signed session are fenced.
// Access and activation tokens are used transiently for verification and are never serialized here.
public interface IBranchAdjustmentStagingWitnessSource
{
    (string SignedGrant, string ActivationLease, string AccessToken, DateTimeOffset TrustedNow)
        ReadCurrent(InventoryAdjustmentStagingBinding exact);
}

public sealed record VerifiedHistoricalBranchAdjustment(
    VerifiedInventoryAdjustmentStage Stage, VerifiedOfflineBranchGrant Grant);

// Windows CurrentUser protection for newly staged adjustments. Opt-in only.
// Historical proof never substitutes for a fresh live write grant.
public sealed class BranchAdjustmentStagingProtection(
    DesktopOfflineBranchGrantVerifier verifier,
    IBranchAdjustmentStagingWitnessSource source,
    IProtectedAggregateCodec codec) : IBranchInventoryAdjustmentStagingProtection
{
    private const int Limit = 65536;
    private readonly ConditionalWeakTable<VerifiedInventoryAdjustmentStage, string> _issued = new();

    [SupportedOSPlatform("windows")]
    public static BranchAdjustmentStagingProtection ForWindows(
        DesktopOfflineBranchGrantVerifier verifier, IBranchAdjustmentStagingWitnessSource source) =>
        new(verifier, source, new WindowsAdjustmentCodec());

    public VerifiedInventoryAdjustmentStage DemandCurrent(InventoryAdjustmentStagingBinding exact)
    {
        var witness = source.ReadCurrent(exact);
        var now = witness.TrustedNow.ToUniversalTime();
        var grant = verifier.Verify(witness.SignedGrant, witness.ActivationLease, witness.AccessToken, now);
        var stage = new VerifiedInventoryAdjustmentStage(exact, grant.Revision, now, grant.IssuedAt, grant.ExpiresAt);
        DemandBinding(stage, grant);
        _issued.Add(stage, witness.SignedGrant);
        return stage;
    }

    public byte[] Protect(VerifiedInventoryAdjustmentStage verified)
    {
        if (!_issued.TryGetValue(verified, out var signed) || !_issued.Remove(verified))
            throw Denied();
        var raw = JsonSerializer.SerializeToUtf8Bytes(new StagingRecord(1, verified, signed));
        try
        {
            if (raw.Length > Limit) throw Denied();
            var envelope = codec.Protect(raw);
            return envelope is { Length: > 0 and <= Limit } ? envelope : throw Denied();
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    public VerifiedHistoricalBranchAdjustment Unprotect(
        ReadOnlySpan<byte> envelope, InventoryAdjustmentStagingBinding expected)
    {
        if (envelope.Length is < 1 or > Limit) throw Denied();
        var raw = codec.Unprotect(envelope);
        try
        {
            if (raw.Length is < 1 or > Limit) throw Denied();
            var item = JsonSerializer.Deserialize<StagingRecord>(raw) ?? throw Denied();
            // Current access is checked separately. The original generation can differ after restart.
            if (item.Version != 1 || item.Stage is null || item.Stage.Binding is null ||
                (item.Stage.Binding with { AccessStamp = expected.AccessStamp }) != expected)
                throw Denied();
            var grant = verifier.VerifyStagedAdjustment(item.SignedGrant, item.Stage.TrustedStagedAt);
            DemandBinding(item.Stage, grant);
            return new(item.Stage, grant);
        }
        catch (Exception error) when (error is JsonException or FormatException or
            InvalidOperationException or KeyNotFoundException or OverflowException)
        {
            throw Denied();
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    private static void DemandBinding(VerifiedInventoryAdjustmentStage stage, VerifiedOfflineBranchGrant grant)
    {
        var b = stage.Binding;
        if (b.DatabaseInstanceId == Guid.Empty || b.AccessStamp == Guid.Empty ||
            b.TenantId != grant.TenantId || b.UserId != grant.UserId.ToString(CultureInfo.InvariantCulture) ||
            b.ActivationId != grant.ActivationId || b.DeviceId != grant.DeviceId ||
            stage.Revision != grant.Revision || stage.GrantIssuedAt != grant.IssuedAt || stage.GrantExpiresAt != grant.ExpiresAt ||
            stage.TrustedStagedAt.Offset != TimeSpan.Zero || stage.TrustedStagedAt < grant.IssuedAt ||
            stage.TrustedStagedAt >= grant.ExpiresAt || !grant.BranchIds.Contains(b.BranchId, StringComparer.Ordinal) ||
            !grant.LocationBranches.TryGetValue(b.StockLocationId, out var branch) || branch != b.BranchId ||
            !grant.Permissions.Contains("inventory.adjust", StringComparer.Ordinal) ||
            b.OriginalPayloadSha256 is not { Length: 64 } hash || hash.Any(c => c is not (>= '0' and <= '9' or >= 'A' and <= 'F')) ||
            string.IsNullOrWhiteSpace(b.LocalProductBatchId) || string.IsNullOrWhiteSpace(b.IdempotencyKey))
            throw Denied();
    }

    private static CryptographicException Denied() =>
        new("The original adjustment authorization could not be authenticated.");

    private sealed record StagingRecord(int Version, VerifiedInventoryAdjustmentStage Stage, string SignedGrant);

    [SupportedOSPlatform("windows")]
    private sealed class WindowsAdjustmentCodec : IProtectedAggregateCodec
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Darmaltoon.Desktop.AdjustmentStaging.V1");
        public byte[] Protect(ReadOnlySpan<byte> plaintext)
        {
            var copy = plaintext.ToArray();
            try { return ProtectedData.Protect(copy, Entropy, DataProtectionScope.CurrentUser); }
            finally { CryptographicOperations.ZeroMemory(copy); }
        }
        public byte[] Unprotect(ReadOnlySpan<byte> envelope) =>
            ProtectedData.Unprotect(envelope.ToArray(), Entropy, DataProtectionScope.CurrentUser);
    }
}
