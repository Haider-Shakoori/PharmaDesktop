using System.Security.Cryptography;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Licensing;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class ConnectedWindowsAdjustmentStoreTests
{
    [Fact]
    public void Retained_adjustment_survives_restart_and_cannot_be_rebound_or_overwritten()
    {
        var directory = Directory.CreateTempSubdirectory("connected-adjustment-").FullName;
        using var codec = new Codec();
        try
        {
            var first = new ConnectedWindowsAdjustmentStore(directory, _ => codec);
            var scope = Scope();
            var original = Adjustment("11111111-1111-4111-8111-111111111111");
            Assert.Throws<InvalidOperationException>(() => first.Retain(scope, original with { PayloadJson = original.PayloadJson.Replace("journal_instance_id", "database_instance_id") }));
            first.Retain(scope, original);
            var reopened = new ConnectedWindowsAdjustmentStore(directory, _ => codec);
            Assert.Equal(original, reopened.Read(scope)!.Original);
            Assert.Throws<InvalidOperationException>(() => reopened.Retain(scope, Adjustment("22222222-2222-4222-8222-222222222222")));
            Assert.Throws<InvalidOperationException>(() => reopened.Retain(scope, original with { PayloadJson = original.PayloadJson.Replace("stock-a", "stock-b") }));
            var changed = Scope(new string('b', 64));
            Assert.Equal(original, reopened.Read(changed)!.Original);
            Assert.Throws<InvalidOperationException>(() => reopened.Retain(changed, original));
            Assert.Null(reopened.Read(Scope(user: "8")));
            var accepted = new ConnectedAdjustmentAcceptance(original.IdempotencyKey, "accepted", false, "adjustment-a");
            Assert.Throws<InvalidOperationException>(() => reopened.Accept(scope, original, accepted with { IdempotencyKey = "wrong" }));
            Assert.Throws<InvalidOperationException>(() => reopened.Accept(scope, original, accepted with { RequiresReconciliation = true }));
            Assert.Null(reopened.Read(scope)!.ServerId);
            reopened.Accept(scope, original, accepted);
            Assert.Equal("adjustment-a", first.Read(scope)!.ServerId);
            Assert.Equal("adjustment-a", reopened.Retain(scope, original).ServerId);
            reopened.Retain(scope, Adjustment("22222222-2222-4222-8222-222222222222"));
            Assert.Null(first.Read(scope)!.ServerId);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static BranchSyncScope Scope(string? revision = null, string user = "7") =>
        new("tenant-a", user, "activation-a", "branch-a", revision ?? new string('a', 64), ["stock-a"], true, Guid.NewGuid());

    private static CloudSyncOutboxItem Adjustment(string key) => new(key, "tenant-a", "7", "inventory.adjusted", $"connected-adjustment:{key}:posted",
        System.Text.Json.JsonSerializer.Serialize(new { idempotency_key = $"connected-adjustment:{key}:posted", protocol = "connected_online_adjustment_v1",
            stock_location_id = "stock-a", tenant_id = "tenant-a", actor_user_id = "7", branch_id = "branch-a", local_id = key,
            journal_instance_id = "33333333-3333-4333-8333-333333333333", scope_revision = new string('a', 64) }), 0, DateTimeOffset.UtcNow);

    private sealed class Codec : IProtectedAggregateCodec, IDisposable
    {
        private readonly AesGcm _cipher = new(RandomNumberGenerator.GetBytes(32), tagSizeInBytes: 16);
        public byte[] Protect(ReadOnlySpan<byte> plaintext)
        {
            var result = new byte[28 + plaintext.Length];
            RandomNumberGenerator.Fill(result.AsSpan(0, 12));
            _cipher.Encrypt(result.AsSpan(0, 12), plaintext, result.AsSpan(28), result.AsSpan(12, 16));
            return result;
        }

        public byte[] Unprotect(ReadOnlySpan<byte> envelope)
        {
            var result = new byte[envelope.Length - 28];
            _cipher.Decrypt(envelope[..12], envelope[28..], envelope.Slice(12, 16), result);
            return result;
        }

        public void Dispose() => _cipher.Dispose();
    }
}
