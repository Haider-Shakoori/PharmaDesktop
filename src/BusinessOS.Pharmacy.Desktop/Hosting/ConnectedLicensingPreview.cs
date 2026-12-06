using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using BusinessOS.Pharmacy.Desktop.Localization;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Licensing;
using Microsoft.Extensions.Configuration;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

/// <summary>Isolated developer preview. It cannot open a pharmacy database or an operational desktop session.</summary>
internal static class ConnectedLicensingPreview
{
    internal static void Show()
    {
        var window = new Window
        {
            Title = "Darmaltoon | Connected licensing preview",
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
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        foreach (var control in new UIElement[] { language, notice, licenseLabel, license, activate, emailLabel, email, passwordLabel, password, signIn, status })
            panel.Children.Add(control);

        string T(string en, string fa, string ps) => (language.SelectedItem as UiLanguage)?.Code switch
        {
            "fa" => fa, "ps" => ps, _ => en,
        };
        void Translate()
        {
            window.FlowDirection = (language.SelectedItem as UiLanguage)?.IsRightToLeft == true
                ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            notice.Text = T("Developer preview only. Use test credentials. No pharmacy data or dashboard will open.",
                "فقط پیش‌نمایش آزمایشی. از حساب آزمایشی استفاده کنید. اطلاعات دواخانه و داشبورد باز نمی‌شوند.",
                "یوازې ازمایښتي بڼه. ازمایښتي حساب وکاروئ. د درملتون معلومات او ډشبورډ نه پرانیستل کېږي.");
            licenseLabel.Text = T("Connected license key", "کلید جواز متصل", "د نښلول شوي جواز کیلي");
            emailLabel.Text = T("Pharmacy email", "ایمیل دواخانه", "د درملتون برېښنالیک");
            passwordLabel.Text = T("Password", "رمز عبور", "پټنوم");
            activate.Content = T("Activate", "فعال‌سازی", "فعالول");
            signIn.Content = T("Verify sign-in", "تأیید ورود", "ننوتل تایید کړئ");
        }

        language.SelectionChanged += (_, _) => { status.Text = string.Empty; Translate(); };
        Translate();

        (StandaloneActivationClient Client, System.Net.Http.HttpClient Transport) test;
        try
        {
            var config = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("connected-preview.json", optional: false, reloadOnChange: false).Build();
            if (!int.TryParse(config["Port"], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var port))
                throw new FormatException();
            test = StandaloneActivationClient.CreateLoopbackPreview(port,
                config["CertificateSha256"] ?? "", config["SigningPublicKey"] ?? "");
        }
        catch (Exception error) when (error is FormatException or IOException or InvalidOperationException or ArgumentException)
        {
            status.Text = T("The preview requires a pinned local test server. No production connection was attempted.",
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
        var paths = new ApplicationPaths(Path.Combine(root, "Darmaltoon", "ConnectedLicensingPreview"));
        Directory.CreateDirectory(paths.LicensingDirectory);
        if ((File.GetAttributes(paths.LicensingDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The preview requires a regular local licensing directory.");
        // Serialize preview processes through enrollment and save, so a
        // concurrent first launch cannot create a competing device identity.
        using var previewLock = new FileStream(Path.Combine(paths.LicensingDirectory, "connected-preview.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var store = new WindowsConnectedActivationStore(paths, client);
        var busy = false;
        void SetBusy(bool value)
        {
            busy = value;
            activate.IsEnabled = signIn.IsEnabled = language.IsEnabled = email.IsEnabled =
                password.IsEnabled = license.IsEnabled = !value;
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
            if (busy) return;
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
                status.Text = T("Activation verified. You can now test sign-in.",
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
            var enteredPassword = password.Password;
            password.Clear();
            SetBusy(true);
            try
            {
                var id = await InstallationIdAsync(mayCreate: false);
                using var key = WindowsStandaloneDeviceKey.OpenOrCreate(paths, id);
                var entitlement = store.ReadForOnlineSignIn(key) ??
                    throw new InvalidOperationException("An active connected entitlement is required.");
                _ = await client.SignInConnectedAsync(entitlement, key, email.Text, enteredPassword);
                status.Text = T("Sign-in verified. This preview does not open the pharmacy dashboard.",
                    "ورود تأیید شد. داشبورد دواخانه در این پیش‌نمایش باز نمی‌شود.",
                    "ننوتل تایید شول. په دې ازمایښتي بڼه کې د درملتون ډشبورډ نه پرانیستل کېږي.");
            }
            catch (Exception)
            {
                status.Text = T("Sign-in could not be verified. Check test credentials, activation, and connection.",
                    "ورود تأیید نشد. معلومات حساب آزمایشی، جواز و اتصال را بررسی کنید.",
                    "ننوتل تایید نه شول. ازمایښتي حساب، جواز او اړیکه وګورئ.");
            }
            finally { SetBusy(false); }
        };
        window.Closing += (_, args) =>
        {
            if (busy) args.Cancel = true;
            else { password.Clear(); license.Clear(); }
        };
        window.ShowDialog();
    }
}
