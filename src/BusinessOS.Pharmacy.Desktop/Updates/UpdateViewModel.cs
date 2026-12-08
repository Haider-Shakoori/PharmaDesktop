using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Microsoft.Win32;
using System.Windows;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Desktop.Hosting;
using BusinessOS.Pharmacy.Application.Abstractions.Backup;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Desktop.Localization;
using BusinessOS.Pharmacy.Infrastructure.Networking;
using BusinessOS.Pharmacy.LocalClient;
using BusinessOS.Pharmacy.Updater;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;

namespace BusinessOS.Pharmacy.Desktop.Updates;

public sealed partial class UpdateViewModel : ObservableObject
{
    private readonly IServiceProvider _services;
    private readonly NetworkConfiguration _network;
    private readonly UpdateService _updater;
    private UiLanguage _language = UiLanguageCatalog.All[0];
    private UpdateCheckResult? _check;
    private PreparedUpdate? _prepared;

    [ObservableProperty] private string currentVersion = string.Empty;
    [ObservableProperty] private string availableVersion = "—";
    [ObservableProperty] private string statusMessage = string.Empty;
    [ObservableProperty] private string releaseNotes = string.Empty;
    [ObservableProperty] private string compatibilityText = string.Empty;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string conflictSummary = string.Empty;
    [ObservableProperty] private bool hasConflicts;

    public UpdateViewModel(
        IServiceProvider services,
        NetworkConfiguration network,
        UpdateService updater)
    {
        _services = services;
        _network = network;
        _updater = updater;

        CurrentVersion = GetCurrentVersion().ToString();
        CompatibilityText = ModeText();

        CheckCommand = new AsyncRelayCommand(CheckAsync, () => !IsBusy);
        VerifyReleaseFileCommand = new AsyncRelayCommand(VerifyReleaseFileAsync, () => !IsBusy && HasReleaseTrust);
        VerifyLicenseCommand = new AsyncRelayCommand(VerifyLicenseAsync, () => !IsBusy && IsStandaloneIsolated);
        MigrationConsentCommand = new AsyncRelayCommand(MigrationConsentAsync, () => !IsBusy && CanReviewMigration);
        DownloadCommand = new AsyncRelayCommand(
            DownloadAsync,
            () => !IsBusy && _check?.Manifest is not null &&
                  _check.Availability is UpdateAvailability.Available or UpdateAvailability.Required);
        InstallCommand = new AsyncRelayCommand(
            InstallAsync,
            () => !IsBusy && _prepared is not null);
        RefreshConflictsCommand = new AsyncRelayCommand(
            RefreshConflictsAsync,
            () => !IsBusy && !IsStandaloneIsolated);
        RetryConflictCommand = new AsyncRelayCommand<string>(
            RetryConflictAsync,
            _ => !IsBusy && !IsStandaloneIsolated);
        DismissConflictCommand = new AsyncRelayCommand<string>(
            DismissConflictAsync,
            _ => !IsBusy && !IsStandaloneIsolated);
        SyncNowCommand = new AsyncRelayCommand(SyncNowAsync, () => !IsBusy && !IsStandaloneIsolated);
    }

    public bool IsStandaloneIsolated => _services.GetService<StandaloneCloudIsolation>() is not null;
    public Visibility SyncControlsVisibility => IsStandaloneIsolated ? Visibility.Collapsed : Visibility.Visible;
    public Visibility VerifyLicenseVisibility => IsStandaloneIsolated ? Visibility.Visible : Visibility.Collapsed;
    public IAsyncRelayCommand VerifyLicenseCommand { get; }
    public IAsyncRelayCommand MigrationConsentCommand { get; }
    public bool CanReviewMigration => IsStandaloneIsolated &&
        _services.GetService<IUserSessionService>()?.Current is { UserId: "standalone-owner" } session && session.Roles.Contains("owner");
    public Visibility MigrationConsentVisibility => CanReviewMigration ? Visibility.Visible : Visibility.Collapsed;
    public string MigrationConsentLabel => T("Review subscription change", "بررسی تغییر اشتراک", "د ګډون بدلون وڅېړئ");
    public string VerifyLicenseLabel => T("Verify / renew license", "بررسی / تمدید جواز", "جواز وګورئ / تمدید کړئ");

    public ObservableCollection<SyncConflictItemViewModel> Conflicts { get; } = new();

    public IAsyncRelayCommand CheckCommand { get; }
    public IAsyncRelayCommand VerifyReleaseFileCommand { get; }
    public string VerifyReleaseFileLabel => T("Verify local installer", "تأیید نصب‌کنندهٔ محلی", "ځايي نصبوونکی تایید کړئ");
    public bool HasReleaseTrust => !string.IsNullOrWhiteSpace(ReleasePin("DarmaltoonReleasePublicKey")) &&
        !string.IsNullOrWhiteSpace(ReleasePin("DarmaltoonReleaseMinimumVersion")) &&
        WindowsInstallerPublisherVerifier.IsValidPin(ReleasePin("DarmaltoonPublisherSha256"));
    public IAsyncRelayCommand DownloadCommand { get; }
    public IAsyncRelayCommand InstallCommand { get; }
    public IAsyncRelayCommand RefreshConflictsCommand { get; }
    public IAsyncRelayCommand<string> RetryConflictCommand { get; }
    public IAsyncRelayCommand<string> DismissConflictCommand { get; }
    public IAsyncRelayCommand SyncNowCommand { get; }

    public string ConflictsTitle => T(
        "Cloud synchronization conflicts",
        "تعارض‌های همگام‌سازی ابری",
        "د کلود سینک نړۍوالۍConflicts");
    public string ConflictsEmptyText => T(
        "No cloud synchronization conflicts require review.",
        "هیچ تعارضی برای همگام‌سازی ابری وجود ندارد.",
        "د کلود سینک کوم نړۍوال نه دي.");
    public string ConflictsHelpText => T(
        "Retrying re-sends the event to Darmaltoon cloud sync. The local sale is never deleted or rewritten.",
        "تلاش دوباره رویداد را به فضای ابری BusinessOS ارسال می‌کند. فروش محلی هرگز حذف یا بازنویسی نمی‌شود.",
        "بیا هڅه په کلود ته ولېږي. پلارې نه شي پاک یا بیا لیکل کېږي.");
    public string RetryLabel => T("Retry", "تلاش دوباره", "بیا هڅه");
    public string DismissLabel => T("Dismiss", "نادیده گرفتن", "پرېږده");
    public string RefreshConflictsLabel => T("Refresh conflicts", "به‌روزرسانی تعارض‌ها", "Conflicts نوې کړئ");

    public string Title => T("Application Updates", "به‌روزرسانی برنامه", "د اپلېکېشن تازه کول");
    public string Subtitle => T(
        "Signed, version-aware Darmaltoon releases",
        "نسخه‌های امضاشده و کنترل‌شده دارملتون",
        "د درملتون لاسلیک شوي او نسخه-خبر تازه معلومات");
    public string CheckLabel => T("Check for Updates", "بررسی به‌روزرسانی", "تازه معلومات وګورئ");
    public string DownloadLabel => T("Download & Verify", "دانلود و تأیید", "ډاونلوډ او تایید");
    public string InstallLabel => T("Install Update", "نصب به‌روزرسانی", "تازه کول نصب کړئ");
    public string SyncNowLabel => T("Sync now", "همگام‌سازی اکنون", "اوس همغږي");
    public void SetLanguage(UiLanguage language)
    {
        _language = language;
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(CheckLabel));
        OnPropertyChanged(nameof(VerifyReleaseFileLabel));
        OnPropertyChanged(nameof(VerifyLicenseLabel));
        OnPropertyChanged(nameof(MigrationConsentLabel));
        OnPropertyChanged(nameof(MigrationConsentVisibility));
        OnPropertyChanged(nameof(DownloadLabel));
        OnPropertyChanged(nameof(InstallLabel));
        OnPropertyChanged(nameof(SyncNowLabel));
        CompatibilityText = ModeText();
    }

    private async Task MigrationConsentAsync()
    {
        if (!CanReviewMigration || _services.GetService<StandaloneMigrationPreparation>() is not { } preparation)
            return;
        var confirmed = MessageBox.Show(T(
            "Prepare a local verified backup and contact Darmaltoon to review your proposed subscription? Only identity and snapshot digests are sent, not pharmacy records.",
            "نسخه پشتیبان محلی تأییدشده تهیه و برای بررسی اشتراک پیشنهادی با درملتون ارتباط برقرار شود؟ فقط شناسه‌ها ارسال می‌شوند، نه اطلاعات دواخانه.",
            "ځايي تایید شوی بیک اپ جوړ او د وړاندیز شوي ګډون لپاره له درملتون سره اړیکه ونیول شي؟ یوازې پېژندونه لېږل کېږي، نه د درملتون معلومات."),
            Title, MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirmed != MessageBoxResult.Yes) return;
        await BusyAsync(async () =>
        {
            try
            {
                var first = MigrationConsentDialog.Credentials(T);
                if (first is not { } credentials) return;
                var review = await preparation.PrepareReviewAsync(credentials.Username, credentials.Password);
                first = null;
                if (!CanReviewMigration) return;
                var decision = MigrationConsentDialog.Decide(review, T);
                if (decision is null) return;
                var second = MigrationConsentDialog.Credentials(T);
                if (second is not { } reconfirmed) return;
                await preparation.SubmitReviewAsync(reconfirmed.Username, reconfirmed.Password, review, decision.Value);
                StatusMessage = T("Decision recorded. No data transfer or edition change was authorized.",
                    "تصمیم ثبت شد. انتقال داده یا تغییر نوع اشتراک مجاز نشد.",
                    "پرېکړه ثبت شوه. د معلوماتو لېږد یا د ګډون بدلون ته اجازه نه ده ورکړل شوې.");
            }
            catch (Exception)
            {
                // A lost response may follow a committed receipt. Do not
                // report a definite failure or automatically resubmit.
                StatusMessage = T("Decision could not be confirmed. Contact support before preparing a new review.",
                    "تصمیم تأیید نشد. پیش از بررسی جدید با پشتیبانی تماس بگیرید.",
                    "پرېکړه تایید نه شوه. له نوې کتنې مخکې له ملاتړ سره اړیکه ونیسئ.");
            }
        });
    }

    private async Task VerifyLicenseAsync()
    {
        if (_services.GetService<StandaloneRuntimeLicense>() is not { } runtime) return;
        var permissions = _services.GetRequiredService<IPermissionAuthorizer>();
        if (!permissions.HasPermission("settings.manage") && !permissions.HasPermission("archive.renewal")) return;
        await BusyAsync(async () =>
        {
            var active = await runtime.StartAsync();
            StatusMessage = active is null
                ? T("License not currently authorized. Renew through Darmaltoon and verify again.", "جواز فعال نیست. آن را تمدید کرده و دوباره بررسی کنید.", "جواز فعال نه دی. تمدید یې کړئ او بیا یې وګورئ.")
                : T("License verified. Local operation is authorized.", "جواز تأیید شد. عملیات محلی مجاز است.", "جواز تایید شو. ځايي عملیات مجاز دي.");
        });
    }

    private async Task SyncNowAsync()
    {
        var sync = _services.GetService<ICloudSyncService>();
        if (sync is null)
        {
            StatusMessage = T(
                "Darmaltoon cloud sync is handled by the Main Pharmacy Server in this terminal mode.",
                "همگام‌سازی دارملتون توسط سرور اصلی انجام می‌شود.",
                "د دارملتون کلاوډ همغږي د اصلي سرور له لارې کېږي.");
            return;
        }

        IsBusy = true;
        try
        {
            StatusMessage = T("Synchronizing…", "در حال همگام‌سازی…", "همغږي روانه ده…");
            StatusMessage = (await sync.SyncOnceAsync()).Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public Task LoadAsync()
    {
        CurrentVersion = GetCurrentVersion().ToString();
        CompatibilityText = ModeText();
        if (string.IsNullOrWhiteSpace(StatusMessage))
        {
            StatusMessage = T(
                "Updates are accepted only when the release manifest signature and package checksum are valid.",
                "به‌روزرسانی فقط با امضای معتبر و بررسی صحت بسته پذیرفته می‌شود.",
                "تازه کول یوازې د سم لاسلیک او د بسته د سم checksum سره منل کېږي.");
        }

        return RefreshConflictsAsync();
    }

    private async Task RefreshConflictsAsync()
    {
        var sync = _services.GetService<ICloudSyncService>();
        if (sync is null)
        {
            ApplyConflicts(
                CloudSyncConflictReview.Unavailable(
                    "Cloud synchronization is disabled for this terminal mode."),
                keepSummary: true);
            return;
        }

        await BusyAsync(async () =>
        {
            try
            {
                ApplyConflicts(
                    await sync.GetConflictReviewAsync(),
                    keepSummary: false);
            }
            catch (Exception exception)
            {
                ConflictSummary = exception.Message;
                HasConflicts = false;
                Conflicts.Clear();
            }
        });
    }

    private async Task RetryConflictAsync(string? idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            return;

        var sync = _services.GetService<ICloudSyncService>();
        if (sync is null)
            return;

        await BusyAsync(async () =>
        {
            try
            {
                ApplyConflicts(await sync.RetryConflictAsync(idempotencyKey), keepSummary: false);
            }
            catch (Exception exception)
            {
                ConflictSummary = exception.Message;
            }
        });
    }

    private async Task DismissConflictAsync(string? idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            return;

        var sync = _services.GetService<ICloudSyncService>();
        if (sync is null)
            return;

        await BusyAsync(async () =>
        {
            try
            {
                ApplyConflicts(await sync.DismissConflictAsync(idempotencyKey), keepSummary: false);
            }
            catch (Exception exception)
            {
                ConflictSummary = exception.Message;
            }
        });
    }

    private void ApplyConflicts(
        CloudSyncConflictReview review,
        bool keepSummary)
    {
        if (!keepSummary)
            ConflictSummary = review.Message;

        Conflicts.Clear();
        foreach (var conflict in review.Conflicts)
            Conflicts.Add(new SyncConflictItemViewModel(conflict));

        HasConflicts = Conflicts.Count > 0;
        NotifyCommands();
    }

    private static string? ReleasePin(string name) =>
        typeof(UpdateViewModel).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(attribute => attribute.Key == name)?.Value;

    private static async Task<byte[]> ReadReleaseMetadataAsync(string path, int maximum)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length < 1 || file.Length > maximum)
            throw new InvalidOperationException("Invalid release metadata size.");
        var bytes = new byte[(int)file.Length];
        await file.ReadExactlyAsync(bytes);
        if (file.ReadByte() != -1)
            throw new InvalidOperationException("Release metadata changed while reading.");
        return bytes;
    }

    private async Task VerifyReleaseFileAsync()
    {
        if (!HasReleaseTrust) return;
        var permissions = _services.GetRequiredService<IPermissionAuthorizer>();
        if (!permissions.HasPermission("settings.manage") && !permissions.HasPermission("archive.renewal")) return;
        await BusyAsync(async () =>
        {
            var manifestDialog = new OpenFileDialog { Filter = "Release manifest (*.json)|*.json", CheckFileExists = true };
            if (manifestDialog.ShowDialog() != true) return;
            var signatureDialog = new OpenFileDialog { Filter = "Detached signature (*.sig)|*.sig", CheckFileExists = true };
            if (signatureDialog.ShowDialog() != true) return;
            var installerDialog = new OpenFileDialog { Filter = "Windows installer (*.exe;*.msi)|*.exe;*.msi", CheckFileExists = true };
            if (installerDialog.ShowDialog() != true) return;

            var manifest = await ReadReleaseMetadataAsync(manifestDialog.FileName, 16384);
            var signature = await ReadReleaseMetadataAsync(signatureDialog.FileName, 64);
            var pinnedKey = ReleasePin("DarmaltoonReleasePublicKey")!;
            var configuredMinimum = Version.Parse(ReleasePin("DarmaltoonReleaseMinimumVersion")!);
            var installed = GetCurrentVersion();
            var installedFloor = new Version(installed.Major, installed.Minor, Math.Max(0, installed.Build));
            var minimum = (configuredMinimum > installedFloor ? configuredMinimum : installedFloor).ToString(3);

            using var doc = JsonDocument.Parse(manifest, new JsonDocumentOptions { MaxDepth = 8 });
            var version = doc.RootElement.GetProperty("version").GetString()
                ?? throw new InvalidOperationException("Missing release version.");
            var verifier = new SignedReleaseArtifactVerifier(pinnedKey);
            // Authenticate the metadata before displaying the version to the operator.
            verifier.VerifyMetadata(manifest, signature, "stable", version, minimum);
            var confirmation = MessageBox.Show(
                T($"Verify Darmaltoon {version}? This does not install or approve the installer.",
                  $"نسخه {version} دارملتون تأیید شود؟ این کار نصب یا مجوز نصب نیست.",
                  $"د درملتون {version} نسخه تایید کړئ؟ دا نصب یا د نصب اجازه نه ده."),
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirmation != MessageBoxResult.Yes) return;

            var paths = _services.GetRequiredService<IApplicationPaths>();
            var state = new WindowsReleaseVerificationState(
                Path.Combine(paths.LicensingDirectory, "release-integrity"), verifier);
            await using var artifact = new FileStream(installerDialog.FileName, FileMode.Open, FileAccess.Read, FileShare.Read);
            // Authenticate the bytes before asking Windows to evaluate the publisher.
            await verifier.VerifyAsync(manifest, signature, artifact, "stable", version, minimum);
            await WindowsInstallerPublisherVerifier.VerifyAsync(artifact, ReleasePin("DarmaltoonPublisherSha256")!);
            // Rehash under the same open read-only handle before recording acceptance.
            await state.VerifyAndRememberAsync(manifest, signature, artifact, "stable", version, minimum);
            StatusMessage = T(
                "Release manifest, installer bytes and timestamped Windows publisher verified. Deployment approval is still required. Nothing was installed.",
                "فهرست انتشار، فایل نصب‌کننده و ناشر امضاشدهٔ ویندوز تأیید شدند. مجوز نصب هنوز لازم است. چیزی نصب نشد.",
                "د خپرونې لېست، نصبوونکی او د وینډوز لاسلیک شوی خپروونکی تایید شول. د نصب اجازه لا اړینه ده. هېڅ شی نصب نه شو.");
        });
    }

    private async Task CheckAsync()
    {
        await BusyAsync(async () =>
        {
            Version? serverVersion = null;
            if (_network.Mode == DeploymentMode.Client)
            {
                serverVersion = await _services
                    .GetRequiredService<LanTerminalPairingClient>()
                    .GetServerApplicationVersionAsync();
            }
            _check = await _updater.CheckAsync(
                GetCurrentVersion(),
                _network.Mode.ToString(),
                serverVersion);

            AvailableVersion = _check.AvailableVersion?.ToString() ?? "—";
            ReleaseNotes = _check.Manifest?.ReleaseNotes ?? string.Empty;
            StatusMessage = _check.Message;
            NotifyCommands();
        });
    }

    private async Task DownloadAsync()
    {
        if (_check?.Manifest is null)
            return;

        await BusyAsync(async () =>
        {
            _prepared = await _updater.DownloadAndStageAsync(_check.Manifest);
            StatusMessage = T(
                $"Darmaltoon {_prepared.Manifest.Version} package verified. Use the approved signed Windows installer to update.",
                $"بستهٔ نسخه {_prepared.Manifest.Version} تأیید شد. برای به‌روزرسانی، از نصب‌کنندهٔ امضاشده و تأییدشدهٔ ویندوز استفاده کنید.",
                $"د {_prepared.Manifest.Version} نسخې بسته تایید شوه. د تازه کولو لپاره د وینډوز تایید شوی او لاسلیک شوی نصبوونکی وکاروئ.");
            NotifyCommands();
        });
    }

    private async Task InstallAsync()
    {
        if (_prepared is null)
            return;
        if (OperatingSystem.IsWindows())
        {
            StatusMessage = T(
                "Use the approved signed Darmaltoon Windows installer. In-app installation is unavailable.",
                "از نصب‌کنندهٔ امضاشده و تأییدشدهٔ دارملتون برای ویندوز استفاده کنید. نصب از داخل برنامه در دسترس نیست.",
                "د درملتون تایید شوی او لاسلیک شوی وینډوز نصبوونکی وکاروئ. له اپلېکېشن څخه نصب اوس نشي کېدای.");
            return;
        }

        await BusyAsync(async () =>
        {
            string? preUpdateBackupPath = null;
            if (_network.Mode != DeploymentMode.Client)
            {
                var backup = _services.GetRequiredService<ILocalBackupService>();
                var licensing = _services.GetRequiredService<ILicenseService>();
                var entitlement = await licensing.GetCachedEntitlementAsync()
                    ?? throw new InvalidOperationException(
                        "A valid pharmacy activation is required before application update.");

                var safety = await backup.CreateAsync(entitlement.TenantId);
                preUpdateBackupPath = safety.FullPath;
            }

            var paths = _services.GetRequiredService<IApplicationPaths>();
            var installDirectory = AppContext.BaseDirectory;
            var executable = Environment.ProcessPath;
            var serviceName = _network.Mode == DeploymentMode.Server
                ? WindowsLocalServerServiceController.ServiceName
                : null;

            var plan = await _updater.WriteApplyPlanAsync(
                _prepared,
                installDirectory,
                paths.RootDirectory,
                _network.Mode.ToString(),
                Environment.ProcessId,
                executable,
                serviceName,
                preUpdateBackupPath);

            _ = _updater.LaunchApplyAgent(plan);
            StatusMessage = T(
                "Verified update is starting. Darmaltoon will close and reopen after installation.",
                "به‌روزرسانی تأییدشده در حال شروع است. دارملتون پس از نصب دوباره باز می‌شود.",
                "تایید شوی تازه کول پیلېږي. درملتون به د نصب وروسته بیا پرانیستل شي.");

            System.Windows.Application.Current.Shutdown();
        });
    }
    private async Task BusyAsync(Func<Task> action)
    {
        if (IsBusy) return;
        IsBusy = true;
        NotifyCommands();
        try { await action(); }
        catch (Exception exception) { StatusMessage = exception.Message; }
        finally
        {
            IsBusy = false;
            NotifyCommands();
        }
    }

    private void NotifyCommands()
    {
        CheckCommand.NotifyCanExecuteChanged();
        VerifyReleaseFileCommand.NotifyCanExecuteChanged();
        VerifyLicenseCommand.NotifyCanExecuteChanged();
        MigrationConsentCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(MigrationConsentVisibility));
        DownloadCommand.NotifyCanExecuteChanged();
        InstallCommand.NotifyCanExecuteChanged();
        RefreshConflictsCommand.NotifyCanExecuteChanged();
        RetryConflictCommand.NotifyCanExecuteChanged();
        DismissConflictCommand.NotifyCanExecuteChanged();
    }

    private string ModeText() => _network.Mode switch
    {
        DeploymentMode.Server => T(
            "Main Server mode: a database safety backup is created before installation and the LAN service is stopped only during file replacement.",
            "حالت سرور اصلی: قبل از نصب نسخه ایمنی پایگاه داده ساخته می‌شود و سرویس شبکه فقط هنگام جایگزینی فایل‌ها متوقف می‌شود.",
            "اصلي سرور: د نصب مخکې خوندي بیک اپ جوړېږي او د LAN خدمت یوازې د فایلونو د بدلولو پر مهال درېږي."),
        DeploymentMode.Client => T(
            "Client Terminal mode: no local pharmacy database is replaced. The update is blocked unless the paired Main Server is compatible.",
            "حالت ترمینال: پایگاه داده محلی جایگزین نمی‌شود و نسخه فقط با سرور اصلی سازگار نصب می‌شود.",
            "کلاینټ ترمینل: محلي ډیټابیس نه بدلېږي او تازه کول یوازې له سازګار اصلي سرور سره نصب کېږي."),
        _ => T(
            "Standalone mode: a database safety backup is created before application files are replaced.",
            "حالت مستقل: قبل از جایگزینی فایل‌های برنامه نسخه ایمنی پایگاه داده ساخته می‌شود.",
            "خپلواک حالت: د اپلېکېشن فایلونو تر بدلولو مخکې د ډیټابیس خوندي بیک اپ جوړېږي."),
    };

    private static Version GetCurrentVersion() =>
        typeof(UpdateViewModel).Assembly.GetName().Version ?? new Version(1, 0, 0);

    private string T(string en, string fa, string ps) =>
        _language.Code switch { "fa" => fa, "ps" => ps, _ => en };
}
