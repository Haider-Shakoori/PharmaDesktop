using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using BusinessOS.Pharmacy.Sync;

namespace BusinessOS.Pharmacy.Desktop.Purchasing;

/// <summary>Connected purchase operations use only server identities and never
/// fall back to local inventory or accounting writes.</summary>
internal sealed class NativePurchasingWindow : Window
{
    private readonly NativeDesktopWorkspace workspace;
    private readonly Func<string, string, string, string> t;
    private readonly StackPanel form = new() { Margin = new Thickness(16) };
    private readonly ComboBox locations = new() { DisplayMemberPath = "Label" };
    private readonly ComboBox corrections = new() { DisplayMemberPath = "Label" };
    private readonly ComboBox returns = new() { DisplayMemberPath = "Label" };
    private readonly TextBox quantity = new() { Text = "1" };
    private readonly CheckBox refundable = new();
    private readonly TextBox reason = new() { MaxLength = 200 };
    private readonly ComboBox method = new() { SelectedIndex = 0 };
    private readonly TextBox refund = new();
    private readonly TextBox reference = new() { MaxLength = 160 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap };
    private NativeReturnPreview? preview;
    private bool busy;

    public NativePurchasingWindow(NativeDesktopWorkspace workspace, Func<string, string, string, string> translate)
    {
        this.workspace = workspace;
        t = translate;
        Title = t("Connected purchasing", "خرید متصل", "تړلی پېرود");
        Width = 620;
        Height = 760;
        MinWidth = 440;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AddLabel(t("Authorized server location", "محل مجاز سرور", "د سرور اجازه لرونکی ځای"));
        form.Children.Add(locations);
        AddButton(t("Refresh authorized locations", "تازه‌سازی محل‌های مجاز", "اجازه لرونکي ځایونه تازه کړئ"), LoadLocationsAsync);
        AddButton(t("Load purchases", "بارگیری خریدها", "پېرودونه پورته کړئ"), LoadPurchasesAsync);
        AddLabel(t("Unpaid posted purchase correction", "اصلاح خرید ثبت‌شده پرداخت‌نشده", "د ناتادیه ثبت شوي پېرود سمون"));
        form.Children.Add(corrections);
        AddButton(t("Reverse and create linked draft", "برگشت و ایجاد پیش‌نویس مرتبط", "بېرته ګرځول او تړلې مسوده جوړول"), CorrectAsync);
        AddLabel(t("Supplier return candidate", "قلم مرجوعی تأمین‌کننده", "عرضه کوونکي ته د بېرته ورکولو توکی"));
        form.Children.Add(returns);
        AddLabel(t("Quantity", "مقدار", "مقدار"));
        form.Children.Add(quantity);
        refundable.Content = t("Landed cost refundable", "هزینه جانبی قابل بازپرداخت", "اضافي لګښت بېرته ورکول کېږي");
        form.Children.Add(refundable);
        AddButton(t("Calculate on server", "محاسبه در سرور", "په سرور کې محاسبه"), PreviewAsync);
        form.Children.Add(summary);
        AddLabel(t("Settlement method", "روش تسویه", "د تادیې لاره"));
        method.Items.Add(new ComboBoxItem { Content = t("Cash", "نقد", "نغدې"), Tag = "cash" });
        method.Items.Add(new ComboBoxItem { Content = t("Bank", "بانک", "بانک"), Tag = "bank" });
        method.Items.Add(new ComboBoxItem { Content = t("Supplier credit", "اعتبار تأمین‌کننده", "د عرضه کوونکي اعتبار"), Tag = "credit" });
        method.SelectedIndex = 0;
        form.Children.Add(method);
        AddLabel(t("Actual confirmed refund or credit (AFN)", "بازپرداخت یا اعتبار تأییدشده (افغانی)", "تایید شوې بېرته ورکړه یا اعتبار (افغانۍ)"));
        form.Children.Add(refund);
        AddLabel(t("Settlement reference", "مرجع تسویه", "د تادیې مرجع"));
        form.Children.Add(reference);
        AddLabel(t("Reason (for correction or return)", "دلیل (اصلاح یا برگشت)", "د سمون یا بېرته ورکولو دلیل"));
        form.Children.Add(reason);
        AddButton(t("Confirm and post return", "تأیید و ثبت برگشت", "بېرته ورکړه تایید او ثبت کړئ"), PostAsync);
        AddButton(t("Retry original retained purchase request", "تکرار درخواست اصلی محفوظ", "اصلي ساتل شوې غوښتنه بیا هڅه کړئ"), RetryAsync);
        form.Children.Add(status);

        locations.SelectionChanged += (_, _) => ClearPurchases();
        returns.SelectionChanged += (_, _) => ClearPreview();
        quantity.TextChanged += (_, _) => ClearPreview();
        refundable.Checked += (_, _) => ClearPreview();
        refundable.Unchecked += (_, _) => ClearPreview();
        Loaded += async (_, _) => await RunAsync(LoadLocationsAsync);
        Closing += (_, e) => { if (busy) e.Cancel = true; };
    }

    private void AddLabel(string text) =>
        form.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 3) });

    private void AddButton(string text, Func<Task> action)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 5, 0, 3), Padding = new Thickness(8) };
        button.Click += async (_, _) => await RunAsync(action);
        form.Children.Add(button);
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        form.IsEnabled = false;
        status.Text = "";
        try { await action(); }
        catch (Exception error)
        {
            ClearPurchases();
            status.Text = error.Message;
        }
        finally { form.IsEnabled = true; busy = false; }
    }

    private void ClearPreview()
    {
        preview = null;
        refund.Text = "";
        reference.Text = "";
        summary.Text = "";
    }

    private void ClearPurchases()
    {
        corrections.ItemsSource = null;
        returns.ItemsSource = null;
        ClearPreview();
    }

    private async Task LoadLocationsAsync()
    {
        ClearPurchases();
        locations.ItemsSource = null;
        locations.ItemsSource = await workspace.ReadPurchasingLocationsAsync();
        if (locations.Items.Count == 1) locations.SelectedIndex = 0;
    }

    private async Task LoadPurchasesAsync()
    {
        var location = locations.SelectedItem as NativePurchaseLocation
            ?? throw new InvalidOperationException(t("Select a server location.", "محل سرور را انتخاب کنید.", "د سرور ځای وټاکئ."));
        ClearPurchases();
        var snapshot = await workspace.ReadPurchasingAsync(location.Id);
        corrections.ItemsSource = snapshot.Corrections;
        returns.ItemsSource = snapshot.Returns;
    }

    private static decimal Amount(string text) =>
        decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            && value >= 0m && decimal.Round(value, 4) == value ? value
            : throw new ArgumentException("Enter an exact non-negative amount, up to four decimal places.");

    private async Task PreviewAsync()
    {
        var candidate = returns.SelectedItem as NativePurchaseReturnCandidate
            ?? throw new InvalidOperationException("Select an original receipt and batch.");
        ClearPreview();
        var amount = Amount(quantity.Text);
        if (amount <= 0m || amount > candidate.Available)
            throw new InvalidOperationException("Quantity exceeds available stock.");
        preview = await workspace.PreviewReturnAsync(candidate.Input(amount, refundable.IsChecked == true));
        summary.Text = string.Join(Environment.NewLine,
            $"{t("Stock value", "ارزش موجودی", "د زېرمتون ارزښت")}: {preview.InventoryValue:N4} AFN",
            $"{t("Supplier credit", "اعتبار تأمین‌کننده", "د عرضه کوونکي اعتبار")}: {preview.Credit:N4} AFN",
            $"{t("Remaining payable", "بدهی باقی‌مانده", "پاتې پور")}: {preview.RevisedDue:N4} AFN",
            $"{t("Required refund or credit", "بازپرداخت یا اعتبار لازم", "اړینه بېرته ورکړه یا اعتبار")}: {preview.Refund:N4} AFN");
    }

    private bool Confirm(string text) =>
        MessageBox.Show(this, text, Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    private async Task CorrectAsync()
    {
        var candidate = corrections.SelectedItem as NativeCorrectionCandidate
            ?? throw new InvalidOperationException("Select an unpaid posted purchase.");
        if (string.IsNullOrWhiteSpace(reason.Text)) throw new ArgumentException("A reason is required.");
        if (!Confirm(t("Reverse original stock and debt and create a linked server draft?",
            "موجودی و بدهی اصلی برگشت و پیش‌نویس مرتبط ایجاد شود؟",
            "اصلي زېرمتون او پور بېرته وګرځول شي او تړلې مسوده جوړه شي؟"))) return;
        var result = await workspace.CorrectPurchaseAsync(candidate.Order, candidate.Invoice,
            candidate.Supplier, candidate.Location, candidate.Receipts, candidate.Total, reason.Text.Trim());
        ClearPurchases();
        ShowOutcome(result.Status, result.ServerId);
    }

    private async Task PostAsync()
    {
        var reviewed = preview ?? throw new InvalidOperationException("Calculate the current return first.");
        var amount = Amount(refund.Text);
        if (amount != reviewed.Refund || string.IsNullOrWhiteSpace(reason.Text))
            throw new InvalidOperationException("Confirm the exact received amount and reason.");
        if (!Confirm(t("Confirm the server-calculated stock and supplier settlement?",
            "موجودی و تسویه محاسبه‌شده سرور تأیید شود؟",
            "د سرور حساب شوی زېرمتون او تادیه تایید شي؟"))) return;
        var settlement = (method.SelectedItem as ComboBoxItem)?.Tag as string ?? "cash";
        var result = await workspace.PostReturnAsync(reviewed, amount, settlement, reference.Text.Trim(), reason.Text.Trim());
        ClearPurchases();
        ShowOutcome(result.Status, result.ServerId);
    }

    private async Task RetryAsync()
    {
        if (!Confirm(t("Retry the original retained purchase command without changes?",
            "درخواست اصلی خرید بدون تغییر تکرار شود؟",
            "اصلي ساتل شوې پېرود غوښتنه بې بدله بیا هڅه شي؟"))) return;
        var result = await workspace.RetryPurchaseAsync();
        ClearPurchases();
        if (result is null)
            status.Text = t("No retained purchase request.", "درخواست خرید محفوظ وجود ندارد.", "ساتل شوې پېرود غوښتنه نشته.");
        else ShowOutcome(result.Status, result.ServerId);
    }

    private void ShowOutcome(string statusCode, string? serverId) =>
        status.Text = statusCode == "accepted"
            ? t("Server confirmed. Synchronize and refresh before the next transaction.",
                "سرور تأیید کرد. پیش از معامله بعدی همگام‌سازی و تازه‌سازی کنید.",
                "سرور تایید کړه. تر بلې معاملې مخکې همغږي او تازه کړئ.") + " " + serverId
            : t("Not confirmed. Original request retained; review before retrying.",
                "تأیید نشد. درخواست اصلی محفوظ است؛ قبل از تکرار بررسی کنید.",
                "تایید نه شوه. اصلي غوښتنه ساتل شوې؛ تر بیا هڅې مخکې وګورئ.");
}
