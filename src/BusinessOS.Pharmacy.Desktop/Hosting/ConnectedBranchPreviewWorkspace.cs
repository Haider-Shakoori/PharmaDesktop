#if DARMALTOON_BRANCH_ASSIGNMENT_PREVIEW
using System.IO;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Persistence;
using BusinessOS.Pharmacy.Persistence.Branches;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

/// <summary>Existing database, read-only SQLite connection, fresh signed grant and no legacy host.</summary>
internal sealed class ConnectedBranchPreviewWorkspace(DesktopBranchCatalogClient catalog,
    IActivationStore activations, IUserSessionStore sessions, IUserSessionService staff,
    IApplicationPaths paths, IClock clock, string signingKey)
{
    internal async Task<IReadOnlyList<string>> ReadAsync(DesktopBranchSelection selection,
        BranchReadResource resource, CancellationToken ct = default)
    {
        var selected = selection.Selected?.Id ?? throw Denied();
        var generation = selection.SelectionVersion;
        var refreshed = await catalog.RefreshOfflineGrantAsync(activations,
            new WindowsOfflineBranchGrantStore(paths, new DesktopOfflineBranchGrantVerifier(signingKey), clock), ct);
        if (refreshed.TenantId != selection.Catalog.TenantId || refreshed.UserId != selection.Catalog.UserId ||
            refreshed.Revision != selection.Catalog.Revision || !refreshed.Branches.Any(x => x.Id == selected) ||
            selection.SelectionVersion != generation || selection.Selected?.Id != selected)
            throw Denied();
        var activation = await activations.LoadAsync(ct) ?? throw Denied();
        var session = await sessions.LoadAsync(ct) ?? throw Denied();
        if (!File.Exists(paths.DatabasePath) || activation.Entitlement.TenantId != refreshed.TenantId ||
            session.User.TenantId != refreshed.TenantId || session.User.UserId != refreshed.UserId)
            throw Denied();

        var options = new DbContextOptionsBuilder<PharmacyDbContext>().UseSqlite(
            new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath, Mode = SqliteOpenMode.ReadOnly,
                Pooling = false, ForeignKeys = true }.ToString()).Options;
        var factory = new ReadOnlyFactory(options);
        var id = await VerifiedBranchDatabaseReader.ReadExistingAsync(factory, refreshed.TenantId, ct);
        var workspace = new WindowsBranchReadWorkspace(new WindowsOfflineBranchGrantStore(paths,
            new DesktopOfflineBranchGrantVerifier(signingKey), clock));
        try
        {
            workspace.Start(activation.LeaseToken, session.AccessToken, id);
            workspace.SelectBranch(selected);
            var queries = new ConnectedBranchReadServices(factory, workspace, staff).Queries;
            IReadOnlyList<string> rows = resource switch
            {
                BranchReadResource.Inventory => (await queries.ListStockAsync(100, ct)).Select(x =>
                    $"{x.MedicineId} · {x.BatchNumber ?? "—"} · {x.Available:0.####} · {x.Status}").ToArray(),
                BranchReadResource.Sales => (await queries.ListSalesAsync(100, ct)).Select(x =>
                    $"{x.Number} · {x.BusinessDate:yyyy-MM-dd} · {x.Total:0.####} {x.Currency} · {x.Status}").ToArray(),
                BranchReadResource.GoodsReceipts => (await queries.ListReceiptsAsync(100, ct)).Select(x =>
                    $"{x.Number} · {x.Status}").ToArray(),
                BranchReadResource.Expenses => (await queries.ListExpensesAsync(100, ct)).Select(x =>
                    $"{x.Number} · {x.BusinessDate:yyyy-MM-dd} · {x.Amount:0.####} {x.Currency} · {x.Status}").ToArray(),
                BranchReadResource.PostedLedger => (await queries.ListPostedLedgerLinesAsync(100, ct)).Select(x =>
                    $"{x.AccountId} · {x.BusinessDate:yyyy-MM-dd} · {x.Debit:0.####} / {x.Credit:0.####} {x.Currency}").ToArray(),
                _ => throw Denied(),
            };
            var current = await sessions.LoadAsync(ct);
            if (current is null || current.AccessToken != session.AccessToken ||
                selection.SelectionVersion != generation || selection.Selected?.Id != selected)
                throw Denied();
            return rows;
        }
        finally { workspace.Close(); }
    }

    private sealed class ReadOnlyFactory(DbContextOptions<PharmacyDbContext> options) : IDbContextFactory<PharmacyDbContext>
    {
        public PharmacyDbContext CreateDbContext() => new(options);
    }

    private static UnauthorizedAccessException Denied() => new("The selected branch or local pharmacy could not be verified.");
}
#endif
