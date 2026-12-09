using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Sync;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

internal static class ConnectedTransactionForms
{
    private static Window Dialog(Window owner, string title, out StackPanel panel)
    {
        var dialog = new Window { Owner = owner, Title = title, Width = 650, Height = 620,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FlowDirection = owner.FlowDirection };
        panel = new StackPanel { Margin = new Thickness(16) };
        dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        return dialog;
    }

    private static bool Quantity(string input, decimal max, out decimal value) =>
        decimal.TryParse(input, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value) &&
        value > 0 && value <= max && decimal.Round(value, 4) == value;

    private static bool Confirm(Window dialog, string summary) =>
        MessageBox.Show(dialog, summary, dialog.Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    private static string Money(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    internal static Task SaleReturnAsync(Window owner, ConnectedWindowsWorkspace workspace, ProtectedConnectedPurchaseJournal journal,
        BranchSyncScope scope, string location, Func<string, string, string, string> t)
    {
        var dialog = Dialog(owner, t("Sales return", "برگشت فروش", "د پلور بېرته ورکړه"), out var panel);
        var invoice = new TextBox { MaxLength = 120 };
        var search = new Button { Content = t("Find exact invoice", "جستجوی بل اصلی", "اصلي بل ولټوئ") };
        var lineChoices = new ComboBox { DisplayMemberPath = nameof(ConnectedSaleReturnLine.Label) };
        var quantity = new TextBox { Text = "1", MaxLength = 20 };
        var reason = new TextBox { MaxLength = 1000 };
        var add = new Button { Content = t("Add return line", "افزودن قلم برگشت", "د بېرته ورکړې توکی زیات کړئ") };
        var selected = new List<(string LineId, decimal Quantity)>();
        var selectedText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var reset = new Button { Content = t("Clear selected lines", "پاک کردن اقلام انتخابی", "ټاکل شوي توکي پاک کړئ") };
        var submit = new Button { Content = t("Review and confirm server refund", "بررسی و تأیید بازپرداخت سرور", "د سرور بېرته ورکړه وګورئ او تایید کړئ") };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        foreach (var control in new UIElement[] { new TextBlock { Text = t("Original sale number", "شماره فروش اصلی", "د اصلي پلور شمېره") }, invoice, search,
            lineChoices, new TextBlock { Text = t("Return quantity", "تعداد برگشت", "د بېرته ورکړې مقدار") }, quantity, add, selectedText, reset,
            new TextBlock { Text = t("Reason", "دلیل", "دلیل") }, reason, submit, status }) panel.Children.Add(control);
        ConnectedSaleReturnSource? source = null;
        var busy = false;
        var locked = false;
        void ClearSelection()
        {
            selected.Clear();
            selectedText.Text = "";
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
                status.Text = t("Operation unavailable. Close and review the retained request before retrying.", "عملیات ممکن نیست. درخواست محفوظ را بررسی کنید.", "عملیات نشته. ساتل شوې غوښتنه وګورئ.");
            }
            finally { busy = false; panel.IsEnabled = !locked; }
        }
        invoice.TextChanged += (_, _) => { source = null; lineChoices.ItemsSource = null; ClearSelection(); };
        reset.Click += (_, _) => ClearSelection();
        search.Click += async (_, _) => await Run(async () =>
        {
            if (string.IsNullOrWhiteSpace(invoice.Text)) return;
            source = null;
            ClearSelection();
            lineChoices.ItemsSource = null;
            source = await workspace.ReadSaleReturnSourceAsync(location, invoice.Text.Trim());
            lineChoices.ItemsSource = source.Lines.Where(x => x.Remaining > 0).ToArray();
            status.Text = t("Current debt: ", "قرض فعلی: ", "اوسنی پور: ") + Money(source.Due) + " AFN";
        });
        add.Click += (_, _) =>
        {
            if (source is null || lineChoices.SelectedItem is not ConnectedSaleReturnLine line ||
                !Quantity(quantity.Text, line.Remaining, out var count) || selected.Any(x => x.LineId == line.Id)) return;
            selected.Add((line.Id, count));
            selectedText.Text = string.Join(Environment.NewLine, selected.Select(x =>
                source.Lines.Single(y => y.Id == x.LineId).Description + " × " + Money(x.Quantity)));
        };
        submit.Click += async (_, _) => await Run(async () =>
        {
            if (source is null || selected.Count == 0 || string.IsNullOrWhiteSpace(reason.Text)) return;
            var lines = selected.ToArray();
            var quote = await workspace.ReadSaleReturnQuoteAsync(location, source, lines);
            var summary = source.Number + Environment.NewLine + selectedText.Text + Environment.NewLine +
                t("Total return: ", "مجموع برگشت: ", "ټوله بېرته ورکړه: ") + Money(quote.Total) + " AFN" + Environment.NewLine +
                t("Debt reduction: ", "کاهش قرض: ", "د پور کمښت: ") + Money(quote.Credit) + " AFN" + Environment.NewLine +
                string.Join(Environment.NewLine, quote.Refunds.Select(x => x.Method + ": " + Money(x.Amount) + " AFN"));
            if (!Confirm(dialog, summary)) return;
            var command = NativePurchaseCommand.SaleReturn(scope.TenantId, scope.UserId, scope.Revision, Guid.NewGuid(),
                quote.BusinessDate, location, source.SaleId, quote.Due, quote.Total, lines, quote.Refunds, reason.Text, DateTimeOffset.UtcNow);
            locked = true;
            var result = await journal.SubmitAsync(command.Event);
            status.Text = result.ServerId is not null ? t("Return accepted: ", "برگشت ثبت شد: ", "بېرته ورکړه ثبت شوه: ") + result.ServerId :
                t("Original request retained. Retry from review.", "درخواست اصلی محفوظ است؛ از بررسی دوباره بفرستید.", "اصلي غوښتنه ساتل شوې؛ له کتنې بیا ولېږئ.");
        });
        dialog.Closing += (_, e) => { if (busy) e.Cancel = true; };
        dialog.ShowDialog();
        return Task.CompletedTask;
    }

    internal static Task TransferAsync(Window owner, ConnectedWindowsWorkspace workspace, ProtectedConnectedPurchaseJournal journal,
        BranchSyncScope scope, string location, ConnectedStockBatch? batch, Func<string, string, string, string> t)
    {
        var dialog = Dialog(owner, t("Stock transfers", "انتقال موجودی", "د زېرمې لېږد"), out var panel);
        var reload = new Button { Content = t("Load transfers and destinations", "دریافت انتقال‌ها و مقصدها", "لېږدونه او مقصدونه راوړئ") };
        var destinations = new ComboBox { DisplayMemberPath = nameof(ConnectedTransferDestination.Name) };
        var count = new TextBox { Text = "1", MaxLength = 20 };
        var notes = new TextBox { MaxLength = 1000 };
        var request = new Button { IsEnabled = false, Content = t("Request selected batch transfer", "درخواست انتقال بچ انتخابی", "د ټاکلې بستې د لېږد غوښتنه") };
        var transfers = new ComboBox { DisplayMemberPath = nameof(ConnectedTransferItem.Label) };
        var actions = new ComboBox();
        var lines = new ComboBox { DisplayMemberPath = nameof(ConnectedTransferLine.Label) };
        var receiveCount = new TextBox { Text = "1", MaxLength = 20 };
        var apply = new Button { Content = t("Confirm transfer action", "تأیید عملیات انتقال", "د لېږد کړنه تایید کړئ") };
        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        foreach (var control in new UIElement[] { reload,
            new TextBlock { Text = t("Selected source batch: ", "بچ منبع انتخابی: ", "ټاکل شوې سرچینه: ") + (batch is null ? "-" : batch.Medicine + " · " + batch.BatchNumber + " · " + Money(batch.Available)), TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = t("Destination", "مقصد", "مقصد") }, destinations,
            new TextBlock { Text = t("Quantity", "تعداد", "مقدار") }, count, notes, request,
            new TextBlock { Text = t("Existing transfers", "انتقال‌های موجود", "موجود لېږدونه") }, transfers, detail, actions, lines,
            new TextBlock { Text = t("Receive quantity (one line)", "تعداد دریافت (یک قلم)", "د ترلاسه کولو مقدار (یو توکی)") }, receiveCount, apply, status }) panel.Children.Add(control);
        ConnectedTransferSnapshot? snapshot = null;
        var busy = false;
        var locked = false;
        void Update()
        {
            request.IsEnabled = !locked && snapshot?.CanRequest == true && batch is { Available: > 0, Status: "active" } &&
                destinations.SelectedItem is ConnectedTransferDestination;
            apply.IsEnabled = !locked && transfers.SelectedItem is ConnectedTransferItem && actions.SelectedItem is string;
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
                status.Text = t("Operation unavailable. Close and review the retained request before retrying.", "عملیات ممکن نیست. درخواست محفوظ را بررسی کنید.", "عملیات نشته. ساتل شوې غوښتنه وګورئ.");
            }
            finally { busy = false; panel.IsEnabled = !locked; Update(); }
        }
        reload.Click += async (_, _) => await Run(async () =>
        {
            snapshot = await workspace.ReadTransfersAsync(location);
            destinations.ItemsSource = snapshot.Destinations;
            transfers.ItemsSource = snapshot.Items;
            status.Text = snapshot.HasMore ? t("Only the latest 50 transfers are shown.", "فقط ۵۰ انتقال اخیر نمایش داده می‌شود.", "یوازې وروستي ۵۰ لېږدونه ښودل کېږي.") : "";
        });
        destinations.SelectionChanged += (_, _) => Update();
        transfers.SelectionChanged += (_, _) =>
        {
            actions.ItemsSource = null;
            lines.ItemsSource = null;
            detail.Text = "";
            if (transfers.SelectedItem is ConnectedTransferItem transfer)
            {
                actions.ItemsSource = transfer.Actions;
                lines.ItemsSource = transfer.Lines.Where(x => x.Received < x.Quantity).ToArray();
                detail.Text = transfer.Source + " → " + transfer.Destination + Environment.NewLine +
                    string.Join(Environment.NewLine, transfer.Lines.Select(x => x.Medicine + " · " + x.Batch + " · " + Money(x.Received) + "/" + Money(x.Quantity)));
            }
            Update();
        };
        actions.SelectionChanged += (_, _) => Update();
        async Task Send(NativePurchaseCommand command)
        {
            locked = true;
            var result = await journal.SubmitAsync(command.Event);
            status.Text = result.ServerId is not null ? t("Transfer action accepted: ", "عملیات انتقال ثبت شد: ", "د لېږد کړنه ثبت شوه: ") + result.ServerId :
                t("Original request retained. Retry from review.", "درخواست اصلی محفوظ است؛ از بررسی دوباره بفرستید.", "اصلي غوښتنه ساتل شوې؛ له کتنې بیا ولېږئ.");
        }
        request.Click += async (_, _) => await Run(async () =>
        {
            if (snapshot?.CanRequest != true || batch is not { Status: "active" } ||
                destinations.SelectedItem is not ConnectedTransferDestination destination ||
                !Quantity(count.Text, batch.Available, out var quantity)) return;
            var command = NativePurchaseCommand.TransferRequest(scope.TenantId, scope.UserId, scope.Revision, Guid.NewGuid(),
                location, destination.Id, new[] { (batch.Id, quantity) }, notes.Text, DateTimeOffset.UtcNow);
            if (Confirm(dialog, batch.Medicine + " · " + batch.BatchNumber + " × " + Money(quantity) + " → " + destination.Name))
                await Send(command);
        });
        apply.Click += async (_, _) => await Run(async () =>
        {
            if (transfers.SelectedItem is not ConnectedTransferItem transfer || actions.SelectedItem is not string action ||
                !transfer.Actions.Contains(action, StringComparer.Ordinal)) return;
            var receipt = new List<(string LineId, decimal Quantity)>();
            var summary = transfer.Label + Environment.NewLine + action + Environment.NewLine + detail.Text;
            if (action == "receive")
            {
                if (lines.SelectedItem is not ConnectedTransferLine line || !Quantity(receiveCount.Text, line.Quantity - line.Received, out var quantity)) return;
                receipt.Add((line.Id, quantity));
                summary += Environment.NewLine + line.Label + " × " + Money(quantity);
            }
            var command = NativePurchaseCommand.TransferTransition(scope.TenantId, scope.UserId, scope.Revision, Guid.NewGuid(),
                location, transfer.Id, action, receipt, DateTimeOffset.UtcNow);
            if (Confirm(dialog, summary)) await Send(command);
        });
        dialog.Closing += (_, e) => { if (busy) e.Cancel = true; };
        Update();
        dialog.ShowDialog();
        return Task.CompletedTask;
    }
}
