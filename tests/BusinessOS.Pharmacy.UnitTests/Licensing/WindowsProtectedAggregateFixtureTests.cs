using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using BusinessOS.Pharmacy.Licensing;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class WindowsProtectedAggregateFixtureTests
{
    private const string StateName = "licensing-v2-aggregate.rehearsal.bin";

    [WindowsFact]
    public void DetachedFixtureRoundTripsAndReplacesWithActualWindowsDpapi()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The fixture requires the Windows runner.");
        }

        var directory = Directory.CreateTempSubdirectory("darmaltoon-windows-dpapi-");
        try
        {
            var codec = new WindowsFixtureCodec();
            var first = new DetachedProtectedAggregateStore(directory.FullName, codec);
            var second = new DetachedProtectedAggregateStore(directory.FullName, codec);
            var original = Encoding.UTF8.GetBytes("synthetic original activation evidence");
            var replacement = Encoding.UTF8.GetBytes("synthetic signed recovery evidence");
            var digest = first.Initialize(original);

            var path = Path.Combine(directory.FullName, StateName);
            var encrypted = File.ReadAllBytes(path);
            Assert.DoesNotContain(Encoding.UTF8.GetString(original), Encoding.UTF8.GetString(encrypted), StringComparison.Ordinal);
            Assert.Equal(original, Assert.IsType<ProtectedAggregateSnapshot>(second.Read()).Plaintext);
            var updatedDigest = second.ReplaceExpected(digest, replacement);
            Assert.Throws<ProtectedAggregateConflictException>(() => first.ReplaceExpected(digest, original));
            var current = Assert.IsType<ProtectedAggregateSnapshot>(first.Read());
            Assert.Equal(updatedDigest, current.EnvelopeSha256);
            Assert.Equal(replacement, current.Plaintext);

            // Corrupt only the temporary test fixture. An exact bytes digest
            // is not enough to authorize replacement after DPAPI rejects it.
            var corrupted = File.ReadAllBytes(path);
            corrupted[^1] ^= 1;
            File.WriteAllBytes(path, corrupted);
            var tamperedDigest = Convert.ToHexStringLower(SHA256.HashData(corrupted));
            Assert.ThrowsAny<CryptographicException>(() => first.ReplaceExpected(tamperedDigest, original));
            Assert.Equal(corrupted, File.ReadAllBytes(path));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [WindowsFact]
    public async Task ASeparateWindowsProcessCanHoldTheExclusiveLock()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The fixture requires the Windows runner.");
        }

        var directory = Directory.CreateTempSubdirectory("darmaltoon-windows-file-lock-");
        try
        {
            var store = new DetachedProtectedAggregateStore(directory.FullName, new WindowsFixtureCodec());
            var digest = store.Initialize(new byte[] { 1 });
            var state = Path.Combine(directory.FullName, StateName);
            var previous = File.ReadAllBytes(state);
            var start = new ProcessStartInfo("pwsh")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            };
            start.ArgumentList.Add("-NoLogo");
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-Command");
            start.ArgumentList.Add("""
                $ErrorActionPreference = 'Stop'
                $file = [IO.File]::Open($env:DARMALTOON_TEMP_REHEARSAL_LOCK, 'Open', 'ReadWrite', 'None')
                try {
                    [Console]::WriteLine('held')
                    $null = [Console]::ReadLine()
                } finally {
                    $file.Dispose()
                }
                """);
            start.Environment["DARMALTOON_TEMP_REHEARSAL_LOCK"] = state + ".lock";
            using var child = Process.Start(start) ?? throw new InvalidOperationException("The Windows lock-holder fixture did not start.");
            try
            {
                Assert.Equal("held", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)));
                Assert.ThrowsAny<IOException>(() => store.ReplaceExpected(digest, new byte[] { 2 }));
                Assert.Equal(previous, File.ReadAllBytes(state));
                await child.StandardInput.WriteLineAsync("release");
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal(0, child.ExitCode);
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }

            _ = store.ReplaceExpected(digest, new byte[] { 2 });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [SupportedOSPlatform("windows")]
    private sealed class WindowsFixtureCodec : IProtectedAggregateCodec
    {
        public byte[] Protect(ReadOnlySpan<byte> plaintext)
        {
            var copy = plaintext.ToArray();
            try
            {
                return ProtectedData.Protect(copy, optionalEntropy: null, DataProtectionScope.LocalMachine);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(copy);
            }
        }

        public byte[] Unprotect(ReadOnlySpan<byte> envelope) =>
            ProtectedData.Unprotect(envelope.ToArray(), optionalEntropy: null, DataProtectionScope.LocalMachine);
    }

    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows())
            {
                Skip = "Exercises the Windows DPAPI and Windows file-sharing APIs.";
            }
        }
    }
}
