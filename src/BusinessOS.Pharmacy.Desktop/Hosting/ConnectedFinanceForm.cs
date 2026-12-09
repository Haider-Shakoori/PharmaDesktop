using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Sync;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

internal static class ConnectedFinanceForm
{
    internal static Task ShowAsync(Window owner, ConnectedWindowsWorkspace workspace, ProtectedConnectedPurchaseJournal journal,
        BranchSyncScope scope, string location, Func<string, string, string, string> t)
    {
        var dialog = new Window { Owner = owner, Title = t("Expenses and daily closing", "مصارف و بستن روزانه", "لګښتونه او ورځنی تړل"),
            Width = 680, Height = 690, WindowStartupLocation = WindowStartupLocation.CenterOwner, FlowDirection = owner.FlowDirection };
        var panel = new StackPanel { Margin = new Thickness(16) };
        dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var load = new Button { Content = t("Load current business day", "دریافت روز کاری فعلی", "اوسنۍ کاري ورځ راوړئ") };
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var report = new Button { Content = t("Historical financial report", "گزارش مالی تاریخی", "تاریخي مالي راپور") };
        var expenseAccount = new ComboBox { DisplayMemberPath = nameof(ConnectedFinanceAccount.Label) };
        var paymentAccount = new ComboBox { DisplayMemberPath = nameof(ConnectedFinanceAccount.Label) };
        var amount = new TextBox { MaxLength = 20 };
        var payee = new TextBox { MaxLength = 180 };
        var reference = new TextBox { MaxLength = 160 };
        var expenseNotes = new TextBox { MaxLength = 2000 };
        var post = new Button { Content = t("Post expense", "ثبت مصرف", "لګښت ثبت کړئ") };
        var expenses = new ComboBox { DisplayMemberPath = nameof(ConnectedFinanceExpense.Label) };
        var reason = new TextBox { MaxLength = 500 };
        var reverse = new Button { Content = t("Reverse selected expense", "معکوس‌سازی مصرف", "ټاکل شوی لګښت بېرته واړوئ") };
        var cash = new TextBox { MaxLength = 20 };
        var notes = new TextBox { MaxLength = 1000 };
        var open = new Button { Content = t("Open cashier shift", "باز کردن نوبت صندوق", "د صندوق نوبت پرانیزئ") };
        var close = new Button { Content = t("Close my cashier shift", "بستن نوبت صندوق من", "زما د صندوق نوبت وتړئ") };
        var finalize = new Button { Content = t("Finalize daily closing", "نهایی کردن بستن روزانه", "ورځنی تړل وروستی کړئ") };
        var approve = new Button { Content = t("Approve closing", "تأیید بستن", "تړل تایید کړئ") };
        var reopen = new Button { Content = t("Reopen closing", "بازگشایی روز", "ورځ بیا پرانیزئ") };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        TextBlock Label(string en, string fa, string ps) => new() { Text = t(en, fa, ps) };
        foreach (var control in new UIElement[] { load, summary, report, Label("Expense account", "حساب مصرف", "د لګښت حساب"), expenseAccount,
            Label("Payment account", "حساب پرداخت", "د تادیې حساب"), paymentAccount, Label("Amount AFN", "مبلغ افغانی", "مبلغ افغانۍ"), amount,
            Label("Payee", "دریافت‌کننده", "ترلاسه کوونکی"), payee, Label("Reference", "مرجع", "مرجع"), reference,
            Label("Expense notes", "یادداشت مصرف", "د لګښت یادښت"), expenseNotes, post,
            Label("Today's expenses", "مصارف امروز", "د نن لګښتونه"), expenses,
            Label("Reversal / reopening reason", "دلیل معکوس‌سازی یا بازگشایی", "د بېرته اړولو یا پرانیستلو دلیل"), reason, reverse,
            Label("Opening or counted cash (AFN)", "نقد ابتدایی یا شمارش‌شده (افغانی)", "پیل یا شمېرل شوې نغدې (افغانۍ)"), cash,
            Label("Closing notes", "یادداشت بستن", "د تړلو یادښت"), notes, open, close, finalize, approve, reopen, status }) panel.Children.Add(control);
        ConnectedFinanceSnapshot? snapshot = null;
        var busy = false;
        var locked = false;
        string Money(decimal n) => n.ToString("0.####", CultureInfo.InvariantCulture);
        bool Parse(string text, bool zero, out decimal value) =>
            decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value) &&
            (zero ? value >= 0 : value > 0) && value <= 999999999999m && decimal.Round(value, 4) == value;
        void Update()
        {
            post.IsEnabled = !locked && snapshot?.CanPostExpense == true && expenseAccount.SelectedItem is ConnectedFinanceAccount && paymentAccount.SelectedItem is ConnectedFinanceAccount;
            reverse.IsEnabled = !locked && snapshot?.CanReverseExpense == true && expenses.SelectedItem is ConnectedFinanceExpense { Status: "posted" };
            open.IsEnabled = !locked && snapshot?.CanOpenShift == true;
            close.IsEnabled = !locked && snapshot?.CanCloseShift == true;
            finalize.IsEnabled = !locked && snapshot?.CanFinalize == true;
            approve.IsEnabled = !locked && snapshot?.CanApprove == true;
            reopen.IsEnabled = !locked && snapshot?.CanReopen == true;
        }
        async Task Run(Func<Task> action)
        {
            if (busy || locked) return;
            busy = true;
            panel.IsEnabled = false;
            try { await action(); }
            catch
            {
                locked = true;
                status.Text = t("Operation unavailable. Review retained requests before retrying.", "عملیات ممکن نیست. درخواست محفوظ را بررسی کنید.", "عملیات نشته. ساتل شوې غوښتنه وګورئ.");
            }
            finally { busy = false; panel.IsEnabled = !locked; Update(); }
        }
        string SummaryLabel(string key) => key switch
        {
            "gross_sales" => t("Gross sales", "فروش مجموعی", "ټول پلور"),
            "discount_total" => t("Discounts", "تخفیف", "تخفیف"),
            "returns_total" => t("Returns", "برگشت‌ها", "بېرته ورکړې"),
            "cash_collected" => t("Net cash collected", "نقد خالص", "خالصې نغدې"),
            "bank_collected" => t("Bank collected", "دریافتی بانک", "بانکي ترلاسه شوې"),
            "mobile_collected" => t("Mobile collected", "دریافتی موبایل", "موبایل ترلاسه شوې"),
            "credit_sales" => t("Credit sales", "فروش قرض", "پور پلور"),
            "opening_cash" => t("Opening cash", "نقد ابتدایی", "پیل نغدې"),
            "expected_cash" => t("Expected cash", "نقد مورد انتظار", "تمه شوې نغدې"),
            _ => key
        };
        load.Click += async (_, _) => await Run(async () =>
        {
            snapshot = await workspace.ReadFinanceAsync(location);
            expenseAccount.ItemsSource = snapshot.ExpenseAccounts;
            paymentAccount.ItemsSource = snapshot.PaymentAccounts;
            expenses.ItemsSource = snapshot.Expenses;
            summary.Text = snapshot.BusinessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + Environment.NewLine +
                string.Join(Environment.NewLine, snapshot.Summary.Select(x => SummaryLabel(x.Key) + ": " + Money(x.Value) + " AFN")) + Environment.NewLine +
                t("Cashier shifts: ", "نوبت صندوق: ", "د صندوق نوبت: ") + (snapshot.ShiftsEnabled ? t("Enabled", "فعال", "فعال") : t("Disabled", "غیرفعال", "غیر فعال")) + Environment.NewLine +
                t("Closing state: ", "وضعیت بستن: ", "د تړلو حالت: ") + (snapshot.Closing?.Status ?? "-");
            status.Text = snapshot.ExpensesHasMore ? t("Latest 50 expenses shown.", "۵۰ مصرف اخیر نمایش داده شد.", "وروستي ۵۰ لګښتونه ښودل شوي.") : "";
        });
        report.Click += async (_, _) => await Run(async () =>
        {
            if (snapshot is null) return;
            await ConnectedHistoricalFinanceForm.ShowAsync(dialog, workspace, location, snapshot.BusinessDate, t);
        });
        expenseAccount.SelectionChanged += (_, _) => Update();
        paymentAccount.SelectionChanged += (_, _) => Update();
        expenses.SelectionChanged += (_, _) => Update();
        async Task Send(NativePurchaseCommand command, string confirmation)
        {
            if (MessageBox.Show(dialog, confirmation, dialog.Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            locked = true;
            var result = await journal.SubmitAsync(command.Event);
            status.Text = result.ServerId is not null ? t("Operation accepted: ", "عملیات ثبت شد: ", "کړنه ثبت شوه: ") + result.ServerId :
                t("Original request retained. Retry from review.", "درخواست اصلی محفوظ است؛ از بررسی دوباره بفرستید.", "اصلي غوښتنه ساتل شوې؛ له کتنې بیا ولېږئ.");
        }
        post.Click += async (_, _) => await Run(async () =>
        {
            if (snapshot?.CanPostExpense != true || expenseAccount.SelectedItem is not ConnectedFinanceAccount expense ||
                paymentAccount.SelectedItem is not ConnectedFinanceAccount payment || !Parse(amount.Text, false, out var value)) return;
            var command = NativePurchaseCommand.ExpensePost(scope.TenantId, scope.UserId, scope.Revision, Guid.NewGuid(),
                snapshot.BusinessDate, location, expense.Id, payment.Id, value, payee.Text, reference.Text, expenseNotes.Text, DateTimeOffset.UtcNow);
            await Send(command, expense.Label + Environment.NewLine + payment.Label + Environment.NewLine + Money(value) + " AFN");
        });
        reverse.Click += async (_, _) => await Run(async () =>
        {
            if (snapshot?.CanReverseExpense != true || expenses.SelectedItem is not ConnectedFinanceExpense { Status: "posted" } expense ||
                string.IsNullOrWhiteSpace(reason.Text)) return;
            var command = NativePurchaseCommand.ExpenseReverse(scope.TenantId, scope.UserId, scope.Revision, Guid.NewGuid(),
                snapshot.BusinessDate, location, expense.Id, expense.Amount, reason.Text, DateTimeOffset.UtcNow);
            await Send(command, expense.Label + Environment.NewLine + reason.Text);
        });
        async Task Shift(string operation)
        {
            if (snapshot is null || !Parse(cash.Text, true, out var value) ||
                !(operation switch { "open" => snapshot.CanOpenShift, "close" => snapshot.CanCloseShift, "finalize" => snapshot.CanFinalize, _ => false })) return;
            var command = NativePurchaseCommand.CashierShift(scope.TenantId, scope.UserId, scope.Revision, Guid.NewGuid(),
                snapshot.BusinessDate, location, operation, operation == "close" ? snapshot.Shift?.Id : null, value, notes.Text, DateTimeOffset.UtcNow);
            await Send(command, operation + Environment.NewLine + snapshot.BusinessDate + Environment.NewLine + Money(value) + " AFN" + Environment.NewLine + notes.Text);
        }
        async Task Closing(string operation)
        {
            if (snapshot?.Closing is not ConnectedFinanceClosing closing ||
                !(operation == "approve" ? snapshot.CanApprove : snapshot.CanReopen) ||
                (operation == "reopen" && string.IsNullOrWhiteSpace(reason.Text))) return;
            var command = NativePurchaseCommand.ClosingTransition(scope.TenantId, scope.UserId, scope.Revision, Guid.NewGuid(),
                snapshot.BusinessDate, location, closing.Id, closing.Status, operation, operation == "reopen" ? reason.Text : null, DateTimeOffset.UtcNow);
            await Send(command, operation + Environment.NewLine + closing.Status + Environment.NewLine + Money(closing.CountedCash) + " AFN");
        }
        open.Click += async (_, _) => await Run(() => Shift("open"));
        close.Click += async (_, _) => await Run(() => Shift("close"));
        finalize.Click += async (_, _) => await Run(() => Shift("finalize"));
        approve.Click += async (_, _) => await Run(() => Closing("approve"));
        reopen.Click += async (_, _) => await Run(() => Closing("reopen"));
        dialog.Closing += (_, e) => { if (busy) e.Cancel = true; };
        Update();
        dialog.ShowDialog();
        return Task.CompletedTask;
    }
}
