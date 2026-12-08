using BusinessOS.Pharmacy.Application.Abstractions.Backup;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using BusinessOS.Pharmacy.Application.Abstractions.Accounting;
using BusinessOS.Pharmacy.Application.Abstractions.Customers;
using BusinessOS.Pharmacy.Application.Abstractions.Dashboard;
using BusinessOS.Pharmacy.Application.Abstractions.DailyClosing;
using BusinessOS.Pharmacy.Application.Abstractions.Inventory;
using BusinessOS.Pharmacy.Application.Abstractions.Medicines;
using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Application.Abstractions.Purchasing;
using BusinessOS.Pharmacy.Application.Abstractions.Reports;
using BusinessOS.Pharmacy.Application.Abstractions.Sales;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BusinessOS.Pharmacy.Persistence;

public static class DependencyInjection
{
    public static IServiceCollection AddBusinessOSPersistence(this IServiceCollection services, bool isolateCloud = false, bool enforceStandaloneWrites = false)
    {
        services.AddSingleton<SqlitePragmaInterceptor>();
        if (isolateCloud) services.AddSingleton<StandaloneOutboxIsolationInterceptor>();
        if (enforceStandaloneWrites)
        {
            if (!isolateCloud) throw new InvalidOperationException("Standalone writes require cloud isolation.");
            services.AddSingleton(sp => new StandaloneMutationInterceptor(() => sp.GetRequiredService<IStandaloneWriteGuard>()));
            services.AddSingleton(sp => new StandaloneTransactionInterceptor(() => sp.GetRequiredService<IStandaloneWriteGuard>()));
            services.AddSingleton(sp => new StandaloneSaveFence(() => sp.GetRequiredService<IStandaloneWriteGuard>()));
        }

        services.AddPooledDbContextFactory<PharmacyDbContext>((serviceProvider, options) =>
        {
            var paths = serviceProvider.GetRequiredService<IApplicationPaths>();
            paths.EnsureCreated();

            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = paths.DatabasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Shared,
                Pooling = true,
                ForeignKeys = true,
                DefaultTimeout = 10,
            }.ToString();

            options.UseSqlite(connectionString);
            options.AddInterceptors(serviceProvider.GetRequiredService<SqlitePragmaInterceptor>());
            if (isolateCloud) options.AddInterceptors(serviceProvider.GetRequiredService<StandaloneOutboxIsolationInterceptor>());
            if (enforceStandaloneWrites) options.AddInterceptors(serviceProvider.GetRequiredService<StandaloneMutationInterceptor>(),
                serviceProvider.GetRequiredService<StandaloneTransactionInterceptor>(),
                serviceProvider.GetRequiredService<StandaloneSaveFence>());
        }, poolSize: 16);

        services.AddSingleton<LocalDatabaseInitializer>();
        services.AddSingleton<ILocalDatabaseInitializer>(sp => sp.GetRequiredService<LocalDatabaseInitializer>());
        services.AddSingleton<IStandalonePharmacyProfile>(sp => sp.GetRequiredService<LocalDatabaseInitializer>());
        services.AddSingleton<LocalBackupService>();
        services.AddSingleton<ILocalBackupService>(sp => sp.GetRequiredService<LocalBackupService>());
        if (!isolateCloud)
        {
            services.AddSingleton<ICloudSyncStore, CloudSyncStore>();
            services.AddSingleton<INativePurchaseRequestStore, NativePurchaseRequestStore>();
        }
        services.AddSingleton<ILocalSettingsStore, LocalSettingsStore>();
        services.AddSingleton<ILocalSequenceService, LocalSequenceService>();
        services.AddSingleton<ILocalDashboardQueryService, LocalDashboardQueryService>();
        services.AddSingleton<IMedicineCatalogService, MedicineCatalogService>();
        services.AddSingleton<IMedicineCsvService, MedicineCsvService>();
        services.AddSingleton<IMedicineSeedService, MedicineSeedService>();
        services.AddSingleton<StockLedger>();
        services.AddSingleton<IInventoryService, InventoryService>();
        if (enforceStandaloneWrites) services.AddSingleton<IStandaloneBranchService, StandaloneBranchService>();
        services.AddSingleton<IStockAllocationService, StockAllocationService>();
        services.AddSingleton<ISupplierService, SupplierService>();
        services.AddSingleton<CustomerService>();
        services.AddSingleton<ICustomerService>(sp => sp.GetRequiredService<CustomerService>());
        services.AddSingleton<ICustomerCreditPolicy>(sp => sp.GetRequiredService<CustomerService>());
        services.AddSingleton<IPurchasingService, PurchasingService>();
        services.AddSingleton<IPosService>(sp => new PosService(
            sp.GetRequiredService<IDbContextFactory<PharmacyDbContext>>(),
            sp.GetRequiredService<BusinessOS.Pharmacy.Application.Abstractions.Authentication.IPermissionAuthorizer>(),
            sp.GetRequiredService<BusinessOS.Pharmacy.Application.Abstractions.Authentication.IUserSessionService>(),
            sp.GetRequiredService<BusinessOS.Pharmacy.Application.Abstractions.Time.IClock>(),
            sp.GetRequiredService<StockLedger>(),
            sp.GetService<ICloudSyncChangeSignal>(),
            branchAuthority: sp.GetService<IBranchPosWriteAuthority>(),
            standaloneAdjustmentSupported: isolateCloud && enforceStandaloneWrites));
        services.AddSingleton<ISaleReturnService, SaleReturnService>();
        services.AddSingleton<AccountingProvisioner>();
        services.AddSingleton<LedgerPostingService>();
        services.AddSingleton<IExpenseService, ExpenseService>();
        services.AddSingleton<IDailyClosingService, DailyClosingService>();
        services.AddSingleton<IPharmacyReportService, PharmacyReportService>();
        services.AddSingleton<ILocalLanCredentialStore, LocalLanCredentialStore>();
        services.AddSingleton<ILocalTerminalService, LocalTerminalService>();

        return services;
    }
}
