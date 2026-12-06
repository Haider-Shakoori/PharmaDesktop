using System.Security.Cryptography;
using BusinessOS.Pharmacy.Domain.Authentication;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("BusinessOS.Pharmacy.UnitTests")]

namespace BusinessOS.Pharmacy.Licensing;

public enum BranchTransferCommandKind { Request, Approve, Dispatch, Receive }

public sealed record BranchTransferCommand(BranchTransferCommandKind Kind, string? TransferId,
    string? SourceLocation, string? DestinationLocation, string? Notes, IReadOnlyList<DesktopBranchTransferLine> Lines);

public sealed record PendingBranchTransfer(Guid IntentId, BranchTransferCommand Command);

/// <summary>
/// Opt-in online-only attempt ledger. The GUID names one operator intent, not
/// a network try. A new GUID is only for a genuinely new operation, never a retry.
/// A lost/ambiguous response intentionally retains the exact pending command.
/// </summary>
public sealed class BranchTransferAttemptCoordinator : IDisposable
{
    private readonly BranchTransferAttemptStore store;
    private readonly HttpClient transport;
    private readonly IUserSessionStore sessions;
    private readonly ISignedDesktopSessionVerifier verifier;

    public BranchTransferAttemptCoordinator(BranchTransferAttemptStore store,
        IUserSessionStore sessions, ISignedDesktopSessionVerifier verifier)
        : this(store, sessions, verifier, new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
    }

    internal BranchTransferAttemptCoordinator(BranchTransferAttemptStore store, IUserSessionStore sessions,
        ISignedDesktopSessionVerifier verifier, HttpMessageHandler handler)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        this.verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        transport = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(20) };
    }

    public void Dispose() => transport.Dispose();

    public async Task PrepareAsync(Guid intentId, DesktopBranchSelection selection, BranchTransferCommand command,
        CancellationToken ct = default)
    {
        if (intentId == Guid.Empty) throw new ArgumentException("A nonempty durable transfer intent ID is required.", nameof(intentId));
        var validated = CopyCommand(command);
        var verified = await AuthenticateAsync(selection, ct);
        if (validated.Kind == BranchTransferCommandKind.Request &&
            (!selection.Catalog.Locations.Any(location => location.Id == validated.SourceLocation && location.BranchId == verified.Scope.BranchId) ||
             !selection.Catalog.Locations.Any(location => location.Id == validated.DestinationLocation)))
            throw new UnauthorizedAccessException("Choose current assigned transfer locations.");
        ct.ThrowIfCancellationRequested();
        var current = await StorageAsync(() => store.Read(intentId), ct);
        if (current is not null)
        {
            Match(current.Intent, verified.Scope, validated);
            return;
        }

        await DemandPinnedSessionAsync(verified, selection, ct);
        var intent = new TransferIntent(1, intentId, ActionKey(intentId), verified.Scope, validated, null);
        try
        {
            await StorageAsync(() => { store.Create(intent); return true; }, ct);
        }
        catch (ProtectedAggregateConflictException)
        {
            // Another process committed the durable intent. The key is
            // derived from that stable ID, but the payload must still match.
            current = await StorageAsync(() => store.Read(intentId), ct) ??
                throw new CryptographicException("The protected transfer intent is unavailable.");
            Match(current.Intent, verified.Scope, validated);
        }
    }

    public async Task<IReadOnlyList<PendingBranchTransfer>> ListPendingAsync(DesktopBranchSelection selection,
        CancellationToken ct = default)
    {
        var verified = await AuthenticateAsync(selection, ct);
        var pending = new List<PendingBranchTransfer>();
        foreach (var intentId in store.Discover())
        {
            ct.ThrowIfCancellationRequested();
            var current = (await StorageAsync(() => store.Read(intentId), ct))?.Intent;
            if (current is not null && current.Scope == verified.Scope && current.Result is null)
                pending.Add(new PendingBranchTransfer(current.IntentId, CopyCommand(current.Command)));
        }
        await DemandPinnedSessionAsync(verified, selection, ct);
        return pending.AsReadOnly();
    }

    public async Task<DesktopBranchTransferStatus> SubmitAsync(Guid intentId, DesktopBranchSelection selection,
        CancellationToken ct = default)
    {
        var verified = await AuthenticateAsync(selection, ct);
        var before = await StorageAsync(() => store.Read(intentId), ct) ??
            throw new InvalidOperationException("Prepare and persist a transfer intent before submitting it.");
        Match(before.Intent, verified.Scope);
        var command = CopyCommand(before.Intent.Command);
        if (before.Intent.Result is { } known)
        {
            await DemandPinnedSessionAsync(verified, selection, ct);
            return known;
        }

        // Existing transport verifies the bearer and the scope again. Both
        // of its session loads use this pin, so an account, activation or
        // branch switch cannot substitute a new authority mid-request.
        var client = new DesktopBranchCatalogClient(transport, new PinnedSessionReader(this, selection, verified), verifier);
        var actionKey = before.Intent.ActionKey;
        var result = command.Kind == BranchTransferCommandKind.Request
            ? await client.RequestTransferAsync(selection, actionKey, command.SourceLocation!, command.DestinationLocation!,
                command.Lines, command.Notes, ct)
            : await client.TransitionTransferAsync(selection, command.TransferId!, Transition(command.Kind),
                actionKey, command.Lines, ct);

        if (!ValidResult(command, result))
            throw new CryptographicException("The server did not confirm the original transfer intent.");
        await DemandPinnedSessionAsync(verified, selection, ct);
        try
        {
            await StorageAsync(() => { store.Complete(before, result); return true; }, ct);
        }
        catch (ProtectedAggregateConflictException)
        {
            var current = await StorageAsync(() => store.Read(intentId), ct) ??
                throw new CryptographicException("The protected transfer intent is unavailable.");
            Match(current.Intent, verified.Scope, command);
            if (current.Intent.ActionKey != actionKey || current.Intent.Result is not { } recorded || recorded.Id != result.Id)
                throw new CryptographicException("Conflicting server confirmation for the same transfer intent.");
            await DemandPinnedSessionAsync(verified, selection, ct);
            return recorded;
        }
        await DemandPinnedSessionAsync(verified, selection, ct);
        return result;
    }

    private async Task<Authenticated> AuthenticateAsync(DesktopBranchSelection selection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(selection);
        var selected = selection.Selected;
        var stamp = selection.SelectionVersion;
        var catalog = selection.Catalog;
        if (selected is null || !ValidId(selected.Id) || !ValidRevision(catalog.Revision) ||
            !catalog.Branches.Contains(selected))
            throw new UnauthorizedAccessException("Select a current assigned branch.");

        var active = await sessions.LoadAsync(ct) ?? throw new UnauthorizedAccessException("Sign in online for transfers.");
        if (string.IsNullOrEmpty(active.AccessToken) || active.AccessToken.Length > 8192)
            throw new CryptographicException("The current transfer sign-in is invalid.");
        var user = verifier.Verify(active.AccessToken);
        var now = DateTimeOffset.UtcNow;
        if (!ValidId(user.TenantId) || !ValidId(user.UserId) || !ValidId(user.ActivationId) || !ValidId(user.DeviceId) ||
            user.TenantId != catalog.TenantId || user.UserId != catalog.UserId || !SamePrincipal(user, active.User) ||
            user.IssuedAt > now.AddMinutes(2) || user.ExpiresAt <= now ||
            selection.SelectionVersion != stamp || selection.Selected?.Id != selected.Id)
            throw new UnauthorizedAccessException("The signed session and selected branch no longer match.");
        return new Authenticated(new TransferScope(user.TenantId, user.UserId, user.ActivationId, user.DeviceId,
            selected.Id, catalog.Revision), stamp, active);
    }

    private async Task<DesktopSessionState> DemandPinnedSessionAsync(Authenticated expected,
        DesktopBranchSelection selection, CancellationToken ct)
    {
        var current = await AuthenticateAsync(selection, ct);
        if (current.Scope != expected.Scope || current.SelectionStamp != expected.SelectionStamp ||
            !string.Equals(current.State.AccessToken, expected.State.AccessToken, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The transfer sign-in or branch changed during submission.");
        return current.State;
    }

    private static bool SamePrincipal(UserSessionSnapshot signed, UserSessionSnapshot stored) =>
        signed.TenantId == stored.TenantId && signed.UserId == stored.UserId &&
        signed.ActivationId == stored.ActivationId && signed.DeviceId == stored.DeviceId;

    private static void Match(TransferIntent intent, TransferScope scope, BranchTransferCommand? command = null)
    {
        if (intent.Scope != scope)
            throw new UnauthorizedAccessException("The pending transfer belongs to another sign-in, branch or revision.");

        if (command is not null && !SameCommand(intent.Command, command))
            throw new InvalidOperationException("This intent already has a different immutable transfer command.");
    }

    private static bool SameCommand(BranchTransferCommand a, BranchTransferCommand b) =>
        a.Kind == b.Kind && a.TransferId == b.TransferId && a.SourceLocation == b.SourceLocation &&
        a.DestinationLocation == b.DestinationLocation && a.Notes == b.Notes && a.Lines is not null &&
        a.Lines.SequenceEqual(b.Lines);

    private static BranchTransferCommand CopyCommand(BranchTransferCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(command.Lines);
        var copy = command.Lines.ToArray();
        var validShape = command.Kind switch
        {
            BranchTransferCommandKind.Request => command.TransferId is null && ValidId(command.SourceLocation) &&
                ValidId(command.DestinationLocation) && command.SourceLocation != command.DestinationLocation &&
                command.Notes is not { Length: > 1000 },
            BranchTransferCommandKind.Approve or BranchTransferCommandKind.Dispatch or BranchTransferCommandKind.Receive =>
                ValidId(command.TransferId) && command.SourceLocation is null && command.DestinationLocation is null &&
                command.Notes is null,
            _ => false,
        };
        var hasLines = command.Kind is BranchTransferCommandKind.Request or BranchTransferCommandKind.Receive;
        if (!validShape || (hasLines ? copy.Length is < 1 or > 100 : copy.Length != 0) ||
            copy.Any(row => row is null || !ValidId(row.Id) || row.Id.Length > 26 ||
                row.Quantity <= 0 || row.Quantity >= 1000000000000m || decimal.Round(row.Quantity, 4) != row.Quantity) ||
            copy.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != copy.Length)
            throw new ArgumentException("Invalid branch transfer command.");
        return command with { Lines = Array.AsReadOnly(copy) };
    }

    private static DesktopBranchTransferAction Transition(BranchTransferCommandKind kind) => kind switch
    {
        BranchTransferCommandKind.Approve => DesktopBranchTransferAction.Approve,
        BranchTransferCommandKind.Dispatch => DesktopBranchTransferAction.Dispatch,
        BranchTransferCommandKind.Receive => DesktopBranchTransferAction.Receive,
        _ => throw new InvalidOperationException("Invalid transfer transition."),
    };

    private static bool ValidId(string? value) =>
        value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    private static bool ValidRevision(string? revision) =>
        revision is { Length: 64 } && revision.All(c => c is >= 'a' and <= 'f' or >= '0' and <= '9');

    internal static string ActionKey(Guid id) => "desktop-" + id.ToString("N");

    internal static bool ValidResult(BranchTransferCommand command, DesktopBranchTransferStatus result) =>
        ValidId(result.Id) && (command.TransferId is null || command.TransferId == result.Id) &&
        result.Status is "requested" or "approved" or "cancelled" or "in_transit" or "partially_received" or "received";

    private static async Task<T> StorageAsync<T>(Func<T> action, CancellationToken ct)
    {
        // The OS-backed protected-aggregate lock is nonwaiting. Brief bounded
        // retries handle a cooperating process holding it; persistent errors
        // remain errors and cannot clear or repurpose a durable intent.
        for (var retries = 0; ; retries++)
        {
            ct.ThrowIfCancellationRequested();
            try { return action(); }
            catch (IOException) when (retries < 6) { await Task.Delay(TimeSpan.FromMilliseconds(20 * (retries + 1)), ct); }
        }
    }

    private sealed record Authenticated(TransferScope Scope, long SelectionStamp, DesktopSessionState State);

    private sealed class PinnedSessionReader(BranchTransferAttemptCoordinator owner, DesktopBranchSelection selection,
        Authenticated expected) : IUserSessionStore
    {
        public async Task<DesktopSessionState?> LoadAsync(CancellationToken cancellationToken = default) =>
            await owner.DemandPinnedSessionAsync(expected, selection, cancellationToken);
        public Task SaveAsync(DesktopSessionState state, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ClearAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
