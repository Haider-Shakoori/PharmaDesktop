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
    internal static void Show(Window owner, ConnectedWindowsWorkspace workspace, ProtectedConnectedPurchaseJournal journal, BranchSyncScope scope, Func<string, string, string, string> t)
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
        var returnButton = new Button { Content = t("Return selected invoice", "برگشت خرید انتخاب‌شده", "ټاکل شوی پېرود بېرته ورکړئ") };
        var retry = new Button { Content = t("Retry original purchase", "تلاش دوباره خرید اصلی", "اصلي پېرود بیا ولېږئ") };
        var sources = new ComboBox { DisplayMemberPath = nameof(ConnectedReturnSource.Label) };
        var quantity = new TextBox { Text = "1", MaxLength = 16 };
        var reason = new TextBox { MaxLength = 200 };
        var reference = new TextBox { MaxLength = 160 };
        var landed = new CheckBox { Content = t("Refundable landed charges", "هزینه‌های جانبی قابل استرداد", "د بېرته ورکړې وړ لګښتونه") };
        var settle = new ComboBox { ItemsSource = new[] { "credit", "bank", "cash" }, SelectedIndex = 0 };
        var post = new Button { Content = t("Preview and confirm return", "پیش‌نمایش و تأیید برگشت", "بېرته ورکړه وګورئ او تایید کړئ") };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        foreach (var control in new UIElement[] {
            new TextBlock { Text = t("Disposable server only. Return transactions require explicit server authorization.", "فقط سرور آزمایشی؛ برگشت خرید نیازمند اجازه سرور است.", "یوازې ازمایښتي سرور؛ بېرته ورکړه د سرور اجازه غواړي."), TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = t("Stock location", "محل ذخیره", "د زېرمې ځای") }, locations,
            new TextBlock { Text = t("Search medicine, batch or invoice number", "جستجوی دوا، بچ یا شماره بل", "درمل، بسته یا بل ولټوئ") }, query, refresh,
            new TextBlock { Text = t("Inventory batches", "بچ‌های موجودی", "د زېرمې بستې") }, stock,
            new TextBlock { Text = t("Supplier invoices", "بل‌های عرضه‌کننده", "د عرضه کوونکي بلونه") }, invoices, returnButton, sources,
            new TextBlock { Text = t("Return quantity", "تعداد برگشت", "د بېرته ورکړې مقدار") }, quantity, landed,
            new TextBlock { Text = t("Reason", "دلیل", "دلیل") }, reason,
            new TextBlock { Text = t("Settlement (credit/bank/cash)", "تسویه (اعتبار/بانک/نقد)", "تصفیه (اعتبار/بانک/نغدي)") }, settle,
            new TextBlock { Text = t("Refund reference (if applicable)", "مرجع بازپرداخت", "د بېرته ورکړې مرجع") }, reference, post, retry, status })
            panel.Children.Add(control);
        var busy = false;
        var valid = true;
        var pending = false;
        var inspected = false;
        ConnectedStockSnapshot? snapshot = null;
        ConnectedPurchaseInvoice? selectedInvoice = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        void Clear()
        {
            snapshot = null;
            selectedInvoice = null;
            sources.ItemsSource = null;
            stock.ItemsSource = null;
            invoices.ItemsSource = null;
            status.Text = "";
        }
        void Update()
        {
            refresh.IsEnabled = valid && !busy && locations.SelectedItem is string;
            returnButton.IsEnabled = valid && inspected && !busy && !pending && snapshot?.PurchaseWriteEnabled == true && invoices.SelectedItem is ConnectedPurchaseInvoice;
            post.IsEnabled = valid && inspected && !busy && !pending && selectedInvoice is not null && sources.SelectedItem is ConnectedReturnSource;
            retry.IsEnabled = valid && inspected && !busy && pending;
            sources.IsEnabled = quantity.IsEnabled = reason.IsEnabled = reference.IsEnabled = landed.IsEnabled = settle.IsEnabled = valid && !busy && !pending;
        }
        async Task InspectAsync()
        {
            var original = await journal.InspectAsync();
            pending = original is { ServerId: null };
            inspected = true;
            if (pending) status.Text = t("Unresolved purchase retained. Retry only the original.", "خرید حل‌نشده محفوظ است. فقط درخواست اصلی را بفرستید.", "ناحل شوی پېرود ساتل شوی. یوازې اصلي غوښتنه ولېږئ.");
        }
        async Task RunAsync(Func<Task> action)
        {
            if (busy || !valid) return;
            busy = true;
            locations.IsEnabled = query.IsEnabled = invoices.IsEnabled = false;
            Update();
            try { await action(); }
            catch
            {
                valid = false;
                Clear();
                timer.Stop();
                status.Text = t("Access unavailable. Close this window and sign in again.", "دسترسی ممکن نیست. پنجره را بسته دوباره وارد شوید.", "لاسرسی نشته. کړکۍ وتړئ او بیا ننوځئ.");
            }
            finally { busy = false; locations.IsEnabled = query.IsEnabled = invoices.IsEnabled = valid; Update(); }
        }
        locations.SelectionChanged += (_, _) => { Clear(); Update(); };
        refresh.Click += async (_, _) => await RunAsync(async () =>
        {
            Clear();
            if (locations.SelectedItem is not string location) return;
            snapshot = await workspace.ReadStockWorkspaceAsync(location, query.Text.Trim());
            stock.ItemsSource = snapshot.Batches;
            invoices.ItemsSource = snapshot.Invoices;
            status.Text = snapshot.BusinessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " · " +
                (!snapshot.CanAdjust ? t("Inventory access unavailable. ", "دسترسی موجودی موجود نیست. ", "زېرمه ته لاسرسی نشته. ") : "") +
                (!snapshot.CanManagePurchases ? t("Purchasing access unavailable. ", "دسترسی خرید موجود نیست. ", "پېرود ته لاسرسی نشته. ") : "") +
                (snapshot.BatchesHasMore || snapshot.InvoicesHasMore ? t("Refine search to view more records.", "جستجو را دقیق‌تر کنید.", "لټون دقیق کړئ.") : "");
        });
        invoices.SelectionChanged += (_, _) => { selectedInvoice = null; sources.ItemsSource = null; Update(); };
        sources.SelectionChanged += (_, _) => Update();
        returnButton.Click += async (_, _) => await RunAsync(async () =>
        {
            if (pending || snapshot?.PurchaseWriteEnabled != true || invoices.SelectedItem is not ConnectedPurchaseInvoice invoice ||
                locations.SelectedItem is not string location) return;
            selectedInvoice = invoice;
            sources.ItemsSource = await workspace.ReadReturnSourcesAsync(location, invoice);
            sources.SelectedIndex = -1;
        });
        post.Click += async (_, _) => await RunAsync(async () =>
        {
            if (pending || selectedInvoice is not { } invoice || sources.SelectedItem is not ConnectedReturnSource source ||
                locations.SelectedItem is not string location || !decimal.TryParse(quantity.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) ||
                amount <= 0 || amount > source.Available || decimal.Round(amount, 4) != amount || string.IsNullOrWhiteSpace(reason.Text) ||
                settle.SelectedItem is not string method) return;
            var refundable = landed.IsChecked == true;
            var quote = await workspace.PreviewReturnAsync(location, invoice, source, amount, refundable);
            var command = NativePurchaseCommand.Return(scope.TenantId, scope.UserId, scope.Revision, Guid.NewGuid(), quote.BusinessDate,
                invoice.OrderId, invoice.Id, invoice.SupplierId, source.ReceiptLineId, source.BatchId, location,
                amount, quote.Available, quote.Total, quote.Paid, quote.Due, quote.Credit, quote.InventoryValue, quote.Refund,
                refundable, method, reference.Text, reason.Text, DateTimeOffset.UtcNow);
            if (MessageBox.Show(window, t("Confirm return credit / refund / remaining due (AFN): ", "اعتبار / بازپرداخت / باقی را تأیید کنید: ", "اعتبار / بېرته ورکړه / پاتې تایید کړئ: ") +
                $"{quote.Credit:0.####} / {quote.Refund:0.####} / {quote.RevisedDue:0.####}", window.Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            var result = await journal.SubmitAsync(command.Event);
            Clear();
            await InspectAsync();
            if (result.ServerId is not null) status.Text = t("Return accepted: ", "برگشت ثبت شد: ", "بېرته ورکړه ثبت شوه: ") + result.ServerId;
        });
        retry.Click += async (_, _) => await RunAsync(async () =>
        {
            if (!pending || MessageBox.Show(window, t("Retry exact original purchase?", "درخواست اصلی دوباره ارسال شود؟", "اصلي پېرود بیا ولېږئ؟"),
                window.Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            var result = await journal.RetryAsync();
            Clear();
            await InspectAsync();
            if (result?.ServerId is not null) status.Text = t("Purchase accepted: ", "خرید ثبت شد: ", "پېرود ثبت شو: ") + result.ServerId;
        });
        timer.Tick += async (_, _) => await RunAsync(async () =>
        {
            if (!(await workspace.VerifyCurrentAsync()).Matches(scope)) throw new InvalidOperationException();
        });
        window.Loaded += async (_, _) => { await RunAsync(InspectAsync); if (valid) timer.Start(); };
        window.Closing += (_, args) => { if (busy) args.Cancel = true; else { timer.Stop(); Clear(); } };
        window.ShowDialog();
    }
}
