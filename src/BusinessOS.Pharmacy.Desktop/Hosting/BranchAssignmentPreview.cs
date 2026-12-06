using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using BusinessOS.Pharmacy.Desktop.Localization;
using BusinessOS.Pharmacy.Infrastructure.Storage;
using BusinessOS.Pharmacy.Licensing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

/// <summary>Data-free developer entry. Never opens local data or an operational application session.</summary>
internal static class BranchAssignmentPreview
{
    internal static void Show()
    {
        var signingKey = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false).Build()
            [LicenseApiOptions.SectionName + ":SigningPublicKey"];
        if (string.IsNullOrWhiteSpace(signingKey) || Convert.FromBase64String(signingKey).Length != 32)
            throw new FormatException("A trusted desktop session signing key is required.");

        var sessionStore = new WindowsUserSessionStore(new ApplicationPaths());
        var verifier = new SignedDesktopSessionVerifier(Options.Create(new LicenseApiOptions { SigningPublicKey = signingKey }));
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(12),
        };
        var client = new DesktopBranchCatalogClient(http, sessionStore, verifier);
        var window = new Window
        {
            Title = "Darmaltoon",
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
        var heading = new TextBlock { FontSize = 23, TextWrapping = TextWrapping.Wrap };
        var notice = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        var branches = new ComboBox { DisplayMemberPath = nameof(DesktopBranchChoice.Name), Margin = new Thickness(0, 0, 0, 8) };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var refresh = new Button { Margin = new Thickness(0, 6, 0, 6) };
        foreach (var item in new UIElement[] { language, heading, notice, branches, refresh, status }) panel.Children.Add(item);

        string T(string en, string fa, string ps) => (language.SelectedItem as UiLanguage)?.Code switch { "fa" => fa, "ps" => ps, _ => en };
        DesktopBranchSelection? active = null;
        var busy = false;
        var failure = false;

        void Render()
        {
            window.FlowDirection = (language.SelectedItem as UiLanguage)?.IsRightToLeft == true
                ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            heading.Text = T("Branch assignments", "شعبه‌های تعیین‌شده", "ټاکل شوې څانګې");
            notice.Text = T("Preview only. Branch selection does not open pharmacy data or enable operations.",
                "فقط پیش‌نمایش. انتخاب شعبه معلومات دواخانه یا عملیات را باز نمی‌کند.",
                "یوازې ازمایښتي بڼه. د څانګې ټاکل د درملتون معلومات یا عملیات نه پرانیزي.");
            refresh.Content = T("Refresh assignments", "تازه‌سازی شعبه‌ها", "څانګې بیا وګورئ");
            branches.IsEnabled = !busy && active?.Catalog.Branches.Count > 1;
            refresh.IsEnabled = !busy;
            status.Text = busy ? T("Checking assignments…", "در حال بررسی شعبه‌ها…", "څانګې کتل کېږي…")
                : failure ? T("Assignments could not be verified. Sign in online and try again.",
                    "شعبه‌ها تأیید نشدند. آنلاین وارد شوید و دوباره تلاش کنید.",
                    "څانګې تایید نه شوې. آنلاین ننوځئ او بیا هڅه وکړئ.")
                : active?.Selected is { } selected ? T("Selected: ", "انتخاب‌شده: ", "ټاکل شوې: ") + selected.Name
                : active?.Catalog.Branches.Count == 0 ? T("No active branches are assigned.", "هیچ شعبهٔ فعالی تعیین نشده است.", "فعاله څانګه نه ده ټاکل شوې.")
                : T("Choose an assigned branch.", "یک شعبهٔ تعیین‌شده را انتخاب کنید.", "یوه ټاکل شوې څانګه وټاکئ.");
        }

        async Task ReadAsync()
        {
            if (busy) return;
            busy = true;
            failure = false;
            active = null;
            branches.ItemsSource = null;
            Render();
            try
            {
                active = new DesktopBranchSelection(await client.ReadAsync());
                branches.ItemsSource = active.Catalog.Branches;
                branches.SelectedItem = active.Selected;
            }
            catch (Exception)
            {
                active = null;
                branches.ItemsSource = null;
                failure = true;
            }
            finally
            {
                busy = false;
                Render();
            }
        }
        branches.SelectionChanged += (_, _) =>
        {
            if (!busy && active is not null && branches.SelectedItem is DesktopBranchChoice selected)
            {
                active.Select(selected.Id);
                Render();
            }
        };
        language.SelectionChanged += (_, _) => Render();
        window.Loaded += async (_, _) => await ReadAsync();
        refresh.Click += async (_, _) => await ReadAsync();
        window.Closing += (_, args) => { if (busy) args.Cancel = true; };
        Render();
        window.ShowDialog();
    }
}
