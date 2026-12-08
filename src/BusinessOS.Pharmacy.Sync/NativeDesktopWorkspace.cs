using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.Sync;

public sealed record NativeDesktopScope(string TenantId, string UserId, string Revision,
    string Mode, IReadOnlySet<string> Locations, IReadOnlySet<string> Permissions,
    bool CsvEnabled, bool ReturnEnabled, bool CorrectionEnabled, DateOnly? BusinessDate)
{
    public static NativeDesktopScope Parse(JsonElement data)
    {
        string Text(string name) => data.GetProperty(name).GetString()
            ?? throw new InvalidOperationException("Missing scope identity.");
        bool Enabled(string name) => data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        HashSet<string> Set(string name) => data.GetProperty(name).EnumerateArray()
            .Select(x => x.GetString() ?? throw new InvalidOperationException("Invalid scope item."))
            .ToHashSet(StringComparer.Ordinal);
        var revision = Text("revision");
        if (!Regex.IsMatch(revision, "^[a-f0-9]{64}$"))
            throw new InvalidOperationException("Invalid branch revision.");
        DateOnly? date = data.TryGetProperty("business_date", out var day) &&
            day.ValueKind == JsonValueKind.String &&
            DateOnly.TryParseExact(day.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed : null;
        return new(Text("tenant_id"), Text("user_id"), revision, Text("mode"), Set("location_ids"),
            Set("permissions"), Enabled("native_csv_import_v1"), Enabled("native_purchase_return_v1"),
            Enabled("native_purchase_correction_v1"), date);
    }

    public void DemandCsv(UserSessionSnapshot user, string kind, string? location)
    {
        NativeCsvCommand.ValidateScope(Revision, kind, location);
        if (!CsvEnabled || TenantId != user.TenantId || UserId != user.UserId)
            throw new InvalidOperationException("Cloud CSV import is not enabled for the current account.");
        var permissions = kind == "medicines" ? new[] { "medicines.manage" }
            : new[] { "inventory.manage", "inventory.adjust", "accounting.manage" };
        if (permissions.Any(x => !Permissions.Contains(x) || !user.HasPermission(x)) ||
            (kind == "medicines" ? Mode != "all" : !Locations.Contains(location!)))
            throw new InvalidOperationException("CSV import is outside the current authorized scope.");
    }
}

/// <summary>Online server-authoritative native operations. Never falls back to local writes.</summary>
public sealed class NativeDesktopWorkspace(CloudSyncClient client, INativePurchaseRequestStore requests,
    IUserSessionService sessions, IUserSessionStore protectedSessions, IClock clock)
{
    private readonly SemaphoreSlim gate = new(1, 1);

    private async Task<(UserSessionSnapshot User, string Token, NativeDesktopScope Scope)> AuthorityAsync(CancellationToken ct)
    {
        var user = sessions.Current;
        var state = await protectedSessions.LoadAsync(ct);
        if (user is null || !user.IsValidAt(clock.UtcNow) || state is null ||
            string.IsNullOrWhiteSpace(state.AccessToken) || state.User.UserId != user.UserId ||
            state.User.TenantId != user.TenantId || state.User.ActivationId != user.ActivationId ||
            !string.Equals(state.User.DeviceId, user.DeviceId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Sign in online with the current pharmacy account.");
        var scope = await client.GetNativeScopeAsync(state.AccessToken, ct);
        if (scope.TenantId != user.TenantId || scope.UserId != user.UserId || sessions.Current != user)
            throw new InvalidOperationException("Current scope identity changed.");
        return (user, state.AccessToken, scope);
    }

    public async Task<string> CsvTemplateAsync(string kind, string? location, CancellationToken ct = default)
    {
        var (user, token, scope) = await AuthorityAsync(ct);
        scope.DemandCsv(user, kind, location);
        return await client.GetCsvTemplateAsync(token, scope.Revision, kind, location, ct);
    }

    public async Task<NativeCsvImportReceipt> ImportCsvAsync(string kind, string? location, string csv, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            var (user, token, scope) = await AuthorityAsync(ct);
            scope.DemandCsv(user, kind, location);
            var pending = await requests.PendingAsync(ct);
            NativeCsvCommand command;
            if (pending is not null)
            {
                command = NativeCsvCommand.Restore(pending);
                var proposed = NativeCsvCommand.Create(user.TenantId, user.UserId, scope.Revision,
                    Guid.Parse(pending.IdempotencyKey), kind, location, csv, pending.CreatedAt);
                if (proposed.Event.PayloadJson != pending.PayloadJson)
                    throw new InvalidOperationException("Resolve the original retained request before importing another file.");
            }
            else command = NativeCsvCommand.Create(user.TenantId, user.UserId, scope.Revision,
                Guid.NewGuid(), kind, location, csv, clock.UtcNow);
            return await new NativeCsvCommandJournal(requests, client).SubmitAsync(command, token, scope.Revision, ct);
        }
        finally { gate.Release(); }
    }

    public async Task<NativeCsvImportReceipt?> RetryCsvAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            var (user, token, scope) = await AuthorityAsync(ct);
            var pending = await requests.PendingAsync(ct);
            if (pending is null) return null;
            var command = NativeCsvCommand.Restore(pending);
            using var payload = JsonDocument.Parse(pending.PayloadJson);
            scope.DemandCsv(user, payload.RootElement.GetProperty("kind").GetString()!,
                payload.RootElement.GetProperty("location_id").GetString());
            return await new NativeCsvCommandJournal(requests, client).SubmitAsync(command, token, scope.Revision, ct);
        }
        finally { gate.Release(); }
    }
}
