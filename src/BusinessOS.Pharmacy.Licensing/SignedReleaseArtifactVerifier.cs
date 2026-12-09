using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NSec.Cryptography;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Verifies the separate release-manifest contract, not a licensing
/// lease or the legacy RSA ZIP update contract. No artifact is executed.</summary>
public sealed class SignedReleaseArtifactVerifier(string trustedReleasePublicKey, string? expectedEdition = null)
{
    public string? Edition => expectedEdition;

    private static readonly string[] Fields =
    [
        "schema_version", "product", "platform", "channel", "version",
        "file_name", "byte_size", "sha256", "download_url",
    ];

    public async Task<VerifiedReleaseIdentity> VerifyAsync(
        byte[] manifest, byte[] signature, FileStream artifact,
        string expectedChannel, string expectedVersion, string minimumVersion,
        VerifiedReleaseIdentity? previouslyAccepted = null, CancellationToken ct = default)
    {
        var metadata = VerifyMetadata(manifest, signature, expectedChannel, expectedVersion, minimumVersion, previouslyAccepted);
        var (name, size, hash) = metadata;
        if (!artifact.CanRead || !artifact.CanSeek || Path.GetFileName(artifact.Name) != name ||
            artifact.Length != size)
            throw new CryptographicException("Release artifact identity or size differs.");
        artifact.Position = 0;
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(artifact, ct)).ToLowerInvariant();
        if (artifact.Position != size || artifact.Length != size || actual != hash)
            throw new CryptographicException("Release artifact integrity check failed.");
        artifact.Position = 0;
        return new(expectedChannel, expectedVersion, hash, expectedEdition);
    }

    /// <summary>Authenticate metadata before an explicit network request.</summary>
    public (string Name, long Size, string Sha256) VerifyMetadata(
        byte[] manifest, byte[] signature, string expectedChannel, string expectedVersion, string minimumVersion,
        VerifiedReleaseIdentity? previouslyAccepted = null)
    {
        // The expected target and key must be supplied by trusted application
        // configuration, never the manifest or downloaded metadata.
        var pinned = Convert.FromBase64String(trustedReleasePublicKey);
        if (pinned.Length != 32 || Convert.ToBase64String(pinned) != trustedReleasePublicKey ||
            manifest.Length > 16384 || signature.Length != 64)
            throw new CryptographicException("Invalid release verification inputs.");

        var algorithm = SignatureAlgorithm.Ed25519;
        var key = PublicKey.Import(algorithm, pinned, KeyBlobFormat.RawPublicKey);
        if (expectedEdition is not (null or "legacy_offline" or "connected_online"))
            throw new CryptographicException("Unknown trusted release edition.");
        var domain = expectedEdition is null ? "darmaltoon:release-manifest:v1\0" : "darmaltoon:release-manifest:v2\0";
        var payload = Encoding.UTF8.GetBytes(domain).Concat(manifest).ToArray();
        if (!algorithm.Verify(key, payload, signature))
            throw new CryptographicException("Release signature verification failed.");

        using var doc = JsonDocument.Parse(manifest, new JsonDocumentOptions { MaxDepth = 8 });
        var root = doc.RootElement;
        var expectedFields = expectedEdition is null ? Fields : Fields.Take(3).Append("edition").Concat(Fields.Skip(3)).ToArray();
        if (root.ValueKind != JsonValueKind.Object ||
            !root.EnumerateObject().Select(p => p.Name).SequenceEqual(expectedFields) ||
            root.GetProperty("schema_version").GetRawText() != (expectedEdition is null ? "1" : "2") ||
            (expectedEdition is not null && Text(root, "edition") != expectedEdition) ||
            Text(root, "product") != "darmaltoon" ||
            Text(root, "platform") != "windows" ||
            Text(root, "channel") != expectedChannel ||
            Text(root, "version") != expectedVersion ||
            expectedChannel is not ("stable" or "beta" or "internal"))
            throw new CryptographicException("Unexpected release manifest target.");

        var name = Text(root, "file_name");
        var hash = Text(root, "sha256");
        var size = root.GetProperty("byte_size").GetInt64();
        var url = Text(root, "download_url");
        var version = ParseVersion(expectedVersion);
        if (name.Length > 120 || !Regex.IsMatch(name, @"\Adarmaltoon-[a-z0-9]+(?:[._-][a-z0-9]+)*\z") ||
            Path.GetExtension(name) is not (".exe" or ".msi") ||
            !IsDigest(hash) || size is < 1 or > 536870912 ||
            url != $"https://downloads.darmaltoon.com/releases/windows/{(expectedEdition is null ? "" : expectedEdition + "/")}{expectedChannel}/{name}" ||
            version < ParseVersion(minimumVersion))
            throw new CryptographicException("Release artifact policy rejected.");

        // All permitted string values are ASCII and need no JSON escaping.
        var canonical = expectedEdition is null ? "{\"schema_version\":1,\"product\":\"darmaltoon\",\"platform\":\"windows\"," :
            $"{{\"schema_version\":2,\"product\":\"darmaltoon\",\"platform\":\"windows\",\"edition\":\"{expectedEdition}\",";
        canonical +=
            $"\"channel\":\"{expectedChannel}\",\"version\":\"{expectedVersion}\",\"file_name\":\"{name}\"," +
            $"\"byte_size\":{size.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"sha256\":\"{hash}\",\"download_url\":\"{url}\"}}";
        if (!manifest.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(canonical)))
            throw new CryptographicException("Release manifest is not canonical.");

        if (previouslyAccepted is not null)
        {
            var known = ParseVersion(previouslyAccepted.Version);
            if (previouslyAccepted.Channel != expectedChannel || previouslyAccepted.Edition != expectedEdition || !IsDigest(previouslyAccepted.Sha256) ||
                version < known || (version == known && hash != previouslyAccepted.Sha256))
                throw new CryptographicException("Release rollback or same-version replacement rejected.");
        }

        return (name, size, hash);
    }

    private static bool IsDigest(string hash) => Regex.IsMatch(hash, @"\A[a-f0-9]{64}\z");

    private static Version ParseVersion(string value)
    {
        if (!Regex.IsMatch(value, @"\A(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\z"))
            throw new CryptographicException("Invalid trusted release version.");
        return Version.Parse(value);
    }

    private static string Text(JsonElement root, string key) =>
        root.GetProperty(key).GetString() ?? throw new CryptographicException("Invalid release field.");
}

/// <summary>Persist only in an independently protected trusted release state.</summary>
public sealed record VerifiedReleaseIdentity(string Channel, string Version, string Sha256, string? Edition = null);
