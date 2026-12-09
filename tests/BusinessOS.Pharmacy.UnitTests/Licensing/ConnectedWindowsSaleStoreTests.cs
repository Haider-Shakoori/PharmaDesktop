using System.Security.Cryptography;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Licensing;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class ConnectedWindowsSaleStoreTests
{
    [Fact]
    public void Retained_sale_survives_restart_and_cannot_be_rebound_or_overwritten()
    {
        var directory = Directory.CreateTempSubdirectory("connected-sale-").FullName;
        using var codec = new Codec();
        try
        {
            var first = new ConnectedWindowsSaleStore(directory, _ => codec);
            var scope = Scope();
            var original = Sale("key-a");
            first.Retain(scope, original);
            var reopened = new ConnectedWindowsSaleStore(directory, _ => codec);
            Assert.Equal(original, reopened.Read(scope)!.Original);
            Assert.Throws<InvalidOperationException>(() => reopened.Retain(scope, Sale("key-b")));
            Assert.Throws<InvalidOperationException>(() => reopened.Retain(scope, original with { PayloadJson = original.PayloadJson.Replace("stock-a", "stock-b") }));
            var changed = Scope(new string('b', 64));
            Assert.Equal(original, reopened.Read(changed)!.Original);
            Assert.Throws<InvalidOperationException>(() => reopened.Retain(changed, original));
            Assert.Null(reopened.Read(Scope(user: "8")));
            var accepted = new CloudSyncPushAcknowledgement(original.IdempotencyKey, "accepted", null, null, false, "sale-a", null);
            Assert.Throws<InvalidOperationException>(() => reopened.Accept(scope, original, accepted with { IdempotencyKey = "wrong" }));
            Assert.Throws<InvalidOperationException>(() => reopened.Accept(scope, original, accepted with { RequiresReconciliation = true }));
            Assert.Null(reopened.Read(scope)!.ServerId);
            reopened.Accept(scope, original, accepted);
            Assert.Equal("sale-a", first.Read(scope)!.ServerId);
            Assert.Equal("sale-a", reopened.Retain(scope, original).ServerId);
            reopened.Retain(scope, Sale("key-b"));
            Assert.Null(first.Read(scope)!.ServerId);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static BranchSyncScope Scope(string? revision = null, string user = "7") =>
        new("tenant-a", user, "activation-a", "branch-a", revision ?? new string('a', 64), ["stock-a"], true, Guid.NewGuid());

    private static CloudSyncOutboxItem Sale(string key) => new(key, "tenant-a", "7", "sale.completed", key,
        System.Text.Json.JsonSerializer.Serialize(new { idempotency_key = key, stock_location_id = "stock-a" }), 0, DateTimeOffset.UtcNow);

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
