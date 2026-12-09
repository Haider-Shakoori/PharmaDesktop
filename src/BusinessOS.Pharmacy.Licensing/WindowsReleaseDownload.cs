using System.Net;
using System.Net.Http;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Explicit signed installer preparation, not an installer launcher.
/// The caller must provide an ACL-protected application-private spool.
/// No automatic network request or application-state change on startup.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsReleaseDownload(
    SignedReleaseArtifactVerifier verifier, WindowsReleaseVerificationState state)
{
    public Task<string> PrepareAsync(
        byte[] manifest, byte[] signature, string channel, string version,
        string minimumVersion, string privateSpool, CancellationToken cancellationToken = default) =>
        PrepareCoreAsync(manifest, signature, channel, version, minimumVersion, privateSpool, remember: true, cancellationToken: cancellationToken);

    /// <summary>Download for a subsequent publisher-verified handoff. Does not
    /// advance the accepted release state; the handoff must reverify the file.</summary>
    public Task<string> DownloadForReviewAsync(
        byte[] manifest, byte[] signature, string channel, string version,
        string minimumVersion, string privateSpool, CancellationToken cancellationToken = default) =>
        PrepareCoreAsync(manifest, signature, channel, version, minimumVersion, privateSpool, remember: false, cancellationToken: cancellationToken);

    private async Task<string> PrepareCoreAsync(
        byte[] manifest, byte[] signature, string channel, string version,
        string minimumVersion, string privateSpool, bool remember, CancellationToken cancellationToken)
    {
        manifest = (byte[])manifest.Clone();
        signature = (byte[])signature.Clone();
        if (remember && verifier.Edition == "connected_online")
            throw new CryptographicException("Connected downloads require publisher-verified handoff before acceptance.");
        var metadata = verifier.VerifyMetadata(manifest, signature, channel, version, minimumVersion);
        var root = Path.GetFullPath(privateSpool);
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new CryptographicException("A protected update workspace is required.");

        var workspace = Path.Combine(root, "release-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        var path = Path.Combine(workspace, metadata.Name);
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        try
        {
            var editionPath = verifier.Edition is null ? "" : verifier.Edition + "/";
            var uri = new Uri($"https://downloads.darmaltoon.com/releases/windows/{editionPath}{channel}/{metadata.Name}");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentLength is long size && size != metadata.Size ||
                response.Content.Headers.ContentEncoding.Any(value => value != "identity"))
                throw new CryptographicException("Unexpected release download response.");

            await using var input = await response.Content.ReadAsStreamAsync(ct);
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                var buffer = new byte[81920];
                long received = 0;
                while (true)
                {
                    var count = await input.ReadAsync(buffer, ct);
                    if (count == 0) break;
                    received += count;
                    if (received > metadata.Size)
                        throw new CryptographicException("Release exceeded the signed size.");
                    await file.WriteAsync(buffer.AsMemory(0, count), ct);
                }
                if (received != metadata.Size)
                    throw new CryptographicException("Release download was incomplete.");
                file.Flush(flushToDisk: true);
                // Reverify the exact file before recording the accepted version.
                if (remember)
                    await state.VerifyAndRememberAsync(manifest, signature, file, channel, version, minimumVersion, ct);
                else
                    await verifier.VerifyAsync(manifest, signature, file, channel, version, minimumVersion, ct: ct);
            }
            // Caller must independently validate Authenticode and reverify
            // before handoff. A returned path is not installation authority.
            return path;
        }
        catch
        {
            Directory.Delete(workspace, recursive: true);
            throw;
        }
    }
}
