using System.Linq.Expressions;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;

namespace BusinessOS.Pharmacy.Persistence.Branches;

/// <summary>
/// Explicit connected branch reads. Do not expose an unscoped DbContext,
/// tracked entity, or fallback to legacy reports through this surface.
/// </summary>
public sealed class BranchOperationalQueries(
    IDbContextFactory<PharmacyDbContext> factory, IBranchReadAuthority authority) : IBranchOperationalQueries
{
    private static readonly Expression<Func<SaleEntity, BranchSaleRow>> Sale = row =>
        new BranchSaleRow(row.Id, row.SaleNumber, row.StockLocationId, row.BusinessDate, row.Status, row.Currency, row.GrandTotal);

    public Task<IReadOnlyList<BranchStockRow>> ListStockAsync(int limit = 100, CancellationToken ct = default) =>
        ListAsync(BranchReadResource.Inventory, limit,
            (db, branch, locations) => db.Set<ProductBatchEntity>().AsNoTracking()
                .Where(row => row.BranchId == branch && row.StockLocation.BranchId == branch &&
                    row.StockLocation.IsActive && locations.Contains(row.StockLocationId))
                .OrderBy(row => row.Id)
                .Select(row => new BranchStockRow(row.Id, row.MedicineId, row.StockLocationId,
                    row.BatchNumber, row.AvailableQuantity, row.Status)), ct);

    public Task<IReadOnlyList<BranchSaleRow>> ListSalesAsync(int limit = 100, CancellationToken ct = default) =>
        ListAsync(BranchReadResource.Sales, limit, (db, branch, locations) => Sales(db, branch, locations)
            .OrderByDescending(row => row.BusinessDate).ThenBy(row => row.Id).Select(Sale), ct);

    public Task<BranchSaleRow?> GetSaleAsync(string saleId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(saleId);
        return ReadAsync(BranchReadResource.Sales, (db, scope, locations) => Sales(db, scope.BranchId, locations)
            .Where(row => row.Id == saleId).Select(Sale).SingleOrDefaultAsync(ct), ct);
    }

    public Task<IReadOnlyList<BranchReceiptRow>> ListReceiptsAsync(int limit = 100, CancellationToken ct = default) =>
        ListAsync(BranchReadResource.GoodsReceipts, limit,
            (db, branch, locations) => db.Set<GoodsReceiptEntity>().AsNoTracking()
                .Where(row => row.StockLocation != null && row.StockLocation.IsActive && row.StockLocation.BranchId == branch &&
                    locations.Contains(row.StockLocationId!))
                .OrderBy(row => row.Id)
                .Select(row => new BranchReceiptRow(row.Id, row.ReceiptNumber, row.StockLocationId!, row.Status)), ct);

    public Task<IReadOnlyList<BranchExpenseRow>> ListExpensesAsync(int limit = 100, CancellationToken ct = default) =>
        ListAsync(BranchReadResource.Expenses, limit,
            (db, branch, locations) => db.Set<ExpenseEntity>().AsNoTracking()
                .Where(row => row.StockLocation != null && row.StockLocation.IsActive && row.StockLocation.BranchId == branch &&
                    locations.Contains(row.StockLocationId!))
                .OrderByDescending(row => row.BusinessDate).ThenBy(row => row.Id)
                .Select(row => new BranchExpenseRow(row.Id, row.ExpenseNumber, row.StockLocationId!,
                    row.BusinessDate, row.Status, row.Currency, row.Amount)), ct);

    public Task<IReadOnlyList<BranchLedgerLineRow>> ListPostedLedgerLinesAsync(int limit = 100, CancellationToken ct = default) =>
        ListAsync(BranchReadResource.PostedLedger, limit,
            (db, branch, locations) => from line in db.Set<JournalLineEntity>().AsNoTracking()
                join location in db.Set<StockLocationEntity>() on line.StockLocationId equals location.Id
                where location.BranchId == branch && location.IsActive && locations.Contains(location.Id) && line.JournalEntry.Status == "posted"
                orderby line.JournalEntry.BusinessDate descending, line.Id
                select new BranchLedgerLineRow(line.Id, line.LedgerAccountId, location.Id,
                    line.JournalEntry.BusinessDate, line.JournalEntry.Currency, line.Debit, line.Credit), ct);

    private static IQueryable<SaleEntity> Sales(PharmacyDbContext db, string branch, string[] locations) =>
        db.Set<SaleEntity>().AsNoTracking().Where(row => row.StockLocation.BranchId == branch && row.StockLocation.IsActive && locations.Contains(row.StockLocationId));

    private Task<IReadOnlyList<T>> ListAsync<T>(BranchReadResource resource, int limit,
        Func<PharmacyDbContext, string, string[], IQueryable<T>> query, CancellationToken ct)
    {
        if (limit < 1 || limit > 500)
            throw new ArgumentOutOfRangeException(nameof(limit), "Expected between 1 and 500 results.");
        return ReadAsync<IReadOnlyList<T>>(resource,
            async (db, scope, locations) => await query(db, scope.BranchId, locations).Take(limit).ToListAsync(ct), ct);
    }

    private async Task<T> ReadAsync<T>(BranchReadResource resource,
        Func<PharmacyDbContext, BranchReadScope, string[], Task<T>> query, CancellationToken ct)
    {
        var scope = authority.DemandCurrent(resource);
        if (scope is null || string.IsNullOrWhiteSpace(scope.BranchId) || string.IsNullOrWhiteSpace(scope.TenantId)
            || scope.DatabaseInstanceId == Guid.Empty || scope.AccessStamp == Guid.Empty || scope.AllowedLocationIds is null)
            throw NotAuthorized();

        var locations = scope.AllowedLocationIds.ToArray();
        await using var db = await factory.CreateDbContextAsync(ct);
        // Keep the identity, active-branch check and data query on one SQLite
        // snapshot; no tracked data or unscoped service leaves this method.
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync(ct);
        await using var snapshot = connection.BeginTransaction(deferred: true);
        await db.Database.UseTransactionAsync(snapshot, ct);
        if (!await db.Set<LocalDatabaseIdentityEntity>().AsNoTracking().AnyAsync(
                row => row.Id == 1 && row.TenantId == scope.TenantId && row.DatabaseInstanceId == scope.DatabaseInstanceId, ct)
            || !await db.Set<BranchEntity>().AsNoTracking().AnyAsync(
                row => row.Id == scope.BranchId && row.IsActive, ct))
            throw NotAuthorized();

        var result = await query(db, scope, locations);
        await snapshot.RollbackAsync(ct);
        var current = authority.DemandCurrent(resource);
        if (current is null || current.AllowedLocationIds is null || (current with { AllowedLocationIds = scope.AllowedLocationIds }) != scope ||
            !locations.ToHashSet(StringComparer.Ordinal).SetEquals(current.AllowedLocationIds))
            throw NotAuthorized();
        ct.ThrowIfCancellationRequested();
        return result;
    }

    private static UnauthorizedAccessException NotAuthorized() =>
        new("An active verified branch and matching local pharmacy are required.");
}
