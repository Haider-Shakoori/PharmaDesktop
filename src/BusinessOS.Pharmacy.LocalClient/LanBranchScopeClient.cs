namespace BusinessOS.Pharmacy.LocalClient;

/// <summary>Reads assignment metadata from the paired test host. Does not authorize any LAN operation.</summary>
public sealed class LanBranchScopeClient(LanApiClient api, LanClientSessionState sessions)
{
    public async Task<LanBranchAssignments> ReadAsync(CancellationToken cancellationToken = default)
    {
        var before = sessions.Get() ?? throw new UnauthorizedAccessException("Sign in to the paired pharmacy terminal.");
        var result = await api.GetAsync<LanBranchAssignments>("api/local/v1/access/branch-scope", cancellationToken);
        var current = sessions.Get();
        if (current is null || current.AccessToken != before.AccessToken ||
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

        return result;
    }
}

public sealed record LanBranchAssignments(string TenantId, string UserId, string Revision,
    IReadOnlyList<LanBranchChoice> Branches, IReadOnlyList<LanBranchLocation> Locations);
public sealed record LanBranchChoice(string Id, string Code, string Name);
public sealed record LanBranchLocation(string Id, string BranchId);
