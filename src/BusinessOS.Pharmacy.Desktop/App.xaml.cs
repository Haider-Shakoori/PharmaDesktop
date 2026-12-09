using System.IO;
using System.Windows;
using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Desktop.Appearance;
using BusinessOS.Pharmacy.Desktop.Diagnostics;
using BusinessOS.Pharmacy.Desktop.Hosting;
using BusinessOS.Pharmacy.Desktop.Networking;
using BusinessOS.Pharmacy.Infrastructure.Networking;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.LocalClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace BusinessOS.Pharmacy.Desktop;

public partial class App : System.Windows.Application
{
#if !DARMALTOON_RECOVERY_REHEARSAL
    private IHost? _host;
    private bool _hostStartRequested;
#endif

    protected override async void OnStartup(StartupEventArgs e)
    {
        try
        {
            base.OnStartup(e);
            await StartApplicationAsync(e);
        }
        catch (Exception exception)
        {
            // Startup failures must be visible even before the DI/logging host
            // exists. Never disclose credentials or connection details.
            MessageBox.Show("Darmaltoon could not start. Contact support. (" + exception.GetType().Name + ")",
                "Darmaltoon startup error", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    private async Task StartApplicationAsync(StartupEventArgs e)
    {

#if DARMALTOON_RECOVERY_REHEARSAL
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Shutdown(await Hosting.RecoveryStartupRehearsal.RunAsync(e.Args));
#else

#if DARMALTOON_CONNECTED_LICENSING_PREVIEW
        // This test build is never a distribution build. Without the explicit
        // rehearsal flag it must not open or initialize any normal pharmacy data.
        if (!e.Args.Contains("--connected-licensing-preview", StringComparer.Ordinal))
        {
            Shutdown(64);
            return;
        }
#endif
#if DARMALTOON_CONNECTED_ONLY
        // The separate connected package never composes the local database,
        // LAN host or legacy login, even if shortcuts or marker files change.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        if (e.Args.Length == 1 && e.Args[0].StartsWith("--verify-install=", StringComparison.OrdinalIgnoreCase))
        {
            try { Shutdown(TryHandleInstallVerification(e.Args) ? 0 : 64); }
            catch { Shutdown(70); }
            return;
        }
        if (e.Args.Length == 0 || (e.Args.Length == 1 && e.Args[0] == "--connected-online"))
        {
            try { ConnectedLicensingPreview.Show(online: true); Shutdown(0); }
            catch { Shutdown(70); }
        }
        else Shutdown(64);
        return;
#else
        if (e.Args.Contains("--connected-online", StringComparer.Ordinal))
        {
#if DARMALTOON_CONNECTED_ONLINE
            if (e.Args.Length != 1)
            {
                Shutdown(64);
                return;
            }
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try { ConnectedLicensingPreview.Show(online: true); Shutdown(0); }
            catch { Shutdown(70); }
#else
            Shutdown(64);
#endif
            return;
        }
        if (e.Args.Contains("--connected-licensing-preview", StringComparer.Ordinal))
        {
#if DARMALTOON_CONNECTED_LICENSING_PREVIEW
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try { ConnectedLicensingPreview.Show(); Shutdown(0); }
            catch { Shutdown(70); }
#else
            // This command must never fall through into the operational host.
            Shutdown(64);
#endif
            return;
        }

        if (e.Args.Contains("--branch-assignment-preview", StringComparer.Ordinal))
        {
#if DARMALTOON_BRANCH_ASSIGNMENT_PREVIEW
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try { BranchAssignmentPreview.Show(); Shutdown(0); }
            catch { Shutdown(70); }
#else
            Shutdown(64);
#endif
            return;
        }

        ApplyStoredAppearance();

        if (TryHandleInstallVerification(e.Args))
        {
            Shutdown(0);
            return;
        }

        var paths = new ApplicationPaths();
        paths.EnsureCreated();

        var configurationStore = new NetworkConfigurationStore(paths);
        var networkConfiguration = await configurationStore.LoadAsync();
        var installerMode = ReadInstallerDeploymentMode();

        if (!networkConfiguration.IsConfigured)
        {
            var hasLegacyPharmacyState =
                File.Exists(paths.ActivationStatePath) ||
                File.Exists(paths.DatabasePath) ||
                StandaloneSetupStartup.HasV2State(paths);

            if (hasLegacyPharmacyState)
            {
                networkConfiguration = networkConfiguration with
                {
                    Mode = DeploymentMode.Standalone,
                    ServerName = "Standalone Pharmacy",
                    DiscoveryEnabled = false,
                    IsConfigured = true,
                };

                await configurationStore.SaveAsync(networkConfiguration);
            }
            else
            {
                var secretStore = new WindowsNetworkSecretStore(paths);
                var discovery = new UdpLocalServerDiscovery(configurationStore);
                var pairingClient = new LanTerminalPairingClient(
                    configurationStore,
                    secretStore);

                var setupViewModel = new DeploymentSetupViewModel(
                    configurationStore,
                    discovery,
                    pairingClient,
                    installerMode);
                var setupWindow = new DeploymentSetupWindow(setupViewModel);

                if (setupWindow.ShowDialog() != true)
                {
                    Shutdown();
                    return;
                }

                networkConfiguration = await configurationStore.LoadAsync();
                networkConfiguration.Validate();
            }
        }

        var host = DesktopHost.Build(paths, networkConfiguration);
        _host = host;
        host.Services
            .GetRequiredService<GlobalExceptionHandler>()
            .Attach(this);

        await _host.Services
            .GetRequiredService<StartupCoordinator>()
            .StartAsync(async cancellationToken =>
            {
                _hostStartRequested = true;
                await host.StartAsync(cancellationToken);
            });
#endif
#endif
    }

    private static void ApplyStoredAppearance()
    {
        var stored = new AppearanceSettingsStore().Load();
        var theme = Enum.TryParse<AppearanceTheme>(stored.Theme, true, out var parsed)
            ? parsed
            : AppearanceTheme.Classic;
        ThemeManager.Apply(theme);
    }

    private static bool TryHandleInstallVerification(IReadOnlyList<string> args)
    {
        var prefix = "--verify-install=";
        var argument = args.FirstOrDefault(x => x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        if (argument is null) return false;

        var output = argument[prefix.Length..].Trim().Trim('"');
        var version = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        var payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            product = "Darmaltoon",
            version,
            base_directory = AppContext.BaseDirectory,
            process_architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
            framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
#if DARMALTOON_CONNECTED_ONLY
            deployment_hint = "ConnectedOnline",
            connected_only = true,
#else
            deployment_hint = ReadInstallerDeploymentMode()?.ToString(),
            connected_only = false,
#endif
        });

        var directory = Path.GetDirectoryName(Path.GetFullPath(output));
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        File.WriteAllText(output, payload);
        return true;
    }

    private static DeploymentMode? ReadInstallerDeploymentMode()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "deployment-default.txt");
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path).Trim();
            return Enum.TryParse<DeploymentMode>(text, true, out var mode) ? mode : null;
        }
        catch
        {
            return null;
        }
    }

#if !DARMALTOON_RECOVERY_REHEARSAL
    protected override async void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            if (_hostStartRequested)
                await _host.StopAsync(TimeSpan.FromSeconds(5));

            _host.Dispose();
        }

        Log.CloseAndFlush();
        base.OnExit(e);
    }
#endif
}
