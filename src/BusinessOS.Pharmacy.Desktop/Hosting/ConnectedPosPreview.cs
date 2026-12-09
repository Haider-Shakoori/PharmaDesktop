using System.Globalization;
using System.Windows;
using System.Windows.Controls;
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
        var totalLabel = new TextBlock { FontWeight = FontWeights.Bold };
        var checkout = new Button { Content = t("Confirm exact cash sale", "تأیید فروش نقدی", "نغدي پلور تایید کړئ") };
        var retry = new Button { Content = t("Retry retained original", "تلاش دوباره درخواست اصلی", "اصلي غوښتنه بیا ولېږئ") };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        foreach (var control in new UIElement[] {
            new TextBlock { Text = online ? t("Online non-prescription, fixed-price cash sales only.", "فروش نقدی آنلاین ادویه بدون نسخه با قیمت ثابت.", "یوازې بې نسخې ثابت قیمت آنلاین نغدي پلور.") : t("Disposable server only. Non-prescription, fixed-price cash sales only.", "فقط سرور آزمایشی؛ فروش نقدی ادویه بدون نسخه با قیمت ثابت.", "یوازې ازمایښتي سرور؛ بې نسخې ثابت قیمت نغدي پلور."), TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = t("Stock location", "محل ذخیره", "د زېرمې ځای") }, locations, query, search, results,
            new TextBlock { Text = t("Quantity", "تعداد", "مقدار") }, quantity, add, cartList, remove, totalLabel, checkout, retry, status })
            panel.Children.Add(control);
        var cart = new Dictionary<string, CartLine>(StringComparer.Ordinal);
        var busy = false;
        var ready = false;
        var pending = false;
        var closed = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        decimal Total() => cart.Values.Sum(x => x.Quantity * x.Medicine.PriceMin);
        void Refresh()
        {
            cartList.ItemsSource = cart.Values.ToArray();
            totalLabel.Text = Total().ToString("0.####", CultureInfo.InvariantCulture) + " AFN";
            locations.IsEnabled = ready && !busy && !pending;
            query.IsEnabled = search.IsEnabled = ready && !busy && !pending && locations.SelectedItem is string;
            add.IsEnabled = query.IsEnabled && results.SelectedItem is MedicineRow;
            remove.IsEnabled = ready && !busy && !pending && cartList.SelectedItem is CartLine;
            checkout.IsEnabled = ready && !busy && !pending && cart.Count > 0;
            retry.IsEnabled = ready && !busy && pending;
        }
        async Task InspectAsync()
        {
            var retained = await journal.InspectAsync();
            pending = retained is { ServerId: null };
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
                cart.Clear();
                results.ItemsSource = null;
                status.Text = t("Operation unavailable. Close and sign in again. Any retained original stays protected.", "عملیات ممکن نیست. دوباره وارد شوید. درخواست اصلی محفوظ است.", "کار ممکن نه دی. بیا ننوځئ. اصلي غوښتنه خوندي ده.");
            }
            finally { busy = false; Refresh(); }
        }
        locations.SelectionChanged += (_, _) => { cart.Clear(); results.ItemsSource = null; Refresh(); };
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
            if (MessageBox.Show(window, t("Confirm exact cash received: ", "نقد دریافتی را تأیید کنید: ", "ترلاسه شوې نغدې تایید کړئ: ") + total.ToString("0.####", CultureInfo.InvariantCulture) + " AFN",
                window.Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            var key = Guid.NewGuid().ToString("D");
            var textTotal = total.ToString("0.####", CultureInfo.InvariantCulture);
            var original = new CloudSyncOutboxItem(key, scope.TenantId, scope.UserId, "sale.completed", key,
                JsonSerializer.Serialize(new { idempotency_key = key, local_id = key, cashier_user_id = scope.UserId,
                    stock_location_id = location, expected_checkout_total = textTotal,
                    lines = cart.Values.Select(x => new { medicine_id = x.Medicine.Id, quantity = x.Quantity.ToString("0.####", CultureInfo.InvariantCulture) }).ToArray(),
                    payments = new[] { new { method = "cash", amount = textTotal } } }), 0, DateTimeOffset.UtcNow);
            await RunAsync(async () =>
            {
                var result = await journal.SubmitAsync(original);
                cart.Clear();
                results.ItemsSource = null;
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
        window.Closing += (_, args) => { if (busy) args.Cancel = true; else { closed = true; timer.Stop(); cart.Clear(); results.ItemsSource = null; } };
        Refresh();
        window.ShowDialog();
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
