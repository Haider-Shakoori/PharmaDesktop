using BusinessOS.Pharmacy.Application.Abstractions.Accounting;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

internal sealed class ExpenseService : IExpenseService
{
    private readonly IDbContextFactory<PharmacyDbContext> _factory; private readonly IPermissionAuthorizer _permissions;
    private readonly IUserSessionService _sessions; private readonly IClock _clock; private readonly AccountingProvisioner _provisioner; private readonly LedgerPostingService _ledger;
    private readonly IBranchExpenseAuthority? _branchAuthority;
    public ExpenseService(IDbContextFactory<PharmacyDbContext> factory,IPermissionAuthorizer permissions,IUserSessionService sessions,IClock clock,AccountingProvisioner provisioner,LedgerPostingService ledger,
        IBranchExpenseAuthority? branchAuthority = null)
    { _factory=factory;_permissions=permissions;_sessions=sessions;_clock=clock;_provisioner=provisioner;_ledger=ledger; _branchAuthority=branchAuthority; }

    public async Task EnsureDefaultsAsync(CancellationToken ct=default)
    {
        _permissions.Demand("accounting.manage");
        var session = _sessions.Current;
        var branch = _branchAuthority?.DemandCurrentExpenseScope();
        if (branch is null)
            await _provisioner.EnsureDefaultsAsync(ct);
        else
        {
            await using var c = await _factory.CreateDbContextAsync(ct);
            await VerifyDatabaseAsync(c, branch, session, ct);
        }
    }
    public async Task<ExpenseReferenceData> GetReferenceDataAsync(CancellationToken ct=default)
    {
        _permissions.Demand("accounting.manage");
        var session = _sessions.Current;
        var branch = _branchAuthority?.DemandCurrentExpenseScope();
        if (branch is null) await _provisioner.EnsureDefaultsAsync(ct);
        await using var c=await _factory.CreateDbContextAsync(ct);
        if (branch is not null) await VerifyDatabaseAsync(c, branch, session, ct);
        var accounts=await c.Set<LedgerAccountEntity>().AsNoTracking().Where(x=>x.IsActive).OrderBy(x=>x.Code).ToListAsync(ct);
        var locationQuery = c.Set<StockLocationEntity>().AsNoTracking().Include(x=>x.Branch)
            .Where(x=>x.IsActive&&x.Branch.IsActive);
        if (branch is not null)
            locationQuery = locationQuery.Where(x => x.Id == branch.StockLocationId && x.BranchId == branch.BranchId);
        var locations=await locationQuery.OrderByDescending(x=>x.IsDefault).ThenBy(x=>x.Name)
            .Select(x=>new ExpenseLocationItem(x.Id,x.Name,x.Branch.Name,x.IsDefault)).ToListAsync(ct);
        var categories=await c.Set<ExpenseCategoryEntity>().AsNoTracking()
            .Where(x=>x.IsActive).OrderBy(x=>x.Name)
            .Select(x=>new ExpenseCategoryItem(x.Id,x.Name)).ToListAsync(ct);
        LedgerAccountItem Map(LedgerAccountEntity x)=>new(x.Id,x.Code,x.Name,x.Type,x.NormalBalance,x.SystemKey,x.Currency,x.IsSystem,x.IsActive);
        if (branch is not null) RecheckScope(branch, session);
        return new ExpenseReferenceData(accounts.Where(x=>x.Type=="expense").Select(Map).ToList(),accounts.Where(IsPaymentAccount).Select(Map).ToList(),locations,categories);
    }

    public async Task<ExpenseCategoryItem> CreateCategoryAsync(string name,CancellationToken ct=default)
    {
        _permissions.Demand("accounting.manage");
        if (_branchAuthority is not null) throw BranchDenied();
        var clean=Norm(name,100)??throw new ArgumentException("Enter an expense category name.",nameof(name));
        var normalized=clean.ToUpperInvariant();
        var actor=_sessions.Current?.UserId??throw new InvalidOperationException("A pharmacy user must be signed in.");
        await using var c=await _factory.CreateDbContextAsync(ct);
        await using var tx=await InventoryWriteTransaction.BeginAsync(c,ct);
        if(await c.Set<ExpenseCategoryEntity>().AnyAsync(x=>x.NormalizedName==normalized,ct))
            throw new InvalidOperationException("An expense category with this name already exists.");
        var now=_clock.UtcNow;
        var category=new ExpenseCategoryEntity
        {
            Id=Guid.CreateVersion7().ToString(),Name=clean,NormalizedName=normalized,
            IsActive=true,CreatedAt=now,UpdatedAt=now
        };
        c.Add(category);
        await c.SaveChangesAsync(ct);
        await InventoryWriteTransaction.CommitAsync(c, tx, ct);
        return new ExpenseCategoryItem(category.Id,category.Name);
    }

    public async Task<ExpenseDetail> PostAsync(PostExpenseRequest r,CancellationToken ct=default)
    {
        _permissions.Demand("accounting.manage"); Validate(r);
        var branch = _branchAuthority?.DemandCurrentExpenseScope();
        if (branch is null) await _provisioner.EnsureDefaultsAsync(ct);
        var session = _sessions.Current;
        var actor = GetActor(branch, session);
        await using var c=await _factory.CreateDbContextAsync(ct); await using var tx=await InventoryWriteTransaction.BeginAsync(c,ct);
        if (branch is not null)
        {
            if (r.StockLocationId != branch.StockLocationId) throw BranchDenied();
            await VerifyDatabaseAsync(c, branch, session, ct);
        }

        var key = r.IdempotencyKey.Trim();
        var existing=await ScopedExpenses(c, branch).AsNoTracking().SingleOrDefaultAsync(x=>x.IdempotencyKey==key,ct);
        if (existing is not null)
        {
            if (branch is not null && !MatchesReplay(existing, r, actor)) throw BranchDenied();
            await CommitAsync(c, tx, branch, session, ct);
            return ToDetail(existing);
        }
        if (branch is not null && await c.Set<ExpenseEntity>().AsNoTracking().AnyAsync(x => x.IdempotencyKey == key, ct))
            throw BranchDenied();
        var expense=await c.Set<LedgerAccountEntity>().SingleOrDefaultAsync(x=>x.Id==r.ExpenseAccountId&&x.IsActive,ct)??throw new InvalidOperationException("Expense account was not found or is inactive.");
        var payment=await c.Set<LedgerAccountEntity>().SingleOrDefaultAsync(x=>x.Id==r.PaymentAccountId&&x.IsActive,ct)??throw new InvalidOperationException("Payment account was not found or is inactive.");
        if(expense.Type!="expense") throw new InvalidOperationException("Select an expense account.");
        if(!IsPaymentAccount(payment)) throw new InvalidOperationException("Select a cash, bank, mobile, hawala, or other settlement asset account.");
        if(r.CategoryId is not null && !await c.Set<ExpenseCategoryEntity>().AnyAsync(x=>x.Id==r.CategoryId&&x.IsActive,ct))
            throw new InvalidOperationException("Select an active expense category.");
        StockLocationEntity? location=null;
        if(!string.IsNullOrWhiteSpace(r.StockLocationId)) location=await c.Set<StockLocationEntity>().SingleOrDefaultAsync(x=>x.Id==r.StockLocationId&&x.IsActive,ct)??throw new InvalidOperationException("Stock location was not found or is inactive.");
        var now=_clock.UtcNow; var amount=Scale(r.Amount); var currency=r.Currency.Trim().ToUpperInvariant();
        var row=new ExpenseEntity
        {
            Id=Guid.CreateVersion7().ToString(),ExpenseNumber=$"EXP-{r.BusinessDate:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..10].ToUpperInvariant()}",
            ExpenseAccountId=expense.Id,PaymentAccountId=payment.Id,CategoryId=r.CategoryId,StockLocationId=location?.Id,BusinessDate=r.BusinessDate,Currency=currency,Amount=amount,
            Payee=Norm(r.Payee,180),Reference=Norm(r.Reference,160),Notes=Norm(r.Notes,2000),Status="posted",IdempotencyKey=r.IdempotencyKey.Trim(),
            CreatedBy=actor,PostedAt=now,CreatedAt=now,UpdatedAt=now
        };
        c.Add(row);
        await _ledger.PostAsync(c,new JournalPostDraft(r.BusinessDate,now,currency,"expense",row.Id,"posted",row.ExpenseNumber,$"accounting:expense:{row.Id}",row.Reference,$"Expense {row.ExpenseNumber}{(row.Payee is null?"":$" · {row.Payee}")}",actor),
            [new JournalLineDraft(expense,row.StockLocationId,amount,0m,Memo:row.Notes??"Operating expense"),new JournalLineDraft(payment,row.StockLocationId,0m,amount,Memo:"Expense settlement")],ct);
        await c.SaveChangesAsync(ct);
        if (branch is not null)
        {
            var result = await ScopedExpenses(c, branch).AsNoTracking().SingleOrDefaultAsync(x => x.Id == row.Id, ct)
                ?? throw BranchDenied();
            await CommitAsync(c, tx, branch, session, ct);
            return ToDetail(result);
        }
        await InventoryWriteTransaction.CommitAsync(c, tx, ct);
        await using var read=await _factory.CreateDbContextAsync(ct); return ToDetail(await ExpenseQuery(read).AsNoTracking().SingleAsync(x=>x.Id==row.Id,ct));
    }

    public async Task<ExpenseDetail> ReverseAsync(string expenseId,string reason,CancellationToken ct=default)
    {
        _permissions.Demand("accounting.manage"); ArgumentException.ThrowIfNullOrWhiteSpace(expenseId);
        reason=reason?.Trim()??""; if(reason.Length<3||reason.Length>2000) throw new ArgumentOutOfRangeException(nameof(reason));
        var branch = _branchAuthority?.DemandCurrentExpenseScope();
        var session = _sessions.Current;
        var actor = GetActor(branch, session);
        await using var c=await _factory.CreateDbContextAsync(ct); await using var tx=await InventoryWriteTransaction.BeginAsync(c,ct);
        if (branch is not null) await VerifyDatabaseAsync(c, branch, session, ct);
        var row=await ScopedExpenses(c, branch).SingleOrDefaultAsync(x=>x.Id==expenseId,ct)
            ?? throw MissingExpense(branch);
        if(row.Status=="reversed"){await CommitAsync(c, tx, branch, session, ct);return ToDetail(row);}
        var journal=await c.Set<JournalEntryEntity>().Include(x=>x.Lines).ThenInclude(x=>x.LedgerAccount).SingleAsync(x=>x.SourceType=="expense"&&x.SourceId==row.Id&&x.SourceEvent=="posted"&&x.Status=="posted",ct);
        await _ledger.ReverseAsync(c,journal,reason,actor,ct);
        row.Status="reversed"; row.ReversedAt=_clock.UtcNow; row.UpdatedAt=_clock.UtcNow; await c.SaveChangesAsync(ct);
        if (branch is not null && !await ScopedExpenses(c, branch).AnyAsync(x => x.Id == row.Id, ct)) throw BranchDenied();
        await CommitAsync(c, tx, branch, session, ct);
        return ToDetail(row);
    }

    public async Task<ExpenseDetail> AmendAsync(string expenseId,PostExpenseRequest r,string reason,CancellationToken ct=default)
    {
        _permissions.Demand("accounting.manage");
        ArgumentException.ThrowIfNullOrWhiteSpace(expenseId);
        Validate(r);
        reason=reason?.Trim()??"";
        if(reason.Length<3||reason.Length>2000) throw new ArgumentOutOfRangeException(nameof(reason));
        var branch = _branchAuthority?.DemandCurrentExpenseScope();
        if (branch is null) await _provisioner.EnsureDefaultsAsync(ct);
        var session = _sessions.Current;
        var actor = GetActor(branch, session);

        await using var c=await _factory.CreateDbContextAsync(ct);
        await using var tx=await InventoryWriteTransaction.BeginAsync(c,ct);
        if (branch is not null)
        {
            if (r.StockLocationId != branch.StockLocationId) throw BranchDenied();
            await VerifyDatabaseAsync(c, branch, session, ct);
            if (await c.Set<ExpenseEntity>().AsNoTracking().AnyAsync(x => x.IdempotencyKey == r.IdempotencyKey.Trim(), ct))
                throw BranchDenied();
        }

        var original=await ScopedExpenses(c, branch).SingleOrDefaultAsync(x=>x.Id==expenseId,ct)
            ?? throw MissingExpense(branch);
        if(original.Status!="posted")
            throw new InvalidOperationException("Only a posted expense can be updated.");

        var expense=await c.Set<LedgerAccountEntity>().SingleOrDefaultAsync(x=>x.Id==r.ExpenseAccountId&&x.IsActive,ct)
            ??throw new InvalidOperationException("Expense account was not found or is inactive.");
        var payment=await c.Set<LedgerAccountEntity>().SingleOrDefaultAsync(x=>x.Id==r.PaymentAccountId&&x.IsActive,ct)
            ??throw new InvalidOperationException("Payment account was not found or is inactive.");
        if(expense.Type!="expense") throw new InvalidOperationException("Select an expense account.");
        if(!IsPaymentAccount(payment)) throw new InvalidOperationException("Select a cash, bank, mobile, hawala, or other settlement asset account.");
        if(r.CategoryId is not null && !await c.Set<ExpenseCategoryEntity>().AnyAsync(x=>x.Id==r.CategoryId&&x.IsActive,ct))
            throw new InvalidOperationException("Select an active expense category.");

        StockLocationEntity? location=null;
        if(!string.IsNullOrWhiteSpace(r.StockLocationId))
            location=await c.Set<StockLocationEntity>().SingleOrDefaultAsync(x=>x.Id==r.StockLocationId&&x.IsActive,ct)
                ??throw new InvalidOperationException("Stock location was not found or is inactive.");

        var journal=await c.Set<JournalEntryEntity>()
            .Include(x=>x.Lines).ThenInclude(x=>x.LedgerAccount)
            .SingleAsync(x=>x.SourceType=="expense"&&x.SourceId==original.Id&&x.SourceEvent=="posted"&&x.Status=="posted",ct);
        await _ledger.ReverseAsync(c,journal,reason,actor,ct);

        var now=_clock.UtcNow;
        original.Status="reversed";
        original.ReversedAt=now;
        original.UpdatedAt=now;

        var amount=Scale(r.Amount);
        var currency=r.Currency.Trim().ToUpperInvariant();
        var replacement=new ExpenseEntity
        {
            Id=Guid.CreateVersion7().ToString(),
            ExpenseNumber=$"EXP-{r.BusinessDate:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..10].ToUpperInvariant()}",
            ExpenseAccountId=expense.Id,
            PaymentAccountId=payment.Id,
            CategoryId=r.CategoryId,
            StockLocationId=location?.Id,
            BusinessDate=r.BusinessDate,
            Currency=currency,
            Amount=amount,
            Payee=Norm(r.Payee,180),
            Reference=Norm(r.Reference,160),
            Notes=Norm(r.Notes,2000),
            Status="posted",
            IdempotencyKey=r.IdempotencyKey.Trim(),
            CreatedBy=actor,
            PostedAt=now,
            CreatedAt=now,
            UpdatedAt=now
        };
        c.Add(replacement);

        await _ledger.PostAsync(c,new JournalPostDraft(
            r.BusinessDate,now,currency,"expense",replacement.Id,"posted",replacement.ExpenseNumber,
            $"accounting:expense:{replacement.Id}",replacement.Reference,
            $"Expense {replacement.ExpenseNumber}{(replacement.Payee is null?"":$" · {replacement.Payee}")} · amended from {original.ExpenseNumber}",actor),
            [
                new JournalLineDraft(expense,replacement.StockLocationId,amount,0m,Memo:replacement.Notes??"Operating expense"),
                new JournalLineDraft(payment,replacement.StockLocationId,0m,amount,Memo:$"Expense settlement · amended from {original.ExpenseNumber}")
            ],ct);

        await c.SaveChangesAsync(ct);
        if (branch is not null)
        {
            if (!await ScopedExpenses(c, branch).AnyAsync(x => x.Id == original.Id, ct)) throw BranchDenied();
            var result = await ScopedExpenses(c, branch).AsNoTracking().SingleOrDefaultAsync(x => x.Id == replacement.Id, ct)
                ?? throw BranchDenied();
            await CommitAsync(c, tx, branch, session, ct);
            return ToDetail(result);
        }
        await InventoryWriteTransaction.CommitAsync(c, tx, ct);

        await using var read=await _factory.CreateDbContextAsync(ct);
        return ToDetail(await ExpenseQuery(read).AsNoTracking().SingleAsync(x=>x.Id==replacement.Id,ct));
    }

    public async Task<IReadOnlyList<ExpenseListItem>> SearchAsync(ExpenseSearchFilter f,CancellationToken ct=default)
    {
        _permissions.Demand("accounting.manage"); ArgumentNullException.ThrowIfNull(f); var take=Math.Clamp(f.Take,1,1000); var search=Norm(f.Search,180); var status=Norm(f.Status,24)?.ToLowerInvariant();
        var session = _sessions.Current;
        var branch = _branchAuthority?.DemandCurrentExpenseScope();
        await using var c=await _factory.CreateDbContextAsync(ct);
        if (branch is not null) await VerifyDatabaseAsync(c, branch, session, ct);
        var q=ScopedExpenses(c, branch).AsNoTracking();
        if(f.From is not null) q=q.Where(x=>x.BusinessDate>=f.From); if(f.To is not null) q=q.Where(x=>x.BusinessDate<=f.To); if(status is not null) q=q.Where(x=>x.Status==status);
        if(search is not null){var p=$"%{search}%";q=q.Where(x=>EF.Functions.Like(x.ExpenseNumber,p)||(x.Payee!=null&&EF.Functions.Like(x.Payee,p))||(x.Reference!=null&&EF.Functions.Like(x.Reference,p)));}
        var rows = await q.OrderByDescending(x=>x.BusinessDate).ThenByDescending(x=>x.Id).Take(take).ToListAsync(ct);
        if (branch is not null) RecheckScope(branch, session);
        return rows.Select(ToListProjection).ToList();
    }
    public async Task<ExpenseDetail?> GetAsync(string id,CancellationToken ct=default)
    {
        _permissions.Demand("accounting.manage");
        var session = _sessions.Current;
        var branch = _branchAuthority?.DemandCurrentExpenseScope();
        await using var c=await _factory.CreateDbContextAsync(ct);
        if (branch is not null) await VerifyDatabaseAsync(c, branch, session, ct);
        var x=await ScopedExpenses(c, branch).AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
        if (branch is not null) RecheckScope(branch, session);
        return x is null ? null : ToDetail(x);
    }
    public async Task<IReadOnlyList<JournalEntryDetail>> GetJournalsAsync(string expenseId,CancellationToken ct=default)
    {
        _permissions.Demand("accounting.manage");
        var session = _sessions.Current;
        var branch = _branchAuthority?.DemandCurrentExpenseScope();
        await using var c=await _factory.CreateDbContextAsync(ct);
        var rows = c.Set<JournalEntryEntity>().AsNoTracking()
            .Include(x=>x.Lines).ThenInclude(x=>x.LedgerAccount).Where(x=>x.SourceType=="expense"&&x.SourceId==expenseId);
        if (branch is not null)
        {
            await VerifyDatabaseAsync(c, branch, session, ct);
            // Join against the scoped source within the same SELECT as the journal read.
            var sources = ScopedExpenses(c, branch);
            rows = rows.Where(x => sources.Any(source => source.Id == x.SourceId));
        }
        var result = await rows.OrderBy(x=>x.Id).ToListAsync(ct);
        if (branch is not null) RecheckScope(branch, session);
        return result.Select(ToJournal).ToList();
    }

    private static IQueryable<ExpenseEntity> ScopedExpenses(PharmacyDbContext c, BranchExpenseScope? branch)
    {
        var rows = ExpenseQuery(c);
        if (branch is null) return rows;
        var locationId = branch.StockLocationId;
        var branchId = branch.BranchId;
        var journals = c.Set<JournalEntryEntity>().Where(j => j.SourceType == "expense");
        return rows.Where(x => x.StockLocationId == locationId && x.StockLocation != null &&
            x.StockLocation.BranchId == branchId && x.StockLocation.IsActive && x.StockLocation.Branch.IsActive &&
            journals.Any(j => j.SourceId == x.Id && j.SourceEvent == "posted") &&
            !journals.Any(j => j.SourceId == x.Id &&
                (!j.Lines.Any() || j.Lines.Any(l => l.StockLocationId == null || l.StockLocationId != locationId))));
    }

    private static bool MatchesReplay(ExpenseEntity existing, PostExpenseRequest request, string actor) =>
        existing.CreatedBy == actor && existing.StockLocationId == request.StockLocationId &&
        existing.BusinessDate == request.BusinessDate && existing.ExpenseAccountId == request.ExpenseAccountId &&
        existing.PaymentAccountId == request.PaymentAccountId && existing.CategoryId == request.CategoryId &&
        existing.Currency == request.Currency.Trim().ToUpperInvariant() && existing.Amount == Scale(request.Amount) &&
        existing.Payee == Norm(request.Payee, 180) && existing.Reference == Norm(request.Reference, 160) &&
        existing.Notes == Norm(request.Notes, 2000);

    private static string GetActor(BranchExpenseScope? branch, UserSessionSnapshot? session) =>
        session?.UserId ?? throw MissingActor(branch);

    private static Exception MissingActor(BranchExpenseScope? branch) => branch is null
        ? new InvalidOperationException("A pharmacy user must be signed in.") : BranchDenied();

    private static Exception MissingExpense(BranchExpenseScope? branch) => branch is null
        ? new InvalidOperationException("Expense was not found.") : BranchDenied();

    private async Task VerifyDatabaseAsync(PharmacyDbContext c, BranchExpenseScope branch,
        UserSessionSnapshot? session, CancellationToken ct)
    {
        RecheckScope(branch, session);
        var db = await c.Set<LocalDatabaseIdentityEntity>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
        if (db is null || db.TenantId != branch.TenantId || db.DatabaseInstanceId != branch.DatabaseInstanceId ||
            !await c.Set<StockLocationEntity>().AsNoTracking().AnyAsync(x =>
                x.Id == branch.StockLocationId && x.BranchId == branch.BranchId && x.IsActive && x.Branch.IsActive, ct))
            throw BranchDenied();
    }

    private void RecheckScope(BranchExpenseScope expected, UserSessionSnapshot? session)
    {
        var active = _sessions.Current;
        if (_branchAuthority!.DemandCurrentExpenseScope() != expected || session is null || active is null ||
            expected.DatabaseInstanceId == Guid.Empty || expected.AccessStamp == Guid.Empty ||
            string.IsNullOrWhiteSpace(expected.TenantId) || string.IsNullOrWhiteSpace(expected.UserId) ||
            string.IsNullOrWhiteSpace(expected.ActivationId) || string.IsNullOrWhiteSpace(expected.DeviceId) ||
            string.IsNullOrWhiteSpace(expected.BranchId) || string.IsNullOrWhiteSpace(expected.StockLocationId) ||
            session.UserId != expected.UserId || session.TenantId != expected.TenantId ||
            session.DeviceId != expected.DeviceId || session.ActivationId != expected.ActivationId ||
            active.UserId != expected.UserId || active.TenantId != expected.TenantId ||
            active.DeviceId != expected.DeviceId || active.ActivationId != expected.ActivationId ||
            active.ExpiresAt <= _clock.UtcNow || !active.Permissions.Contains("accounting.manage"))
            throw BranchDenied();
    }

    private async Task CommitAsync(PharmacyDbContext c, SqliteTransaction tx, BranchExpenseScope? branch,
        UserSessionSnapshot? session, CancellationToken ct)
    {
        if (branch is null)
        {
            await InventoryWriteTransaction.CommitAsync(c, tx, ct);
            return;
        }

        await VerifyDatabaseAsync(c, branch, session, ct);
        _branchAuthority!.CommitExpense(branch, () =>
        {
            ct.ThrowIfCancellationRequested();
            RecheckScope(branch, session);
            InventoryWriteTransaction.Commit(c, tx, ct);
        }, ct);
    }

    private static UnauthorizedAccessException BranchDenied() =>
        new("The current branch session does not authorize this expense operation.");

    private static IQueryable<ExpenseEntity> ExpenseQuery(PharmacyDbContext c)=>c.Set<ExpenseEntity>()
        .Include(x=>x.ExpenseAccount).Include(x=>x.PaymentAccount).Include(x=>x.StockLocation).Include(x=>x.Category);
    private static bool IsPaymentAccount(LedgerAccountEntity x)=>x.Type=="asset"&&x.SystemKey!="accounts_receivable"&&x.SystemKey!="inventory";
    private static ExpenseListItem ToListProjection(ExpenseEntity x)=>new(x.Id,x.ExpenseNumber,x.BusinessDate,x.ExpenseAccount.Name,x.PaymentAccount.Name,x.StockLocation==null?null:x.StockLocation.Name,x.Currency,x.Amount,x.Payee,x.Reference,x.Status,x.PostedAt,x.ReversedAt,x.Category?.Name,x.CategoryId);
    private static ExpenseDetail ToDetail(ExpenseEntity x)=>new(ToListProjection(x),x.Notes,x.CreatedBy,x.IdempotencyKey);
    private static JournalEntryDetail ToJournal(JournalEntryEntity x)=>new(x.Id,x.JournalNumber,x.BusinessDate,x.OccurredAt,x.Status,x.Currency,x.SourceType,x.SourceId,x.SourceEvent,x.SourceNumber,x.Description,x.TotalDebit,x.TotalCredit,x.ReversalOfId,x.ReversalReason,x.Lines.Select(l=>new JournalLineItem(l.Id,l.LedgerAccount.Code,l.LedgerAccount.Name,l.StockLocationId,l.Debit,l.Credit,l.Memo)).ToList());
    private static decimal Scale(decimal x)=>decimal.Round(x,4,MidpointRounding.AwayFromZero);
    private static string? Norm(string? x,int max){var s=string.IsNullOrWhiteSpace(x)?null:x.Trim();if(s?.Length>max)throw new ArgumentOutOfRangeException(nameof(x));return s;}
    private static void Validate(PostExpenseRequest r)
    {
        ArgumentNullException.ThrowIfNull(r);ArgumentException.ThrowIfNullOrWhiteSpace(r.ExpenseAccountId);ArgumentException.ThrowIfNullOrWhiteSpace(r.PaymentAccountId);ArgumentException.ThrowIfNullOrWhiteSpace(r.Currency);ArgumentException.ThrowIfNullOrWhiteSpace(r.IdempotencyKey);
        if(r.IdempotencyKey.Trim().Length>191)throw new ArgumentOutOfRangeException(nameof(r.IdempotencyKey));if(r.Amount<=0||r.Amount>999_999_999_999m)throw new ArgumentOutOfRangeException(nameof(r.Amount));
        var cur=r.Currency.Trim();if(cur.Length!=3||cur.Any(ch=>!char.IsLetter(ch)))throw new ArgumentException("Currency must be a three-letter code.");
        Norm(r.Payee,180);Norm(r.Reference,160);Norm(r.Notes,2000);
    }
}
