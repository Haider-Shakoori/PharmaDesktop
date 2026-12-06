using System.IO;
using System.Windows;
using System.Windows.Controls;
using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Desktop.Authentication;
using BusinessOS.Pharmacy.Desktop.Localization;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

/// <summary>
/// Opt-in actual WPF setup entry. Deliberately stops before the operational host
/// until the local session and transaction guards are integrated. Existing v2
/// installations must never silently fall back to the v1/cloud login path.
/// </summary>
internal static class StandaloneSetupStartup
{
    public static bool HasV2State(IApplicationPaths paths) =>
        Exists(Path.Combine(paths.LicensingDirectory, DetachedProtectedAggregateStore.StandaloneStateName)) ||
        Exists(Path.Combine(paths.LicensingDirectory, "device-key-v2.provider"));

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    public static bool ShouldHandle(IServiceProvider services, NetworkConfiguration configuration)
    {
        var paths = services.GetRequiredService<IApplicationPaths>();
        if (HasV2State(paths)) return true;
        var enabled = services.GetService<IOptions<LicenseApiOptions>>()?.Value.EnableStandaloneV2Setup == true;
        return enabled && configuration.Mode == DeploymentMode.Standalone &&
            !Exists(paths.ActivationStatePath) && !Exists(paths.DatabasePath);
    }

    public static async Task RunAsync(IServiceProvider services, NetworkConfiguration configuration, CancellationToken cancellationToken)
    {
        var paths = services.GetRequiredService<IApplicationPaths>();
        var options = services.GetService<IOptions<LicenseApiOptions>>()?.Value;
        var language = UiLanguageCatalog.Resolve(configuration.InitialUiLanguageCode);
        string Copy(string en, string fa, string ps) => language.Code switch { "fa" => fa, "ps" => ps, _ => en };

        if (options?.EnableStandaloneV2Setup != true || configuration.Mode != DeploymentMode.Standalone ||
            Exists(paths.ActivationStatePath))
        {
            MessageBox.Show(Copy("This installation requires the authorized standalone setup. Legacy activation will not be used.",
                "این نصب به راه‌اندازی مجاز مستقل نیاز دارد. فعال‌سازی قبلی استفاده نمی‌شود.",
                "دا نصب مجاز خپلواک تنظیم ته اړتیا لري. پخوانی فعالول نه کارول کېږي."),
                "Darmaltoon", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            using var http = StandaloneActivationClient.CreateLicensingHttpClient();
            var client = new StandaloneActivationClient(http, options.SigningPublicKey);
            var clock = services.GetRequiredService<IClock>();
            var store = new WindowsStandaloneEntitlementStore(paths, client);
            var coordinator = new StandaloneActivationCoordinator(paths,
                services.GetRequiredService<IInstallationIdentityProvider>(), client, store, clock);
            var administrators = new StandaloneAdminBootstrapStore(paths,
                services.GetRequiredService<IDbContextFactory<PharmacyDbContext>>(), clock);
            var activated = Exists(Path.Combine(paths.LicensingDirectory, DetachedProtectedAggregateStore.StandaloneStateName));
            if (!activated)
            {
                if (Exists(paths.DatabasePath))
                    throw new InvalidOperationException("An existing database cannot be enrolled as a new installation.");
                if (!ShowActivation())
                    return;
            }

            // An interrupted confirmation must reuse the existing committed
            // database. No owner reset, second database, or cloud login fallback.
            if (Exists(paths.DatabasePath))
            {
                await coordinator.ResumeAdministratorConfirmationAsync(administrators, cancellationToken);
            }
            else
            {
                var admin = new StandaloneAdministratorSetupWindow(language, async (username, password) =>
                {
                    if (Exists(paths.DatabasePath))
                        await coordinator.ResumeAdministratorConfirmationAsync(administrators, cancellationToken);
                    else
                        await coordinator.ProvisionAdministratorAsync(administrators, username, password, cancellationToken);
                });
                if (admin.ShowDialog() != true) return;
            }

            MessageBox.Show(Copy(
                "Standalone activation and administrator setup are confirmed. This development build does not yet enable pharmacy operations.",
                "فعال‌سازی مستقل و ایجاد مدیر تأیید شد. در این نسخه آزمایشی عملیات دواخانه هنوز فعال نیست.",
                "خپلواک فعالول او مدیر جوړول تایید شول. په دې ازمایښتي نسخه کې د درملتون عملیات لا نه دي فعال."),
                "Darmaltoon", MessageBoxButton.OK, MessageBoxImage.Information);

            bool ShowActivation()
            {
                var window = new Window
                {
                    Title = Copy("Activate Darmaltoon", "فعال‌سازی درملتون", "درملتون فعال کړئ"),
                    Width = 520, SizeToContent = SizeToContent.Height,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    ResizeMode = ResizeMode.NoResize,
                    FlowDirection = language.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
                };
                var body = new StackPanel { Margin = new Thickness(28) };
                var heading = new TextBlock
                {
                    Text = Copy("Activate your standalone pharmacy", "فعال‌سازی دواخانه مستقل", "خپلواک درملتون فعال کړئ"),
                    FontSize = 22, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16),
                };
                var input = new PasswordBox { MaxLength = 120, Margin = new Thickness(0, 8, 0, 16) };
                var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
                var button = new Button { Content = Copy("Activate", "فعال‌سازی", "فعالول"), IsDefault = true, Margin = new Thickness(0, 0, 0, 12) };
                var busy = false;
                body.Children.Add(heading);
                body.Children.Add(new TextBlock { Text = Copy("License key", "کلید جواز", "د جواز کیلي") });
                body.Children.Add(input);
                body.Children.Add(button);
                body.Children.Add(status);
                window.Content = body;
                window.Closing += (_, args) => { if (busy) args.Cancel = true; else input.Clear(); };
                button.Click += async (_, _) =>
                {
                    if (busy || string.IsNullOrWhiteSpace(input.Password)) return;
                    var entered = input.Password;
                    input.Clear();
                    busy = true;
                    button.IsEnabled = input.IsEnabled = false;
                    status.Text = Copy("Verifying license…", "در حال بررسی جواز…", "جواز کتل کېږي…");
                    try
                    {
                        await coordinator.ActivateAsync(entered, cancellationToken);
                        busy = false;
                        window.DialogResult = true;
                    }
                    catch (Exception)
                    {
                        status.Text = Copy("Activation was not completed. Verify the license and internet connection.",
                            "فعال‌سازی تکمیل نشد. جواز و اتصال اینترنت را بررسی کنید.",
                            "فعالول بشپړ نه شول. جواز او انټرنېټ وګورئ.");
                    }
                    finally
                    {
                        busy = false;
                        button.IsEnabled = input.IsEnabled = true;
                    }
                };
                window.Loaded += (_, _) => input.Focus();
                return window.ShowDialog() == true;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            MessageBox.Show(Copy("Setup could not be verified. Existing data has not been reset. Connect to the internet and retry.",
                "راه‌اندازی تأیید نشد. معلومات موجود بازنشانی نشده است. به اینترنت وصل شوید و دوباره تلاش کنید.",
                "تنظیم تایید نه شو. شته معلومات نه دي ړنګ شوي. انټرنېټ سره ونښلئ او بیا هڅه وکړئ."),
                "Darmaltoon", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
