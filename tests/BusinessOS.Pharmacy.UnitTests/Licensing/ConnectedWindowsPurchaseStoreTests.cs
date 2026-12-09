using System.Security.Cryptography;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Licensing;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class ConnectedWindowsPurchaseStoreTests
{
    [Fact]
    public void Retained_purchase_survives_restart_and_cannot_be_rebound_or_overwritten()
    {
        var directory = Directory.CreateTempSubdirectory("connected-purchase-").FullName;
        using var codec = new Codec();
        try
        {
            var first = new ConnectedWindowsPurchaseStore(directory, _ => codec);
            var scope = Scope();
            var original = Purchase("11111111-1111-4111-8111-111111111111");
            first.Retain(scope, original);
            var reopened = new ConnectedWindowsPurchaseStore(directory, _ => codec);
            Assert.Equal(original, reopened.Read(scope)!.Original);
            Assert.Throws<InvalidOperationException>(() => reopened.Retain(scope, Purchase("22222222-2222-4222-8222-222222222222")));
            Assert.Throws<InvalidOperationException>(() => reopened.Retain(scope, original with { PayloadJson = original.PayloadJson.Replace("stock-a", "stock-b") }));
            var changed = Scope(new string('b', 64));
            Assert.Equal(original, reopened.Read(changed)!.Original);
            Assert.Throws<InvalidOperationException>(() => reopened.Retain(changed, original));
            Assert.Null(reopened.Read(Scope(user: "8")));
            var accepted = new ConnectedPurchaseAcceptance(original.IdempotencyKey, "accepted", false, "purchase-a");
            Assert.Throws<InvalidOperationException>(() => reopened.Accept(scope, original, accepted with { IdempotencyKey = "wrong" }));
            Assert.Throws<InvalidOperationException>(() => reopened.Accept(scope, original, accepted with { RequiresReconciliation = true }));
            Assert.Null(reopened.Read(scope)!.ServerId);
            reopened.Accept(scope, original, accepted);
            Assert.Equal("purchase-a", first.Read(scope)!.ServerId);
            Assert.Equal("purchase-a", reopened.Retain(scope, original).ServerId);
            reopened.Retain(scope, Purchase("22222222-2222-4222-8222-222222222222"));
            Assert.Null(first.Read(scope)!.ServerId);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static BranchSyncScope Scope(string? revision = null, string user = "7") =>
        new("tenant-a", user, "activation-a", "branch-a", revision ?? new string('a', 64), ["stock-a"], true, Guid.NewGuid());

    private static CloudSyncOutboxItem Purchase(string key) => new(key, "tenant-a", "7", "purchase.return.v1", key,
        System.Text.Json.JsonSerializer.Serialize(new { idempotency_key = key, location_id = "stock-a", actor_id = "7", scope_revision = new string('a', 64) }), 0, DateTimeOffset.UtcNow);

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
