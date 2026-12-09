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
    internal static void Show(Window owner, ConnectedWindowsWorkspace workspace, ProtectedConnectedPurchaseJournal journal, ProtectedConnectedAdjustmentJournal adjustments, BranchSyncScope scope, Func<string, string, string, string> t, bool online = false)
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
        var delta = new TextBox { MaxLength = 16 };
        var adjustReason = new TextBox { MaxLength = 500 };
        var adjustCode = new ComboBox { ItemsSource = new[] { "count_correction", "damage", "other" }, SelectedIndex = 0 };
        var adjust = new Button { Content = t("Confirm stock adjustment", "تأیید تعدیل موجودی", "د زېرمې سمون تایید کړئ") };
        var retryAdjustment = new Button { Content = t("Retry original adjustment", "تلاش دوباره تعدیل اصلی", "اصلي سمون بیا ولېږئ") };
        var returnButton = new Button { Content = t("Return selected invoice", "برگشت خرید انتخاب‌شده", "ټاکل شوی پېرود بېرته ورکړئ") };
        var reverse = new Button { Content = t("Reverse unpaid purchase", "معکوس‌سازی خرید پرداخت‌نشده", "ناورکړل شوی پېرود بېرته واړوئ") };
        var loadDrafts = new Button { Content = t("Load correction drafts", "دریافت پیش‌نویس اصلاح", "د سمون مسودې راوړئ") };
        var drafts = new ComboBox { DisplayMemberPath = nameof(ConnectedCorrectionChoice.Label) };
        var editDraft = new Button { Content = t("Edit selected correction draft", "ویرایش پیش‌نویس اصلاح", "ټاکل شوې مسوده سمه کړئ") };
        var medicineQuery = new TextBox { MaxLength = 120 };
        var searchMedicines = new Button { Content = t("Find active medicine", "جستجوی دوای فعال", "فعال درمل ولټوئ") };
        var medicineChoices = new ComboBox { DisplayMemberPath = nameof(NativeCorrectionMedicine.Label) };
        var addMedicine = new Button { Content = t("Add medicine to correction", "افزودن دوا به اصلاح", "سمون ته درمل زیات کړئ") };
        var draftPanel = new StackPanel();
        var dueDate = new TextBox { MaxLength = 10 };
        var complete = new Button { Content = t("Confirm corrected purchase", "تأیید خرید اصلاح‌شده", "سم شوی پېرود تایید کړئ") };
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
            new TextBlock { Text = online ? t("Online transactions require explicit current server authorization.", "معاملات آنلاین نیازمند اجازه فعلی سرور است.", "آنلاین معاملې د سرور اوسنۍ اجازه غواړي.") : t("Disposable server only. Return transactions require explicit server authorization.", "فقط سرور آزمایشی؛ برگشت خرید نیازمند اجازه سرور است.", "یوازې ازمایښتي سرور؛ بېرته ورکړه د سرور اجازه غواړي."), TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = t("Stock location", "محل ذخیره", "د زېرمې ځای") }, locations,
            new TextBlock { Text = t("Search medicine, batch or invoice number", "جستجوی دوا، بچ یا شماره بل", "درمل، بسته یا بل ولټوئ") }, query, refresh,
            new TextBlock { Text = t("Inventory batches", "بچ‌های موجودی", "د زېرمې بستې") }, stock,
            new TextBlock { Text = t("Quantity change (+/-)", "تغییر تعداد (+/-)", "د مقدار بدلون (+/-)") }, delta, adjustCode,
            new TextBlock { Text = t("Adjustment reason", "دلیل تعدیل", "د سمون دلیل") }, adjustReason, adjust, retryAdjustment,
            new TextBlock { Text = t("Supplier invoices", "بل‌های عرضه‌کننده", "د عرضه کوونکي بلونه") }, invoices, returnButton, sources,
            new TextBlock { Text = t("Return quantity", "تعداد برگشت", "د بېرته ورکړې مقدار") }, quantity, landed,
            new TextBlock { Text = t("Reason", "دلیل", "دلیل") }, reason,
            new TextBlock { Text = t("Settlement (credit/bank/cash)", "تسویه (اعتبار/بانک/نقد)", "تصفیه (اعتبار/بانک/نغدي)") }, settle,
            new TextBlock { Text = t("Refund reference (if applicable)", "مرجع بازپرداخت", "د بېرته ورکړې مرجع") }, reference, post, reverse, loadDrafts, drafts, editDraft, medicineQuery, searchMedicines, medicineChoices, addMedicine, draftPanel,
            new TextBlock { Text = t("Due date (yyyy-MM-dd)", "تاریخ سررسید", "د ورکړې نېټه") }, dueDate, complete, retry, status })
            panel.Children.Add(control);
        var busy = false;
        var valid = true;
        var pending = false;
        var adjustmentPending = false;
        var inspected = false;
        ConnectedStockSnapshot? snapshot = null;
        ConnectedPurchaseInvoice? selectedInvoice = null;
        ConnectedCorrectionDraft? activeDraft = null;
        var draftRows = new List<(NativeCorrectionDraftLine Line, StackPanel Panel, TextBox Quantity, TextBox Cost, TextBox Discount, TextBox Landed, TextBox Batch, TextBox Manufacture, TextBox Expiry, TextBox Price)>();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        void Clear()
        {
            snapshot = null;
            selectedInvoice = null;
            activeDraft = null;
            draftRows.Clear();
            draftPanel.Children.Clear();
            medicineChoices.ItemsSource = null;
            medicineQuery.Clear();
            drafts.ItemsSource = null;
            dueDate.Clear();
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
            var canPurchase = valid && inspected && !busy && !pending && snapshot?.PurchaseWriteEnabled == true;
            reverse.IsEnabled = canPurchase && invoices.SelectedItem is ConnectedPurchaseInvoice { Paid: 0, Currency: "AFN", Status: "open" };
            loadDrafts.IsEnabled = drafts.IsEnabled = canPurchase;
            editDraft.IsEnabled = canPurchase && drafts.SelectedItem is ConnectedCorrectionChoice;
            complete.IsEnabled = canPurchase && activeDraft is not null;
            draftPanel.IsEnabled = dueDate.IsEnabled = canPurchase;
            medicineQuery.IsEnabled = searchMedicines.IsEnabled = medicineChoices.IsEnabled = canPurchase && activeDraft is not null;
            addMedicine.IsEnabled = canPurchase && activeDraft is not null && medicineChoices.SelectedItem is NativeCorrectionMedicine && draftRows.Count < 250;
            adjust.IsEnabled = valid && inspected && !busy && !adjustmentPending && !pending && snapshot?.AdjustmentWriteEnabled == true &&
                stock.SelectedItem is ConnectedStockBatch { Status: not "recalled" };
            retryAdjustment.IsEnabled = valid && inspected && !busy && adjustmentPending;
            delta.IsEnabled = adjustReason.IsEnabled = adjustCode.IsEnabled = valid && !busy && !adjustmentPending && !pending;
            retry.IsEnabled = valid && inspected && !busy && pending;
            sources.IsEnabled = quantity.IsEnabled = reason.IsEnabled = reference.IsEnabled = landed.IsEnabled = settle.IsEnabled = valid && !busy && !pending;
        }
        async Task InspectAsync()
        {
            var original = await journal.InspectAsync();
            pending = original is { ServerId: null };
            adjustmentPending = await adjustments.InspectAsync() is { ServerId: null };
            inspected = true;
            if (adjustmentPending) status.Text = t("Unresolved adjustment retained.", "تعدیل حل‌نشده محفوظ است.", "ناحل شوی سمون ساتل شوی.");
            if (pending) status.Text = t("Unresolved purchase retained. Retry only the original.", "خرید حل‌نشده محفوظ است. فقط درخواست اصلی را بفرستید.", "ناحل شوی پېرود ساتل شوی. یوازې اصلي غوښتنه ولېږئ.");
        }
        async Task RunAsync(Func<Task> action)
        {
            if (busy || !valid) return;
            busy = true;
            locations.IsEnabled = query.IsEnabled = invoices.IsEnabled = stock.IsEnabled = false;
            Update();
            try { await action(); }
            catch
            {
                valid = false;
                Clear();
                timer.Stop();
                status.Text = t("Access unavailable. Close this window and sign in again.", "دسترسی ممکن نیست. پنجره را بسته دوباره وارد شوید.", "لاسرسی نشته. کړکۍ وتړئ او بیا ننوځئ.");
            }
            finally { busy = false; locations.IsEnabled = query.IsEnabled = invoices.IsEnabled = stock.IsEnabled = valid; Update(); }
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
        stock.SelectionChanged += (_, _) => Update();
        adjust.Click += async (_, _) => await RunAsync(async () =>
        {
            if (pending || adjustmentPending || snapshot?.AdjustmentWriteEnabled != true ||
                stock.SelectedItem is not ConnectedStockBatch batch || locations.SelectedItem is not string location ||
                adjustCode.SelectedItem is not string code || !decimal.TryParse(delta.Text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var change) || change == 0 || batch.Available + change < 0 || string.IsNullOrWhiteSpace(adjustReason.Text))
                return;
            var original = ConnectedOnlineAdjustment.Create(scope, location, batch, change, code, adjustReason.Text, DateTimeOffset.UtcNow);
            if (MessageBox.Show(window, t("Confirm stock change: ", "تغییر موجودی را تأیید کنید: ", "د زېرمې بدلون تایید کړئ: ") +
                $"{batch.Medicine} / {batch.BatchNumber} / {batch.Available:0.####} → {batch.Available + change:0.####}", window.Title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            var result = await adjustments.SubmitAsync(original);
            Clear();
            await InspectAsync();
            if (result.ServerId is not null) status.Text = t("Adjustment accepted: ", "تعدیل ثبت شد: ", "سمون ثبت شو: ") + result.ServerId;
        });
        retryAdjustment.Click += async (_, _) => await RunAsync(async () =>
        {
            if (!adjustmentPending || MessageBox.Show(window, t("Retry exact retained adjustment?", "تعدیل اصلی دوباره ارسال شود؟", "اصلي سمون بیا ولېږئ؟"),
                window.Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            var result = await adjustments.RetryAsync();
            Clear();
            await InspectAsync();
            if (result?.ServerId is not null) status.Text = t("Adjustment accepted: ", "تعدیل ثبت شد: ", "سمون ثبت شو: ") + result.ServerId;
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
        reverse.Click += async (_, _) => await RunAsync(async () =>
        {
            if (pending || snapshot?.PurchaseWriteEnabled != true || invoices.SelectedItem is not ConnectedPurchaseInvoice invoice ||
                locations.SelectedItem is not string location || string.IsNullOrWhiteSpace(reason.Text)) return;
            var original = await workspace.ReadCorrectionOriginalAsync(location, invoice);
            var command = NativePurchaseCommand.Correction(scope.TenantId, scope.UserId, scope.Revision, Guid.NewGuid(),
                original.BusinessDate, invoice.OrderId, invoice.Id, invoice.SupplierId, location, original.ReceiptIds,
                original.Total, reason.Text, DateTimeOffset.UtcNow);
            if (MessageBox.Show(window, t("Reverse original stock and liability, and create a replacement draft? AFN ", "موجودی و بدهی اصلی معکوس و پیش‌نویس جایگزین ساخته شود؟ ", "اصلي زېرمه او پور بېرته واړوو او نوې مسوده جوړه کړو؟ ") +
                original.Total.ToString("0.####", CultureInfo.InvariantCulture), window.Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            var result = await journal.SubmitAsync(command.Event);
            Clear();
            await InspectAsync();
            if (result.ServerId is not null) status.Text = t("Replacement draft created. Reload records to continue: ", "پیش‌نویس جایگزین ساخته شد: ", "بدیله مسوده جوړه شوه: ") + result.ServerId;
        });
        drafts.SelectionChanged += (_, _) =>
        {
            activeDraft = null;
            draftRows.Clear();
            draftPanel.Children.Clear();
            medicineChoices.ItemsSource = null;
            medicineQuery.Clear();
            Update();
        };
        loadDrafts.Click += async (_, _) => await RunAsync(async () =>
        {
            if (pending || locations.SelectedItem is not string location) return;
            drafts.ItemsSource = await workspace.ReadCorrectionChoicesAsync(location);
            drafts.SelectedIndex = -1;
        });
        editDraft.Click += async (_, _) => await RunAsync(async () =>
        {
            if (pending || locations.SelectedItem is not string location || drafts.SelectedItem is not ConnectedCorrectionChoice choice) return;
            var loaded = await workspace.ReadCorrectionDraftAsync(location, choice.Id);
            activeDraft = loaded;
            draftRows.Clear();
            draftPanel.Children.Clear();
            dueDate.Text = loaded.BusinessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            medicineChoices.ItemsSource = null;
            medicineQuery.Clear();
            foreach (var line in loaded.Draft.ExpectedLines) AddDraftRow(line);
        });
        void AddDraftRow(NativeCorrectionDraftLine line)
        {
            var linePanel = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            draftPanel.Children.Add(linePanel);
            linePanel.Children.Add(new TextBlock { Text = line.Description, FontWeight = FontWeights.Bold });
            TextBox Field(string label, string value, int max = 24)
            {
                linePanel.Children.Add(new TextBlock { Text = label });
                var field = new TextBox { Text = value, MaxLength = max };
                linePanel.Children.Add(field);
                return field;
            }
            string Num(decimal n) => n.ToString("0.####", CultureInfo.InvariantCulture);
            draftRows.Add((line, linePanel, Field(t("Quantity", "تعداد", "مقدار"), Num(line.Quantity)),
                Field(t("Unit cost", "قیمت خرید", "د پېرود بیه"), Num(line.Cost)),
                Field(t("Discount", "تخفیف", "تخفیف"), Num(line.Discount)),
                Field(t("Landed cost", "هزینه جانبی", "اضافي لګښت"), Num(line.Landed)),
                Field(t("Batch number (optional)", "شماره بچ (اختیاری)", "د بستې شمېره (اختیاري)"), "", 120),
                Field(t("Manufactured (yyyy-MM-dd, optional)", "تاریخ تولید (اختیاری)", "د تولید نېټه (اختیاري)"), "", 10),
                Field(t("Expiry (yyyy-MM-dd, optional)", "تاریخ انقضا (اختیاری)", "د پای نېټه (اختیاري)"), "", 10),
                Field(t("Sale price (optional)", "قیمت فروش (اختیاری)", "د پلور بیه (اختیاري)"), "")));
            var remove = new Button { Content = t("Remove from replacement", "حذف از جایگزین", "له بدیل څخه لرې کړئ") };
            linePanel.Children.Add(remove);
            remove.Click += (_, _) =>
            {
                if (busy || pending || adjustmentPending || activeDraft is null) return;
                draftRows.RemoveAll(x => ReferenceEquals(x.Panel, linePanel));
                draftPanel.Children.Remove(linePanel);
                Update();
            };
        }
        medicineChoices.SelectionChanged += (_, _) => Update();
        medicineQuery.TextChanged += (_, _) => { medicineChoices.ItemsSource = null; Update(); };
        searchMedicines.Click += async (_, _) => await RunAsync(async () =>
        {
            if (pending || adjustmentPending || activeDraft is not { } loaded || locations.SelectedItem is not string location ||
                loaded.Draft.Location != location || string.IsNullOrWhiteSpace(medicineQuery.Text)) return;
            var result = await workspace.SearchCorrectionMedicinesAsync(location, loaded.Draft.Id, medicineQuery.Text.Trim());
            medicineChoices.ItemsSource = result.Medicines;
            medicineChoices.SelectedIndex = -1;
            if (result.HasMore) status.Text = t("Refine medicine search.", "جستجوی دوا را دقیق‌تر کنید.", "د درملو لټون دقیق کړئ.");
        });
        addMedicine.Click += (_, _) =>
        {
            if (busy || pending || adjustmentPending || activeDraft is null || medicineChoices.SelectedItem is not NativeCorrectionMedicine medicine ||
                draftRows.Count >= 250) return;
            if (draftRows.Any(x => x.Line.MedicineId == medicine.Id))
            {
                status.Text = t("Medicine already exists in the replacement.", "دوا در جایگزین موجود است.", "درمل لا په بدیل کې شته.");
                return;
            }
            AddDraftRow(new NativeCorrectionDraftLine("", medicine.Id, medicine.Label, 1m, 0m, 0m, 0m));
            Update();
        };
        complete.Click += async (_, _) => await RunAsync(async () =>
        {
            if (pending || activeDraft is not { } loaded || locations.SelectedItem is not string location || location != loaded.Draft.Location) return;
            decimal Amount(TextBox field)
            {
                if (!decimal.TryParse(field.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) ||
                    n < 0 || n > 999999999999m || decimal.Round(n, 4) != n) throw new ArgumentException("Invalid amount.");
                return n;
            }
            DateOnly? Date(TextBox field) => string.IsNullOrWhiteSpace(field.Text) ? null :
                DateOnly.TryParseExact(field.Text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : throw new ArgumentException("Invalid date.");
            NativePurchaseCommand command;
            try
            {
                var lines = draftRows.Select(r => r.Line with { Quantity = Amount(r.Quantity), Cost = Amount(r.Cost),
                    Discount = Amount(r.Discount), Landed = Amount(r.Landed), BatchNumber = string.IsNullOrWhiteSpace(r.Batch.Text) ? null : r.Batch.Text.Trim(),
                    ManufacturedAt = Date(r.Manufacture), ExpiresAt = Date(r.Expiry), SalePrice = string.IsNullOrWhiteSpace(r.Price.Text) ? null : Amount(r.Price) }).ToArray();
                if (lines.Length == 0 || lines.Any(x => x.Quantity <= 0 || x.Discount > x.Quantity * x.Cost)) throw new ArgumentException("Invalid quantity or discount.");
                command = NativePurchaseCommand.CompleteCorrection(scope.TenantId, scope.UserId, scope.Revision, Guid.NewGuid(),
                    loaded.BusinessDate, loaded.Draft, lines, Date(dueDate) ?? throw new ArgumentException("Due date required."), DateTimeOffset.UtcNow);
                var total = lines.Sum(x => x.Quantity * x.Cost - x.Discount + x.Landed);
                if (total <= 0 || total > 999999999999m) throw new ArgumentException("Invalid total.");
                if (MessageBox.Show(window, t("Post corrected receipt and invoice? Calculated AFN ", "رسید و بل اصلاح‌شده ثبت شود؟ ", "سم شوی رسید او بل ثبت شي؟ ") +
                    total.ToString("0.####", CultureInfo.InvariantCulture), window.Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            }
            catch (ArgumentException)
            {
                status.Text = t("Review quantities, amounts and dates.", "تعداد، مبالغ و تاریخ‌ها را بررسی کنید.", "مقدارونه، پیسې او نېټې وګورئ.");
                return;
            }
            var result = await journal.SubmitAsync(command.Event);
            Clear();
            await InspectAsync();
            if (result.ServerId is not null) status.Text = t("Corrected invoice accepted: ", "بل اصلاح‌شده ثبت شد: ", "سم شوی بل ثبت شو: ") + result.ServerId;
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
