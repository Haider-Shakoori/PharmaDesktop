using System.Data;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using BusinessOS.Pharmacy.Sync;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

internal static class ConnectedDetailedReportForm
{
    internal static Task ShowAsync(Window owner, ConnectedWindowsWorkspace workspace, string location, DateOnly businessDate,
        Func<string, string, string, string> t)
    {
        var window = new Window { Owner = owner, Title = t("Detailed transaction reports", "گزارش تفصیلی معاملات", "تفصیلي معاملاتي راپورونه"),
            Width = 850, Height = 640, WindowStartupLocation = WindowStartupLocation.CenterOwner, FlowDirection = owner.FlowDirection };
        var panel = new StackPanel { Margin = new Thickness(16) };
        window.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var last = businessDate.ToDateTime(TimeOnly.MinValue);
        var from = new DatePicker { SelectedDate = new DateTime(last.Year, last.Month, 1), DisplayDateEnd = last };
        var to = new DatePicker { SelectedDate = last, DisplayDateEnd = last };
        var kinds = new[] { (Code: "sales", Label: t("Sales", "فروش", "پلور")), (Code: "returns", Label: t("Returns", "برگشت‌ها", "بېرته ورکړې")),
            (Code: "purchases", Label: t("Purchases", "خرید", "پېرود")), (Code: "movements", Label: t("Stock movements", "حرکات موجودی", "د زېرمې حرکتونه")) };
        var kind = new ComboBox { ItemsSource = kinds.Select(x => x.Label).ToArray(), SelectedIndex = 0 };
        var load = new Button { Content = t("Load first page", "دریافت صفحه اول", "لومړۍ پاڼه راوړئ") };
        var next = new Button { Content = t("Next page", "صفحه بعد", "بله پاڼه"), IsEnabled = false };
        var export = new Button { Content = t("Export current page (CSV)", "صدور صفحه فعلی (CSV)", "اوسنۍ پاڼه صادر کړئ (CSV)"), IsEnabled = false };
        var exportAll = new Button { Content = t("Export entire period (CSV)", "صدور تمام دوره (CSV)", "ټوله موده صادر کړئ (CSV)"), IsEnabled = false };
        var grid = new DataGrid { Height = 320, AutoGenerateColumns = true, IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        foreach (var element in new UIElement[] { kind, new TextBlock { Text = t("From", "از", "له") }, from,
            new TextBlock { Text = t("To", "تا", "تر") }, to, load, grid, next, export, exportAll,
            new TextBlock { Text = t("Paid and outstanding amounts are current recorded values. Stock movement dates use recorded timestamps.",
                "مبالغ پرداخت و باقی‌مانده مقادیر ثبت‌شده فعلی هستند؛ تاریخ حرکات موجودی مطابق زمان ثبت است.",
                "ورکړل شوې او پاتې پیسې اوسني ثبت شوي ارزښتونه دي؛ د زېرمې حرکتونه د ثبت وخت کاروي."), TextWrapping = TextWrapping.Wrap }, status }) panel.Children.Add(element);
        ConnectedDetailedReport? current = null;
        string? pageStart = null;
        var busy = false;
        void Clear()
        {
            current = null;
            pageStart = null;
            grid.ItemsSource = null;
            next.IsEnabled = export.IsEnabled = exportAll.IsEnabled = false;
        }
        void Update()
        {
            next.IsEnabled = !busy && current?.NextCursor is not null;
            export.IsEnabled = exportAll.IsEnabled = !busy && current is not null;
        }
        from.SelectedDateChanged += (_, _) => Clear();
        to.SelectedDateChanged += (_, _) => Clear();
        kind.SelectionChanged += (_, _) => Clear();
        async Task Read(string? after)
        {
            if (busy || from.SelectedDate is not DateTime a || to.SelectedDate is not DateTime b ||
                a > b || b > last || (b - a).TotalDays > 366 || kind.SelectedIndex < 0) return;
            busy = true;
            panel.IsEnabled = false;
            try
            {
                var result = await workspace.ReadDetailedReportAsync(location, kinds[kind.SelectedIndex].Code,
                    DateOnly.FromDateTime(a), DateOnly.FromDateTime(b), after);
                var table = new DataTable();
                foreach (var column in result.Columns) table.Columns.Add(column, typeof(string));
                foreach (var row in result.Rows) table.Rows.Add(row.Cast<object>().ToArray());
                current = result;
                pageStart = after;
                grid.ItemsSource = table.DefaultView;
                status.Text = t("Rows on this page: ", "تعداد اقلام صفحه: ", "په دې پاڼه کې شمېر: ") + result.Rows.Count.ToString(CultureInfo.InvariantCulture);
            }
            catch { Clear(); status.Text = t("Report unavailable.", "گزارش در دسترس نیست.", "راپور نشته."); }
            finally { busy = false; panel.IsEnabled = true; Update(); }
        }
        load.Click += async (_, _) => await Read(null);
        next.Click += async (_, _) => { if (current?.NextCursor is string cursor) await Read(cursor); };
        static string Csv(string value)
        {
            // Protect spreadsheet consumers from formulas in names, notes and other text.
            var trimmed = value.TrimStart();
            if (trimmed.Length > 0 && "=+-@".Contains(trimmed[0]) &&
                !decimal.TryParse(trimmed, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out _))
                value = "'" + value;
            if (value.StartsWith('\t') || value.StartsWith('\r') || value.StartsWith('\n')) value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
        export.Click += async (_, _) =>
        {
            if (busy || current is not ConnectedDetailedReport original) return;
            busy = true;
            panel.IsEnabled = false;
            try
            {
                var fresh = await workspace.ReadDetailedReportAsync(location, original.Kind, original.From, original.To, pageStart);
                var picker = new Microsoft.Win32.SaveFileDialog { Filter = "CSV (*.csv)|*.csv", DefaultExt = ".csv",
                    FileName = $"{fresh.Kind}-{fresh.From:yyyy-MM-dd}-to-{fresh.To:yyyy-MM-dd}-page.csv" };
                if (picker.ShowDialog(window) != true) return;
                var lines = new List<string> { string.Join(",", fresh.Columns.Select(Csv)) };
                lines.AddRange(fresh.Rows.Select(row => string.Join(",", row.Select(Csv))));
                File.WriteAllLines(picker.FileName, lines, new UTF8Encoding(true));
                status.Text = t("Current page exported.", "صفحه فعلی صادر شد.", "اوسنۍ پاڼه صادر شوه.");
            }
            catch { Clear(); status.Text = t("Export unavailable.", "صدور ممکن نیست.", "صادرول ممکن نه دي."); }
            finally { busy = false; panel.IsEnabled = true; Update(); }
        };
        exportAll.Click += async (_, _) =>
        {
            if (busy || current is not ConnectedDetailedReport original) return;
            busy = true;
            panel.IsEnabled = false;
            string? temporary = null;
            try
            {
                var picker = new Microsoft.Win32.SaveFileDialog { Filter = "CSV (*.csv)|*.csv", DefaultExt = ".csv",
                    FileName = $"{original.Kind}-{original.From:yyyy-MM-dd}-to-{original.To:yyyy-MM-dd}.csv" };
                if (picker.ShowDialog(window) != true) return;
                temporary = Path.Combine(Path.GetDirectoryName(picker.FileName)!, "." + Guid.NewGuid().ToString("N") + ".tmp");
                var count = 0;
                string? cursor = null;
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(true)))
                {
                    await writer.WriteLineAsync(string.Join(",", original.Columns.Select(Csv)));
                    do
                    {
                        var page = await workspace.ReadDetailedReportAsync(location, original.Kind, original.From, original.To, cursor);
                        if (!page.Columns.SequenceEqual(original.Columns) || count + page.Rows.Count > 100000)
                            throw new InvalidOperationException("Export limit exceeded; choose a shorter period.");
                        foreach (var row in page.Rows) await writer.WriteLineAsync(string.Join(",", row.Select(Csv)));
                        count += page.Rows.Count;
                        cursor = page.NextCursor;
                        status.Text = t("Rows prepared: ", "اقلام آماده: ", "چمتو شوي توکي: ") + count.ToString(CultureInfo.InvariantCulture);
                    } while (cursor is not null);
                }
                File.Move(temporary, picker.FileName, overwrite: true);
                temporary = null;
                status.Text = t("Period exported. Rows: ", "دوره صادر شد. اقلام: ", "موده صادر شوه. توکي: ") + count.ToString(CultureInfo.InvariantCulture);
            }
            catch
            {
                Clear();
                status.Text = t("Export failed or limit exceeded. Choose a shorter period and check access.",
                    "صدور ناموفق بود یا از حد گذشت. دوره کوتاه‌تر و دسترسی را بررسی کنید.",
                    "صادرول ناکام یا له حده ډېر شول. لنډه موده او لاسرسی وګورئ.");
            }
            finally
            {
                if (temporary is not null) { try { File.Delete(temporary); } catch { } }
                busy = false;
                panel.IsEnabled = true;
                Update();
            }
        };
        window.Closing += (_, e) => { if (busy) e.Cancel = true; };
        window.ShowDialog();
        return Task.CompletedTask;
    }
}
