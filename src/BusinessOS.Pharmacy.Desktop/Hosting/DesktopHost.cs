using System.Net;
using System.IO;
using System.Net.Http;
using System.Security.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Backup;
using BusinessOS.Pharmacy.Application.Abstractions.Administration;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using Microsoft.Extensions.Options;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Desktop.Activation;
using BusinessOS.Pharmacy.Desktop.Administration;
using BusinessOS.Pharmacy.Desktop.Authentication;
using BusinessOS.Pharmacy.Desktop.Backup;
using BusinessOS.Pharmacy.Desktop.Dashboard;
using BusinessOS.Pharmacy.Desktop.Diagnostics;
using BusinessOS.Pharmacy.Desktop.Inventory;
using BusinessOS.Pharmacy.Desktop.Purchasing;
using BusinessOS.Pharmacy.Desktop.Customers;
using BusinessOS.Pharmacy.Desktop.Pos;
using BusinessOS.Pharmacy.Desktop.Printing;
using BusinessOS.Pharmacy.Desktop.Returns;
using BusinessOS.Pharmacy.Desktop.Expenses;
using BusinessOS.Pharmacy.Desktop.DailyClosing;
using BusinessOS.Pharmacy.Desktop.Reports;
using BusinessOS.Pharmacy.Desktop.Medicines;
using BusinessOS.Pharmacy.Desktop.Networking;
using BusinessOS.Pharmacy.Desktop.Updates;
using BusinessOS.Pharmacy.Infrastructure;
using BusinessOS.Pharmacy.Infrastructure.Networking;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.LocalClient;
using BusinessOS.Pharmacy.Persistence;
using BusinessOS.Pharmacy.Sync;
using BusinessOS.Pharmacy.Updater;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

public static class DesktopHost
{
    public static IHost Build(
        ApplicationPaths? paths = null,
        NetworkConfiguration? networkConfiguration = null) =>
        BuildCore(paths, networkConfiguration, null);

#if DARMALTOON_RECOVERY_REHEARSAL
    internal static IHost BuildForRecoveryRehearsal(
        ApplicationPaths paths, NetworkConfiguration networkConfiguration, Action<IServiceCollection> configure) =>
        BuildCore(paths, networkConfiguration, configure);
#endif

    private static IHost BuildCore(
        ApplicationPaths? paths, NetworkConfiguration? networkConfiguration, Action<IServiceCollection>? configure)
    {
        paths ??= new ApplicationPaths();
        paths.EnsureCreated();

        networkConfiguration ??= new NetworkConfigurationStore(paths)
            .LoadAsync()
            .GetAwaiter()
            .GetResult();

        Log.Logger = LoggingBootstrapper.CreateLogger(paths);

        return Host.CreateDefaultBuilder()
            .ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.SetBasePath(AppContext.BaseDirectory);
                configuration.AddJsonFile("appsettings.json", optional: false, reloadOnChange: false);
            })
            .UseSerilog()
            .ConfigureServices((context, services) =>
            {
                services.AddBusinessOSInfrastructure(paths);

                var isolated = StandaloneSetupStartup.HasV2State(paths) ||
                    (context.Configuration.GetValue<bool>(LicenseApiOptions.SectionName + ":EnableStandaloneV2Setup") &&
                     networkConfiguration.Mode == DeploymentMode.Standalone &&
                     !File.Exists(paths.ActivationStatePath) && !File.Exists(paths.DatabasePath));
                if (isolated) services.AddSingleton<StandaloneCloudIsolation>();

                if (!isolated && networkConfiguration.Mode == DeploymentMode.Client &&
                    networkConfiguration.IsConfigured)
                {
                    services.AddBusinessOSLocalClient();
                }
                else
                {
                    services.AddBusinessOSPersistence(isolateCloud: isolated, enforceStandaloneWrites: isolated);
                    services.AddBusinessOSLicensing(context.Configuration, standalone: isolated);
                    if (isolated)
                    {
                        services.AddSingleton<HttpClient>(_ => StandaloneActivationClient.CreateLicensingHttpClient());
                        services.AddSingleton(sp => new StandaloneActivationClient(sp.GetRequiredService<HttpClient>(),
                            sp.GetRequiredService<IOptions<LicenseApiOptions>>().Value.SigningPublicKey));
                        services.AddSingleton<WindowsStandaloneEntitlementStore>();
                        services.AddSingleton<StandaloneActivationCoordinator>();
                        services.AddSingleton<IStandaloneAdminBootstrapStore, StandaloneAdminBootstrapStore>();
                        services.AddSingleton<StandaloneRuntimeLicense>();
                        services.AddSingleton<ILicenseService>(sp => sp.GetRequiredService<StandaloneRuntimeLicense>());
                        services.AddSingleton<IStandaloneWriteGuard>(sp => sp.GetRequiredService<StandaloneRuntimeLicense>());
                        services.AddSingleton<IActivationStore, StandalonePresentationStore>();
                        services.AddSingleton<IStandaloneAccessStore, StandaloneAccessStore>();
                        services.AddSingleton<StandaloneAccessAuthority>();
                        services.AddSingleton<IAccessManagementService, StandaloneAccessManagementService>();
                        services.AddSingleton<StandaloneInstallGate>();
                        services.AddSingleton<StandaloneOwnerSessionService>();
                        services.AddSingleton<IUserSessionService>(sp => sp.GetRequiredService<StandaloneOwnerSessionService>());
                        services.AddSingleton<IStandaloneMigrationExporter, StandaloneMigrationExporter>();
                        services.AddSingleton<StandaloneMigrationPreparation>();
                        services.AddHostedService<StandaloneRuntimeWorker>();
                    }

                    if (!isolated)
                    {
                    var syncSection =
                        context.Configuration.GetSection("BusinessOS:Sync");
                    var syncOptions = new CloudSyncOptions(
                        syncSection["BaseUrl"] ??
                        context.Configuration["BusinessOS:Licensing:BaseUrl"] ??
                        "https://darmaltoon.com",
                        syncSection["PushPath"] ??
                        "/api/v1/desktop/sync/push",
                        syncSection["PullPath"] ??
                        "/api/v1/desktop/sync/pull",
                        int.TryParse(
                            syncSection["TimeoutSeconds"],
                            out var syncTimeout)
                            ? syncTimeout
                            : 20,
                        int.TryParse(
                            syncSection["BatchSize"],
                            out var syncBatchSize)
                            ? syncBatchSize
                            : 25,
                        int.TryParse(
                            syncSection["PullPageSize"],
                            out var syncPullPageSize)
                            ? syncPullPageSize
                            : 100,
                        int.TryParse(
                            syncSection["MaxPullPagesPerRun"],
                            out var syncMaxPages)
                            ? syncMaxPages
                            : 5,
                        int.TryParse(
                            syncSection["IntervalSeconds"],
                            out var syncInterval)
                            ? syncInterval
                            : 30);

                    syncOptions.Validate();
                    services.AddSingleton(syncOptions);
                    services.AddSingleton(_ => new CloudSyncClient(syncOptions));
                    services.AddSingleton<ICloudSyncTransport>(sp => sp.GetRequiredService<CloudSyncClient>());
                    services.AddSingleton<NativeDesktopWorkspace>();
                    services.AddSingleton<ICloudSyncChangeSignal, CloudSyncChangeSignal>();
                    services.AddSingleton<ICloudSyncService, CloudSyncService>();
                    services.AddHostedService<CloudSyncWorker>();
                    }
                    services.AddHostedService<AutomaticBackupWorker>();
                }

                var updaterSection = context.Configuration.GetSection("BusinessOS:Updater");
                var updaterChannel = Enum.TryParse<UpdateChannel>(updaterSection["Channel"], true, out var parsedChannel)
                    ? parsedChannel
                    : UpdateChannel.Stable;
                var updaterOptions = new UpdateOptions(
                    updaterSection["ManifestUrl"] ?? string.Empty,
                    updaterSection["SigningPublicKeyPem"] ?? string.Empty,
                    int.TryParse(updaterSection["TimeoutSeconds"], out var updateTimeout) ? updateTimeout : 30,
                    updaterChannel,
                    long.TryParse(updaterSection["MaximumPackageBytes"], out var maxPackageBytes) ? maxPackageBytes : 536_870_912);

                services.AddSingleton(updaterOptions);
                services.AddSingleton(_ => new UpdateService(
                    CreateUpdateHttpClient(updaterOptions.TimeoutSeconds),
                    updaterOptions,
                    paths.UpdatesDirectory));
                services.AddSingleton(networkConfiguration);
                services.AddSingleton<GlobalExceptionHandler>();
                services.AddSingleton<ActivationViewModel>();
                services.AddSingleton<ActivationWindow>();
                services.AddTransient<LoginViewModel>();
                services.AddTransient<LoginWindow>();
                services.AddSingleton<AccessManagementViewModel>();
                services.AddSingleton<DashboardViewModel>();
                services.AddSingleton<MedicinesViewModel>();
                services.AddSingleton<InventoryViewModel>();
                services.AddSingleton<PurchasingViewModel>();
                services.AddSingleton<CustomersViewModel>();
                services.AddSingleton<ISaleReceiptPrinter, SaleReceiptPrinter>();
                services.AddSingleton(sp => new PosViewModel(
                    sp.GetRequiredService<BusinessOS.Pharmacy.Application.Abstractions.Sales.IPosService>(),
                    sp.GetService<ICloudSyncStore>(),
                    sp.GetRequiredService<IUserSessionService>(),
                    sp.GetRequiredService<IPermissionAuthorizer>(),
                    sp.GetRequiredService<BusinessOS.Pharmacy.Application.Abstractions.Time.IClock>(),
                    sp.GetRequiredService<ISaleReceiptPrinter>(),
                    sp.GetRequiredService<PosSettingsStore>()));
                services.AddSingleton<ReturnsViewModel>();
                services.AddSingleton<ExpensesViewModel>();
                services.AddSingleton<DailyClosingViewModel>();
                services.AddSingleton<ReportsViewModel>();
                services.AddSingleton<BackupRestoreViewModel>();
                services.AddSingleton<UpdateViewModel>();
                services.AddSingleton<NetworkSettingsViewModel>();
                services.AddSingleton<PasswordChangeViewModel>();
                services.AddSingleton<Barcode.BarcodePrintViewModel>();
                services.AddSingleton<Notifications.NotificationSettingsStore>();
                services.AddSingleton<Notifications.NotificationHistoryStore>();
                services.AddSingleton<Notifications.NotificationPurchaseExportService>();
                services.AddSingleton<Notifications.NotificationDashboardExportService>();
                services.AddSingleton<Notifications.NotificationService>();
                services.AddSingleton<Notifications.NotificationCenterViewModel>();
                if (!isolated) services.AddHostedService<Notifications.CloudSyncNotificationBridge>();
                services.AddSingleton<Profile.UserProfileStore>();
                services.AddSingleton<Printing.ReceiptSettingsStore>();
                services.AddSingleton<Pos.PosSettingsStore>();
                services.AddSingleton<Appearance.AppearanceSettingsStore>();
                services.AddSingleton<MainWindowViewModel>();
                services.AddSingleton<MainWindow>();
                services.AddSingleton<StartupCoordinator>();
                configure?.Invoke(services);
            })
            .Build();
    }

    private static HttpClient CreateUpdateHttpClient(int timeoutSeconds)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression =
                DecompressionMethods.GZip |
                DecompressionMethods.Deflate |
                DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            MaxConnectionsPerServer = 4,
            SslOptions = new()
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            },
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 300)),
        };
    }
}
