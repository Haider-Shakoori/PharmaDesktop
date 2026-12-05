using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using BusinessOS.Pharmacy.Licensing;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class DetachedProtectedAggregateStoreTests
{
    private const string StateName = "licensing-v2-aggregate.rehearsal.bin";

    [Fact]
    public void WritesOnlyProtectedBytesAndRejectsStaleReplayWithoutChangingNewState()
    {
        using var fixture = new TempFixture();
        using var codec = new TestCodec();
        var firstWriter = fixture.Store(codec);
        var secondWriter = fixture.Store(codec);
        var first = Encoding.UTF8.GetBytes("a previously verified signed-denial aggregate");
        var second = Encoding.UTF8.GetBytes("a replacement aggregate");
        Assert.Null(firstWriter.Read());

        var initialDigest = firstWriter.Initialize(first);
        var stored = File.ReadAllBytes(fixture.StatePath);
        Assert.DoesNotContain(Encoding.UTF8.GetString(first), Encoding.UTF8.GetString(stored), StringComparison.Ordinal);
        Assert.Equal(initialDigest, Convert.ToHexStringLower(SHA256.HashData(stored)));
        var snapshot = Assert.IsType<ProtectedAggregateSnapshot>(secondWriter.Read());
        Assert.Equal(first, snapshot.Plaintext);

        var finalDigest = secondWriter.ReplaceExpected(snapshot.EnvelopeSha256, second);
        var finalBytes = File.ReadAllBytes(fixture.StatePath);
        Assert.NotEqual(initialDigest, finalDigest);
        Assert.Throws<ProtectedAggregateConflictException>(() => firstWriter.ReplaceExpected(initialDigest, first));
        Assert.Throws<ProtectedAggregateConflictException>(() => firstWriter.Initialize(first));
        Assert.Equal(finalBytes, File.ReadAllBytes(fixture.StatePath));
        Assert.Equal(second, Assert.IsType<ProtectedAggregateSnapshot>(firstWriter.Read()).Plaintext);
        Assert.Empty(Directory.EnumerateFiles(fixture.DirectoryPath, "*.tmp"));
    }

    [Fact]
    public void ExpectedButMissingAggregateIsNeverInitialized()
    {
        using var fixture = new TempFixture();
        using var codec = new TestCodec();
        var store = fixture.Store(codec);

        Assert.Throws<ProtectedAggregateConflictException>(() => store.ReplaceExpected(new string('0', 64), new byte[] { 1 }));
        Assert.Null(store.Read());
        Assert.False(File.Exists(fixture.StatePath));
    }

    [Fact]
    public void ExactDigestOfCorruptEnvelopeDoesNotAuthorizeReplacingIt()
    {
        using var fixture = new TempFixture();
        using var codec = new TestCodec();
        var store = fixture.Store(codec);
        _ = store.Initialize(new byte[] { 1 });
        var corrupted = File.ReadAllBytes(fixture.StatePath);
        corrupted[^1] ^= 1;
        File.WriteAllBytes(fixture.StatePath, corrupted);
        var suppliedDigest = Convert.ToHexStringLower(SHA256.HashData(corrupted));

        Assert.ThrowsAny<CryptographicException>(() => store.Read());
        Assert.ThrowsAny<CryptographicException>(() => store.ReplaceExpected(suppliedDigest, new byte[] { 2 }));
        Assert.Equal(corrupted, File.ReadAllBytes(fixture.StatePath));
    }

    [Fact]
    public void ASecondHandleCannotReadOrWriteWhileTheSameDirectoryLockIsHeld()
    {
        using var fixture = new TempFixture();
        using var codec = new TestCodec();
        var first = fixture.Store(codec);
        var second = fixture.Store(codec);
        var digest = first.Initialize(new byte[] { 1 });
        var previousBytes = File.ReadAllBytes(fixture.StatePath);

        using (new FileStream(fixture.StatePath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => second.Read());
            Assert.ThrowsAny<IOException>(() => second.ReplaceExpected(digest, new byte[] { 2 }));
            Assert.Equal(previousBytes, File.ReadAllBytes(fixture.StatePath));
        }

        _ = second.ReplaceExpected(digest, new byte[] { 2 });
        Assert.Equal(new byte[] { 2 }, Assert.IsType<ProtectedAggregateSnapshot>(first.Read()).Plaintext);
    }

    [Fact]
    public async Task ASeparateLinuxProcessCanHoldTheOperatingSystemLock()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var fixture = new TempFixture();
        using var codec = new TestCodec();
        var store = fixture.Store(codec);
        var digest = store.Initialize(new byte[] { 1 });
        var previousBytes = File.ReadAllBytes(fixture.StatePath);
        var start = new ProcessStartInfo("/usr/bin/flock")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add("--exclusive");
        start.ArgumentList.Add(fixture.StatePath + ".lock");
        start.ArgumentList.Add("/bin/sh");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("printf 'held\\n'; read -r release");
        using var child = Process.Start(start) ?? throw new InvalidOperationException("The synthetic lock holder did not start.");
        try
        {
            var marker = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("held", marker);
            Assert.ThrowsAny<IOException>(() => store.ReplaceExpected(digest, new byte[] { 2 }));
            Assert.Equal(previousBytes, File.ReadAllBytes(fixture.StatePath));
            await child.StandardInput.WriteLineAsync("release");
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, child.ExitCode);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }
        }

        _ = store.ReplaceExpected(digest, new byte[] { 2 });
    }

    [Fact]
    public void CodecFailureAndUnreadableEntryDoNotOverwriteState()
    {
        using var fixture = new TempFixture();
        using var codec = new TestCodec();
        var store = fixture.Store(codec);
        var digest = store.Initialize(new byte[] { 1 });
        var previousBytes = File.ReadAllBytes(fixture.StatePath);
        var failing = fixture.Store(new FailingProtection(codec));

        Assert.Throws<CryptographicException>(() => failing.ReplaceExpected(digest, new byte[] { 2 }));
        Assert.Equal(previousBytes, File.ReadAllBytes(fixture.StatePath));
        Assert.Empty(Directory.EnumerateFiles(fixture.DirectoryPath, "*.tmp"));

        using var unreadable = new TempFixture();
        Directory.CreateDirectory(unreadable.StatePath);
        Assert.ThrowsAny<IOException>(() => unreadable.Store(codec).Initialize(new byte[] { 1 }));
        Assert.True(Directory.Exists(unreadable.StatePath));
    }

    [Fact]
    public void AnAccidentalPlaintextCodecCannotWriteAnEnvelope()
    {
        using var fixture = new TempFixture();
        var store = fixture.Store(new EchoCodec());

        Assert.Throws<CryptographicException>(() => store.Initialize(new byte[] { 1 }));
        Assert.False(File.Exists(fixture.StatePath));
    }

    private sealed class TempFixture : IDisposable
    {
        public string DirectoryPath { get; } = Directory.CreateTempSubdirectory("darmaltoon-aggregate-").FullName;
        public string StatePath => Path.Combine(DirectoryPath, StateName);

        public DetachedProtectedAggregateStore Store(IProtectedAggregateCodec codec) => new(DirectoryPath, codec);

        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }

    private sealed class TestCodec : IProtectedAggregateCodec, IDisposable
    {
        private readonly AesGcm cipher = new(RandomNumberGenerator.GetBytes(32), tagSizeInBytes: 16);

        public byte[] Protect(ReadOnlySpan<byte> plaintext)
        {
            var result = new byte[28 + plaintext.Length];
            RandomNumberGenerator.Fill(result.AsSpan(0, 12));
            cipher.Encrypt(result.AsSpan(0, 12), plaintext, result.AsSpan(28), result.AsSpan(12, 16));
            return result;
        }

        public byte[] Unprotect(ReadOnlySpan<byte> envelope)
        {
            if (envelope.Length < 29)
            {
                throw new CryptographicException("Fixture envelope is truncated.");
            }

            var plaintext = new byte[envelope.Length - 28];
            cipher.Decrypt(envelope[..12], envelope[28..], envelope.Slice(12, 16), plaintext);
            return plaintext;
        }

        public void Dispose() => cipher.Dispose();
    }

    private sealed class FailingProtection(TestCodec source) : IProtectedAggregateCodec
    {
        public byte[] Protect(ReadOnlySpan<byte> plaintext) => throw new CryptographicException("Synthetic encryption failure.");
        public byte[] Unprotect(ReadOnlySpan<byte> envelope) => source.Unprotect(envelope);
    }

    private sealed class EchoCodec : IProtectedAggregateCodec
    {
        public byte[] Protect(ReadOnlySpan<byte> plaintext) => plaintext.ToArray();
        public byte[] Unprotect(ReadOnlySpan<byte> envelope) => envelope.ToArray();
    }
}
