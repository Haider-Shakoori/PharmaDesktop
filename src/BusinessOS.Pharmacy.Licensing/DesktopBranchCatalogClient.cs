using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>
/// Authenticated preview only. A catalog response is not an offline grant
/// and cannot authorize queries, transactions or synchronization.
/// </summary>
public sealed class DesktopBranchCatalogClient(
    HttpClient http, IUserSessionStore sessions, ISignedDesktopSessionVerifier verifier)
{
    private static readonly Uri Endpoint = new("https://darmaltoon.com/api/v1/desktop/access/branch-scope");
    private const int MaxBytes = 256 * 1024;

    public async Task<DesktopBranchCatalog> ReadAsync(CancellationToken cancellationToken = default)
    {
        var cached = await sessions.LoadAsync(cancellationToken)
            ?? throw new InvalidOperationException("An online pharmacy sign-in is required.");
        if (string.IsNullOrWhiteSpace(cached.AccessToken) || cached.AccessToken.Length > 8192)
            throw new CryptographicException("The stored pharmacy sign-in is invalid.");

        var user = verifier.Verify(cached.AccessToken);
        var now = DateTimeOffset.UtcNow;
        if (user.ExpiresAt <= now || user.IssuedAt > now.AddMinutes(2) ||
            user.TenantId != cached.User.TenantId || user.UserId != cached.User.UserId ||
            user.ActivationId != cached.User.ActivationId || user.DeviceId != cached.User.DeviceId)
            throw new CryptographicException("The stored pharmacy sign-in is expired or mismatched.");

        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cached.AccessToken);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.RequestMessage?.RequestUri != Endpoint)
            throw new CryptographicException("Unexpected branch scope endpoint.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("The authenticated branch catalog is not available.");
        if (response.Content.Headers.ContentLength > MaxBytes)
            throw new InvalidOperationException("The branch catalog exceeds its size limit.");

        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await body.ReadAsync(chunk.AsMemory(), cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxBytes)
                throw new InvalidOperationException("The branch catalog exceeds its size limit.");
            buffer.Write(chunk, 0, read);
        }

        using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
        var catalog = Parse(document.RootElement.GetProperty("data"), user.TenantId, user.UserId);
        // Do not retain a response obtained for a session replaced mid-flight.
        var current = await sessions.LoadAsync(cancellationToken);
        if (current is null || !string.Equals(cached.AccessToken, current.AccessToken, StringComparison.Ordinal) ||
            user.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new CryptographicException("The pharmacy sign-in changed during branch discovery.");

        return catalog;
    }

    private static DesktopBranchCatalog Parse(JsonElement data, string tenant, string user)
    {
        var mode = Text(data, "mode", 10);
        var revision = Text(data, "revision", 64);
        if (data.GetProperty("schema_version").GetInt32() != 1 || Text(data, "tenant_id", 128) != tenant ||
            Text(data, "user_id", 128) != user || mode is not ("all" or "assigned") ||
            Text(data, "enforcement", 32) != "preview_only" ||
            revision.Length != 64 || revision.Any(ch => ch is not (>= 'a' and <= 'f' or >= '0' and <= '9')))
            throw new CryptographicException("The branch scope does not match this signed-in user.");

        var branchIds = Identifiers(data.GetProperty("branch_ids"));
        var locationIds = Identifiers(data.GetProperty("location_ids"));
        var branches = data.GetProperty("branches").EnumerateArray()
            .Select(row => new DesktopBranchChoice(Id(row.GetProperty("id")), Text(row, "code", 64), Text(row, "name", 200))).ToArray();
        var locations = data.GetProperty("locations").EnumerateArray()
            .Select(row => new DesktopBranchLocation(Id(row.GetProperty("id")), Id(row.GetProperty("branch_id")))).ToArray();
        if (branches.Length != branchIds.Count || locations.Length != locationIds.Count ||
            !branchIds.SetEquals(branches.Select(x => x.Id)) || !locationIds.SetEquals(locations.Select(x => x.Id)) ||
            locations.Any(x => !branchIds.Contains(x.BranchId)))
            throw new CryptographicException("The branch catalog contains unexpected or inconsistent assignments.");

        return new DesktopBranchCatalog(tenant, user, revision, Array.AsReadOnly(branches), Array.AsReadOnly(locations));
    }

    private static string Text(JsonElement row, string field, int max) =>
        row.GetProperty(field).GetString() is { Length: > 0 } value && value.Length <= max &&
        !value.Any(char.IsControl) ? value : throw new CryptographicException("Invalid branch catalog field.");

    private static string Id(JsonElement item) =>
        item.GetString() is { Length: > 0 and <= 128 } value &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') ? value
            : throw new CryptographicException("Invalid branch catalog identifier.");

    private static HashSet<string> Identifiers(JsonElement array)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in array.EnumerateArray())
            if (!set.Add(Id(item)))
                throw new CryptographicException("Duplicate branch catalog identifier.");
        return set;
    }
}

public sealed record DesktopBranchChoice(string Id, string Code, string Name);
public sealed record DesktopBranchLocation(string Id, string BranchId);
public sealed record DesktopBranchCatalog(string TenantId, string UserId, string Revision,
    IReadOnlyList<DesktopBranchChoice> Branches, IReadOnlyList<DesktopBranchLocation> Locations);

/// <summary>Transient selection display only; creates no operational scope or local grant.</summary>
public sealed class DesktopBranchSelection
{
    public DesktopBranchSelection(DesktopBranchCatalog catalog)
    {
        Catalog = catalog;
        Selected = catalog.Branches.Count == 1 ? catalog.Branches[0] : null;
    }

    public DesktopBranchCatalog Catalog { get; }
    public DesktopBranchChoice? Selected { get; private set; }

    public void Select(string branchId)
    {
        Selected = Catalog.Branches.SingleOrDefault(branch => branch.Id == branchId)
            ?? throw new InvalidOperationException("The branch is not assigned to the signed-in user.");
    }
}
