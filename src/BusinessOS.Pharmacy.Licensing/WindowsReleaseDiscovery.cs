using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BusinessOS.Pharmacy.Licensing;

public sealed record DiscoveredWindowsRelease(string Version, byte[] Manifest, byte[] Signature);

/// <summary>Fetches only the fixed public metadata endpoint, without sending
/// activation credentials. The envelope is transport only; the exact manifest
/// bytes must pass the independent edition-bound release signature verifier.</summary>
public sealed class WindowsReleaseDiscovery(SignedReleaseArtifactVerifier verifier)
{
    public const int MaximumEnvelopeBytes = 24000;

    public async Task<DiscoveredWindowsRelease?> CheckAsync(string installedVersion, string minimumVersion,
        CancellationToken cancellationToken = default)
    {
        if (verifier.Edition != "connected_online")
            throw new CryptographicException("Connected release discovery requires a connected edition verifier.");
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://downloads.darmaltoon.com/releases/windows/connected_online/stable/latest.json");
        request.Headers.AcceptEncoding.ParseAdd("identity");
        request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.OK ||
            response.Content.Headers.ContentLength is long size && (size < 1 || size > MaximumEnvelopeBytes) ||
            response.Content.Headers.ContentEncoding.Any(x => x != "identity"))
            throw new CryptographicException("Release discovery response unavailable or invalid.");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        while (true)
        {
            var count = await input.ReadAsync(chunk, ct);
            if (count == 0) break;
            if (buffer.Length + count > MaximumEnvelopeBytes)
                throw new CryptographicException("Release discovery envelope exceeds its limit.");
            buffer.Write(chunk, 0, count);
        }
        return ReadEnvelope(buffer.ToArray(), installedVersion, minimumVersion);
    }

    public DiscoveredWindowsRelease? ReadEnvelope(byte[] envelope, string installedVersion, string minimumVersion)
    {
        if (verifier.Edition != "connected_online" || envelope.Length is < 1 or > MaximumEnvelopeBytes)
            throw new CryptographicException("Unexpected release discovery target.");
        using var doc = JsonDocument.Parse(envelope, new JsonDocumentOptions { MaxDepth = 3 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.EnumerateObject().Select(x => x.Name).SequenceEqual(new[] { "manifest", "signature" }))
            throw new CryptographicException("Invalid release discovery envelope.");
        static byte[] Decode(JsonElement row, string name)
        {
            var value = row.GetProperty(name).GetString() ?? throw new CryptographicException("Missing release metadata.");
            var decoded = Convert.FromBase64String(value);
            if (Convert.ToBase64String(decoded) != value)
                throw new CryptographicException("Noncanonical base64 release envelope.");
            return decoded;
        }
        var manifest = Decode(root, "manifest");
        var signature = Decode(root, "signature");
        if (manifest.Length is < 1 or > 16384 || signature.Length != 64)
            throw new CryptographicException("Invalid release metadata size.");
        using var metadata = JsonDocument.Parse(manifest, new JsonDocumentOptions { MaxDepth = 8 });
        var version = metadata.RootElement.GetProperty("version").GetString() ??
            throw new CryptographicException("Missing release version.");
        // Verify before comparing or displaying any remotely supplied version.
        verifier.VerifyMetadata(manifest, signature, "stable", version, minimumVersion);
        // Validate the independently supplied installed version's canonical format too.
        if (!System.Text.RegularExpressions.Regex.IsMatch(installedVersion,
            @"\A(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\z"))
            throw new CryptographicException("Invalid installed version.");
        return Version.Parse(version) > Version.Parse(installedVersion)
            ? new(version, manifest, signature) : null;
    }
}
