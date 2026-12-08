using BusinessOS.Pharmacy.Application.Abstractions.Branches;

namespace BusinessOS.Pharmacy.LocalClient;

/// <summary>Reads assignment metadata from the paired test host. Does not authorize any LAN operation.</summary>
public sealed class LanBranchScopeClient(LanApiClient api, LanClientSessionState sessions)
{
    public async Task<IReadOnlyList<BranchStockRow>> ReadStockAsync(LanBranchAssignments selection, string branchId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var before = sessions.Capture() ?? throw new UnauthorizedAccessException("Sign in to the paired pharmacy terminal.");
        if (selection.SessionGeneration != before.Generation || selection.UserId != before.User.UserId || selection.TenantId != before.User.TenantId ||
            before.User.ExpiresAt <= DateTimeOffset.UtcNow || selection.Revision is not { Length: 64 } ||
            selection.Revision.Any(ch => ch is not (>= 'a' and <= 'f' or >= '0' and <= '9')) ||
            !selection.Branches.Any(item => item.Id == branchId))
            throw new UnauthorizedAccessException("Select a currently assigned branch.");

        var path = "api/local/v1/branches/stock?branch=" + Uri.EscapeDataString(branchId) + "&revision=" + selection.Revision;
        var result = await api.GetAsync<LanBranchStockSnapshot>(path, cancellationToken);
        var locations = selection.Locations.Where(item => item.BranchId == branchId).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        if (sessions.Capture() is not { } current || current.AccessToken != before.AccessToken || current.Generation != before.Generation ||
            current.User.ExpiresAt <= DateTimeOffset.UtcNow || result.BranchId != branchId ||
            result.Revision != selection.Revision || result.Rows is null || result.Rows.Count > 100 ||
            result.Rows.Any(row => !locations.Contains(row.LocationId)))
            throw new UnauthorizedAccessException("The returned stock does not match the selected branch and current sign-in.");

        return result.Rows;
    }

    public async Task<LanBranchAssignments> ReadAsync(CancellationToken cancellationToken = default)
    {
        var before = sessions.Capture() ?? throw new UnauthorizedAccessException("Sign in to the paired pharmacy terminal.");
        var result = await api.GetAsync<LanBranchAssignments>("api/local/v1/access/branch-scope", cancellationToken);
        if (sessions.Capture() is not { } current || current.AccessToken != before.AccessToken || current.Generation != before.Generation ||
            result.TenantId != current.User.TenantId || result.UserId != current.User.UserId ||
            current.User.ExpiresAt <= DateTimeOffset.UtcNow ||
            result.Revision is not { Length: 64 } ||
            result.Revision.Any(ch => ch is not (>= 'a' and <= 'f' or >= '0' and <= '9')) ||
            result.Branches is null || result.Locations is null)
            throw new UnauthorizedAccessException("The branch assignments do not match this current terminal session.");

        var branches = result.Branches.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        var locations = result.Locations.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        if (branches.Count != result.Branches.Count || locations.Count != result.Locations.Count ||
            result.Locations.Any(x => !branches.Contains(x.BranchId)))
            throw new UnauthorizedAccessException("The terminal returned inconsistent branch assignments.");

        return result with { SessionGeneration = before.Generation };
    }
}

public sealed record LanBranchAssignments(string TenantId, string UserId, string Revision,
    IReadOnlyList<LanBranchChoice> Branches, IReadOnlyList<LanBranchLocation> Locations)
{
    internal long? SessionGeneration { get; init; }
}
public sealed record LanBranchChoice(string Id, string Code, string Name);
public sealed record LanBranchLocation(string Id, string BranchId);

internal sealed record LanBranchStockSnapshot(string BranchId, string Revision, IReadOnlyList<BranchStockRow> Rows);
