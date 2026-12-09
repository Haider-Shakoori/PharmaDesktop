using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.Sync;

/// <summary>
/// Online-only workspace lifecycle. A branch preview is not a signed offline
/// grant or authority over the installed pharmacy database. All operations
/// require fresh server scope; this class never writes a local database.
/// The caller owns the transport and must dispose it after closing the workspace.
/// </summary>
public sealed class ConnectedWindowsWorkspace(ConnectedWindowsSession session, ConnectedWindowsSyncTransport transport)
{
    private readonly object _state = new();
    private readonly SemaphoreSlim _operations = new(1, 1);
    private BranchSyncScope? _scope;
    private long _generation;
    private bool _closed;

    public bool HasLiveSession
    {
        get { lock (_state) return !_closed && session.ExpiresAt > DateTimeOffset.UtcNow; }
    }

    public void ClearSelection()
    {
        lock (_state) { _scope = null; _generation++; }
    }

    public void Close()
    {
        lock (_state) { _closed = true; _scope = null; _generation++; }
    }

    public async Task<BranchSyncScope> SelectAsync(string branchId, CancellationToken ct = default)
    {
        await _operations.WaitAsync(ct);
        try
        {
            long generation;
            lock (_state)
            {
                DemandLive();
                _scope = null;
                generation = ++_generation;
            }
            if (!(await transport.GetPolicyAsync(ct)).Enabled)
                throw Denied();
            var selected = await transport.SelectScopeAsync(branchId, ct);
            string? cursor = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var confirmed = false;
            for (var pageNumber = 0; pageNumber < 40; pageNumber++)
            {
                var page = await transport.PullBranchAsync(session.AccessToken, selected.Revision, "branches", cursor, 250, ct);
                if (page.Records.Any(row => row.ServerId == selected.BranchId))
                {
                    confirmed = true;
                    break;
                }
                if (!page.HasMore || string.IsNullOrWhiteSpace(page.NextCursor) || !seen.Add(page.NextCursor))
                    break;
                cursor = page.NextCursor;
            }
            if (!confirmed) throw Denied();
            lock (_state)
            {
                DemandGeneration(generation);
                _scope = selected;
                return selected;
            }
        }
        catch { ClearSelection(); throw; }
        finally { _operations.Release(); }
    }

    public async Task<BranchSyncScope> VerifyCurrentAsync(CancellationToken ct = default)
    {
        await _operations.WaitAsync(ct);
        try { return (await VerifyAsync(ct)).Scope; }
        catch { ClearSelection(); throw; }
        finally { _operations.Release(); }
    }

    public async Task<ConnectedWindowsDashboardSnapshot> ReadDashboardAsync(CancellationToken ct = default)
    {
        await _operations.WaitAsync(ct);
        try
        {
            var (scope, generation) = await VerifyAsync(ct);
            var snapshot = await transport.ReadDashboardAsync(scope, ct);
            // Do not publish a late result after branch selection or logout.
            var (current, verifiedGeneration) = await VerifyAsync(ct);
            lock (_state)
            {
                DemandGeneration(generation);
                if (verifiedGeneration != generation || !current.Matches(scope)) throw Denied();
                return snapshot;
            }
        }
        catch { ClearSelection(); throw; }
        finally { _operations.Release(); }
    }

    public async Task<ConnectedPosCatalog> SearchPosAsync(string location, string query, CancellationToken ct = default)
    {
        await _operations.WaitAsync(ct);
        try
        {
            var (scope, generation) = await VerifyAsync(ct);
            var catalog = await transport.ReadPosCatalogAsync(scope, location, query, ct);
            var (current, verifiedGeneration) = await VerifyAsync(ct);
            lock (_state)
            {
                DemandGeneration(generation);
                if (verifiedGeneration != generation || !current.Matches(scope)) throw Denied();
                return catalog;
            }
        }
        catch { ClearSelection(); throw; }
        finally { _operations.Release(); }
    }

    public Task<ConnectedPosReceipt> ReadPosReceiptAsync(string location, string sale, string key, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.ReadPosReceiptAsync(scope, location, sale, key, token), ct);

    public Task<ConnectedPosCustomers> SearchPosCustomersAsync(string location, string search, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.ReadPosCustomersAsync(scope, location, search, token), ct);

    public Task<ConnectedSaleReturnSource> ReadSaleReturnSourceAsync(string location, string number, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.ReadSaleReturnSourceAsync(scope, location, number, token), ct);

    public Task<ConnectedSaleReturnQuote> ReadSaleReturnQuoteAsync(string location, ConnectedSaleReturnSource source,
        IReadOnlyList<(string LineId, decimal Quantity)> lines, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.ReadSaleReturnQuoteAsync(scope, location, source, lines, token), ct);

    public Task<ConnectedAdministration> ReadAdministrationAsync(string location, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.ReadAdministrationAsync(scope, location, token), ct);

    public Task<ConnectedDetailedReport> ReadDetailedReportAsync(string location, string kind, DateOnly from, DateOnly to,
        string? after = null, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.ReadDetailedReportAsync(scope, location, kind, from, to, after, token), ct);

    public Task<ConnectedHistoricalFinance> ReadHistoricalFinanceAsync(string location, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.ReadHistoricalFinanceAsync(scope, location, from, to, token), ct);

    public Task<ConnectedFinanceSnapshot> ReadFinanceAsync(string location, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.ReadFinanceAsync(scope, location, token), ct);

    public Task<ConnectedTransferSnapshot> ReadTransfersAsync(string location, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.ReadTransfersAsync(scope, location, token), ct);

    public Task<ConnectedSettlementChoices> SearchSettlementChoicesAsync(string location, string kind, string search, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.ReadSettlementChoicesAsync(scope, location, kind, search, token), ct);

    public Task<ConnectedPurchaseChoices> SearchPurchaseChoicesAsync(string location, string kind, string search, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.ReadPurchaseChoicesAsync(scope, location, kind, search, token), ct);

    public async Task<ConnectedStockSnapshot> ReadStockWorkspaceAsync(string location, string query, CancellationToken ct = default)
    {
        await _operations.WaitAsync(ct);
        try
        {
            var (scope, generation) = await VerifyAsync(ct);
            var snapshot = await transport.ReadStockWorkspaceAsync(scope, location, query, ct);
            var (current, verifiedGeneration) = await VerifyAsync(ct);
            lock (_state)
            {
                DemandGeneration(generation);
                if (verifiedGeneration != generation || !current.Matches(scope)) throw Denied();
                return snapshot;
            }
        }
        catch { ClearSelection(); throw; }
        finally { _operations.Release(); }
    }

    public Task<IReadOnlyList<ConnectedReturnSource>> ReadReturnSourcesAsync(string location, ConnectedPurchaseInvoice invoice, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.ReadReturnSourcesAsync(scope, location, invoice, token), ct);

    public Task<ConnectedReturnQuote> PreviewReturnAsync(string location, ConnectedPurchaseInvoice invoice, ConnectedReturnSource source,
        decimal quantity, bool refundable, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.PreviewReturnAsync(scope, location, invoice, source, quantity, refundable, token), ct);

    public Task<ConnectedCorrectionOriginal> ReadCorrectionOriginalAsync(string location, ConnectedPurchaseInvoice invoice, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.ReadCorrectionOriginalAsync(scope, location, invoice, token), ct);

    public Task<IReadOnlyList<ConnectedCorrectionChoice>> ReadCorrectionChoicesAsync(string location, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.ReadCorrectionChoicesAsync(scope, location, token), ct);

    public Task<ConnectedCorrectionDraft> ReadCorrectionDraftAsync(string location, string draft, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.ReadCorrectionDraftAsync(scope, location, draft, token), ct);

    public Task<ConnectedCorrectionMedicineResults> SearchCorrectionMedicinesAsync(string location, string draft, string search, CancellationToken ct = default) =>
        ReadPurchaseAsync((scope, token) => transport.SearchCorrectionMedicinesAsync(scope, location, draft, search, token), ct);

    private async Task<T> ReadPurchaseAsync<T>(Func<BranchSyncScope, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        await _operations.WaitAsync(ct);
        try
        {
            var (scope, generation) = await VerifyAsync(ct);
            var result = await read(scope, ct);
            var (current, verifiedGeneration) = await VerifyAsync(ct);
            lock (_state)
            {
                DemandGeneration(generation);
                if (verifiedGeneration != generation || !current.Matches(scope)) throw Denied();
                return result;
            }
        }
        catch { ClearSelection(); throw; }
        finally { _operations.Release(); }
    }

    // An operational caller must retain its original durable sale until this
    // returns an accepted matching acknowledgement. Never construct a local
    // sale or grant offline posting rights here.
    public async Task<CloudSyncPushAcknowledgement> SubmitOriginalSaleAsync(
        CloudSyncOutboxItem original, CancellationToken ct = default) =>
        await SubmitOriginalSaleAsync(original, null, ct);

    internal async Task<CloudSyncPushAcknowledgement> SubmitOriginalSaleAsync(
        CloudSyncOutboxItem original, BranchSyncScope? expected, CancellationToken ct)
    {
        await _operations.WaitAsync(ct);
        try
        {
            var (scope, generation) = await VerifyAsync(ct);
            if (expected is not null && !scope.Matches(expected)) throw Denied();
            using var payload = JsonDocument.Parse(original.PayloadJson);
            var root = payload.RootElement;
            if (!scope.CanPostSales || original.EventType != "sale.completed" ||
                original.TenantId != scope.TenantId || original.ActorUserId != scope.UserId ||
                root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("stock_location_id", out var location) ||
                location.ValueKind != JsonValueKind.String || !scope.IncludesLocation(location.GetString()!) ||
                !root.TryGetProperty("idempotency_key", out var key) || key.ValueKind != JsonValueKind.String ||
                key.GetString() != original.IdempotencyKey)
                throw Denied();
            lock (_state) DemandGeneration(generation);
            var reply = await transport.PushBranchAsync(session.AccessToken, scope.Revision, [original], ct);
            // A delayed acknowledgement after logout/selection change is not
            // authority to clear a local outbox. Retrying remains idempotent.
            lock (_state) DemandGeneration(generation);
            return reply.Single();
        }
        catch { ClearSelection(); throw; }
        finally { _operations.Release(); }
    }

    public Task<CloudSyncPushAcknowledgement> SubmitPurchaseAsync(NativePurchaseCommand command, CancellationToken ct = default) =>
        SubmitExtendedAsync((scope, token) => transport.PushPurchaseAsync(scope, command, token), ct);

    internal Task<CloudSyncPushAcknowledgement> SubmitProtectedPurchaseAsync(NativePurchaseCommand command, BranchSyncScope expected, CancellationToken ct) =>
        SubmitExtendedAsync((scope, token) => transport.PushPurchaseAsync(scope, command, token), ct, expected);

    public Task<CloudSyncPushAcknowledgement> SubmitAdjustmentAsync(CloudSyncOutboxItem original, CancellationToken ct = default) =>
        SubmitExtendedAsync((scope, token) => transport.PushAdjustmentAsync(scope, original, token), ct);

    internal Task<CloudSyncPushAcknowledgement> SubmitProtectedAdjustmentAsync(CloudSyncOutboxItem original, BranchSyncScope expected, CancellationToken ct) =>
        SubmitExtendedAsync((scope, token) => transport.PushAdjustmentAsync(scope, original, token), ct, expected);

    private async Task<CloudSyncPushAcknowledgement> SubmitExtendedAsync(
        Func<BranchSyncScope, CancellationToken, Task<CloudSyncPushAcknowledgement>> send, CancellationToken ct, BranchSyncScope? expected = null)
    {
        await _operations.WaitAsync(ct);
        try
        {
            var (scope, generation) = await VerifyAsync(ct);
            if (expected is not null && !scope.Matches(expected)) throw Denied();
            lock (_state) DemandGeneration(generation);
            var reply = await send(scope, ct);
            lock (_state) DemandGeneration(generation);
            return reply;
        }
        catch { ClearSelection(); throw; }
        finally { _operations.Release(); }
    }

    private async Task<(BranchSyncScope Scope, long Generation)> VerifyAsync(CancellationToken ct)
    {
        BranchSyncScope expected;
        long generation;
        lock (_state)
        {
            DemandLive();
            expected = _scope ?? throw Denied();
            generation = _generation;
        }
        if (!(await transport.GetPolicyAsync(ct)).Enabled)
            throw Denied();
        var fresh = await transport.SelectScopeAsync(expected.BranchId, ct);
        lock (_state)
        {
            DemandGeneration(generation);
            if (fresh.ScopeKey != expected.ScopeKey || fresh.CanPostSales != expected.CanPostSales)
                throw Denied();
            return (expected, generation);
        }
    }

    private void DemandLive()
    {
        if (_closed || session.ExpiresAt <= DateTimeOffset.UtcNow) throw Denied();
    }

    private void DemandGeneration(long expected)
    {
        DemandLive();
        if (_generation != expected) throw Denied();
    }

    private static CloudSyncAuthorizationException Denied() =>
        new("Current connected branch access is unavailable. Retain pending transactions and sign in again.");
}
