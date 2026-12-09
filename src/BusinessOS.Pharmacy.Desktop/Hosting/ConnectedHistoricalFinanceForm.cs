using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using BusinessOS.Pharmacy.Sync;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

internal static class ConnectedHistoricalFinanceForm
{
    internal static Task ShowAsync(Window owner, ConnectedWindowsWorkspace workspace, string location, DateOnly businessDate,
        Func<string, string, string, string> t)
    {
        var window = new Window { Owner = owner, Title = t("Historical financial report", "گزارش مالی تاریخی", "تاریخي مالي راپور"),
            Width = 650, Height = 650, WindowStartupLocation = WindowStartupLocation.CenterOwner, FlowDirection = owner.FlowDirection };
        var panel = new StackPanel { Margin = new Thickness(16) };
        window.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var last = businessDate.ToDateTime(TimeOnly.MinValue);
        var from = new DatePicker { SelectedDate = new DateTime(last.Year, last.Month, 1), DisplayDateEnd = last };
        var to = new DatePicker { SelectedDate = last, DisplayDateEnd = last };
        var load = new Button { Content = t("Load report", "دریافت گزارش", "راپور راوړئ") };
        var export = new Button { Content = t("Export CSV", "صدور CSV", "CSV صادر کړئ"), IsEnabled = false };
        var details = new Button { Content = t("Detailed transaction reports", "گزارش تفصیلی معاملات", "تفصیلي معاملاتي راپورونه") };
        var report = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        foreach (var element in new UIElement[] {
            new TextBlock { Text = t("From", "از", "له") }, from, new TextBlock { Text = t("To", "تا", "تر") }, to, load,
            new TextBlock { Text = t("Stock valuation and receivables are current balances; cash balance is through period end.",
                "ارزش موجودی و مطالبات مانده فعلی هستند؛ مانده نقد تا پایان دوره است.",
                "د زېرمې ارزښت او پورونه اوسني دي؛ نغدې د دورې تر پایه دي."), TextWrapping = TextWrapping.Wrap },
            report, export, details, status }) panel.Children.Add(element);
        var busy = false;
        ConnectedHistoricalFinance? current = null;
        string Label(string key) => key switch
        {
            "revenue" => t("Revenue", "درآمد", "عاید"),
            "cogs" => t("Cost of goods sold", "بهای تمام‌شده فروش", "د پلورل شوو توکو لګښت"),
            "gross_profit" => t("Gross profit", "مفاد ناخالص", "ناخالصه ګټه"),
            "expenses" => t("Expenses", "مصارف", "لګښتونه"),
            "net_income" => t("Net income", "مفاد خالص", "خالصه ګټه"),
            "cash_balance" => t("Cash balance", "مانده نقد", "نغدي پاتې"),
            "physical_stock_value" => t("Physical stock value", "ارزش موجودی فیزیکی", "د موجودې زېرمې ارزښت"),
            "in_transit_value" => t("In-transit stock value", "ارزش موجودی در انتقال", "د لېږد زېرمې ارزښت"),
            "total_stock_value" => t("Total stock value", "ارزش کل موجودی", "د ټولې زېرمې ارزښت"),
            "sale_receivables" => t("Sale receivables", "مطالبات فروش", "د پلور پورونه"),
            _ => key
        };
        void Clear()
        {
            current = null;
            report.Text = "";
            export.IsEnabled = false;
        }
        from.SelectedDateChanged += (_, _) => Clear();
        to.SelectedDateChanged += (_, _) => Clear();
        load.Click += async (_, _) =>
        {
            if (busy) return;
            Clear();
            if (from.SelectedDate is not DateTime a || to.SelectedDate is not DateTime b || a > b || b > last || (b - a).TotalDays > 366)
            {
                status.Text = t("Choose a valid period of up to 367 inclusive days.", "دوره معتبر حداکثر ۳۶۷ روز انتخاب کنید.", "تر ۳۶۷ ورځو سمه موده وټاکئ.");
                return;
            }
            busy = true;
            panel.IsEnabled = false;
            try
            {
                current = await workspace.ReadHistoricalFinanceAsync(location, DateOnly.FromDateTime(a), DateOnly.FromDateTime(b));
                report.Text = string.Join(Environment.NewLine, current.Metrics.Select(x => Label(x.Key) + ": " +
                    x.Value.ToString("0.0000", CultureInfo.InvariantCulture) + " AFN"));
                status.Text = t("Unposted sales / non-AFN ledger lines / unvalued transfers: ",
                    "فروش ثبت‌نشده / اقلام غیر افغانی / انتقال بدون ارزش: ",
                    "نا ثبت پلور / غیر افغانۍ کرښې / بې ارزښته لېږدونه: ") +
                    $"{current.UnpostedSales} / {current.NonAfnLines} / {current.UnvaluedTransferLines}";
            }
            catch { Clear(); status.Text = t("Report unavailable. Recheck branch access.", "گزارش در دسترس نیست. دسترسی شعبه را بررسی کنید.", "راپور نشته. د څانګې لاسرسی وګورئ."); }
            finally { busy = false; panel.IsEnabled = true; export.IsEnabled = current is not null; }
        };
        export.Click += async (_, _) =>
        {
            if (busy || current is not ConnectedHistoricalFinance original) return;
            busy = true;
            panel.IsEnabled = false;
            try
            {
                // Revalidate authority and regenerate the report at export time.
                var fresh = await workspace.ReadHistoricalFinanceAsync(location, original.From, original.To);
                var picker = new Microsoft.Win32.SaveFileDialog { Filter = "CSV (*.csv)|*.csv", DefaultExt = ".csv",
                    FileName = $"financial-report-{fresh.From:yyyy-MM-dd}-to-{fresh.To:yyyy-MM-dd}.csv" };
                if (picker.ShowDialog(window) != true) return;
                var rows = new List<string> { "metric,amount,currency,basis,period_from,period_to" };
                foreach (var entry in fresh.Metrics)
                {
                    var basis = entry.Key is "physical_stock_value" or "in_transit_value" or "total_stock_value" or "sale_receivables"
                        ? "current_snapshot" : entry.Key == "cash_balance" ? "through_period_end" : "period";
                    rows.Add($"{entry.Key},{entry.Value.ToString("0.0000", CultureInfo.InvariantCulture)},AFN,{basis},{fresh.From:yyyy-MM-dd},{fresh.To:yyyy-MM-dd}");
                }
                rows.Add($"unposted_sales,{fresh.UnpostedSales},,count,{fresh.From:yyyy-MM-dd},{fresh.To:yyyy-MM-dd}");
                rows.Add($"non_afn_lines,{fresh.NonAfnLines},,count,{fresh.From:yyyy-MM-dd},{fresh.To:yyyy-MM-dd}");
                rows.Add($"unvalued_transfer_lines,{fresh.UnvaluedTransferLines},,count,{fresh.From:yyyy-MM-dd},{fresh.To:yyyy-MM-dd}");
                File.WriteAllLines(picker.FileName, rows, new UTF8Encoding(true));
                status.Text = t("CSV saved.", "CSV ذخیره شد.", "CSV خوندي شو.");
            }
            catch { Clear(); status.Text = t("Export unavailable.", "صدور ممکن نیست.", "صادرول ممکن نه دي."); }
            finally { busy = false; panel.IsEnabled = true; export.IsEnabled = current is not null; }
        };
        details.Click += async (_, _) =>
        {
            if (busy) return;
            await ConnectedDetailedReportForm.ShowAsync(window, workspace, location, businessDate, t);
        };
        window.Closing += (_, e) => { if (busy) e.Cancel = true; };
        window.ShowDialog();
        return Task.CompletedTask;
    }
}
