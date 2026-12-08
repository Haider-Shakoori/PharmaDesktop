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
        Show(client);
    }

    internal static void Show(DesktopBranchCatalogClient client, string? languageCode = null)
    {
        var window = new Window
        {
            Title = "Darmaltoon",
            Width = 500,
            MaxHeight = 700,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
        };
        var panel = new StackPanel { Margin = new Thickness(26) };
        window.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var language = new ComboBox
        {
            ItemsSource = UiLanguageCatalog.All,
            DisplayMemberPath = nameof(UiLanguage.DisplayName),
            SelectedItem = UiLanguageCatalog.Resolve(languageCode),
            Margin = new Thickness(0, 0, 0, 12),
        };
        var heading = new TextBlock { FontSize = 23, TextWrapping = TextWrapping.Wrap };
        var notice = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        var branches = new ComboBox { DisplayMemberPath = nameof(DesktopBranchChoice.Name), Margin = new Thickness(0, 0, 0, 8) };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var refresh = new Button { Margin = new Thickness(0, 6, 0, 6) };
        var fromLabel = new TextBlock();
        var from = new DatePicker { SelectedDate = DateTime.Today.AddDays(-6) };
        var toLabel = new TextBlock();
        var to = new DatePicker { SelectedDate = DateTime.Today };
        var loadReports = new Button { Margin = new Thickness(0, 8, 0, 8) };
        var report = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var transfers = new ListBox { MaxHeight = 170 };
        var loadTransfer = new Button { Margin = new Thickness(0, 8, 0, 8) };
        var transferLines = new ListBox { MaxHeight = 160 };
        foreach (var item in new UIElement[] { language, heading, notice, branches, refresh, status, fromLabel, from, toLabel, to, loadReports, report, transfers, loadTransfer, transferLines })
            panel.Children.Add(item);

        string T(string en, string fa, string ps) => (language.SelectedItem as UiLanguage)?.Code switch { "fa" => fa, "ps" => ps, _ => en };
        DesktopBranchSelection? active = null;
        var busy = false;
        var failure = false;

        void Render()
        {
            window.FlowDirection = (language.SelectedItem as UiLanguage)?.IsRightToLeft == true
                ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            heading.Text = T("Branch assignments", "شعبه‌های تعیین‌شده", "ټاکل شوې څانګې");
            notice.Text = T("Read-only preview. You can request financial totals and transfer statuses for the selected branch. No transactions or sync.",
                "پیش‌نمایش فقط‌خواندنی. گزارش مالی و وضعیت انتقالات شعبهٔ انتخاب‌شده را ببینید. معامله و همگام‌سازی انجام نمی‌شود.",
                "یوازې د لوستلو ازمایښتي بڼه. د ټاکلې څانګې مالي ټولګې او د لېږد حالت وګورئ. معاملې او همغږي نشته.");
            refresh.Content = T("Refresh assignments", "تازه‌سازی شعبه‌ها", "څانګې بیا وګورئ");
            branches.IsEnabled = !busy && active?.Catalog.Branches.Count > 1;
            refresh.IsEnabled = language.IsEnabled = !busy;
            from.IsEnabled = to.IsEnabled = loadReports.IsEnabled = !busy && active?.Selected is not null;
            fromLabel.Text = T("From", "از", "له");
            toLabel.Text = T("To", "تا", "تر");
            loadReports.Content = T("Load branch summaries", "نمایش خلاصهٔ شعبه", "د څانګې لنډیز وګورئ");
            loadTransfer.Content = T("View transfer details", "نمایش جزئیات انتقال", "د لېږد جزئیات وګورئ");
            transfers.IsEnabled = !busy;
            loadTransfer.IsEnabled = !busy && transfers.SelectedItem is TransferListItem;
            status.Text = busy ? T("Checking assignments…", "در حال بررسی شعبه‌ها…", "څانګې کتل کېږي…")
                : failure ? T("Assignments could not be verified. Sign in online and try again.",
                    "شعبه‌ها تأیید نشدند. آنلاین وارد شوید و دوباره تلاش کنید.",
                    "څانګې تایید نه شوې. آنلاین ننوځئ او بیا هڅه وکړئ.")
                : active?.Selected is { } selected ? T("Selected: ", "انتخاب‌شده: ", "ټاکل شوې: ") + selected.Name
                : active?.Catalog.Branches.Count == 0 ? T("No active branches are assigned.", "هیچ شعبهٔ فعالی تعیین نشده است.", "فعاله څانګه نه ده ټاکل شوې.")
                : T("Choose an assigned branch.", "یک شعبهٔ تعیین‌شده را انتخاب کنید.", "یوه ټاکل شوې څانګه وټاکئ.");
        }

        void ClearSummaries()
        {
            report.Text = string.Empty;
            transfers.ItemsSource = null;
            transferLines.ItemsSource = null;
        }

        string Side(string side) => side == "inbound" ? T("Incoming", "ورودی", "راتلونکی") : T("Outgoing", "خروجی", "وتونکی");

        string TransferStatus(string code) => code switch
        {
            "requested" => T("Requested", "درخواست‌شده", "غوښتل شوی"),
            "approved" => T("Approved", "تأییدشده", "تایید شوی"),
            "dispatched" or "in_transit" => T("In transit", "در حال انتقال", "د لېږد په حال کې"),
            "partially_received" => T("Partially received", "دریافت قسمی", "یوه برخه ترلاسه شوې"),
            "received" => T("Received", "دریافت‌شده", "ترلاسه شوی"),
            "cancelled" => T("Cancelled", "لغوشده", "لغوه شوی"),
            _ => T("Status unavailable", "وضعیت نامعلوم", "حالت نشته"),
        };

        async Task ReadSummariesAsync()
        {
            if (busy || active is not { Selected: not null } choice || from.SelectedDate is not { } start || to.SelectedDate is not { } end)
                return;
            var begin = DateOnly.FromDateTime(start);
            var finish = DateOnly.FromDateTime(end);
            ClearSummaries();
            if (finish < begin || finish.DayNumber - begin.DayNumber > 366)
            {
                report.Text = T("Choose a valid date range of up to 366 days.", "یک بازهٔ معتبر تا ۳۶۶ روز انتخاب کنید.", "تر ۳۶۶ ورځو پورې سمه موده وټاکئ.");
                return;
            }
            busy = true;
            Render();
            try
            {
                var accounts = await client.ReadFinancialAsync(choice, begin, finish);
                var metrics = new (string Key, string Label)[]
                {
                    ("revenue", T("Revenue", "عواید", "عاید")),
                    ("cogs", T("Cost of goods sold", "بهای تمام‌شدهٔ فروش", "د پلورل شویو توکو لګښت")),
                    ("gross_profit", T("Gross profit", "سود ناخالص", "ناخالصه ګټه")),
                    ("expenses", T("Expenses", "مصارف", "لګښتونه")),
                    ("net_income", T("Net income", "عاید خالص", "خالص عاید")),
                    ("cash_balance", T("Cash balance", "موجودی نقدی", "نغدي موجودي")),
                    ("sale_receivables", T("Sale receivables", "طلب از فروشات", "د پلور پاتې پورونه")),
                    ("physical_stock_value", T("Stock on hand", "ارزش موجودی گدام", "د ګدام د موجودۍ ارزښت")),
                    ("in_transit_value", T("Stock in transit", "ارزش موجودی در انتقال", "د لېږدېدونکو توکو ارزښت")),
                    ("total_stock_value", T("Total stock value", "ارزش مجموعی موجودی", "د ټولو توکو ارزښت")),
                };
                var cautions = new (string Key, string Label)[]
                {
                    ("unposted_sales", T("Unposted sales", "فروشات ثبت‌نشده در دفتر", "په دفتر کې نه ثبت شوی پلور")),
                    ("unvalued_transfer_lines", T("Transfer lines without a value", "اقلام انتقالی بدون ارزش", "بې ارزښته لېږدیز توکي")),
                    ("non_afn_lines", T("Non-AFN entries excluded", "اقلام غیر افغانی شامل نیست", "له افغانۍ پرته ثبتونه نه دي شامل")),
                };
                var unknown = T("Unavailable", "ناموجود", "نشته");
                var reportText = string.Join(Environment.NewLine, metrics.Select(item => item.Label + ": " +
                    (accounts.Totals.TryGetValue(item.Key, out var amount) ? amount + " AFN" : unknown))
                    .Concat(cautions.Where(item => accounts.Totals.TryGetValue(item.Key, out var count) && count != "0")
                        .Select(item => item.Label + ": " + accounts.Totals[item.Key])));
                var rows = await client.ReadTransfersAsync(choice);
                // Do not leave financial figures visible when the subsequent
                // scoped transfer request fails or the authorization changes.
                report.Text = reportText;
                transfers.ItemsSource = rows.Count == 0
                    ? new[] { T("No transfers in this branch.", "در این شعبه انتقالی نیست.", "په دې څانګه کې لېږد نشته.") }
                    : rows.Select(row => new TransferListItem(row.Id, Side(row.Side) + " · " + TransferStatus(row.Status) + " · " + row.Id)).ToArray();
            }
            catch (Exception)
            {
                ClearSummaries();
                report.Text = T("Branch summaries unavailable. Refresh assignments and try again.",
                    "خلاصهٔ شعبه در دسترس نیست. شعبه‌ها را تازه‌سازی کنید و دوباره تلاش کنید.",
                    "د څانګې لنډیز نشته. څانګې بیا وګورئ او هڅه وکړئ.");
            }
            finally
            {
                busy = false;
                Render();
            }
        }

        async Task ReadTransferAsync()
        {
            if (busy || active is not { Selected: not null } choice || transfers.SelectedItem is not TransferListItem selected)
                return;
            transferLines.ItemsSource = null;
            busy = true;
            Render();
            try
            {
                var detail = await client.ReadTransferAsync(choice, selected.Id);
                transferLines.ItemsSource = detail.Lines.Select(line =>
                    (line.MedicineName ?? T("Medicine unavailable", "نام دوا موجود نیست", "د درمل نوم نشته")) + " · " +
                    T("Requested: ", "درخواست: ", "غوښتل شوي: ") + line.Quantity.ToString("0.####") + " · " +
                    T("Received: ", "دریافت: ", "ترلاسه شوي: ") + line.ReceivedQuantity.ToString("0.####")).ToArray();
            }
            catch (Exception)
            {
                transferLines.ItemsSource = new[] { T("Transfer detail unavailable.", "جزئیات انتقال در دسترس نیست.", "د لېږد جزئیات نشته.") };
            }
            finally
            {
                busy = false;
                Render();
            }
        }

        async Task ReadAsync()
        {
            if (busy) return;
            busy = true;
            failure = false;
            active?.Invalidate();
            active = null;
            ClearSummaries();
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
                ClearSummaries();
                Render();
            }
        };
        from.SelectedDateChanged += (_, _) => ClearSummaries();
        to.SelectedDateChanged += (_, _) => ClearSummaries();
        language.SelectionChanged += (_, _) => { ClearSummaries(); Render(); };
        loadReports.Click += async (_, _) => await ReadSummariesAsync();
        transfers.SelectionChanged += (_, _) => { transferLines.ItemsSource = null; Render(); };
        loadTransfer.Click += async (_, _) => await ReadTransferAsync();
        window.Loaded += async (_, _) => await ReadAsync();
        refresh.Click += async (_, _) => await ReadAsync();
        window.Closing += (_, args) =>
        {
            if (busy) { args.Cancel = true; return; }
            active?.Invalidate();
            active = null;
            ClearSummaries();
        };
        Render();
        window.ShowDialog();
    }

    private sealed record TransferListItem(string Id, string Label)
    {
        public override string ToString() => Label;
    }
}
