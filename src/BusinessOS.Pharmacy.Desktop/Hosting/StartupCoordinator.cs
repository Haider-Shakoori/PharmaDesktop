using System.Windows;
using System.Windows.Threading;
using BusinessOS.Pharmacy.Desktop.Localization;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using BusinessOS.Pharmacy.Application.Abstractions.Medicines;
using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Desktop.Activation;
using BusinessOS.Pharmacy.Desktop.Authentication;
using BusinessOS.Pharmacy.Desktop.Dashboard;
using BusinessOS.Pharmacy.Domain.Licensing;
using BusinessOS.Pharmacy.Licensing;
using Microsoft.Extensions.DependencyInjection;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

public sealed class StartupCoordinator
{
    private readonly IServiceProvider _services;
    private readonly NetworkConfiguration _networkConfiguration;
    private MainWindow? _mainWindow;
    private bool _handlingLogout;
    private DispatcherTimer? _standaloneUiTimer;

    public StartupCoordinator(IServiceProvider services, NetworkConfiguration networkConfiguration)
    {
        _services = services;
        _networkConfiguration = networkConfiguration;
    }

    public async Task StartAsync(Func<CancellationToken, Task> startHost, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(startHost);
#if DARMALTOON_BRANCH_ASSIGNMENT_PREVIEW
        // A staging build must never fall through to the tenant-wide host.
        // The operational data/sync registrations are not ready for branch authority.
        await StartBranchAssignmentAsync(cancellationToken);
        return;
#else
        if (StandaloneSetupStartup.ShouldHandle(_services, _networkConfiguration))
        {
            if (!await StandaloneSetupStartup.RunAsync(_services, _networkConfiguration, cancellationToken))
            {
                System.Windows.Application.Current.Shutdown();
                return;
            }
            await StartStandaloneAsync(startHost, cancellationToken);
            return;
        }

        if (_networkConfiguration.Mode == DeploymentMode.Client)
        {
            await StartClientAsync(startHost, cancellationToken);
            return;
        }

        await StartDatabaseOwnerAsync(startHost, cancellationToken);
#endif
    }

#if DARMALTOON_BRANCH_ASSIGNMENT_PREVIEW
    private async Task StartBranchAssignmentAsync(CancellationToken ct)
    {
        var app = System.Windows.Application.Current;
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        BusinessOS.Pharmacy.Application.Abstractions.Authentication.IUserSessionService? session = null;
        try
        {
            if (_networkConfiguration.Mode == DeploymentMode.Client ||
                _services.GetService<StandaloneCloudIsolation>() is not null ||
                StandaloneSetupStartup.ShouldHandle(_services, _networkConfiguration))
                throw new InvalidOperationException("Use an activated connected test installation for branch selection.");

            // This entry deliberately does not initialize a local database, start
            // hosted workers, start the LAN service, or open MainWindow.
            var entitlement = await _services.GetRequiredService<ILicenseService>().GetCachedEntitlementAsync(ct);
            if (entitlement is null)
                throw new InvalidOperationException("A verified connected test activation is required.");

            var login = _services.GetRequiredService<LoginViewModel>();
            login.AllowOfflineSignIn = false;
            var loginWindow = new LoginWindow(login);
            if (loginWindow.ShowDialog() != true) return;

            session = _services.GetRequiredService<BusinessOS.Pharmacy.Application.Abstractions.Authentication.IUserSessionService>();
            if (session.Current is null)
                throw new InvalidOperationException("A current signed pharmacy session is required.");

            using var http = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
            }) { Timeout = TimeSpan.FromSeconds(12) };
            var catalog = new DesktopBranchCatalogClient(http,
                _services.GetRequiredService<IUserSessionStore>(),
                _services.GetRequiredService<ISignedDesktopSessionVerifier>());
            var paths = _services.GetRequiredService<BusinessOS.Pharmacy.Application.Abstractions.Storage.IApplicationPaths>();
            var signingKey = _services.GetRequiredService<Microsoft.Extensions.Options.IOptions<LicenseApiOptions>>().Value.SigningPublicKey;
            var workspace = new ConnectedBranchPreviewWorkspace(catalog, _services.GetRequiredService<IActivationStore>(),
                _services.GetRequiredService<IUserSessionStore>(), session, paths,
                _services.GetRequiredService<BusinessOS.Pharmacy.Application.Abstractions.Time.IClock>(), signingKey,
                _services.GetRequiredService<BusinessOS.Pharmacy.Application.Abstractions.Authentication.IPermissionAuthorizer>());
            using var transfers = new BranchTransferAttemptCoordinator(new BranchTransferAttemptStore(paths),
                _services.GetRequiredService<IUserSessionStore>(), _services.GetRequiredService<ISignedDesktopSessionVerifier>());
            BranchAssignmentPreview.Show(catalog, _networkConfiguration.InitialUiLanguageCode, workspace, transfers);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch
        {
            MessageBox.Show("Branch access could not be verified. The unrestricted pharmacy workspace will not be opened.",
                "Darmaltoon", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            try { if (session is not null) await session.LogoutAsync(CancellationToken.None); }
            finally { app.Shutdown(); }
        }
    }
#endif

    private async Task StartStandaloneAsync(Func<CancellationToken, Task> startHost, CancellationToken ct)
    {
        var runtime = _services.GetRequiredService<StandaloneRuntimeLicense>();
        try
        {
            var entitlement = await runtime.StartAsync(ct);
            if (runtime.Identity is null)
                throw new InvalidOperationException("No verified confirmed local pharmacy.");
            if (entitlement is not null)
            {
                // The identity has already been checked against the committed DB.
                await _services.GetRequiredService<ILocalDatabaseInitializer>().InitializeAsync(entitlement.TenantId, ct);
            }
            // Only the isolated license and local backup workers are registered.
            // Start polling before waiting for local credentials.
            await startHost(ct);
            if (!ShowLogin())
            {
                System.Windows.Application.Current.Shutdown();
                return;
            }
            await ShowMainWindowForCurrentUserAsync();
            var writable = runtime.CanWrite;
            _standaloneUiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _standaloneUiTimer.Tick += async (_, _) =>
            {
                if (_handlingLogout || _mainWindow is null || !_mainWindow.IsVisible) return;
                if (_services.GetRequiredService<StandaloneOwnerSessionService>().Current is null)
                {
                    OnLogoutRequested(this, EventArgs.Empty);
                    return;
                }
                if (runtime.CanWrite == writable) return;
                writable = runtime.CanWrite;
                _services.GetRequiredService<MainWindowViewModel>().ApplyCurrentUser();
                await _services.GetRequiredService<DashboardViewModel>().LoadAsync(force: true);
            };
            _standaloneUiTimer.Start();
            _mainWindow!.Closed += (_, _) => _standaloneUiTimer.Stop();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            MessageBox.Show("The confirmed standalone pharmacy could not be opened. Existing data remains protected.",
                "Darmaltoon", MessageBoxButton.OK, MessageBoxImage.Warning);
            System.Windows.Application.Current.Shutdown();
        }
    }

    private async Task StartClientAsync(Func<CancellationToken, Task> startHost, CancellationToken cancellationToken)
    {
        if (!_networkConfiguration.IsConfigured ||
            string.IsNullOrWhiteSpace(_networkConfiguration.ServerHost) ||
            string.IsNullOrWhiteSpace(_networkConfiguration.ServerId) ||
            string.IsNullOrWhiteSpace(_networkConfiguration.TerminalId))
        {
            MessageBox.Show(
                "This Client Terminal has not been paired with a Main Pharmacy Server. Open the deployment setup and pair this computer first.",
                "Darmaltoon — Client Terminal Setup",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            System.Windows.Application.Current.Shutdown();
            return;
        }

        await startHost(cancellationToken);
        if (!ShowLogin())
        {
            System.Windows.Application.Current.Shutdown();
            return;
        }

        await ShowMainWindowForCurrentUserAsync();
    }

    private async Task StartDatabaseOwnerAsync(Func<CancellationToken, Task> startHost, CancellationToken cancellationToken)
    {
        var licenseService = _services.GetRequiredService<ILicenseService>();
        var activationViewModel = _services.GetRequiredService<ActivationViewModel>();

        var entitlement = await ResolveOwnerEntitlementAsync(licenseService, activationViewModel, cancellationToken);

        if (entitlement is null)
        {
            if (_services.GetRequiredService<ActivationWindow>().ShowDialog() != true)
            {
                System.Windows.Application.Current.Shutdown();
                return;
            }

            entitlement = await licenseService.GetCachedEntitlementAsync(cancellationToken);
            if (entitlement is null)
            {
                System.Windows.Application.Current.Shutdown();
                return;
            }
        }

        if (!await TryStartOwnerInfrastructureAsync(_services, _networkConfiguration, entitlement, startHost, cancellationToken))
        {
            System.Windows.Application.Current.Shutdown();
            return;
        }

        if (!ShowLogin())
        {
            System.Windows.Application.Current.Shutdown();
            return;
        }

        await ShowMainWindowForCurrentUserAsync();
    }

    internal static async Task<bool> TryStartOwnerInfrastructureAsync(
        IServiceProvider services,
        NetworkConfiguration networkConfiguration,
        EntitlementSnapshot? entitlement,
        Func<CancellationToken, Task> startHost,
        CancellationToken cancellationToken = default)
    {
        if (entitlement is null || networkConfiguration.Mode == DeploymentMode.Client)
        {
            return false;
        }

        var localDatabase = services.GetRequiredService<ILocalDatabaseInitializer>();
        try
        {
            if (networkConfiguration.Mode == DeploymentMode.Standalone && networkConfiguration.InitialPharmacyDisplayName is { } displayName)
            {
                await services.GetRequiredService<IStandalonePharmacyProfile>()
                    .InitializeWithProfileAsync(entitlement.TenantId, displayName, cancellationToken);
            }
            else
            {
                await localDatabase.InitializeAsync(entitlement.TenantId, cancellationToken);
            }

            if (networkConfiguration.ShouldImportStarterCatalog())
            {
                try
                {
                    await services.GetRequiredService<IMedicineSeedService>().SeedDefaultsOnceAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    MessageBox.Show(
                        "Darmaltoon could not load the optional starter medicine data. You can still add medicines manually or import CSV.",
                        "Darmaltoon — Starter Data",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
            }
        }
        catch (LocalDatabaseTenantMismatchException)
        {
            MessageBox.Show(
                "This PC already contains local data for another pharmacy. Darmaltoon will not overwrite or mix tenant data. Use the correct pharmacy activation or restore/reset the local database through the supported maintenance workflow.",
                "Darmaltoon — Local Database Protection",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);

            return false;
        }

        await startHost(cancellationToken);

        if (networkConfiguration.Mode == DeploymentMode.Server)
        {
            var terminals = services.GetRequiredService<ILocalTerminalService>();
            await terminals.GetOrCreateServerIdentityAsync(
                entitlement.TenantId,
                networkConfiguration.ServerName,
                cancellationToken);

            try
            {
                var controller = services.GetRequiredService<ILocalServerServiceController>();
                _ = await controller.EnsurePrivateFirewallRuleAsync(
                    networkConfiguration.ServerPort,
                    cancellationToken);
                _ = await controller.EnsurePrivateDiscoveryFirewallRuleAsync(
                    networkConfiguration.DiscoveryPort,
                    cancellationToken);
                var serviceStatus = await controller.StartAsync(cancellationToken);

                if (serviceStatus.IsWindows && serviceStatus.IsInstalled && !serviceStatus.IsRunning)
                {
                    MessageBox.Show(
                        serviceStatus.Message,
                        "Darmaltoon — Main Server Service",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
            catch (Exception exception)
            {
                MessageBox.Show(
                    $"Darmaltoon is ready, but the Main Pharmacy Server Windows Service could not be started automatically. Open Network & Terminals after login to review it.\n\n{exception.Message}",
                    "Darmaltoon — Main Server Service",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        return true;
    }

    internal static async Task<EntitlementSnapshot?> ResolveOwnerEntitlementAsync(
        ILicenseService licenseService,
        ActivationViewModel activationViewModel,
        CancellationToken cancellationToken = default)
    {
        EntitlementSnapshot? entitlement = null;

        try
        {
            entitlement = await licenseService.GetCachedEntitlementAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ClockRollbackDetectedException)
        {
            activationViewModel.StatusMessage =
                "Windows clock rollback was detected. Connect to the internet and verify the subscription.";
        }
        catch
        {
            activationViewModel.StatusMessage =
                "The saved activation could not be verified. Please activate or verify the subscription online.";
        }

        var hasVerifiedCache = entitlement is not null;
        entitlement = null;
        try
        {
            // Preserve device activation after upgrade; an expired cache is not
            // eligible for fallback but can still be refreshed by the server.
            entitlement = hasVerifiedCache
                ? await StartupLicenseRefresh.RefreshWithOfflineFallbackAsync(
                    licenseService, cancellationToken)
                : await licenseService.RefreshAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (InvalidOperationException exception)
            when (!hasVerifiedCache && exception.Message.Contains(
                "has not been activated",
                StringComparison.OrdinalIgnoreCase))
        {
            // No saved activation exists on this PC; show normal activation.
        }
        catch (LicenseApiException exception) when (StartupLicenseRefresh.IsAuthoritativeRejection(exception))
        {
            activationViewModel.StatusMessage =
                "The licensing server rejected this installation or subscription. Verify or reactivate it online.";
        }
        catch (Exception)
        {
            if (string.IsNullOrWhiteSpace(activationViewModel.StatusMessage))
            {
                activationViewModel.StatusMessage =
                    "The existing activation could not be verified. Connect this PC to the internet and try again.";
            }
        }

        return entitlement;
    }

    private async Task ShowMainWindowForCurrentUserAsync()
    {
        var mainViewModel = _services.GetRequiredService<MainWindowViewModel>();
        if (_mainWindow is null)
        {
            _mainWindow = _services.GetRequiredService<MainWindow>();
            mainViewModel.LogoutRequested += OnLogoutRequested;
        }

        mainViewModel.ApplyCurrentUser();
        await _services.GetRequiredService<DashboardViewModel>().LoadAsync();
        _mainWindow.WindowState = WindowState.Maximized;
        _mainWindow.Show();
        _mainWindow.Activate();
    }

    private bool ShowLogin()
    {
        if (_services.GetService<StandaloneOwnerSessionService>() is { } local)
            return new StandaloneOwnerLoginWindow(UiLanguageCatalog.Resolve(_networkConfiguration.InitialUiLanguageCode),
                local, _services.GetRequiredService<StandaloneRuntimeLicense>()).ShowDialog() == true;
        var loginWindow = _services.GetRequiredService<LoginWindow>();
        return loginWindow.ShowDialog() == true;
    }

    private async void OnLogoutRequested(object? sender, EventArgs e)
    {
        if (_handlingLogout || _mainWindow is null)
        {
            return;
        }

        _handlingLogout = true;
        try
        {
            _mainWindow.Hide();

            if (!ShowLogin())
            {
                System.Windows.Application.Current.Shutdown();
                return;
            }

            await ShowMainWindowForCurrentUserAsync();
        }
        finally
        {
            _handlingLogout = false;
        }
    }
}
