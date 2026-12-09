using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BusinessOS.Pharmacy.Desktop.Localization;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Sync;
using Microsoft.Extensions.Configuration;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

/// <summary>Isolated developer preview. It cannot open a pharmacy database or an operational desktop session.</summary>
internal static class ConnectedLicensingPreview
{
    internal static void Show(bool online = false)
    {
        var window = new Window
        {
            Title = online ? "Darmaltoon | Connected online workspace" : "Darmaltoon | Connected licensing preview",
            Width = 500,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
        };
        var panel = new StackPanel { Margin = new Thickness(26) };
        window.Content = panel;
        var language = new ComboBox
        {
            ItemsSource = UiLanguageCatalog.All,
            DisplayMemberPath = nameof(UiLanguage.DisplayName),
            SelectedIndex = 0,
            Margin = new Thickness(0, 0, 0, 12),
        };
        var notice = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        var licenseLabel = new TextBlock();
        var license = new PasswordBox { MaxLength = 120, Margin = new Thickness(0, 4, 0, 8) };
        var activate = new Button { Margin = new Thickness(0, 0, 0, 12) };
        var emailLabel = new TextBlock();
        var email = new TextBox { MaxLength = 254, Margin = new Thickness(0, 4, 0, 8) };
        var passwordLabel = new TextBlock();
        var password = new PasswordBox { MaxLength = 200, Margin = new Thickness(0, 4, 0, 8) };
        var signIn = new Button { Margin = new Thickness(0, 0, 0, 8), IsDefault = true };
        var branchLabel = new TextBlock();
        var branchPicker = new ComboBox { DisplayMemberPath = nameof(ConnectedBranchChoice.Name), Margin = new Thickness(0, 4, 0, 8), IsEnabled = false };
        var verifyBranch = new Button { Margin = new Thickness(0, 0, 0, 8), IsEnabled = false };
        var signOut = new Button { Margin = new Thickness(0, 0, 0, 8), IsEnabled = false };
        var dashboard = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
        var refreshDashboard = new Button { Margin = new Thickness(0, 0, 0, 8), IsEnabled = false };
        var pos = new Button { Margin = new Thickness(0, 0, 0, 8), IsEnabled = false };
        var stock = new Button { Margin = new Thickness(0, 0, 0, 8), IsEnabled = false };
        var release = new Button { Margin = new Thickness(0, 0, 0, 8), IsEnabled = false, Visibility = online && ConnectedReleaseReview.HasTrust ? Visibility.Visible : Visibility.Collapsed };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        foreach (var control in new UIElement[] { language, notice, licenseLabel, license, activate, emailLabel, email, passwordLabel, password, signIn, branchLabel, branchPicker, verifyBranch, dashboard, refreshDashboard, pos, stock, release, signOut, status })
            panel.Children.Add(control);

        string T(string en, string fa, string ps) => (language.SelectedItem as UiLanguage)?.Code switch
        {
            "fa" => fa, "ps" => ps, _ => en,
        };
        void Translate()
        {
            window.FlowDirection = (language.SelectedItem as UiLanguage)?.IsRightToLeft == true
                ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            notice.Text = online ? T("Connected online workspace: current supported operations only; no offline database or LAN. Requires a live authorized session.",
                "محیط آنلاین: فقط عملیات پشتیبانی‌شده؛ بدون دیتابیس آفلاین یا شبکه محلی. نشست مجاز آنلاین لازم است.",
                "آنلاین چاپېریال: یوازې ملاتړ شوي عملیات؛ بې آفلاین ډیټابېس او محلي شبکې. مجازه آنلاین ناسته اړینه ده.") : T("Developer preview only. Use disposable test credentials. Test checkout may write to the pinned test server. No pharmacy database is opened.",
                "فقط آزمایشی. از حساب آزمایشی استفاده کنید. فروش آزمایشی ممکن است در سرور آزمایشی ثبت شود.",
                "یوازې ازمایښتي بڼه. ازمایښتي حساب وکاروئ. ازمایښتي پلور ښايي په ازمایښتي سرور کې ثبت شي.");
            licenseLabel.Text = T("Connected license key", "کلید جواز متصل", "د نښلول شوي جواز کیلي");
            emailLabel.Text = T("Pharmacy email", "ایمیل دواخانه", "د درملتون برېښنالیک");
            passwordLabel.Text = T("Password", "رمز عبور", "پټنوم");
            activate.Content = T("Activate", "فعال‌سازی", "فعالول");
            signIn.Content = T("Sign in", "ورود", "ننوتل");
            branchLabel.Text = T("Assigned branch", "شعبه تعیین‌شده", "ټاکل شوې څانګه");
            verifyBranch.Content = T("Verify branch access", "تأیید دسترسی شعبه", "څانګې ته لاسرسی تایید کړئ");
            signOut.Content = T("Sign out", "خروج", "وتل");
            refreshDashboard.Content = T("Refresh dashboard", "تازه‌سازی داشبورد", "ډشبورډ تازه کړئ");
            pos.Content = online ? T("Open online POS", "فروش آنلاین", "آنلاین پلور") : T("Open test POS", "فروش آزمایشی", "ازمایښتي پلور");
            stock.Content = T("Inventory and purchases", "موجودی و خرید", "زېرمه او پېرود");
            release.Content = T("Verify connected installer", "تأیید نصب‌کننده آنلاین", "آنلاین نصبوونکی تایید کړئ");
        }

        language.SelectionChanged += (_, _) => { status.Text = string.Empty; dashboard.Text = string.Empty; Translate(); };
        Translate();

        (StandaloneActivationClient Client, System.Net.Http.HttpClient Transport) test;
        int port = 0;
        string certificatePin = "", signingKey;
        try
        {
            if (online)
            {
#if DARMALTOON_CONNECTED_ONLINE
                signingKey = typeof(ConnectedLicensingPreview).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                    .Single(x => x.Key == "DarmaltoonConnectedSigningPublicKey").Value ?? throw new CryptographicException();
                if (Convert.FromBase64String(signingKey).Length != 32) throw new CryptographicException();
                var productionHttp = StandaloneActivationClient.CreateLicensingHttpClient();
                test = (new StandaloneActivationClient(productionHttp, signingKey), productionHttp);
#else
                throw new InvalidOperationException("Connected online is not enabled in this build.");
#endif
            }
            else
            {
#if DARMALTOON_CONNECTED_LICENSING_PREVIEW
                var config = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
                    .AddJsonFile("connected-preview.json", optional: false, reloadOnChange: false).Build();
                if (!int.TryParse(config["Port"], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out port))
                    throw new FormatException();
                certificatePin = config["CertificateSha256"] ?? "";
                signingKey = config["SigningPublicKey"] ?? "";
                test = StandaloneActivationClient.CreateLoopbackPreview(port, certificatePin, signingKey);
#else
                throw new InvalidOperationException("Loopback preview is not enabled in this build.");
#endif
            }
        }
        catch (Exception error) when (error is FormatException or IOException or InvalidOperationException or ArgumentException or CryptographicException)
        {
            status.Text = online ? T("Connected online trust is unavailable. No connection was attempted.", "اعتماد آنلاین در دسترس نیست. اتصالی انجام نشد.", "د آنلاین باور معلومات نشته. اړیکه نه ده شوې.") : T("The preview requires a pinned local test server. No production connection was attempted.",
                "پیش‌نمایش به سرور آزمایشی محلی با گواهی معتبر نیاز دارد. اتصالی به سرور اصلی انجام نشد.",
                "ازمایښتي بڼه د تایید شوي ځايي سرور اړتیا لري. له اصلي سرور سره اړیکه نه ده شوې.");
            activate.IsEnabled = signIn.IsEnabled = false;
            window.ShowDialog();
            return;
        }

        using var http = test.Transport;
        var client = test.Client;
        // The normal desktop host, database, operational API and background
        // workers are never composed in this process.
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(root))
            throw new IOException("A local Windows profile is required for the connected licensing preview.");
        var paths = new ApplicationPaths(Path.Combine(root, "Darmaltoon", online ? "ConnectedOnline" : "ConnectedLicensingPreview"));
        Directory.CreateDirectory(paths.LicensingDirectory);
        if ((File.GetAttributes(paths.LicensingDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The preview requires a regular local licensing directory.");
        // Serialize preview processes through enrollment and save, so a
        // concurrent first launch cannot create a competing device identity.
        using var previewLock = new FileStream(Path.Combine(paths.LicensingDirectory, "connected-preview.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var store = new WindowsConnectedActivationStore(paths, client);
        var busy = false;
        ConnectedWindowsSyncTransport? sync = null;
        ConnectedWindowsSession? session = null;
        ConnectedWindowsWorkspace? workspace = null;
        IStandaloneDeviceKey? sessionKey = null;
        bool canPost = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        var selectedVerified = false;
        var activated = File.Exists(Path.Combine(paths.LicensingDirectory, DetachedProtectedAggregateStore.ConnectedStateName));
        void ClearSession()
        {
            timer.Stop();
            workspace?.Close();
            workspace = null;
            selectedVerified = false;
            dashboard.Text = string.Empty;
            refreshDashboard.IsEnabled = false;
            signOut.IsEnabled = false;
            sync?.Dispose();
            sync = null;
            sessionKey?.Dispose();
            sessionKey = null;
            canPost = false;
            pos.IsEnabled = stock.IsEnabled = release.IsEnabled = false;
            session = null;
            branchPicker.ItemsSource = null;
            branchPicker.IsEnabled = verifyBranch.IsEnabled = false;
        }
        void SetBusy(bool value)
        {
            busy = value;
            language.IsEnabled = !value;
            var showLicense = !activated;
            licenseLabel.Visibility = license.Visibility = activate.Visibility = showLicense ? Visibility.Visible : Visibility.Collapsed;
            emailLabel.Visibility = email.Visibility = passwordLabel.Visibility = password.Visibility = signIn.Visibility = activated ? Visibility.Visible : Visibility.Collapsed;
            activate.IsEnabled = license.IsEnabled = !value && showLicense;
            signIn.IsEnabled = email.IsEnabled = password.IsEnabled = !value && activated;
            signOut.IsEnabled = !value && workspace is not null;
            refreshDashboard.IsEnabled = !value && workspace is not null && selectedVerified;
            pos.IsEnabled = !value && workspace is not null && selectedVerified && canPost;
            stock.IsEnabled = !value && workspace is not null && selectedVerified;
            release.IsEnabled = !value && online && ConnectedReleaseReview.HasTrust && workspace is not null && selectedVerified;
            branchPicker.IsEnabled = !value && sync is not null && branchPicker.Items.Count > 0;
            verifyBranch.IsEnabled = !value && sync is not null && branchPicker.SelectedItem is ConnectedBranchChoice;
        }
        branchPicker.SelectionChanged += (_, _) =>
        {
            workspace?.ClearSelection();
            selectedVerified = false;
            canPost = false;
            pos.IsEnabled = stock.IsEnabled = release.IsEnabled = false;
            dashboard.Text = string.Empty;
            refreshDashboard.IsEnabled = false;
            verifyBranch.IsEnabled = !busy && sync is not null && branchPicker.SelectedItem is ConnectedBranchChoice;
        };

        async Task RefreshDashboardAsync()
        {
            dashboard.Text = string.Empty;
            if (workspace is null || !selectedVerified) throw new InvalidOperationException();
            var snapshot = await workspace.ReadDashboardAsync();
            string Format(int? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ??
                T("Not authorized", "بدون دسترسی", "اجازه نشته");
            dashboard.Text = string.Join(Environment.NewLine,
                T("Branch dashboard — online read only", "داشبورد شعبه — فقط خواندنی", "د څانګې ډشبورډ — یوازې لوستل"),
                T("Business date", "تاریخ کاری", "کاري نېټه") + ": " + snapshot.BusinessDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                T("Stocked batches", "بچ‌های دارای موجودی", "موجودې بستې") + ": " + Format(snapshot.StockedBatches),
                T("Expired batches", "بچ‌های منقضی", "تېرې بستې") + ": " + Format(snapshot.ExpiredBatches),
                T("Completed sales today", "فروش‌های تکمیل‌شده امروز", "د نن بشپړ شوي پلورونه") + ": " + Format(snapshot.CompletedToday),
                T("Cashier shifts", "شیفت صندوقدار", "د صندوقدار شیفتونه") + ": " +
                (snapshot.CashierShiftsEnabled switch
                {
                    true => T("Enabled", "فعال", "فعال"),
                    false => T("Disabled", "غیرفعال", "بند"),
                    null => T("Policy unavailable", "پالیسی در دسترس نیست", "تګلاره نشته"),
                }));
        }
        async Task VerifyBranchAsync()
        {
            if (workspace is null || branchPicker.SelectedItem is not ConnectedBranchChoice choice)
                throw new InvalidOperationException("Select an assigned branch.");
            var selected = await workspace.SelectAsync(choice.Id);
            canPost = selected.CanPostSales && selected.LocationIds.Count > 0;
            selectedVerified = true;
            await RefreshDashboardAsync();
            status.Text = T("Branch access verified. Test dashboard is read-only.",
                "دسترسی شعبه تأیید شد. داشبورد آزمایشی فقط خواندنی است.",
                "څانګې ته لاسرسی تایید شو. ازمایښتي ډشبورډ یوازې لوستل کېږي.");
        }
        async Task<string> InstallationIdAsync(bool mayCreate)
        {
            // If protected state exists, never recreate the installation ID
            // after a missing/corrupt identity file.
            var statePath = Path.Combine(paths.LicensingDirectory, DetachedProtectedAggregateStore.ConnectedStateName);
            if (!mayCreate || File.Exists(statePath))
            {
                var persisted = (await File.ReadAllTextAsync(paths.InstallationIdPath)).Trim();
                if (!Guid.TryParseExact(persisted, "D", out var parsed) ||
                    !File.Exists(Path.Combine(paths.LicensingDirectory, "device-key-v2.provider")))
                    throw new CryptographicException("The preview requires authorized device recovery.");
                return parsed.ToString("D");
            }

            return await new InstallationIdentityProvider(paths).GetOrCreateAsync();
        }

        activate.Click += async (_, _) =>
        {
            if (busy || activated) return;
            ClearSession();
            var enteredKey = license.Password;
            license.Clear();
            SetBusy(true);
            try
            {
                var id = await InstallationIdAsync(mayCreate: true);
                using var key = WindowsStandaloneDeviceKey.OpenOrCreate(paths, id);
                if (store.ReadForOnlineSignIn(key) is null)
                {
                    var entitlement = await client.ActivateConnectedAsync(enteredKey, key);
                    store.SaveOnlineEntitlement(entitlement, key);
                }
                activated = true;
                status.Text = T("Activation verified. You can now sign in.",
                    "فعال‌سازی تأیید شد. اکنون می‌توانید ورود را آزمایش کنید.",
                    "فعالول تایید شول. اوس ننوتل ازمایلای شئ.");
            }
            catch (Exception)
            {
                status.Text = T("Activation could not be verified. Check the test license and connection.",
                    "فعال‌سازی تأیید نشد. جواز آزمایشی و اتصال را بررسی کنید.",
                    "فعالول تایید نه شول. ازمایښتي جواز او اړیکه وګورئ.");
            }
            finally { SetBusy(false); }
        };
        signIn.Click += async (_, _) =>
        {
            if (busy) return;
            ClearSession();
            var enteredPassword = password.Password;
            password.Clear();
            SetBusy(true);
            try
            {
                var id = await InstallationIdAsync(mayCreate: false);
                sessionKey = WindowsStandaloneDeviceKey.OpenOrCreate(paths, id);
                var key = sessionKey;
                var prior = store.ReadIdentityForOnlineVerification(key) ??
                    throw new InvalidOperationException("A protected connected activation is required.");
                string entitlement;
                try { entitlement = store.ReadForOnlineSignIn(key) ?? throw new CryptographicException(); }
                catch (CryptographicException)
                {
                    // Renew the same signed device identity; never ask for a new license or replace protected state.
                    entitlement = await client.RefreshConnectedAsync(prior, key);
                    store.SaveOnlineEntitlement(entitlement, key);
                }
                session = await client.SignInConnectedAsync(entitlement, key, email.Text, enteredPassword);
                sync = online ? new ConnectedWindowsSyncTransport(session, client, key) :
                    ConnectedWindowsSyncTransport.CreateLoopbackPreview(session, port, certificatePin, signingKey, key);
                workspace = new ConnectedWindowsWorkspace(session, sync);
                if (!(await sync.GetPolicyAsync()).Enabled)
                    throw new InvalidOperationException("Connected sync rehearsal is not enabled.");
                var branches = await sync.ListBranchesAsync();
                branchPicker.ItemsSource = branches;
                timer.Start();
                if (branches.Count == 1)
                {
                    branchPicker.SelectedIndex = 0;
                    await VerifyBranchAsync();
                }
                else
                    status.Text = T("Sign-in verified. Select an assigned branch to check online access.",
                        "ورود تأیید شد. برای بررسی دسترسی آنلاین یک شعبه را انتخاب کنید.",
                        "ننوتل تایید شول. د آنلاین لاسرسي لپاره یوه ټاکل شوې څانګه غوره کړئ.");
            }
            catch (Exception)
            {
                ClearSession();
                status.Text = T("Sign-in or branch access could not be verified. Check test credentials, activation, and connection.",
                    "ورود تأیید نشد. معلومات حساب آزمایشی، جواز و اتصال را بررسی کنید.",
                    "ننوتل تایید نه شول. ازمایښتي حساب، جواز او اړیکه وګورئ.");
            }
            finally { SetBusy(false); }
        };
        verifyBranch.Click += async (_, _) =>
        {
            if (busy) return;
            SetBusy(true);
            try { await VerifyBranchAsync(); }
            catch
            {
                ClearSession();
                status.Text = T("Branch access changed or is unavailable. Sign in again.", "دسترسی شعبه تغییر کرده یا در دسترس نیست. دوباره وارد شوید.", "څانګې ته لاسرسی بدل شوی یا نشته. بیا ننوځئ.");
            }
            finally { SetBusy(false); }
        };
        refreshDashboard.Click += async (_, _) =>
        {
            if (busy) return;
            SetBusy(true);
            try { await RefreshDashboardAsync(); }
            catch
            {
                ClearSession();
                status.Text = T("Dashboard access is unavailable. Sign in again.", "دسترسی داشبورد در دسترس نیست. دوباره وارد شوید.", "ډشبورډ ته لاسرسی نشته. بیا ننوځئ.");
            }
            finally { SetBusy(false); }
        };
        pos.Click += async (_, _) =>
        {
            if (busy || workspace is null || !selectedVerified || !canPost) return;
            SetBusy(true);
            try
            {
                var active = await workspace.VerifyCurrentAsync();
                var journal = new ConnectedWindowsSaleJournal(workspace, new ConnectedWindowsSaleStore(paths));
                ConnectedPosPreview.Show(window, workspace, journal, active, T, online);
                await RefreshDashboardAsync();
            }
            catch
            {
                ClearSession();
                status.Text = T("POS access unavailable. Retained requests are not deleted.", "دسترسی فروش ممکن نیست. درخواست‌های ذخیره‌شده حذف نمی‌شوند.", "پلور ته لاسرسی نشته. ساتل شوې غوښتنې نه حذف کېږي.");
            }
            finally { SetBusy(false); }
        };
        stock.Click += async (_, _) =>
        {
            if (busy || workspace is null || !selectedVerified) return;
            SetBusy(true);
            try
            {
                var active = await workspace.VerifyCurrentAsync();
                var journal = new ProtectedConnectedPurchaseJournal(workspace, new ConnectedWindowsPurchaseStore(paths));
                var adjustments = new ProtectedConnectedAdjustmentJournal(workspace, new ConnectedWindowsAdjustmentStore(paths));
                ConnectedStockPreview.Show(window, workspace, journal, adjustments, active, T, online);
                await RefreshDashboardAsync();
            }
            catch
            {
                ClearSession();
                status.Text = T("Stock review unavailable. Sign in again.", "بررسی موجودی ممکن نیست. دوباره وارد شوید.", "زېرمه نه ښکاري. بیا ننوځئ.");
            }
            finally { SetBusy(false); }
        };
        release.Click += async (_, _) =>
        {
            if (busy || !online || !ConnectedReleaseReview.HasTrust || workspace is null || !selectedVerified) return;
            SetBusy(true);
            try
            {
                var currentWorkspace = workspace;
                var active = await currentWorkspace.VerifyCurrentAsync();
                var location = active.LocationIds.FirstOrDefault() ?? throw new InvalidOperationException();
                async Task Reauthorize()
                {
                    var current = await currentWorkspace.VerifyCurrentAsync();
                    if (!active.Matches(current) || !(await currentWorkspace.ReadAdministrationAsync(location)).CanReviewSettings)
                        throw new InvalidOperationException("Current authorized administration is required.");
                }
                await Reauthorize();
                var prepared = await ConnectedReleaseReview.PrepareAsync(window, paths.LicensingDirectory, Reauthorize, T);
                if (prepared is not null)
                    status.Text = T("Installer verified and prepared for independent manual review. Nothing was installed.", "نصب‌کننده برای بررسی دستی مستقل آماده شد. چیزی نصب نشد.", "نصبوونکی د خپلواکې لاسي کتنې لپاره چمتو شو. هېڅ شی نصب نه شو.") + Environment.NewLine + prepared;
            }
            catch { status.Text = T("Installer verification unavailable or rejected.", "تأیید نصب‌کننده ممکن نیست یا رد شد.", "د نصبوونکي تایید نشته یا رد شو."); }
            finally { SetBusy(false); }
        };
        signOut.Click += (_, _) =>
        {
            if (busy) return;
            ClearSession();
            status.Text = T("Signed out locally.", "از این دستگاه خارج شدید.", "له دې وسیلې ووتل.");
        };
        timer.Tick += async (_, _) =>
        {
            if (busy || workspace is null) return;
            if (!workspace.HasLiveSession)
            {
                ClearSession();
                status.Text = T("Session expired. Sign in again.", "نشست منقضی شد. دوباره وارد شوید.", "ناسته پای ته ورسېده. بیا ننوځئ.");
                return;
            }
            if (!selectedVerified) return;
            SetBusy(true);
            try { await workspace.VerifyCurrentAsync(); }
            catch
            {
                ClearSession();
                status.Text = T("Branch access is no longer verified. Sign in again.", "دسترسی شعبه دیگر تأیید نیست. دوباره وارد شوید.", "څانګې ته لاسرسی نور تایید نه دی. بیا ننوځئ.");
            }
            finally { SetBusy(false); }
        };
        window.Closing += (_, args) =>
        {
            if (busy) args.Cancel = true;
            else { ClearSession(); password.Clear(); license.Clear(); }
        };
        SetBusy(false);
        window.ShowDialog();
    }
}
