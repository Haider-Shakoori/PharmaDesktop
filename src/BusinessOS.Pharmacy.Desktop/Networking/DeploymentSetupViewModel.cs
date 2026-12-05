using System.Collections.ObjectModel;
using System.Windows;
using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Desktop.Localization;
using BusinessOS.Pharmacy.LocalClient;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BusinessOS.Pharmacy.Desktop.Networking;

public sealed partial class DeploymentSetupViewModel : ObservableObject
{
    private readonly INetworkConfigurationStore _configurationStore;
    private readonly ILocalServerDiscovery _discovery;
    private readonly LanTerminalPairingClient _pairingClient;

    [ObservableProperty] private DeploymentMode selectedMode = DeploymentMode.Standalone;
    [ObservableProperty] private string serverName = "Main Pharmacy Server";
    [ObservableProperty] private string serverHost = string.Empty;
    [ObservableProperty] private int serverPort = NetworkConfiguration.DefaultServerPort;
    [ObservableProperty] private string serverId = string.Empty;
    [ObservableProperty] private string certificateSha256 = string.Empty;
    [ObservableProperty] private string pairingCode = string.Empty;
    [ObservableProperty] private string terminalName = Environment.MachineName;
    [ObservableProperty] private string terminalRole = "POS Terminal";
    [ObservableProperty] private LocalServerDiscoveryAdvertisement? selectedDiscoveredServer;
    [ObservableProperty] private string statusMessage = "Choose how this computer will be used.";
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private bool importStarterCatalog;
    [ObservableProperty] private string pharmacyDisplayName = string.Empty;
    [ObservableProperty] private UiLanguage selectedLanguage = UiLanguageCatalog.All[0];

    public DeploymentSetupViewModel(
        INetworkConfigurationStore configurationStore,
        ILocalServerDiscovery discovery,
        LanTerminalPairingClient pairingClient,
        DeploymentMode? preferredMode = null)
    {
        _configurationStore = configurationStore;
        _discovery = discovery;
        _pairingClient = pairingClient;
        SelectedMode = preferredMode ?? DeploymentMode.Standalone;

        DiscoverCommand = new AsyncRelayCommand(DiscoverAsync, () => !IsBusy);
        SaveCommand = new AsyncRelayCommand(SaveAsync, () => !IsBusy);
    }

    public event EventHandler? SetupCompleted;

    public ObservableCollection<LocalServerDiscoveryAdvertisement> DiscoveredServers { get; } = new();
    public IReadOnlyList<DeploymentMode> Modes { get; } =
        [DeploymentMode.Standalone, DeploymentMode.Server, DeploymentMode.Client];

    public bool IsStandaloneSetup => SelectedMode == DeploymentMode.Standalone;
    public bool IsNetworkSetup => !IsStandaloneSetup;
    public IReadOnlyList<UiLanguage> Languages => UiLanguageCatalog.All;
    public FlowDirection StandaloneFlowDirection => SelectedLanguage?.IsRightToLeft == true ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
    public int PharmacyNameLimit => StandalonePharmacyName.MaxLength;
    public string PharmacyNameLabel => Localize("Pharmacy name (optional)", "نام دواخانه (اختیاری)", "د درملتون نوم (اختیاري)");
    public string PharmacyNameHint => Localize(
        "Shown only on this standalone dashboard. It will not change your registered pharmacy or license.",
        "فقط در داشبورد محلی نمایش داده می‌شود. نام ثبت‌شدهٔ دواخانه یا جواز شما را تغییر نمی‌دهد.",
        "یوازې په همدې ځايي ډشبورډ کې ښکاري. ستاسې ثبت شوی درملتون یا جواز نه بدلوي.");
    public string LanguageLabel => Localize("Application language", "زبان برنامه", "د پروګرام ژبه");
    public string CatalogLabel => Localize("Starter medicine catalog", "فهرست ابتدایی ادویه", "د درملو لومړنی لېست");
    public string ImportCatalogLabel => Localize(
        "Import the starter medicine catalog after activation",
        "فهرست ابتدایی ادویه را پس از فعال‌سازی وارد کنید",
        "له فعالولو وروسته د درملو لومړنی لېست وارد کړئ");
    public string CatalogHint => Localize(
        "Leave this unchecked to start with an empty catalog. You can add medicines or import your own CSV later.",
        "برای شروع با فهرست خالی، این گزینه را انتخاب نکنید. بعداً می‌توانید ادویه اضافه کنید یا فایل CSV خود را وارد کنید.",
        "د تش لېست لپاره دا غوراوی مه ټاکئ. وروسته درمل زیاتولای شئ یا خپل CSV فایل واردولای شئ.");

    public IAsyncRelayCommand DiscoverCommand { get; }
    public IAsyncRelayCommand SaveCommand { get; }

    partial void OnSelectedLanguageChanged(UiLanguage value)
    {
        OnPropertyChanged(nameof(StandaloneFlowDirection));
        OnPropertyChanged(nameof(LanguageLabel));
        OnPropertyChanged(nameof(PharmacyNameLabel));
        OnPropertyChanged(nameof(PharmacyNameHint));
        OnPropertyChanged(nameof(CatalogLabel));
        OnPropertyChanged(nameof(ImportCatalogLabel));
        OnPropertyChanged(nameof(CatalogHint));
    }

    private string Localize(string english, string dari, string pashto) => SelectedLanguage?.Code switch
    {
        "fa" => dari,
        "ps" => pashto,
        _ => english,
    };

    partial void OnSelectedModeChanged(DeploymentMode value)
    {
        OnPropertyChanged(nameof(IsStandaloneSetup));
        OnPropertyChanged(nameof(IsNetworkSetup));
    }

    partial void OnSelectedDiscoveredServerChanged(LocalServerDiscoveryAdvertisement? value)
    {
        if (value is null)
        {
            return;
        }

        ServerHost = value.HostName;
        ServerPort = value.Port;
        ServerId = value.ServerId;
        CertificateSha256 = value.CertificateSha256;
        StatusMessage = $"Found {value.ServerName} on {value.HostName}:{value.Port}.";
    }

    private async Task DiscoverAsync()
    {
        await ExecuteBusyAsync(async () =>
        {
            DiscoveredServers.Clear();
            var servers = await _discovery.DiscoverAsync(TimeSpan.FromSeconds(3));

            foreach (var server in servers)
            {
                DiscoveredServers.Add(server);
            }

            StatusMessage = servers.Count == 0
                ? "No Darmaltoon pharmacy server was found automatically. You can enter the server details manually."
                : $"{servers.Count} pharmacy server(s) found.";
        });
    }

    private async Task SaveAsync()
    {
        await ExecuteBusyAsync(async () =>
        {
            switch (SelectedMode)
            {
                case DeploymentMode.Standalone:
                    await _configurationStore.SaveAsync(
                        new NetworkConfiguration
                        {
                            Mode = DeploymentMode.Standalone,
                            ServerName = "Standalone Pharmacy",
                            ImportStarterCatalog = ImportStarterCatalog,
                            InitialUiLanguageCode = UiLanguageCatalog.Resolve(SelectedLanguage?.Code).Code,
                            InitialPharmacyDisplayName = StandalonePharmacyName.Normalize(PharmacyDisplayName),
                            ServerPort = ServerPort,
                            DiscoveryEnabled = false,
                            IsConfigured = true,
                        });
                    break;

                case DeploymentMode.Server:
                    if (string.IsNullOrWhiteSpace(ServerName))
                    {
                        throw new InvalidOperationException("Enter a name for the Main Pharmacy Server.");
                    }

                    await _configurationStore.SaveAsync(
                        new NetworkConfiguration
                        {
                            Mode = DeploymentMode.Server,
                            ServerName = ServerName.Trim(),
                            ServerPort = ServerPort,
                            DiscoveryEnabled = true,
                            IsConfigured = true,
                        });
                    break;

                case DeploymentMode.Client:
                    if (string.IsNullOrWhiteSpace(ServerHost) ||
                        string.IsNullOrWhiteSpace(ServerId) ||
                        string.IsNullOrWhiteSpace(CertificateSha256) ||
                        string.IsNullOrWhiteSpace(PairingCode))
                    {
                        throw new InvalidOperationException(
                            "Client Terminal setup requires the server address, server identity, certificate fingerprint and pairing code.");
                    }

                    await _pairingClient.PairAsync(
                        ServerHost,
                        ServerPort,
                        ServerId,
                        CertificateSha256,
                        PairingCode,
                        TerminalName,
                        TerminalRole);
                    break;
            }

            StatusMessage = "Deployment setup completed.";
            SetupCompleted?.Invoke(this, EventArgs.Empty);
        });
    }

    private async Task ExecuteBusyAsync(Func<Task> action)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        DiscoverCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();

        try
        {
            await action();
        }
        catch (Exception exception)
        {
            StatusMessage = exception.Message;
        }
        finally
        {
            IsBusy = false;
            DiscoverCommand.NotifyCanExecuteChanged();
            SaveCommand.NotifyCanExecuteChanged();
        }
    }
}
