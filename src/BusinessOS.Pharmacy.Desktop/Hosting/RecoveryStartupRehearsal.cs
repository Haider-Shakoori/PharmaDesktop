using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using BusinessOS.Pharmacy.Application.Abstractions.Medicines;
using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;
using BusinessOS.Pharmacy.Desktop.Activation;
using BusinessOS.Pharmacy.Desktop.Authentication;
using BusinessOS.Pharmacy.Desktop.Localization;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Domain.Licensing;
using BusinessOS.Pharmacy.Infrastructure.Networking;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.LocalClient;
using BusinessOS.Pharmacy.Desktop.Networking;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

/// <summary>Compiled only into the disposable RecoveryRehearsal configuration.</summary>
internal static class RecoveryStartupRehearsal
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 1 || args[0] is not ("--recovery-startup" or "--recovery-restart") ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
        {
            return 90;
        }

        var runnerTemp = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        if (string.IsNullOrWhiteSpace(runnerTemp) || !Path.IsPathFullyQualified(runnerTemp))
        {
            return 90;
        }

        var directory = Path.Combine(runnerTemp, "darmaltoon-wpf-recovery");
        if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
        {
            return 90;
        }

        var restart = args[0] == "--recovery-restart";
        var result = Path.Combine(directory, restart ? "restart-result.json" : "startup-result.json");
        var phase = "vector";
        try
        {
            var vectorPath = Path.Combine(directory, "darmaltoon-https-recovery-vector.json");
            var file = new FileInfo(vectorPath);
            Require(file.Exists && file.Length is > 0 and <= 32768 && (file.Attributes & FileAttributes.ReparsePoint) == 0);
            using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(vectorPath));
            var vector = document.RootElement;
            string Text(string name) => vector.GetProperty(name).GetString() ?? throw new InvalidOperationException();
            var options = Options.Create(new LicenseApiOptions { SigningPublicKey = Text("public_key") });
            var leases = new SignedLeaseVerifier(options);
            var denials = new SignedRefreshDenialVerifier(options, leases);
            var verifier = new SignedRefreshRecoveryVerifier(options, leases, denials);
            var device = Text("device");
            var priorToken = Text("old_lease");
            var replacement = Text("replacement");
            var proof = Text("proof");
            var first = DateTimeOffset.FromUnixTimeSeconds(vector.GetProperty("first_verified_at").GetInt64());
            var reviewedAt = DateTimeOffset.FromUnixTimeSeconds(vector.GetProperty("verified_at").GetInt64());
            var prior = leases.Verify(priorToken);
            Require(prior.TenantId == "01J00000000000000000000001" &&
                    prior.ActivationId == "01J00000000000000000000004" &&
                    device == "fe000000-0000-4000-8000-000000000001");
            var activation = new ActivationState(priorToken, device, prior.IssuedAt, prior.IssuedAt, prior);
            var denial = new PersistedRefreshDenialPolicy(denials).Observe(Text("denial"), activation, device, first);
            var store = new DetachedProtectedAggregateStore(directory, new RehearsalDpapi());
            var service = new IsolatedLicenseService(store, leases, reviewedAt);
            var activationVm = new ActivationViewModel(service, options);
            var paths = new ApplicationPaths(Path.Combine(directory, "desktop-host"));
            Require(restart ? File.Exists(paths.DatabasePath) : !Directory.Exists(paths.RootDirectory));
            var network = new NetworkConfiguration
            {
                Mode = DeploymentMode.Server,
                IsConfigured = true,
                ServerName = "Disposable Windows recovery fixture",
                DiscoveryEnabled = false,
            };
            using var probe = new OperationalProbe(paths, prior.TenantId);
            // Build the actual DesktopHost. Replace workers and system controls
            // so this run never contacts production or starts an OS service.
            using var host = DesktopHost.BuildForRecoveryRehearsal(paths, network, services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddSingleton<IHostedService>(probe);
                services.RemoveAll<ILocalServerServiceController>();
                services.AddSingleton<ILocalServerServiceController>(probe);
                services.RemoveAll<IMedicineSeedService>();
                services.AddSingleton<IMedicineSeedService, NoCatalogSeed>();
                services.RemoveAll<ILicenseService>();
                services.AddSingleton<ILicenseService>(service);
            });
            var startHost = (CancellationToken cancellationToken) => host.StartAsync(cancellationToken);

            if (!restart)
            {
                phase = "denied-activation-window";
                var originalDigest = store.Initialize(Encode(new State(priorToken, denial, 1)));
                var denied = await StartupCoordinator.ResolveOwnerEntitlementAsync(service, activationVm);
                Require(denied is null);
                Require(!await StartupCoordinator.TryStartOwnerInfrastructureAsync(host.Services, network, denied, startHost));
                Require(!File.Exists(paths.DatabasePath) && probe.HostStarts == 0 && probe.ControlCalls == 0);
                Require(activationVm.StatusMessage.Contains("server rejected", StringComparison.Ordinal));
                var activationWindow = new ActivationWindow(activationVm);
                await RenderAsync(activationWindow);

                phase = "rejected-proof";
                Expect<CryptographicException>(() => Apply(proof + ".invalid"));
                Require(store.Read()?.EnvelopeSha256 == originalDigest);
                var stillDenied = await StartupCoordinator.ResolveOwnerEntitlementAsync(service, activationVm);
                Require(stillDenied is null);
                Require(!await StartupCoordinator.TryStartOwnerInfrastructureAsync(host.Services, network, stillDenied, startHost));
                Require(!File.Exists(paths.DatabasePath) && probe.HostStarts == 0 && probe.ControlCalls == 0);
                activationWindow.Close();

                phase = "validated-transition";
                Apply(proof);
                var committed = store.Read()?.EnvelopeSha256;
                Require(committed is not null && committed != originalDigest);
            }

            phase = "database-host-loopback";
            var entitlement = await StartupCoordinator.ResolveOwnerEntitlementAsync(service, activationVm);
            Require(entitlement?.TenantId == prior.TenantId);
            Require(await StartupCoordinator.TryStartOwnerInfrastructureAsync(host.Services, network, entitlement, startHost));
            Require(File.Exists(paths.DatabasePath) && !File.Exists(paths.ActivationStatePath));
            Require(probe.HostStarts == 1 && probe.ControlCalls == 3);
            await probe.VerifyLoopbackAsync();
            phase = "standalone-first-run-language";
            await VerifyStandaloneSetupChoicesAsync(directory, entitlement!, restart);
            phase = "standalone-administrator-window";
            await VerifyStandaloneAdministratorWindowAsync(directory, restart);
            phase = "standalone-v2-startup-selection";
            VerifyStandaloneV2StartupSelection(directory);
            phase = "staff-sign-in";
            Require(service.Current.Revision == 2 && service.Current.Denial is null && service.Current.Lease == replacement);
            var committedDigest = store.Read()?.EnvelopeSha256;
            Expect<CryptographicException>(() => Apply(proof));
            Require(store.Read()?.EnvelopeSha256 == committedDigest);
            var login = new LoginWindow(new LoginViewModel(new NoStaffAuthentication()));
            await RenderAsync(login);
            login.Close();

            await host.StopAsync(TimeSpan.FromSeconds(5));
            WriteResult(result, new
            {
                success = true, phase, processId = Environment.ProcessId, revision = 2,
                dbCreated = true, hostStarts = probe.HostStarts, lanCalls = probe.ControlCalls, serverId = probe.ServerId,
                standaloneCatalogChoices = !restart, standaloneLanguageChoices = true, standaloneProfileChoices = true, standaloneAdministratorWindow = true,
            });
            return 0;

            void Apply(string candidate)
            {
                var snapshot = store.Read() ?? throw new CryptographicException();
                var saved = Decode(snapshot);
                var retained = saved.Denial ?? throw new CryptographicException();
                var verified = verifier.Verify(candidate, replacement, activation with { LeaseToken = saved.Lease }, retained, device, reviewedAt);
                Require(saved.Revision == verified.DenialRevision && verified.AuthorityRevision == 2);
                _ = store.ReplaceExpected(snapshot.EnvelopeSha256, Encode(new State(replacement, null, verified.AuthorityRevision)));
            }
        }
        catch (Exception error)
        {
            WriteResult(result, new { success = false, phase, type = error.GetType().Name });
            return 1;
        }
    }

    private static async Task VerifyStandaloneSetupChoicesAsync(string directory, EntitlementSnapshot entitlement, bool restarting)
    {
        Require(new NetworkConfiguration().ShouldImportStarterCatalog());
        Require(!new NetworkConfiguration { Mode = DeploymentMode.Client }.ShouldImportStarterCatalog());
        Require(UiLanguageCatalog.Resolve(null).Code == "en" && UiLanguageCatalog.Resolve("unknown").Code == "en");
        var choices = new[]
        {
            (Code: "en", Import: false, Flow: FlowDirection.LeftToRight, Label: "Application language", Name: (string?)null),
            (Code: "fa", Import: true, Flow: FlowDirection.RightToLeft, Label: "زبان برنامه", Name: (string?)"دواخانه نمونه"),
            (Code: "ps", Import: false, Flow: FlowDirection.RightToLeft, Label: "د پروګرام ژبه", Name: (string?)"ازمایښتي درملتون"),
        };

        foreach (var choice in choices)
        {
            var paths = new ApplicationPaths(Path.Combine(directory, "standalone-first-run-" + choice.Code));
            var configuration = new NetworkConfigurationStore(paths);
            if (!restarting)
            {
                var viewModel = new DeploymentSetupViewModel(configuration,
                    new UdpLocalServerDiscovery(configuration),
                    new LanTerminalPairingClient(configuration, new WindowsNetworkSecretStore(paths)));
                var setup = new DeploymentSetupWindow(viewModel);
                Exception? failure = null;
                setup.ContentRendered += async (_, _) =>
                {
                    try
                    {
                        Require(setup.IsVisible && PresentationSource.FromVisual(setup) is not null);
                        Require(viewModel.IsStandaloneSetup && !viewModel.IsNetworkSetup && !viewModel.ImportStarterCatalog);
                        Require(viewModel.SelectedLanguage.Code == "en" && viewModel.Languages.Count == 3);
                        viewModel.SelectedLanguage = UiLanguageCatalog.Resolve(choice.Code);
                        Require(viewModel.StandaloneFlowDirection == choice.Flow && viewModel.LanguageLabel == choice.Label);
                        viewModel.ImportStarterCatalog = choice.Import;
                        viewModel.PharmacyDisplayName = choice.Name is null ? "" : $"  {choice.Name}  ";
                        await viewModel.SaveCommand.ExecuteAsync(null);
                    }
                    catch (Exception error)
                    {
                        failure = error;
                    }
                    finally
                    {
                        if (setup.IsVisible) setup.Close();
                    }
                };
                Require(setup.ShowDialog() == true && failure is null && !File.Exists(paths.DatabasePath));
            }
            else
            {
                Require(File.Exists(paths.NetworkConfigurationPath) && File.Exists(paths.DatabasePath));
            }

            var reloaded = await new NetworkConfigurationStore(paths).LoadAsync();
            Require(reloaded.IsConfigured && reloaded.Mode == DeploymentMode.Standalone &&
                    !reloaded.DiscoveryEnabled && reloaded.ImportStarterCatalog == choice.Import &&
                    reloaded.InitialUiLanguageCode == choice.Code && reloaded.InitialPharmacyDisplayName == choice.Name);
            using var owner = DesktopHost.BuildForRecoveryRehearsal(paths, reloaded, services => services.RemoveAll<IHostedService>());
            if (!restarting)
            {
                var starts = 0;
                Task Start(CancellationToken _)
                {
                    starts++;
                    return Task.CompletedTask;
                }
                Require(await StartupCoordinator.TryStartOwnerInfrastructureAsync(owner.Services, reloaded, entitlement, Start));
                Require(starts == 1 && File.Exists(paths.DatabasePath));
            }

            // Resolve the actual launcher view model after each process reads
            // its own persisted files, without starting its workers.
            var shell = owner.Services.GetRequiredService<MainWindowViewModel>();
            Require(shell.SelectedLanguage.Code == choice.Code && shell.LayoutDirection == choice.Flow);
            var profile = owner.Services.GetRequiredService<IStandalonePharmacyProfile>();
            Require(await profile.GetDisplayNameAsync(entitlement.TenantId) == choice.Name);
            Require(await profile.GetDisplayNameAsync("unrelated-test-pharmacy") is null);
            var dashboard = shell.Dashboard;
            Require(await dashboard.ResolvePharmacyDisplayNameAsync(DeploymentMode.Standalone, entitlement.TenantId,
                "Registered fixture name") == (choice.Name ?? "Registered fixture name"));
            Require(await dashboard.ResolvePharmacyDisplayNameAsync(DeploymentMode.Server, entitlement.TenantId,
                "Registered fixture name") == "Registered fixture name");
            if (!restarting)
            {
                var prior = await profile.InitializeWithProfileAsync(entitlement.TenantId, "Must not replace established display");
                Require(prior.TenantId == entitlement.TenantId && await profile.GetDisplayNameAsync(entitlement.TenantId) == choice.Name);
            }
            await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = paths.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
            }.ToString());
            await db.OpenAsync();
            using var sql = db.CreateCommand();
            sql.CommandText = "SELECT COUNT(*) FROM medicines";
            var count = Convert.ToInt64(await sql.ExecuteScalarAsync());
            Require(choice.Import ? count > 0 : count == 0);
        }
    }

    private static void VerifyStandaloneV2StartupSelection(string directory)
    {
        var path = Path.Combine(directory, "standalone-v2-selection-" + Guid.NewGuid().ToString("N"));
        var paths = new ApplicationPaths(path);
        paths.EnsureCreated();
        var standalone = new NetworkConfiguration { Mode = DeploymentMode.Standalone, IsConfigured = true, DiscoveryEnabled = false };
        using var disabled = new ServiceCollection().AddSingleton<IApplicationPaths>(paths)
            .AddSingleton<IOptions<LicenseApiOptions>>(Options.Create(new LicenseApiOptions())).BuildServiceProvider();
        using var enabled = new ServiceCollection().AddSingleton<IApplicationPaths>(paths)
            .AddSingleton<IOptions<LicenseApiOptions>>(Options.Create(new LicenseApiOptions { EnableStandaloneV2Setup = true })).BuildServiceProvider();
        Require(!StandaloneSetupStartup.ShouldHandle(disabled, standalone));
        Require(StandaloneSetupStartup.ShouldHandle(enabled, standalone));
        Require(!StandaloneSetupStartup.ShouldHandle(enabled, standalone with { Mode = DeploymentMode.Client }));
        Require(!StandaloneSetupStartup.ShouldHandle(enabled, standalone with { Mode = DeploymentMode.Server }));
        File.WriteAllText(paths.ActivationStatePath, "synthetic legacy activation");
        Require(!StandaloneSetupStartup.ShouldHandle(enabled, standalone));
        File.Delete(paths.ActivationStatePath); // only this disposable fixture
        File.WriteAllText(paths.DatabasePath, "synthetic legacy database");
        Require(!StandaloneSetupStartup.ShouldHandle(enabled, standalone));
        File.Delete(paths.DatabasePath);
        File.WriteAllText(Path.Combine(paths.LicensingDirectory, "device-key-v2.provider"), "software");
        Require(StandaloneSetupStartup.ShouldHandle(disabled, standalone));
        Require(StandaloneSetupStartup.ShouldHandle(disabled, standalone with { Mode = DeploymentMode.Client }));
        Require(StandaloneSetupStartup.ShouldHandle(enabled, standalone));
        Require(!File.Exists(paths.DatabasePath) && !File.Exists(paths.ActivationStatePath));
    }

    private static async Task VerifyStandaloneAdministratorWindowAsync(string directory, bool restarting)
    {
        var vectorPath = Path.Combine(directory, "darmaltoon-standalone-admin-vector.json");
        var vectorFile = new FileInfo(vectorPath);
        Require(vectorFile.Exists && vectorFile.Length is > 0 and <= 16384 &&
            (vectorFile.Attributes & FileAttributes.ReparsePoint) == 0);
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(vectorPath));
        string Read(string name) => document.RootElement.GetProperty(name).GetString() ?? throw new InvalidOperationException();
        var at = DateTimeOffset.FromUnixTimeSeconds(document.RootElement.GetProperty("trusted_now").GetInt64());
        var options = Options.Create(new LicenseApiOptions { SigningPublicKey = Read("public_key") });
        var leases = new SignedLeaseVerifier(options);
        var lease = Read("lease");
        var grant = Read("grant");
        var entitlement = leases.Verify(lease);
        Require(entitlement.TenantId == "tenant-fixture" && entitlement.DeviceId == "fe000000-0000-4000-8000-000000000001");
        var paths = new ApplicationPaths(Path.Combine(directory, "standalone-dialog-admin"));
        var network = new NetworkConfiguration { IsConfigured = true, Mode = DeploymentMode.Standalone, DiscoveryEnabled = false };
        using var host = DesktopHost.BuildForRecoveryRehearsal(paths, network, services => services.RemoveAll<IHostedService>());
        var store = new StandaloneAdminBootstrapStore(paths,
            host.Services.GetRequiredService<IDbContextFactory<PharmacyDbContext>>(),
            host.Services.GetRequiredService<IClock>());
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var bootstrap = new WindowsStandaloneAdminBootstrap(new StandaloneAdminGrantVerifier(options, leases), leases, store);
        const string username = "fixture-owner";
        const string password = "disposable-settings-paper-31";

        if (!restarting)
        {
            Require(!File.Exists(paths.DatabasePath));
            var window = new StandaloneAdministratorSetupWindow(UiLanguageCatalog.Resolve("ps"),
                (name, secret) => bootstrap.ProvisionAsync(grant, lease, entitlement.DeviceId, at, name, secret));
            Exception? failure = null;
            window.ContentRendered += async (_, _) =>
            {
                try
                {
                    Require(window.IsVisible && window.FlowDirection == FlowDirection.RightToLeft);
                    window.UsernameInput.Text = username;
                    window.PasswordInput.Password = password;
                    window.ConfirmationInput.Password = "different-test-confirmation";
                    await window.SubmitAsync();
                    Require(!File.Exists(paths.DatabasePath) && window.PasswordInput.Password.Length == 0 &&
                        window.ConfirmationInput.Password.Length == 0);
                    window.PasswordInput.Password = password;
                    window.ConfirmationInput.Password = password;
                    await window.SubmitAsync();
                }
                catch (Exception error)
                {
                    failure = error;
                }
                finally
                {
                    if (window.IsVisible) window.Close();
                }
            };
            Require(window.ShowDialog() == true && failure is null);
        }
        else
        {
            Require(File.Exists(paths.DatabasePath));
        }

        Require(await bootstrap.VerifyPasswordAsync(lease, entitlement.DeviceId, at, username, password));
        Require(!await bootstrap.VerifyPasswordAsync(lease, entitlement.DeviceId, at, username, "not-the-fixture-password"));
    }

    private static async Task RenderAsync(Window window)
    {
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.ContentRendered += (_, _) => rendered.TrySetResult();
        window.Show();
        await rendered.Task.WaitAsync(TimeSpan.FromSeconds(12));
        Require(window.IsVisible && PresentationSource.FromVisual(window) is not null);
    }

    private static byte[] Encode(State state) => JsonSerializer.SerializeToUtf8Bytes(state);
    private static State Decode(ProtectedAggregateSnapshot snapshot) =>
        JsonSerializer.Deserialize<State>(snapshot.Plaintext) ?? throw new CryptographicException();

    private static void WriteResult(string path, object value)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, value);
    }

    private static void Require(bool value)
    {
        if (!value) throw new InvalidOperationException("The synthetic startup invariant failed.");
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("A prohibited recovery transition was accepted.");
    }

    private sealed record State(string Lease, PersistedRefreshDenial? Denial, long Revision);

    private sealed class IsolatedLicenseService(
        DetachedProtectedAggregateStore store, SignedLeaseVerifier leases, DateTimeOffset reviewedAt) : ILicenseService
    {
        public State Current => Decode(store.Read() ?? throw new InvalidOperationException());

        public Task<EntitlementSnapshot?> GetCachedEntitlementAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entitlement = leases.Verify(Current.Lease);
            return Task.FromResult<EntitlementSnapshot?>(entitlement.IsOfflineLeaseValidAt(reviewedAt) ? entitlement : null);
        }

        public Task<EntitlementSnapshot> RefreshAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = Current;
            if (state.Denial is not null)
            {
                throw new LicenseApiException("Synthetic authoritative denial.", false, HttpStatusCode.Unauthorized);
            }

            return Task.FromResult(leases.Verify(state.Lease));
        }

        public Task<EntitlementSnapshot> ActivateAsync(string licenseKey, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The disposable harness never activates a license online.");
    }

    private sealed class NoCatalogSeed : IMedicineSeedService
    {
        public Task<int> SeedDefaultsOnceAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class OperationalProbe(ApplicationPaths paths, string tenant) : IHostedService, ILocalServerServiceController, IDisposable
    {
        private TcpListener? _listener;
        public int HostStarts { get; private set; }
        public int ControlCalls { get; private set; }
        public string? ServerId { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(HostStarts == 0 && ControlCalls == 0 && File.Exists(paths.DatabasePath));
            using var db = OpenDatabase();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM local_database_identity";
            Require(Convert.ToInt64(command.ExecuteScalar()) == 1);
            HostStarts++;
            return Task.CompletedTask;
        }

        Task IHostedService.StopAsync(CancellationToken cancellationToken)
        {
            Dispose();
            return Task.CompletedTask;
        }

        Task<LocalServerServiceStatus> ILocalServerServiceController.StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Exercise an actual loopback listener at the boundary, not SCM or firewall.
            Require(HostStarts == 1 && ControlCalls == 2);
            using var db = OpenDatabase();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT server_id FROM local_server_identity WHERE tenant_id = $tenant";
            command.Parameters.AddWithValue("$tenant", tenant);
            ServerId = command.ExecuteScalar() as string;
            Require(Guid.TryParse(ServerId, out _));
            ControlCalls++;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            return Task.FromResult(new LocalServerServiceStatus(true, true, true, "Disposable loopback listener."));
        }

        public async Task VerifyLoopbackAsync()
        {
            if (_listener?.LocalEndpoint is not IPEndPoint endpoint)
                throw new InvalidOperationException("The loopback listener was never started.");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var client = new TcpClient();
            var accept = _listener.AcceptTcpClientAsync(timeout.Token);
            await client.ConnectAsync(IPAddress.Loopback, endpoint.Port, timeout.Token);
            using var connection = await accept;
            Require(connection.Connected);
        }

        public Task<FirewallConfigurationResult> EnsurePrivateFirewallRuleAsync(int port, CancellationToken cancellationToken = default)
        {
            Require(HostStarts == 1 && ControlCalls == 0 && port == NetworkConfiguration.DefaultServerPort);
            ControlCalls++;
            return Task.FromResult(new FirewallConfigurationResult(true, "Recorded; no firewall change."));
        }

        public Task<FirewallConfigurationResult> EnsurePrivateDiscoveryFirewallRuleAsync(int discoveryPort, CancellationToken cancellationToken = default)
        {
            Require(HostStarts == 1 && ControlCalls == 1 && discoveryPort == NetworkConfiguration.DefaultDiscoveryPort);
            ControlCalls++;
            return Task.FromResult(new FirewallConfigurationResult(true, "Recorded; no firewall change."));
        }

        public Task<LocalServerServiceStatus> GetStatusAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException();
        public Task<LocalServerServiceStatus> StopAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException();
        public Task<NetworkProfileStatus> GetNetworkProfileStatusAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException();
        public Task<FirewallConfigurationResult> GetPrivateFirewallRuleStatusAsync(int port, CancellationToken cancellationToken = default) => throw new InvalidOperationException();
        public Task<FirewallConfigurationResult> GetPrivateDiscoveryFirewallRuleStatusAsync(int discoveryPort, CancellationToken cancellationToken = default) => throw new InvalidOperationException();

        public void Dispose() => _listener?.Stop();

        private SqliteConnection OpenDatabase()
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = paths.DatabasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            db.Open();
            return db;
        }
    }

    private sealed class NoStaffAuthentication : IUserSessionService
    {
        public UserSessionSnapshot? Current => null;
        public Task<UserSessionSnapshot> LoginAsync(string email, string password, bool allowOfflineSignIn, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException();
        public Task<UserSessionSnapshot> RefreshAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException();
        public Task LogoutAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException();
    }

    private sealed class RehearsalDpapi : IProtectedAggregateCodec
    {
        public byte[] Protect(ReadOnlySpan<byte> plaintext)
        {
            var copy = plaintext.ToArray();
            try { return ProtectedData.Protect(copy, null, DataProtectionScope.LocalMachine); }
            finally { CryptographicOperations.ZeroMemory(copy); }
        }

        public byte[] Unprotect(ReadOnlySpan<byte> envelope) =>
            ProtectedData.Unprotect(envelope.ToArray(), null, DataProtectionScope.LocalMachine);
    }
}
