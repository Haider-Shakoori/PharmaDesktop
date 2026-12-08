using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence.Branches;

public enum FinancialReviewOutcome { MatchedHeaders, PendingLocalWork, DifferenceRequiresReview, Unlinked }

public sealed record FinancialHeader(string Key, string LocationId, string Currency, DateOnly BusinessDate,
    string Status, decimal Total, decimal Paid, decimal Due);
public sealed record FinancialReview(FinancialReviewOutcome Outcome, FinancialHeader? Local,
    FinancialHeader Remote);
public sealed record ExpenseJournalReview(FinancialReview Review, bool HasExactBalancedPosting);

/// <summary>Read-only comparison of authenticated remote financial headers against a verified
/// local branch. Header equality is not proof of payment-line or ledger equality.
/// Remote input must come from a current scoped authenticated transport, not arbitrary JSON.
/// Never materializes transactions, changes money, advances cursors or acknowledges events.</summary>
public sealed class ScopedBranchFinancialReconciliation(IDbContextFactory<PharmacyDbContext> database,
    IBranchOperationAuthority workspace, IUserSessionService staff, IClock clock)
{
    public async Task<FinancialReview> ReviewSaleAsync(BranchOperationScope expected, FinancialHeader remote,
        CancellationToken ct = default)
    {
        var scope = Demand(expected, "reports.view");
        Validate(remote);
        if (!scope.Branch.AllowedLocationIds.Contains(remote.LocationId)) throw Denied();
        await using var db = await database.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Set<LocalDatabaseIdentityEntity>().AsNoTracking().AnyAsync(x =>
            x.Id == 1 && x.TenantId == scope.Branch.TenantId && x.DatabaseInstanceId == scope.Branch.DatabaseInstanceId, ct) ||
            !await db.Set<StockLocationEntity>().AsNoTracking().AnyAsync(x => x.Id == remote.LocationId &&
                x.BranchId == scope.Branch.BranchId && x.IsActive && x.Branch.IsActive, ct))
            throw Denied();

        // A server ID need not equal the local ID. Match the original operation key,
        // never the display number or a similar amount. Ambiguous matches are denied.
        var rows = await db.Set<SaleEntity>().AsNoTracking()
            .Where(x => x.IdempotencyKey == remote.Key && x.StockLocationId == remote.LocationId &&
                x.StockLocation.BranchId == scope.Branch.BranchId && x.StockLocation.IsActive)
            .Select(x => new FinancialHeader(x.IdempotencyKey, x.StockLocationId, x.Currency, x.BusinessDate,
                x.Status, x.GrandTotal, x.PaidTotal, x.DueTotal)).Take(2).ToListAsync(ct);
        if (rows.Count > 1) throw Denied();
        var local = rows.SingleOrDefault();
        // Older events may have incomplete ownership. Never declare clean reconciliation
        // while unresolved work could change financial totals.
        var pending = await db.Set<CloudSyncOutboxEntity>().AsNoTracking().AnyAsync(x => x.Status != "synced", ct);
        var outcome = Compare(local, remote, pending);
        await tx.RollbackAsync(ct);
        Demand(expected, "reports.view");
        return new(outcome, local, remote);
    }

    public async Task<ExpenseJournalReview> ReviewExpenseAsync(BranchOperationScope expected,
        FinancialHeader remote, CancellationToken ct = default)
    {
        var scope = Demand(expected, "accounting.manage");
        Validate(remote);
        if (!scope.Branch.AllowedLocationIds.Contains(remote.LocationId) || remote.Paid != remote.Total || remote.Due != 0m)
            throw Denied();
        await using var db = await database.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Set<LocalDatabaseIdentityEntity>().AsNoTracking().AnyAsync(x =>
                x.Id == 1 && x.TenantId == scope.Branch.TenantId && x.DatabaseInstanceId == scope.Branch.DatabaseInstanceId, ct) ||
            !await db.Set<StockLocationEntity>().AsNoTracking().AnyAsync(x => x.Id == remote.LocationId &&
                x.BranchId == scope.Branch.BranchId && x.IsActive && x.Branch.IsActive, ct))
            throw Denied();

        var expenses = await db.Set<ExpenseEntity>().AsNoTracking()
            .Where(x => x.IdempotencyKey == remote.Key && x.StockLocationId == remote.LocationId)
            .Take(2).ToListAsync(ct);
        if (expenses.Count > 1) throw Denied();
        var expense = expenses.SingleOrDefault();
        FinancialHeader? local = expense is null ? null : new(expense.IdempotencyKey, remote.LocationId,
            expense.Currency, expense.BusinessDate, expense.Status, expense.Amount, expense.Amount, 0m);
        var pending = await db.Set<CloudSyncOutboxEntity>().AsNoTracking().AnyAsync(x => x.Status != "synced", ct);
        var outcome = Compare(local, remote, pending);
        var balanced = false;
        if (expense is not null && expense.Status == "posted")
        {
            var journals = await db.Set<JournalEntryEntity>().AsNoTracking().Include(x => x.Lines)
                .Where(x => x.SourceType == "expense" && x.SourceId == expense.Id).Take(2).ToListAsync(ct);
            if (journals.Count == 1)
            {
                var journal = journals[0];
                balanced = journal.Status == "posted" && journal.SourceEvent == "posted" &&
                    journal.Currency == expense.Currency && journal.BusinessDate == expense.BusinessDate &&
                    journal.TotalDebit == expense.Amount && journal.TotalCredit == expense.Amount &&
                    journal.Lines.Count == 2 && journal.Lines.All(x => x.StockLocationId == remote.LocationId) &&
                    journal.Lines.Count(x => x.LedgerAccountId == expense.ExpenseAccountId &&
                        x.Debit == expense.Amount && x.Credit == 0m) == 1 &&
                    journal.Lines.Count(x => x.LedgerAccountId == expense.PaymentAccountId &&
                        x.Credit == expense.Amount && x.Debit == 0m) == 1;
            }
        }
        if (outcome == FinancialReviewOutcome.MatchedHeaders && !balanced)
            outcome = FinancialReviewOutcome.DifferenceRequiresReview;
        await tx.RollbackAsync(ct);
        Demand(expected, "accounting.manage");
        return new(new(outcome, local, remote), balanced);
    }

    public static FinancialReviewOutcome Compare(FinancialHeader? local, FinancialHeader remote, bool pending)
    {
        Validate(remote);
        if (local is not null)
        {
            Validate(local);
            if (local.Key != remote.Key || local.LocationId != remote.LocationId) throw Denied();
        }
        if (pending) return FinancialReviewOutcome.PendingLocalWork;
        if (local is null) return FinancialReviewOutcome.Unlinked;
        return local == remote ? FinancialReviewOutcome.MatchedHeaders : FinancialReviewOutcome.DifferenceRequiresReview;
    }

    private BranchOperationScope Demand(BranchOperationScope expected, string permission) => workspace.WithCurrent(current =>
    {
        var user = staff.Current;
        if (user is null || !user.IsValidAt(clock.UtcNow) || user.UserId != current.UserId ||
            user.TenantId != current.Branch.TenantId || user.ActivationId != current.ActivationId ||
            user.DeviceId != current.DeviceId || !user.Permissions.Contains(permission) ||
            !current.Permissions.Contains(permission) || current.Branch.DatabaseInstanceId == Guid.Empty ||
            current.Branch.AccessStamp == Guid.Empty || current.Revision is null ||
            current.UserId != expected.UserId || current.ActivationId != expected.ActivationId ||
            current.DeviceId != expected.DeviceId || current.Revision != expected.Revision ||
            current.SessionBinding != expected.SessionBinding ||
            current.Branch != (expected.Branch with { AllowedLocationIds = current.Branch.AllowedLocationIds }) ||
            !current.Branch.AllowedLocationIds.SetEquals(expected.Branch.AllowedLocationIds))
            throw Denied();
        return current;
    });

    private static void Validate(FinancialHeader row)
    {
        if (string.IsNullOrWhiteSpace(row.Key) || row.Key.Length > 191 ||
            string.IsNullOrWhiteSpace(row.LocationId) || row.Currency is not { Length: 3 } ||
            row.Currency.Any(c => c is < 'A' or > 'Z') || row.BusinessDate == default ||
            string.IsNullOrWhiteSpace(row.Status) || row.Total < 0 || row.Paid < 0 || row.Due < 0 ||
            decimal.Round(row.Total, 4) != row.Total || decimal.Round(row.Paid, 4) != row.Paid ||
            decimal.Round(row.Due, 4) != row.Due || row.Paid > row.Total || row.Due != row.Total - row.Paid)
            throw Denied();
    }

    private static UnauthorizedAccessException Denied() =>
        new("The exact current branch financial header could not be verified.");
}
