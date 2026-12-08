using System.Net.Http;
using System.Globalization;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Persistence;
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

    internal static void Show(DesktopBranchCatalogClient client, string? languageCode = null,
        ConnectedBranchPreviewWorkspace? workspace = null, BranchTransferAttemptCoordinator? coordinator = null)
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

        var localResource = new ComboBox { Margin = new Thickness(0, 8, 0, 4) };
        var localRead = new Button { Margin = new Thickness(0, 4, 0, 4) };
        var localRows = new ListBox { MaxHeight = 180 };
        var pending = new ListBox { MaxHeight = 120 };
        var loadPending = new Button { Margin = new Thickness(0, 8, 0, 4) };
        var retry = new Button { Margin = new Thickness(0, 4, 0, 4) };
        var request = new Button { Margin = new Thickness(0, 4, 0, 4) };
        var receive = new Button { Margin = new Thickness(0, 4, 0, 4) };
        var approve = new Button { Margin = new Thickness(0, 4, 0, 4) };
        var dispatch = new Button { Margin = new Thickness(0, 4, 0, 4) };
        var commandStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        if (workspace is not null)
            foreach (var item in new UIElement[] { localResource, localRead, localRows }) panel.Children.Add(item);
        if (coordinator is not null)
            foreach (var item in new UIElement[] { request, approve, dispatch, receive, loadPending, pending, retry, commandStatus }) panel.Children.Add(item);

        var rehearsal = workspace?.HasRehearsalDatabase == true;
        var recoveryHeading = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 4) };
        var recoveryLocation = new ComboBox { DisplayMemberPath = nameof(DesktopBranchLocation.Id) };
        var recoveryList = new ListBox { MaxHeight = 150 };
        var recoveryLoad = new Button { Margin = new Thickness(0, 4, 0, 4) };
        var recoverySubmit = new Button { Margin = new Thickness(0, 4, 0, 4) };
        var recoveryStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        if (rehearsal)
            foreach (var item in new UIElement[] { recoveryHeading, recoveryLocation, recoveryLoad, recoveryList, recoverySubmit, recoveryStatus })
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
            notice.Text = coordinator is not null ? T("Staging only. Scoped local reads and online transfer commands; no POS or background sync.", "محیط آزمایشی. خواندن محلی و امرهای آنلاین انتقال؛ بدون فروش یا همگام‌سازی پس‌زمینه.", "ازمایښتي بڼه. محلي لوستل او آنلاین لېږدیز امرونه؛ پلور او شالید همغږي نشته.") : T("Read-only preview. You can request financial totals and transfer statuses for the selected branch. No transactions or sync.",
                "پیش‌نمایش فقط‌خواندنی. گزارش مالی و وضعیت انتقالات شعبهٔ انتخاب‌شده را ببینید. معامله و همگام‌سازی انجام نمی‌شود.",
                "یوازې د لوستلو ازمایښتي بڼه. د ټاکلې څانګې مالي ټولګې او د لېږد حالت وګورئ. معاملې او همغږي نشته.");
            refresh.Content = T("Refresh assignments", "تازه‌سازی شعبه‌ها", "څانګې بیا وګورئ");
            branches.IsEnabled = !busy && active?.Catalog.Branches.Count > 1;
            refresh.IsEnabled = language.IsEnabled = !busy;
            recoveryHeading.Text = T("Rehearsal database only — pending local transactions", "فقط دیتابیس آزمایشی — معاملات محلی در انتظار", "یوازې ازمایښتي ډیټابیس — پاتې محلي معاملې");
            recoveryLoad.Content = T("Load pending local commands", "نمایش امرهای محلی در انتظار", "پاتې محلي امرونه وګورئ");
            recoverySubmit.Content = T("Retry selected original transaction", "ارسال دوبارهٔ معاملهٔ اصلی", "اصلي معامله بیا هڅه کړئ");
            recoveryLocation.IsEnabled = recoveryList.IsEnabled = !busy;
            recoveryLoad.IsEnabled = !busy && recoveryLocation.SelectedItem is DesktopBranchLocation;
            recoverySubmit.IsEnabled = !busy && recoveryList.SelectedItem is PendingBranchTransaction;
            localRead.Content = T("Read local branch records", "نمایش اطلاعات محلی شعبه", "د څانګې محلي ریکارډونه");
            loadPending.Content = T("Load pending transfer commands", "نمایش انتقالات در انتظار", "پاتې لېږدیز امرونه");
            retry.Content = T("Retry original command", "تلاش دوبارهٔ امر اصلی", "اصلي امر بیا هڅه کړئ");
            request.Content = T("Request stock transfer", "درخواست انتقال موجودی", "د موجودۍ لېږد غوښتنه");
            receive.Content = T("Receive selected transfer", "دریافت انتقال انتخاب‌شده", "ټاکلی لېږد ترلاسه کړئ");
            request.IsEnabled = !busy && active?.Selected is not null && active.Catalog.Locations.Count > 1;
            receive.IsEnabled = !busy && active?.Selected is not null &&
                transfers.SelectedItem is TransferListItem { Side: "inbound", Status: "in_transit" or "dispatched" or "partially_received" };
            approve.Content = T("Approve selected transfer", "تأیید انتقال انتخاب‌شده", "ټاکلی لېږد تایید کړئ");
            dispatch.Content = T("Dispatch selected transfer", "ارسال انتقال انتخاب‌شده", "ټاکلی لېږد واستوئ");
            localResource.IsEnabled = localRead.IsEnabled = loadPending.IsEnabled = !busy && active?.Selected is not null;
            pending.IsEnabled = !busy;
            retry.IsEnabled = !busy && active?.Selected is not null && pending.SelectedItem is PendingItem;
            approve.IsEnabled = !busy && active?.Selected is not null && transfers.SelectedItem is TransferListItem { Status: "requested" };
            dispatch.IsEnabled = !busy && active?.Selected is not null && transfers.SelectedItem is TransferListItem { Status: "approved" };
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
            localRows.ItemsSource = null;
            pending.ItemsSource = null;
            commandStatus.Text = string.Empty;
            recoveryList.ItemsSource = null;
            recoveryStatus.Text = string.Empty;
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
                    : rows.Select(row => new TransferListItem(row.Id, row.Status, row.Side, Side(row.Side) + " · " + TransferStatus(row.Status) + " · " + row.Id)).ToArray();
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
            RefreshRecoveryLocations();
            branches.ItemsSource = null;
            Render();
            try
            {
                active = new DesktopBranchSelection(await client.ReadAsync());
                branches.ItemsSource = active.Catalog.Branches;
                branches.SelectedItem = active.Selected;
                RefreshRecoveryLocations();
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
        void SetResources()
        {
            localResource.ItemsSource = new ResourceItem[]
            {
                new(BranchReadResource.Inventory, T("Inventory", "موجودی", "موجودي")),
                new(BranchReadResource.Sales, T("Sales", "فروشات", "پلور")),
                new(BranchReadResource.GoodsReceipts, T("Purchase receipts", "رسیدهای خرید", "د پېر رسیدونه")),
                new(BranchReadResource.Expenses, T("Expenses", "مصارف", "لګښتونه")),
                new(BranchReadResource.PostedLedger, T("Posted ledger lines", "اقلام دفتر ثبت‌شده", "ثبت شوي حسابونه")),
            };
            localResource.SelectedIndex = 0;
        }

        async Task ReadLocalAsync()
        {
            if (busy || workspace is null || active is not { Selected: not null } selection ||
                localResource.SelectedItem is not ResourceItem resource) return;
            busy = true;
            localRows.ItemsSource = null;
            Render();
            try { localRows.ItemsSource = await workspace.ReadAsync(selection, resource.Resource); }
            catch { localRows.ItemsSource = new[] { T("Local branch records unavailable.", "اطلاعات محلی شعبه در دسترس نیست.", "محلي ریکارډونه نشته.") }; }
            finally { busy = false; Render(); }
        }

        async Task LoadPendingAsync()
        {
            if (busy || coordinator is null || active is not { Selected: not null } selection) return;
            busy = true; pending.ItemsSource = null; Render();
            try { pending.ItemsSource = (await coordinator.ListPendingAsync(selection)).Select(x => new PendingItem(x)).ToArray(); }
            catch { commandStatus.Text = T("Pending commands could not be verified.", "امرهای در انتظار تأیید نشدند.", "پاتې امرونه تایید نه شول."); }
            finally { busy = false; Render(); }
        }

        BranchTransferCommand? EditLines(DesktopBranchSelection selection, DesktopBranchTransferDetail? detail)
        {
            var dialog = new Window { Owner = window, Title = "Darmaltoon", Width = 470, MaxHeight = 620,
                SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                FlowDirection = window.FlowDirection };
            var body = new StackPanel { Margin = new Thickness(18) };
            dialog.Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            void Label(string label) => body.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 3) });
            var source = new ComboBox { DisplayMemberPath = nameof(DesktopBranchLocation.Id) };
            var destination = new ComboBox { DisplayMemberPath = nameof(DesktopBranchLocation.Id) };
            var notes = new TextBox { MaxLength = 1000 };
            var input = new TextBox { AcceptsReturn = true, Height = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxLength = 5000 };
            var inputs = new List<(DesktopBranchTransferDetailLine Line, TextBox Quantity)>();
            if (detail is null)
            {
                Label(T("Source location", "گدام مبدا", "سرچینه"));
                source.ItemsSource = selection.Catalog.Locations.Where(x => x.BranchId == selection.Selected!.Id).ToArray();
                body.Children.Add(source);
                Label(T("Destination location", "گدام مقصد", "موخه"));
                destination.ItemsSource = selection.Catalog.Locations.ToArray();
                body.Children.Add(destination);
                Label(T("Verified server batch ID and quantity, one per line: ID, quantity (use decimal point).",
                    "شناسهٔ تأییدشدهٔ بستهٔ سرور و تعداد، هر سطر: شناسه، تعداد (نقطهٔ اعشاری).",
                    "تایید شوی سروري بچ ID او شمېر، هره کرښه: ID, شمېر (اعشاري ټکی)."));
                body.Children.Add(input);
                Label(T("Notes (optional)", "یادداشت (اختیاری)", "یادښت (اختیاري)"));
                body.Children.Add(notes);
            }
            else
            {
                foreach (var line in detail.Lines.Where(x => x.Quantity > x.ReceivedQuantity))
                {
                    Label((line.MedicineName ?? line.Id) + " · " + line.Id + " · " +
                        T("Remaining: ", "باقی: ", "پاتې: ") + (line.Quantity - line.ReceivedQuantity).ToString("0.####", CultureInfo.InvariantCulture));
                    var quantity = new TextBox { MaxLength = 24 };
                    inputs.Add((line, quantity)); body.Children.Add(quantity);
                }
            }
            var confirm = new Button { Content = T("Review command", "بررسی امر", "امر وګورئ"), Margin = new Thickness(0, 12, 0, 0), IsDefault = true };
            body.Children.Add(confirm);
            BranchTransferCommand? command = null;
            decimal Parse(string value)
            {
                if (!decimal.TryParse(value.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) ||
                    amount <= 0 || amount >= 1000000000000m || decimal.Round(amount, 4) != amount)
                    throw new FormatException();
                return amount;
            }
            confirm.Click += (_, _) =>
            {
                try
                {
                    var lines = new List<DesktopBranchTransferLine>();
                    if (detail is null)
                    {
                        if (source.SelectedItem is not DesktopBranchLocation fromLocation ||
                            destination.SelectedItem is not DesktopBranchLocation toLocation || fromLocation.Id == toLocation.Id)
                            throw new FormatException();
                        foreach (var row in input.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            var parts = row.Split(',', StringSplitOptions.TrimEntries);
                            if (parts.Length != 2 || parts[0].Length != 26 || !parts[0].All(char.IsAsciiLetterOrDigit)) throw new FormatException();
                            lines.Add(new(parts[0], Parse(parts[1])));
                        }
                        command = new(BranchTransferCommandKind.Request, null, fromLocation.Id, toLocation.Id,
                            string.IsNullOrWhiteSpace(notes.Text) ? null : notes.Text.Trim(), lines.AsReadOnly());
                    }
                    else
                    {
                        foreach (var (line, quantity) in inputs)
                        {
                            if (string.IsNullOrWhiteSpace(quantity.Text)) continue;
                            var amount = Parse(quantity.Text);
                            if (amount > line.Quantity - line.ReceivedQuantity) throw new FormatException();
                            lines.Add(new(line.Id, amount));
                        }
                        command = new(BranchTransferCommandKind.Receive, detail.Id, null, null, null, lines.AsReadOnly());
                    }
                    if (lines.Count is < 1 or > 100 || lines.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != lines.Count)
                        throw new FormatException();
                    dialog.DialogResult = true;
                }
                catch (FormatException)
                {
                    command = null;
                    MessageBox.Show(dialog, T("Enter valid unique lines and quantities within the remaining balance.",
                        "اقلام یکتا و تعداد معتبر در حد موجودی باقی وارد کنید.",
                        "بې تکراره توکي او د پاتې مقدار دننه سم شمېر ولیکئ."), "Darmaltoon");
                }
            };
            return dialog.ShowDialog() == true ? command : null;
        }

        async Task SubmitTransferAsync(BranchTransferCommandKind? kind)
        {
            if (busy || coordinator is null || active is not { Selected: not null } selection) return;
            PendingBranchTransfer? original = kind is null ? (pending.SelectedItem as PendingItem)?.Value : null;
            var selected = transfers.SelectedItem as TransferListItem;
            if (kind is not null && kind != BranchTransferCommandKind.Request && (selected is null ||
                (kind == BranchTransferCommandKind.Approve && selected.Status != "requested") ||
                (kind == BranchTransferCommandKind.Dispatch && selected.Status != "approved") ||
                (kind == BranchTransferCommandKind.Receive && (selected.Side != "inbound" ||
                    selected.Status is not ("in_transit" or "dispatched" or "partially_received"))))) return;
            if (kind is null && original is null) return;
            busy = true; Render();
            try
            {
                var intent = original?.IntentId ?? Guid.NewGuid();
                BranchTransferCommand? command = original?.Command;
                if (original is null)
                {
                    var existing = (await coordinator.ListPendingAsync(selection)).Where(x =>
                        x.Command.Kind == kind && (kind == BranchTransferCommandKind.Request || x.Command.TransferId == selected?.Id)).ToArray();
                    // Do not implicitly submit a prior receive/request with different quantities.
                    if (existing.Length != 0)
                    {
                        pending.ItemsSource = existing.Select(x => new PendingItem(x)).ToArray();
                        commandStatus.Text = T("An original command is pending. Select it and retry.", "امر اصلی در انتظار است. آن را انتخاب و دوباره ارسال کنید.", "اصلي امر پاتې دی. هغه وټاکئ او بیا واستوئ.");
                        return;
                    }
                    if (kind == BranchTransferCommandKind.Request) command = EditLines(selection, null);
                    else if (kind == BranchTransferCommandKind.Receive)
                    {
                        var detail = await client.ReadTransferAsync(selection, selected!.Id);
                        if (detail.Side != "inbound" || detail.Status is not ("in_transit" or "dispatched" or "partially_received")) return;
                        command = EditLines(selection, detail);
                    }
                    else command = new BranchTransferCommand(kind!.Value, selected!.Id, null, null, null, []);
                    if (command is null) return;
                }
                var summary = command!.Kind + " · " + (command.TransferId ?? command.SourceLocation + " → " + command.DestinationLocation) +
                    Environment.NewLine + string.Join(Environment.NewLine, command.Lines.Select(x => x.Id + " · " + x.Quantity.ToString("0.####", CultureInfo.InvariantCulture)));
                if (MessageBox.Show(window, T("Submit this exact transfer command? The server checks current permissions.",
                    "این امر انتقال ارسال شود؟ سرور صلاحیت فعلی را بررسی می‌کند.",
                    "همدا لېږدیز امر واستول شي؟ سرور اوسنۍ اجازه ګوري.") + Environment.NewLine + summary,
                    "Darmaltoon", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                if (original is null) await coordinator.PrepareAsync(intent, selection, command);
                var result = await coordinator.SubmitAsync(intent, selection);
                ClearSummaries();
                commandStatus.Text = TransferStatus(result.Status);
            }
            catch
            {
                ClearSummaries();
                commandStatus.Text = T("Result not confirmed. Load pending commands and retry the original; do not create a new command.",
                    "نتیجه تأیید نشد. امرهای در انتظار را بررسی و امر اصلی را دوباره ارسال کنید.",
                    "پایله تایید نه شوه. پاتې امرونه وګورئ او اصلي امر بیا واستوئ.");
            }
            finally { busy = false; Render(); }
        }

        void RefreshRecoveryLocations()
        {
            recoveryList.ItemsSource = null;
            recoveryStatus.Text = string.Empty;
            var locations = active?.Catalog.Locations.Where(x => x.BranchId == active.Selected?.Id).ToArray();
            recoveryLocation.ItemsSource = locations;
            recoveryLocation.SelectedIndex = locations?.Length == 1 ? 0 : -1;
        }

        recoveryLocation.SelectionChanged += (_, _) => { recoveryList.ItemsSource = null; recoveryStatus.Text = string.Empty; Render(); };
        recoveryList.SelectionChanged += (_, _) => Render();
        recoveryLoad.Click += async (_, _) =>
        {
            if (busy || !rehearsal || workspace is null || active is not { Selected: not null } selection ||
                recoveryLocation.SelectedItem is not DesktopBranchLocation location) return;
            busy = true; recoveryList.ItemsSource = null; Render();
            try { recoveryList.ItemsSource = await workspace.ReadPendingAsync(selection, location.Id); }
            catch { recoveryStatus.Text = T("Rehearsal identity or pending commands could not be verified.", "دیتابیس آزمایشی یا امرها تأیید نشدند.", "ازمایښتي ډیټابیس یا امرونه تایید نه شول."); }
            finally { busy = false; Render(); }
        };
        recoverySubmit.Click += async (_, _) =>
        {
            if (busy || !rehearsal || workspace is null || active is not { Selected: not null } selection ||
                recoveryLocation.SelectedItem is not DesktopBranchLocation location ||
                recoveryList.SelectedItem is not PendingBranchTransaction pendingTransaction) return;
            if (MessageBox.Show(window, T("Retry the persisted original in the rehearsal database only?", "معاملهٔ اصلی فقط در دیتابیس آزمایشی دوباره اجرا شود؟", "اصلي معامله یوازې په ازمایښتي ډیټابیس کې بیا اجرا شي؟") +
                Environment.NewLine + pendingTransaction.IntentId, "Darmaltoon", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            busy = true; Render();
            try
            {
                var result = await workspace.RetryAsync(selection, location.Id, pendingTransaction.IntentId);
                recoveryList.ItemsSource = null;
                recoveryStatus.Text = T("Confirmed: ", "تأیید شد: ", "تایید شو: ") + result.ResultId;
            }
            catch
            {
                recoveryList.ItemsSource = null;
                recoveryStatus.Text = T("Not confirmed. Reload and retry the original.", "تأیید نشد. امر اصلی را دوباره بررسی کنید.", "تایید نه شو. اصلي امر بیا وګورئ.");
            }
            finally { busy = false; Render(); }
        };

        localResource.SelectionChanged += (_, _) => localRows.ItemsSource = null;
        localRead.Click += async (_, _) => await ReadLocalAsync();
        loadPending.Click += async (_, _) => await LoadPendingAsync();
        pending.SelectionChanged += (_, _) => Render();
        retry.Click += async (_, _) => await SubmitTransferAsync(null);
        request.Click += async (_, _) => await SubmitTransferAsync(BranchTransferCommandKind.Request);
        receive.Click += async (_, _) => await SubmitTransferAsync(BranchTransferCommandKind.Receive);
        approve.Click += async (_, _) => await SubmitTransferAsync(BranchTransferCommandKind.Approve);
        dispatch.Click += async (_, _) => await SubmitTransferAsync(BranchTransferCommandKind.Dispatch);
        SetResources();

        branches.SelectionChanged += (_, _) =>
        {
            if (!busy && active is not null && branches.SelectedItem is DesktopBranchChoice selected)
            {
                active.Select(selected.Id);
                ClearSummaries();
                RefreshRecoveryLocations();
                Render();
            }
        };
        from.SelectedDateChanged += (_, _) => ClearSummaries();
        to.SelectedDateChanged += (_, _) => ClearSummaries();
        language.SelectionChanged += (_, _) => { ClearSummaries(); SetResources(); Render(); };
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

    private sealed record ResourceItem(BranchReadResource Resource, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record PendingItem(PendingBranchTransfer Value)
    {
        public override string ToString() => Value.Command.Kind + " · " + (Value.Command.TransferId ?? Value.IntentId.ToString("D"));
    }

    private sealed record TransferListItem(string Id, string Status, string Side, string Label)
    {
        public override string ToString() => Label;
    }
}
