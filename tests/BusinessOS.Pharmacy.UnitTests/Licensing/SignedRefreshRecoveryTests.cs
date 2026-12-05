using System.Security.Cryptography;
using System.Text.Json;
using BusinessOS.Pharmacy.Licensing;
using Microsoft.Extensions.Options;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class SignedRefreshRecoveryTests
{
    [Fact]
    public void PhpVectorRequiresTheExactRecordedDenialAndNewerReplacement()
    {
        var fixture = new Fixture();
        var evidence = fixture.Verifier.Verify(fixture.Recovery, fixture.Replacement, fixture.Cached, fixture.Denial, fixture.Device, fixture.Now);

        Assert.Equal(8, evidence.DenialRevision);
        Assert.Equal(9, evidence.AuthorityRevision);
        Assert.Equal(3, evidence.ReplacementEntitlement.LicenseVersion);
        Assert.Equal(fixture.Device, evidence.ReplacementEntitlement.DeviceId);
        Assert.True(fixture.Now > fixture.Denial.FirstVerifiedAt.AddMinutes(15));

        Assert.Throws<CryptographicException>(() =>
            fixture.Verifier.Verify("HTTP 200", fixture.Replacement, fixture.Cached, fixture.Denial, fixture.Device, fixture.Now));
        Assert.Throws<CryptographicException>(() =>
            fixture.Verifier.Verify(fixture.Denial.SignedToken, fixture.Replacement, fixture.Cached, fixture.Denial, fixture.Device, fixture.Now));
        Assert.Throws<CryptographicException>(() =>
            fixture.Verifier.Verify(fixture.Recovery, fixture.Cached.LeaseToken, fixture.Cached, fixture.Denial, fixture.Device, fixture.Now));
        Assert.Throws<CryptographicException>(() =>
            fixture.Verifier.Verify(fixture.Recovery, fixture.Replacement, fixture.Cached, fixture.Denial, "other-installation", fixture.Now));
        Assert.Throws<CryptographicException>(() =>
            fixture.Verifier.Verify(fixture.Recovery, fixture.Replacement, fixture.Cached, fixture.Denial, fixture.Device, evidence.ExpiresAt));
        Assert.Throws<CryptographicException>(() =>
            fixture.Verifier.Verify(fixture.Recovery, fixture.Replacement, fixture.Cached,
                fixture.Denial with { SignedToken = fixture.Denial.SignedToken + ".different" }, fixture.Device, fixture.Now));
        Assert.Throws<CryptographicException>(() =>
            fixture.Verifier.Verify(fixture.Recovery, fixture.Replacement, fixture.Cached,
                fixture.Denial with { LastTrustedCheckAt = fixture.Now.AddSeconds(1) }, fixture.Device, fixture.Now));
    }

    [Fact]
    public void DetachedStoreCommitsOnlyAValidatedTransitionAndRejectsReplayAgainstNewerState()
    {
        var fixture = new Fixture();
        var path = Directory.CreateTempSubdirectory("darmaltoon-recovery-");
        using var codec = new FixtureCodec();
        var store = new DetachedProtectedAggregateStore(path.FullName, codec);
        try
        {
            _ = store.Initialize(JsonSerializer.SerializeToUtf8Bytes(
                new Aggregate(fixture.Cached.LeaseToken, fixture.Denial, 8)));
            var pending = Assert.IsType<ProtectedAggregateSnapshot>(store.Read());
            Assert.Throws<CryptographicException>(() => Apply(store, pending, fixture, "HTTP 200", fixture.Replacement));
            Assert.Throws<CryptographicException>(() => Apply(store, pending, fixture, fixture.Recovery, fixture.Cached.LeaseToken));
            Assert.Equal(pending.EnvelopeSha256, Assert.IsType<ProtectedAggregateSnapshot>(store.Read()).EnvelopeSha256);

            var digest = Apply(store, pending, fixture, fixture.Recovery, fixture.Replacement);
            var committed = Assert.IsType<ProtectedAggregateSnapshot>(store.Read());
            var state = JsonSerializer.Deserialize<Aggregate>(committed.Plaintext);
            Assert.NotNull(state);
            Assert.Equal(digest, committed.EnvelopeSha256);
            Assert.Equal(fixture.Replacement, state.Lease);
            Assert.Equal(9, state.AuthorityRevision);
            Assert.Null(state.Denial);

            // An old caller may hold a valid, still-fresh proof from before
            // recovery. Its exact prior envelope is no longer current.
            Assert.Throws<ProtectedAggregateConflictException>(() =>
                Apply(store, pending, fixture, fixture.Recovery, fixture.Replacement));
            Assert.Throws<CryptographicException>(() =>
                Apply(store, committed, fixture, fixture.Recovery, fixture.Replacement));
            Assert.Equal(digest, Assert.IsType<ProtectedAggregateSnapshot>(store.Read()).EnvelopeSha256);
        }
        finally
        {
            path.Delete(recursive: true);
        }
    }

    // Fixture-only composition; no application registration or recovery writer.
    private static string Apply(
        DetachedProtectedAggregateStore store,
        ProtectedAggregateSnapshot snapshot,
        Fixture fixture,
        string proof,
        string replacement)
    {
        var state = JsonSerializer.Deserialize<Aggregate>(snapshot.Plaintext)
            ?? throw new CryptographicException("Missing synthetic aggregate.");
        if (state.Denial is null)
        {
            throw new CryptographicException("A recorded denial is required for recovery.");
        }

        var cached = fixture.Cached with { LeaseToken = state.Lease };
        var recovery = fixture.Verifier.Verify(proof, replacement, cached, state.Denial, fixture.Device, fixture.Now);
        if (state.AuthorityRevision != recovery.DenialRevision || state.AuthorityRevision >= recovery.AuthorityRevision)
        {
            throw new CryptographicException("A newer authority revision is required.");
        }

        return store.ReplaceExpected(snapshot.EnvelopeSha256, JsonSerializer.SerializeToUtf8Bytes(
            new Aggregate(replacement, null, recovery.AuthorityRevision)));
    }

    private sealed record Aggregate(string Lease, PersistedRefreshDenial? Denial, long AuthorityRevision);

    private sealed class Fixture
    {
        public Fixture()
        {
            var fixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "desktop-refresh-recovery.v1.json");
            using var document = JsonDocument.Parse(File.ReadAllText(fixturePath));
            var vector = document.RootElement;
            Now = DateTimeOffset.FromUnixTimeSeconds(vector.GetProperty("now").GetInt64());
            var first = DateTimeOffset.FromUnixTimeSeconds(vector.GetProperty("first_verified_at").GetInt64());
            Device = vector.GetProperty("denied_lease_claims").GetProperty("device_id").GetString()!;
            string denied = vector.GetProperty("denied_lease").GetString()!;
            Replacement = vector.GetProperty("replacement_lease").GetString()!;
            Recovery = vector.GetProperty("recovery").GetString()!;
            var options = Options.Create(new LicenseApiOptions
            {
                SigningPublicKey = vector.GetProperty("public_key").GetString()!,
            });
            var leaseVerifier = new SignedLeaseVerifier(options);
            var deniedState = leaseVerifier.Verify(denied);
            Cached = new ActivationState(denied, Device, deniedState.IssuedAt, deniedState.IssuedAt, deniedState);
            var denialVerifier = new SignedRefreshDenialVerifier(options, leaseVerifier);
            Denial = new PersistedRefreshDenialPolicy(denialVerifier).Observe(
                vector.GetProperty("denial").GetString()!, Cached, Device, first);
            Verifier = new SignedRefreshRecoveryVerifier(options, leaseVerifier, denialVerifier);
        }

        public DateTimeOffset Now { get; }
        public string Device { get; }
        public string Replacement { get; }
        public string Recovery { get; }
        public ActivationState Cached { get; }
        public PersistedRefreshDenial Denial { get; }
        public SignedRefreshRecoveryVerifier Verifier { get; }
    }

    private sealed class FixtureCodec : IProtectedAggregateCodec, IDisposable
    {
        private readonly AesGcm cipher = new(RandomNumberGenerator.GetBytes(32), tagSizeInBytes: 16);

        public byte[] Protect(ReadOnlySpan<byte> plaintext)
        {
            var envelope = new byte[28 + plaintext.Length];
            RandomNumberGenerator.Fill(envelope.AsSpan(0, 12));
            cipher.Encrypt(envelope.AsSpan(0, 12), plaintext, envelope.AsSpan(28), envelope.AsSpan(12, 16));
            return envelope;
        }

        public byte[] Unprotect(ReadOnlySpan<byte> envelope)
        {
            var plaintext = new byte[envelope.Length - 28];
            cipher.Decrypt(envelope[..12], envelope[28..], envelope.Slice(12, 16), plaintext);
            return plaintext;
        }

        public void Dispose() => cipher.Dispose();
    }
}
