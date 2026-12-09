using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Sync;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

/// <summary>Permission-filtered server review; no local database and no stock mutation.</summary>
internal static class ConnectedStockPreview
{
    internal static void Show(Window owner, ConnectedWindowsWorkspace workspace, BranchSyncScope scope, Func<string, string, string, string> t)
    {
        var window = new Window { Owner = owner, Title = t("Inventory and purchasing review", "بررسی موجودی و خرید", "د زېرمې او پېرود کتنه"),
            Width = 840, Height = 690, WindowStartupLocation = WindowStartupLocation.CenterOwner, FlowDirection = owner.FlowDirection };
        var panel = new StackPanel { Margin = new Thickness(16) };
        window.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var locations = new ComboBox { ItemsSource = scope.LocationIds, SelectedIndex = scope.LocationIds.Count == 1 ? 0 : -1 };
        var query = new TextBox { MaxLength = 120 };
        var refresh = new Button { Content = t("Load current records", "دریافت معلومات فعلی", "اوسني معلومات راوړئ") };
        var stock = new DataGrid { Height = 210, IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false };
        var invoices = new DataGrid { Height = 210, IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false };
        void Column(DataGrid grid, string path, string label) =>
            grid.Columns.Add(new DataGridTextColumn { Header = label, Binding = new System.Windows.Data.Binding(path) });
        Column(stock, "Medicine", t("Medicine", "دوا", "درمل"));
        Column(stock, "BatchNumber", t("Batch", "بچ", "بسته"));
        Column(stock, "Status", t("Status", "وضعیت", "حالت"));
        Column(stock, "Available", t("Available", "موجود", "موجود"));
        Column(stock, "ExpiresAt", t("Expiry", "انقضا", "پای نېټه"));
        Column(invoices, "Number", t("Invoice", "بل", "بل"));
        Column(invoices, "Status", t("Status", "وضعیت", "حالت"));
        Column(invoices, "Currency", t("Currency", "واحد پول", "پیسې"));
        Column(invoices, "Total", t("Total", "مجموع", "ټول"));
        Column(invoices, "Paid", t("Paid", "پرداخت", "ورکړل شوې"));
        Column(invoices, "Due", t("Due", "باقی", "پاتې"));
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        foreach (var control in new UIElement[] {
            new TextBlock { Text = t("Online test review only. Transaction posting is not available here.", "فقط بررسی آنلاین آزمایشی؛ ثبت معاملات در این صفحه فعال نیست.", "یوازې آنلاین ازمایښتي کتنه؛ دلته معامله نه ثبتېږي."), TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = t("Stock location", "محل ذخیره", "د زېرمې ځای") }, locations,
            new TextBlock { Text = t("Search medicine, batch or invoice number", "جستجوی دوا، بچ یا شماره بل", "درمل، بسته یا بل ولټوئ") }, query, refresh,
            new TextBlock { Text = t("Inventory batches", "بچ‌های موجودی", "د زېرمې بستې") }, stock,
            new TextBlock { Text = t("Supplier invoices", "بل‌های عرضه‌کننده", "د عرضه کوونکي بلونه") }, invoices, status })
            panel.Children.Add(control);
        var busy = false;
        var valid = true;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        void Clear()
        {
            stock.ItemsSource = null;
            invoices.ItemsSource = null;
            status.Text = "";
        }
        void Update() => refresh.IsEnabled = valid && !busy && locations.SelectedItem is string;
        async Task RunAsync(Func<Task> action)
        {
            if (busy || !valid) return;
            busy = true;
            locations.IsEnabled = query.IsEnabled = false;
            Update();
            try { await action(); }
            catch
            {
                valid = false;
                Clear();
                timer.Stop();
                status.Text = t("Access unavailable. Close this window and sign in again.", "دسترسی ممکن نیست. پنجره را بسته دوباره وارد شوید.", "لاسرسی نشته. کړکۍ وتړئ او بیا ننوځئ.");
            }
            finally { busy = false; locations.IsEnabled = query.IsEnabled = valid; Update(); }
        }
        locations.SelectionChanged += (_, _) => { Clear(); Update(); };
        refresh.Click += async (_, _) => await RunAsync(async () =>
        {
            Clear();
            if (locations.SelectedItem is not string location) return;
            var snapshot = await workspace.ReadStockWorkspaceAsync(location, query.Text.Trim());
            stock.ItemsSource = snapshot.Batches;
            invoices.ItemsSource = snapshot.Invoices;
            status.Text = snapshot.BusinessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " · " +
                (!snapshot.CanAdjust ? t("Inventory access unavailable. ", "دسترسی موجودی موجود نیست. ", "زېرمه ته لاسرسی نشته. ") : "") +
                (!snapshot.CanManagePurchases ? t("Purchasing access unavailable. ", "دسترسی خرید موجود نیست. ", "پېرود ته لاسرسی نشته. ") : "") +
                (snapshot.BatchesHasMore || snapshot.InvoicesHasMore ? t("Refine search to view more records.", "جستجو را دقیق‌تر کنید.", "لټون دقیق کړئ.") : "");
        });
        timer.Tick += async (_, _) => await RunAsync(async () =>
        {
            if (!(await workspace.VerifyCurrentAsync()).Matches(scope)) throw new InvalidOperationException();
        });
        window.Loaded += (_, _) => { Update(); timer.Start(); };
        window.Closing += (_, args) => { if (busy) args.Cancel = true; else { timer.Stop(); Clear(); } };
        window.ShowDialog();
    }
}
