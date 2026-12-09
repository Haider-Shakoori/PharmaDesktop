using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using BusinessOS.Pharmacy.Licensing;
using System.Windows.Threading;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Sync;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

/// <summary>Test-only cash checkout on the pinned disposable server, never the local pharmacy DB.</summary>
internal static class ConnectedPosPreview
{
    internal static void Show(Window owner, ConnectedWindowsWorkspace workspace, ConnectedWindowsSaleJournal journal,
        BranchSyncScope scope, Func<string, string, string, string> t, bool online = false)
    {
        var window = new Window { Owner = owner, Title = online ? t("Darmaltoon — Online POS", "فروش آنلاین", "آنلاین پلور") : t("Darmaltoon — Test POS", "فروش آزمایشی", "ازمایښتي پلور"),
            Width = 680, Height = 720, WindowStartupLocation = WindowStartupLocation.CenterOwner, FlowDirection = owner.FlowDirection };
        var panel = new StackPanel { Margin = new Thickness(16) };
        window.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var locations = new ComboBox { ItemsSource = scope.LocationIds, SelectedIndex = scope.LocationIds.Count == 1 ? 0 : -1 };
        var query = new TextBox { MaxLength = 120 };
        var search = new Button { Content = t("Search medicine", "جستجوی دوا", "درمل ولټوئ") };
        var results = new ListBox { Height = 150, DisplayMemberPath = nameof(MedicineRow.Label) };
        var quantity = new TextBox { Text = "1", MaxLength = 12 };
        var add = new Button { Content = t("Add to cart", "افزودن به سبد", "ټوکرۍ ته زیات کړئ") };
        var cartList = new ListBox { Height = 125, DisplayMemberPath = nameof(CartLine.Label) };
        var remove = new Button { Content = t("Remove selected", "حذف انتخاب", "ټاکل شوی لرې کړئ") };
        var hold = new Button { Content = t("Hold cart", "نگهداری سبد", "ټوکرۍ وساتئ") };
        var heldList = new ComboBox { DisplayMemberPath = nameof(HeldCart.Label) };
        var resume = new Button { Content = t("Resume held cart", "ادامه سبد نگهداری‌شده", "ساتل شوې ټوکرۍ بیا پیل کړئ") };
        var discard = new Button { Content = t("Discard held cart", "حذف سبد نگهداری‌شده", "ساتل شوې ټوکرۍ لرې کړئ") };
        var print = new Button { Content = t("Print last confirmed receipt", "چاپ آخرین رسید تأییدشده", "وروستی تایید شوی رسید چاپ کړئ") };
        var totalLabel = new TextBlock { FontWeight = FontWeights.Bold };
        var customerQuery = new TextBox { MaxLength = 120 };
        var customerSearch = new Button { Content = t("Find customer", "جستجوی مشتری", "پېرودونکی ولټوئ") };
        var customers = new ComboBox { DisplayMemberPath = nameof(ConnectedPosCustomer.Label) };
        var walkIn = new Button { Content = t("Clear customer (walk-in)", "حذف مشتری (نقدی)", "پېرودونکی پاک کړئ") };
        var credit = new CheckBox { Content = t("Use customer credit", "فروش قرض", "پور پلور") };
        var cashReceived = new TextBox { MaxLength = 20, Text = "0" };
        var rxReference = new TextBox { MaxLength = 120 };
        var prescriber = new TextBox { MaxLength = 160 };
        var rxDate = new TextBox { MaxLength = 10 };
        var rxReviewed = new CheckBox { Content = t("I have reviewed the original prescription", "نسخه اصلی را بررسی کرده‌ام", "اصلي نسخه مې کتلي ده") };
        var rxPanel = new StackPanel { Visibility = Visibility.Collapsed };
        foreach (var control in new UIElement[] {
            new TextBlock { Text = t("Prescription reference", "مرجع نسخه", "د نسخې مرجع") }, rxReference,
            new TextBlock { Text = t("Prescriber name", "نام تجویزکننده", "د نسخه لیکونکي نوم") }, prescriber,
            new TextBlock { Text = t("Prescription date (yyyy-MM-dd)", "تاریخ نسخه", "د نسخې نېټه") }, rxDate, rxReviewed })
            rxPanel.Children.Add(control);
        var checkout = new Button { Content = t("Confirm exact sale", "تأیید فروش", "پلور تایید کړئ") };
        var retry = new Button { Content = t("Retry retained original", "تلاش دوباره درخواست اصلی", "اصلي غوښتنه بیا ولېږئ") };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        foreach (var control in new UIElement[] {
            new TextBlock { Text = online ? t("Fixed-price sales; prescription medicines require pharmacist review.", "فروش با قیمت ثابت؛ ادویه نسخه‌ای نیاز به بررسی داروساز دارد.", "ثابت قیمت پلور؛ نسخه لرونکي درمل د درمل جوړونکي کتنې ته اړتیا لري.") : t("Disposable server only. Prescription medicines require pharmacist review.", "فقط سرور آزمایشی؛ ادویه نسخه‌ای نیاز به بررسی داروساز دارد.", "یوازې ازمایښتي سرور؛ نسخه لرونکي درمل کتنې ته اړتیا لري."), TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = t("Stock location", "محل ذخیره", "د زېرمې ځای") }, locations, query, search, results,
            new TextBlock { Text = t("Quantity", "تعداد", "مقدار") }, quantity, add, cartList, remove, totalLabel, hold, heldList, resume, discard, customerQuery, customerSearch, customers, walkIn, credit,
            new TextBlock { Text = t("Cash portion of credit sale", "بخش نقدی فروش قرض", "د پور پلور نغدي برخه") }, cashReceived, rxPanel, checkout, retry, print, status })
            panel.Children.Add(control);
        var cart = new Dictionary<string, CartLine>(StringComparer.Ordinal);
        var held = new List<HeldCart>();
        ConnectedSaleIntent? accepted = null;
        var holdSequence = 0;
        var busy = false;
        var ready = false;
        var pending = false;
        var creditAllowed = false;
        var closed = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        decimal Total() => cart.Values.Sum(x => x.Quantity * x.Medicine.PriceMin);
        void Refresh()
        {
            var selectedLine = (cartList.SelectedItem as CartLine)?.Medicine.Id;
            cartList.ItemsSource = cart.Values.ToArray();
            if (selectedLine is not null && cart.TryGetValue(selectedLine, out var selected)) cartList.SelectedItem = selected;
            totalLabel.Text = Total().ToString("0.####", CultureInfo.InvariantCulture) + " AFN";
            locations.IsEnabled = ready && !busy && !pending;
            query.IsEnabled = search.IsEnabled = ready && !busy && !pending && locations.SelectedItem is string;
            add.IsEnabled = query.IsEnabled && results.SelectedItem is MedicineRow;
            remove.IsEnabled = ready && !busy && !pending && cartList.SelectedItem is CartLine;
            var needsRx = cart.Values.Any(x => x.Medicine.PrescriptionRequired);
            rxPanel.Visibility = needsRx ? Visibility.Visible : Visibility.Collapsed;
            rxPanel.IsEnabled = ready && !busy && !pending && needsRx;
            if (!needsRx) ClearPrescription();
            checkout.IsEnabled = ready && !busy && !pending && cart.Count > 0;
            customerQuery.IsEnabled = customerSearch.IsEnabled = customers.IsEnabled = walkIn.IsEnabled = ready && !busy && !pending && locations.SelectedItem is string;
            credit.IsEnabled = customers.IsEnabled && creditAllowed && customers.SelectedItem is ConnectedPosCustomer;
            cashReceived.IsEnabled = credit.IsEnabled && credit.IsChecked == true;
            hold.IsEnabled = ready && !busy && !pending && cart.Count > 0 && held.Count < 10 && locations.SelectedItem is string;
            heldList.IsEnabled = ready && !busy && !pending;
            resume.IsEnabled = heldList.IsEnabled && cart.Count == 0 && heldList.SelectedItem is HeldCart h && Equals(locations.SelectedItem, h.Location);
            discard.IsEnabled = heldList.IsEnabled && heldList.SelectedItem is HeldCart;
            print.IsEnabled = ready && !busy && !pending && accepted is not null;
            retry.IsEnabled = ready && !busy && pending;
        }
        async Task InspectAsync()
        {
            var retained = await journal.InspectAsync();
            pending = retained is { ServerId: null };
            accepted = retained is { ServerId: not null } && retained.ScopeRevision == scope.Revision ? retained : null;
            if (pending)
                status.Text = t("Unresolved original sale. Retry only the retained request: ", "فروش حل‌نشده. فقط درخواست اصلی را دوباره بفرستید: ", "ناحل شوی پلور. یوازې اصلي غوښتنه بیا ولېږئ: ") + retained!.Original.IdempotencyKey;
            ready = true;
        }
        async Task RunAsync(Func<Task> action)
        {
            if (busy || closed) return;
            busy = true;
            Refresh();
            try { await action(); }
            catch
            {
                ready = false;
                accepted = null;
                held.Clear();
                heldList.ItemsSource = null;
                cart.Clear();
                results.ItemsSource = null;
                ClearCustomer();
                status.Text = t("Operation unavailable. Close and sign in again. Any retained original stays protected.", "عملیات ممکن نیست. دوباره وارد شوید. درخواست اصلی محفوظ است.", "کار ممکن نه دی. بیا ننوځئ. اصلي غوښتنه خوندي ده.");
            }
            finally { busy = false; Refresh(); }
        }
        void ClearPrescription() { rxReference.Clear(); prescriber.Clear(); rxDate.Clear(); rxReviewed.IsChecked = false; }
        void ClearCustomer()
        {
            customers.ItemsSource = null;
            creditAllowed = false;
            credit.IsChecked = false;
            cashReceived.Text = "0";
        }
        locations.SelectionChanged += (_, _) => { cart.Clear(); results.ItemsSource = null; ClearCustomer(); Refresh(); };
        void RefreshHeld()
        {
            heldList.ItemsSource = held.ToArray();
            heldList.SelectedIndex = -1;
            Refresh();
        }
        heldList.SelectionChanged += (_, _) => Refresh();
        hold.Click += (_, _) =>
        {
            if (!ready || busy || pending || cart.Count == 0 || held.Count >= 10 || locations.SelectedItem is not string location) return;
            if (MessageBox.Show(window, t("Hold items only for this session? Customer and payment selection will be cleared; stock is not reserved.", "فقط اقلام برای این نشست نگهداری شوند؟ مشتری و پرداخت پاک شده و موجودی رزرو نمی‌شود.", "یوازې توکي د دې ناستې لپاره وساتو؟ پېرودونکی او تادیه پاکېږي؛ زېرمه نه ساتل کېږي."),
                window.Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            held.Add(new HeldCart(++holdSequence, location, cart.Values.ToArray()));
            cart.Clear();
            results.ItemsSource = null;
            ClearCustomer();
            customerQuery.Clear();
            RefreshHeld();
        };
        discard.Click += (_, _) =>
        {
            if (!ready || busy || pending || heldList.SelectedItem is not HeldCart h) return;
            if (MessageBox.Show(window, t("Discard selected held cart?", "سبد انتخاب‌شده حذف شود؟", "ټاکل شوې ساتل شوې ټوکرۍ لرې شي؟"),
                window.Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            held.Remove(h);
            RefreshHeld();
        };
        resume.Click += async (_, _) => await RunAsync(async () =>
        {
            if (pending || cart.Count != 0 || heldList.SelectedItem is not HeldCart h ||
                locations.SelectedItem is not string location || h.Location != location) return;
            var restored = new Dictionary<string, CartLine>(StringComparer.Ordinal);
            foreach (var line in h.Lines)
            {
                var catalog = await workspace.SearchPosAsync(location, line.Medicine.Code);
                var medicine = catalog.Items.SingleOrDefault(x => x.Id == line.Medicine.Id);
                if (medicine is null || medicine.Available < line.Quantity || medicine.PriceMin != medicine.PriceMax ||
                    medicine.PriceMin != line.Medicine.PriceMin || medicine.PrescriptionRequired != line.Medicine.PrescriptionRequired)
                {
                    status.Text = t("Held cart price or stock changed. Discard it and rebuild from current catalog.", "قیمت یا موجودی تغییر کرده؛ سبد را حذف و دوباره بسازید.", "بیه یا زېرمه بدله شوې؛ ټوکرۍ لرې او بیا جوړه کړئ.");
                    return;
                }
                restored.Add(medicine.Id, new(medicine, line.Quantity));
            }
            ClearCustomer();
            customerQuery.Clear();
            foreach (var line in restored) cart.Add(line.Key, line.Value);
            held.Remove(h);
            RefreshHeld();
        });
        print.Click += async (_, _) => await RunAsync(async () =>
        {
            // Re-read the protected acceptance and verify live authority before using server receipt data.
            var retained = await journal.InspectAsync();
            if (retained is not { ServerId: not null } || retained.ScopeRevision != scope.Revision) return;
            using var original = JsonDocument.Parse(retained.Original.PayloadJson);
            var location = original.RootElement.GetProperty("stock_location_id").GetString() ?? "";
            var receipt = await workspace.ReadPosReceiptAsync(location, retained.ServerId, retained.Original.IdempotencyKey);
            var dialog = new PrintDialog();
            if (dialog.ShowDialog() != true) return;
            if (!(await workspace.VerifyCurrentAsync()).Matches(scope)) throw new InvalidOperationException();
            var document = new FlowDocument { FontSize = 12, PagePadding = new Thickness(12), FlowDirection = window.FlowDirection,
                PageWidth = dialog.PrintableAreaWidth, PageHeight = dialog.PrintableAreaHeight, ColumnWidth = double.PositiveInfinity };
            void Add(string text, bool bold = false) => document.Blocks.Add(new Paragraph(new Run(text)) { Margin = new Thickness(0, 2, 0, 2),
                FontWeight = bold ? FontWeights.Bold : FontWeights.Normal });
            Add("Darmaltoon", true);
            Add(t("Confirmed sale / current settlement", "فروش تأییدشده / تسویه فعلی", "تایید شوی پلور / اوسنۍ تصفیه"), true);
            Add(receipt.Number + " · " + receipt.BusinessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            if (receipt.Customer.Length > 0) Add(receipt.Customer);
            foreach (var line in receipt.Lines) Add($"{line.Description} × {line.Quantity:0.####} @ {line.UnitPrice:0.####} = {line.Total:0.####}");
            Add(t("Total", "مجموع", "ټول") + $": {receipt.Total:0.####} AFN", true);
            Add(t("Paid", "پرداخت‌شده", "ورکړل شوي") + $": {receipt.Paid:0.####} AFN");
            Add(t("Due", "باقی", "پاتې") + $": {receipt.Due:0.####} AFN");
            dialog.PrintDocument(((IDocumentPaginatorSource)document).DocumentPaginator, "Darmaltoon " + receipt.Number);
        });
        customers.SelectionChanged += (_, _) => { credit.IsChecked = false; cashReceived.Text = "0"; Refresh(); };
        credit.Checked += (_, _) => Refresh();
        credit.Unchecked += (_, _) => Refresh();
        walkIn.Click += (_, _) => { if (!busy && !pending) { ClearCustomer(); customerQuery.Clear(); Refresh(); } };
        customerSearch.Click += async (_, _) => await RunAsync(async () =>
        {
            if (locations.SelectedItem is not string location || string.IsNullOrWhiteSpace(customerQuery.Text)) return;
            ClearCustomer();
            var matches = await workspace.SearchPosCustomersAsync(location, customerQuery.Text.Trim());
            creditAllowed = matches.CreditEnabled;
            customers.ItemsSource = matches.Customers;
            customers.SelectedIndex = -1;
            status.Text = matches.HasMore ? t("Refine customer search.", "جستجوی مشتری را دقیق‌تر کنید.", "د پېرودونکي لټون دقیق کړئ.") : "";
        });
        results.SelectionChanged += (_, _) => { add.IsEnabled = ready && !busy && !pending && results.SelectedItem is MedicineRow; };
        cartList.SelectionChanged += (_, _) => { remove.IsEnabled = ready && !busy && !pending && cartList.SelectedItem is CartLine; };
        search.Click += async (_, _) => await RunAsync(async () =>
        {
            if (locations.SelectedItem is not string location || string.IsNullOrWhiteSpace(query.Text)) return;
            var catalog = await workspace.SearchPosAsync(location, query.Text.Trim());
            results.ItemsSource = catalog.Items.Select(x => new MedicineRow(x)).ToArray();
            status.Text = catalog.HasMore ? t("Refine the search for more results.", "جستجو را دقیق‌تر کنید.", "لټون دقیق کړئ.") : "";
        });
        add.Click += (_, _) =>
        {
            if (!ready || busy || pending || results.SelectedItem is not MedicineRow row ||
                !decimal.TryParse(quantity.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) ||
                amount <= 0 || amount != decimal.Truncate(amount) || row.Medicine.PriceMin != row.Medicine.PriceMax)
            {
                status.Text = t("Use a positive whole quantity and one current price.", "تعداد صحیح مثبت و قیمت ثابت انتخاب کنید.", "مثبت بشپړ مقدار او یو قیمت وکاروئ.");
                return;
            }
            var old = cart.GetValueOrDefault(row.Medicine.Id);
            var next = (old?.Quantity ?? 0) + amount;
            if (next > row.Medicine.Available || next > 99999999m || cart.Count >= 50 && old is null ||
                old is not null && old.Medicine.PriceMin != row.Medicine.PriceMin) return;
            if (Total() - (old?.Quantity ?? 0) * row.Medicine.PriceMin + next * row.Medicine.PriceMin > 999999999999m) return;
            cart[row.Medicine.Id] = new(row.Medicine, next);
            Refresh();
        };
        remove.Click += (_, _) =>
        {
            if (cartList.SelectedItem is CartLine line) cart.Remove(line.Medicine.Id);
            Refresh();
        };
        checkout.Click += async (_, _) =>
        {
            if (!ready || busy || pending || cart.Count == 0 || locations.SelectedItem is not string location) return;
            var total = Total();
            var customer = customers.SelectedItem as ConnectedPosCustomer;
            var cash = total;
            if (credit.IsChecked == true)
            {
                if (!creditAllowed || customer is null ||
                    !decimal.TryParse(cashReceived.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out cash) ||
                    cash < 0 || cash >= total || decimal.Round(cash, 4) != cash)
                {
                    status.Text = t("Select a customer and enter cash less than total.", "مشتری و مبلغ نقدی کمتر از مجموع انتخاب کنید.", "پېرودونکی او له ټول څخه کمې نغدې وټاکئ.");
                    return;
                }
            }
            var due = total - cash;
            string Num(decimal amount) => amount.ToString("0.####", CultureInfo.InvariantCulture);
            var needsRx = cart.Values.Any(x => x.Medicine.PrescriptionRequired);
            if (needsRx && (string.IsNullOrWhiteSpace(rxReference.Text) || string.IsNullOrWhiteSpace(prescriber.Text) ||
                !DateOnly.TryParseExact(rxDate.Text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) || rxReviewed.IsChecked != true))
            {
                status.Text = t("Complete pharmacist prescription review.", "بررسی نسخه توسط داروساز را تکمیل کنید.", "د درمل جوړونکي د نسخې کتنه بشپړه کړئ.");
                return;
            }
            if (MessageBox.Show(window, t("Confirm total / cash / credit (AFN): ", "مجموع / نقد / قرض را تأیید کنید: ", "ټول / نغدې / پور تایید کړئ: ") +
                $"{Num(total)} / {Num(cash)} / {Num(due)}" + (customer is null ? "" : "\n" + customer.Label),
                window.Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            var key = Guid.NewGuid().ToString("D");
            var payments = new List<object>();
            if (cash > 0) payments.Add(new { method = "cash", amount = Num(cash) });
            if (due > 0) payments.Add(new { method = "credit", amount = Num(due) });
            var original = new CloudSyncOutboxItem(key, scope.TenantId, scope.UserId, "sale.completed", key,
                JsonSerializer.Serialize(new { idempotency_key = key, local_id = key, cashier_user_id = scope.UserId,
                    stock_location_id = location, customer_id = customer?.Id, checkout_protocol = "connected_checkout_v2", expected_checkout_total = Num(total),
                    prescription_reference = needsRx ? rxReference.Text.Trim() : null,
                    prescriber_name = needsRx ? prescriber.Text.Trim() : null,
                    prescription_date = needsRx ? rxDate.Text : null,
                    prescription_reviewed = needsRx && rxReviewed.IsChecked == true,
                    lines = cart.Values.Select(x => new { medicine_id = x.Medicine.Id, quantity = Num(x.Quantity) }).ToArray(),
                    payments }), 0, DateTimeOffset.UtcNow);
            await RunAsync(async () =>
            {
                var result = await journal.SubmitAsync(original);
                cart.Clear();
                results.ItemsSource = null;
                ClearCustomer();
                await InspectAsync();
                if (result.ServerId is not null) status.Text = t("Accepted sale: ", "فروش ثبت شد: ", "پلور ثبت شو: ") + result.ServerId;
            });
        };
        retry.Click += async (_, _) => await RunAsync(async () =>
        {
            if (!pending || MessageBox.Show(window, t("Retry the exact retained original without changes?", "درخواست اصلی بدون تغییر دوباره ارسال شود؟", "اصلي غوښتنه بې بدلون بیا ولېږئ؟"),
                window.Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            var result = await journal.RetryAsync();
            await InspectAsync();
            if (result?.ServerId is not null) status.Text = t("Accepted sale: ", "فروش ثبت شد: ", "پلور ثبت شو: ") + result.ServerId;
        });
        timer.Tick += async (_, _) =>
        {
            if (busy || !ready) return;
            await RunAsync(async () => { if (!(await workspace.VerifyCurrentAsync()).Matches(scope)) throw new InvalidOperationException(); });
        };
        window.Loaded += async (_, _) => { await RunAsync(InspectAsync); if (!closed) timer.Start(); };
        window.Closing += (_, args) =>
        {
            if (busy) { args.Cancel = true; return; }
            if (held.Count > 0 && MessageBox.Show(window, t("Close and discard all session-only held carts?", "بستن و حذف همه سبدهای این نشست؟", "کړکۍ وتړو او ټولې ساتل شوې ټوکرۍ لرې کړو؟"),
                window.Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) { args.Cancel = true; return; }
            closed = true;
            timer.Stop();
            accepted = null;
            held.Clear();
            heldList.ItemsSource = null;
            cart.Clear();
            results.ItemsSource = null;
            ClearCustomer();
        };
        Refresh();
        window.ShowDialog();
    }
    private sealed record HeldCart(int Number, string Location, IReadOnlyList<CartLine> Lines)
    {
        public string Label => $"#{Number} · {Location} · {Lines.Count} · {Lines.Sum(x => x.Quantity * x.Medicine.PriceMin):0.####} AFN";
    }

    private sealed record MedicineRow(ConnectedPosMedicine Medicine)
    {
        public string Label => $"{Medicine.Name} | {Medicine.Code} | {Medicine.Available:0.####} {Medicine.Unit} | {Medicine.PriceMin:0.####}–{Medicine.PriceMax:0.####} AFN";
    }
    private sealed record CartLine(ConnectedPosMedicine Medicine, decimal Quantity)
    {
        public string Label => $"{Medicine.Name} × {Quantity:0.####} = {Quantity * Medicine.PriceMin:0.####} AFN";
    }
}
