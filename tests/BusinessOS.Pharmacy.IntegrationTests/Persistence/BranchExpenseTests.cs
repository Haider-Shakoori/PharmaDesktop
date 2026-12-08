using BusinessOS.Pharmacy.Application.Abstractions.Accounting;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using Microsoft.EntityFrameworkCore;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Inventory;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Infrastructure;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Persistence;

public sealed class BranchExpenseTests
{
    [Fact]
    public async Task Post_replay_amend_and_reverse_stay_within_the_selected_location()
    {
        var root = CreateTemporaryRoot();
        try
        {
            var fixture = await PrepareAsync(root);
            await using var provider = BuildProvider(root, fixture.Authority);
            var service = provider.GetRequiredService<IExpenseService>();
            Assert.Equal("loc-other", Assert.Single((await service.GetReferenceDataAsync()).Locations).Id);
            var request = fixture.Request;
            var posted = await service.PostAsync(request);
            Assert.Equal(posted.Expense.Id, (await service.PostAsync(request)).Expense.Id);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PostAsync(request with { Amount = 82m }));
            Assert.Equal(1, await CountAsync(root, "SELECT COUNT(*) FROM expenses"));
            Assert.Equal(1, await CountAsync(root, "SELECT COUNT(*) FROM journal_entries"));
            Assert.All(Assert.Single(await service.GetJournalsAsync(posted.Expense.Id)).Lines,
                line => Assert.Equal("loc-other", line.StockLocationId));

            var originalScope = fixture.Authority.Scope;
            fixture.Authority.Scope = originalScope with
            {
                BranchId = fixture.DefaultBranch, StockLocationId = fixture.DefaultLocation, AccessStamp = Guid.NewGuid(),
            };
            Assert.Null(await service.GetAsync(posted.Expense.Id));
            Assert.Empty(await service.SearchAsync(new ExpenseSearchFilter()));
            Assert.Empty(await service.GetJournalsAsync(posted.Expense.Id));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ReverseAsync(posted.Expense.Id, "Wrong branch."));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PostAsync(request with { StockLocationId = fixture.DefaultLocation }));

            fixture.Authority.Scope = originalScope;
            var amended = await service.AmendAsync(posted.Expense.Id, request with { Amount = 82m, IdempotencyKey = "corrected" }, "Fix synthetic amount.");
            Assert.Equal("reversed", (await service.GetAsync(posted.Expense.Id))!.Expense.Status);
            Assert.Equal("reversed", (await service.ReverseAsync(amended.Expense.Id, "Reverse synthetic correction.")).Expense.Status);
            Assert.Equal(2, await CountAsync(root, "SELECT COUNT(*) FROM expenses"));
            Assert.Equal(4, await CountAsync(root, "SELECT COUNT(*) FROM journal_entries"));
            Assert.Equal(0, await CountAsync(root, "SELECT COUNT(*) FROM journal_lines WHERE stock_location_id IS NULL OR stock_location_id <> 'loc-other'"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Null_provenance_and_corrupt_import_lines_are_excluded_without_reassignment()
    {
        var root = CreateTemporaryRoot();
        try
        {
            var fixture = await PrepareAsync(root);
            await using var legacyProvider = BuildProvider(root);
            var legacy = legacyProvider.GetRequiredService<IExpenseService>();
            var legacyRow = await legacy.PostAsync(fixture.Request with { StockLocationId = null, IdempotencyKey = "legacy" });
            await using var scopedProvider = BuildProvider(root, fixture.Authority);
            var scoped = scopedProvider.GetRequiredService<IExpenseService>();
            Assert.Null(await scoped.GetAsync(legacyRow.Expense.Id));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                scoped.PostAsync(fixture.Request with { IdempotencyKey = "legacy" }));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                scoped.ReverseAsync(legacyRow.Expense.Id, "Legacy provenance missing."));

            var posted = await scoped.PostAsync(fixture.Request);
            await ExecuteAsync(root, "UPDATE journal_lines SET stock_location_id = NULL WHERE stock_location_id = 'loc-other'");
            Assert.Null(await scoped.GetAsync(posted.Expense.Id));
            Assert.Empty(await scoped.GetJournalsAsync(posted.Expense.Id));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => scoped.ReverseAsync(posted.Expense.Id, "Inconsistent provenance."));
            Assert.Equal(2, await CountAsync(root, "SELECT COUNT(*) FROM expenses WHERE status = 'posted'"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Rotating_scope_or_dropping_accounting_permission_at_commit_rolls_back_expense_and_journal()
    {
        var root = CreateTemporaryRoot();
        try
        {
            var fixture = await PrepareAsync(root);
            await using var provider = BuildProvider(root, fixture.Authority);
            var service = provider.GetRequiredService<IExpenseService>();
            var sessions = (TestUserSessionService)provider.GetRequiredService<IUserSessionService>();
            var original = fixture.Authority.Scope;
            fixture.Authority.Scope = original with { DatabaseInstanceId = Guid.NewGuid() };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PostAsync(fixture.Request));
            fixture.Authority.Scope = original;
            fixture.Authority.BeforeCommit = () => fixture.Authority.Scope = original with { AccessStamp = Guid.NewGuid() };
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PostAsync(fixture.Request));
            fixture.Authority.Scope = original;
            fixture.Authority.BeforeCommit = () => sessions.Permissions.Remove("accounting.manage");
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.PostAsync(fixture.Request));
            Assert.Equal(0, await CountAsync(root, "SELECT COUNT(*) FROM expenses"));
            Assert.Equal(0, await CountAsync(root, "SELECT COUNT(*) FROM journal_entries"));
            Assert.Equal(0, await CountAsync(root, "SELECT COUNT(*) FROM journal_lines"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Durable_expense_intent_recovers_lost_confirmation_without_duplicate_posting()
    {
        var root = CreateTemporaryRoot();
        try
        {
            var fixture = await PrepareAsync(root);
            await using var provider = BuildProvider(root);
            var staff = provider.GetRequiredService<IUserSessionService>();
            var current = staff.Current!;
            var branch = fixture.Authority.Scope;
            var scope = new BranchOperationScope(new BranchReadScope(branch.TenantId, branch.BranchId,
                branch.DatabaseInstanceId, branch.AccessStamp, new HashSet<string> { branch.StockLocationId }),
                current.UserId, current.ActivationId, current.DeviceId, branch.StockLocationId,
                new HashSet<string> { "accounting.manage" })
            { Revision = new string('a', 64), SessionBinding = new string('B', 64) };
            var authority = new JournalAuthority(scope);
            DurableBranchTransactionJournal Open(bool enabled = true) => new(
                provider.GetRequiredService<IDbContextFactory<PharmacyDbContext>>(), authority, staff,
                provider.GetRequiredService<IPermissionAuthorizer>(), provider.GetRequiredService<IClock>(), enabled);
            var id = Guid.NewGuid();
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Open(false).PrepareExpenseAsync(id, fixture.Request));
            var journal = Open();
            await journal.PrepareExpenseAsync(id, fixture.Request);
            await journal.PrepareExpenseAsync(id, fixture.Request);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                journal.PrepareExpenseAsync(id, fixture.Request with { Amount = 82m }));
            Assert.Equal(id, Assert.Single(await journal.ListPendingAsync()).IntentId);
            Assert.Equal(0, await CountAsync(root, "SELECT COUNT(*) FROM expenses"));

            authority.Scope = scope with { Branch = scope.Branch with { BranchId = fixture.DefaultBranch,
                AccessStamp = Guid.NewGuid(), AllowedLocationIds = new HashSet<string> { fixture.DefaultLocation } },
                SelectedLocationId = fixture.DefaultLocation };
            Assert.Empty(await journal.ListPendingAsync());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => journal.SubmitAsync(id));
            authority.Scope = scope with { Branch = scope.Branch with { AccessStamp = Guid.NewGuid() } };
            await ExecuteAsync(root, """
                CREATE TRIGGER simulate_lost_confirmation BEFORE UPDATE OF result_id ON branch_transaction_intents_v1
                BEGIN SELECT RAISE(ABORT,'synthetic confirmation failure'); END;
                """);
            await Assert.ThrowsAsync<SqliteException>(() => journal.SubmitAsync(id));
            Assert.Equal(1, await CountAsync(root, "SELECT COUNT(*) FROM expenses"));
            Assert.Equal(1, await CountAsync(root, "SELECT COUNT(*) FROM journal_entries"));
            Assert.Equal(id, Assert.Single(await Open().ListPendingAsync()).IntentId);
            await ExecuteAsync(root, "DROP TRIGGER simulate_lost_confirmation");
            var reopened = Open();
            var confirmed = await reopened.SubmitAsync(id);
            Assert.Equal(confirmed, await reopened.SubmitAsync(id));
            Assert.Empty(await reopened.ListPendingAsync());
            Assert.Equal(1, await CountAsync(root, "SELECT COUNT(*) FROM expenses"));
            Assert.Equal(1, await CountAsync(root, "SELECT COUNT(*) FROM journal_entries"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteTemporaryRoot(root);
        }
    }

    private sealed class JournalAuthority(BranchOperationScope scope) : IBranchOperationAuthority
    {
        public BranchOperationScope Scope { get; set; } = scope;
        public T WithCurrent<T>(Func<BranchOperationScope, T> operation) => operation(Scope);
    }

    private static async Task<Fixture> PrepareAsync(string root)
    {
        await using var legacyProvider = BuildProvider(root);
        await InitializeAsync(legacyProvider);
        var inventory = legacyProvider.GetRequiredService<IInventoryService>();
        await inventory.EnsureDefaultsAsync();
        var first = (await inventory.GetReferenceDataAsync()).Locations.Single().Id;
        var dbInstance = Guid.Parse((string)(await ScalarAsync(root,
            "SELECT DatabaseInstanceId FROM local_database_identity WHERE Id = 1"))!);
        var branch = (string)(await ScalarAsync(root, "SELECT branch_id FROM stock_locations WHERE is_default = 1"))!;
        await ExecuteAsync(root, """
            INSERT INTO branches(id, code, name, is_default, is_active, created_at, updated_at)
            SELECT 'branch-other', 'OTHER', 'Other', 0, 1, created_at, updated_at FROM branches LIMIT 1;
            INSERT INTO stock_locations(id, branch_id, code, name, kind, is_default, is_active, created_at, updated_at)
            SELECT 'loc-other', 'branch-other', 'OTHER', 'Other', 'store', 0, 1, created_at, updated_at FROM stock_locations LIMIT 1;
            """);
        var legacy = legacyProvider.GetRequiredService<IExpenseService>();
        var reference = await legacy.GetReferenceDataAsync();
        var session = legacyProvider.GetRequiredService<IUserSessionService>().Current!;
        var authority = new Authority(new BranchExpenseScope(session.TenantId, session.UserId, session.ActivationId,
            session.DeviceId, "branch-other", "loc-other", dbInstance, Guid.NewGuid()));
        return new Fixture(authority, branch, first, new PostExpenseRequest(reference.ExpenseAccounts.First().Id,
            reference.PaymentAccounts.First().Id, "loc-other", new DateOnly(2026, 12, 6), "AFN", 81m, "Synthetic Vendor", null, null, "initial"));
    }

    private sealed record Fixture(Authority Authority, string DefaultBranch, string DefaultLocation, PostExpenseRequest Request);

    private sealed class Authority(BranchExpenseScope scope) : IBranchExpenseAuthority
    {
        public BranchExpenseScope Scope { get; set; } = scope;
        public Action? BeforeCommit { get; set; }
        public BranchExpenseScope DemandCurrentExpenseScope() => Scope;
        public void CommitExpense(BranchExpenseScope expected, Action commit, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            BeforeCommit?.Invoke();
            commit();
        }
    }

    private static async Task<int> CountAsync(string root, string sql) =>
        Convert.ToInt32(await ScalarAsync(root, sql));

    private static async Task<object?> ScalarAsync(string root, string sql)
    {
        await using var db = Connection(root);
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    private static async Task ExecuteAsync(string root, string sql)
    {
        await using var db = Connection(root);
        await db.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static SqliteConnection Connection(string root) => new(new SqliteConnectionStringBuilder
        { DataSource = new ApplicationPaths(root).DatabasePath }.ToString());

    private static async Task InitializeAsync(ServiceProvider provider)
    {
        await provider.GetRequiredService<ILocalDatabaseInitializer>()
            .InitializeAsync("tenant-expenses");
    }

    private static ServiceProvider BuildProvider(string root, Authority? authority = null)
    {
        var services = new ServiceCollection();
        var paths = new ApplicationPaths(root);

        services.AddBusinessOSInfrastructure(paths);
        services.AddSingleton<IPermissionAuthorizer>(new AllowAllPermissionAuthorizer());
        services.AddSingleton<IUserSessionService>(new TestUserSessionService());
        services.AddBusinessOSPersistence();
        if (authority is not null) services.AddSingleton<IBranchExpenseAuthority>(authority);

        return services.BuildServiceProvider(validateScopes: true);
    }

    private static string CreateTemporaryRoot() =>
        Path.Combine(
            Path.GetTempPath(),
            "darmaltoon-expense-branch-tests",
            Guid.NewGuid().ToString("N"));

    private static void DeleteTemporaryRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class AllowAllPermissionAuthorizer : IPermissionAuthorizer
    {
        public bool HasPermission(string permission) => true;
        public void Demand(string permission)
        {
        }
    }


    private sealed class TestUserSessionService : IUserSessionService
    {
        public HashSet<string> Permissions { get; } = new(StringComparer.OrdinalIgnoreCase)
        {
            "accounting.manage", "inventory.manage",
        };

        public UserSessionSnapshot? Current => new("expense-user", "tenant-expenses", "activation-expense",
            "device-expense", "Expense Tester", "expenses@test.local",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "accountant" }, Permissions,
            DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(8));

        public Task<UserSessionSnapshot> LoginAsync(string email, string password,
            bool allowOfflineSignIn, CancellationToken cancellationToken = default) => Task.FromResult(Current!);

        public Task<UserSessionSnapshot> RefreshAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Current!);

        public Task LogoutAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
