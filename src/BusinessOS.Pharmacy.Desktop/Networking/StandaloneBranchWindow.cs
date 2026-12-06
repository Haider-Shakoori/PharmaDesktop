using System.Windows;
using System.Windows.Controls;
using BusinessOS.Pharmacy.Application.Abstractions.Inventory;
using BusinessOS.Pharmacy.Desktop.Localization;

namespace BusinessOS.Pharmacy.Desktop.Networking;

internal sealed class StandaloneBranchWindow : Window
{
    private readonly IStandaloneBranchService _branches;
    private readonly UiLanguage _language;
    private readonly TextBlock _usage = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ListBox _list = new() { MinHeight = 180, DisplayMemberPath = "Name" };
    private readonly TextBox _code = new() { MaxLength = 60 };
    private readonly TextBox _name = new() { MaxLength = 160 };
    private readonly Button _add = new(), _toggle = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private bool _busy, _canChange;

    internal StandaloneBranchWindow(IStandaloneBranchService branches, UiLanguage language)
    {
        _branches = branches;
        _language = language;
        Title = T("Pharmacy branches", "شعبات دواخانه", "د درملتون څانګې");
        Width = 530; SizeToContent = SizeToContent.Height; MaxHeight = 720;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FlowDirection = language.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        var body = new StackPanel { Margin = new Thickness(24) };
        body.Children.Add(_usage);
        body.Children.Add(_list);
        body.Children.Add(new TextBlock { Text = T("Branch code", "کد شعبه", "د څانګې کوډ"), Margin = new Thickness(0, 12, 0, 0) });
        body.Children.Add(_code);
        body.Children.Add(new TextBlock { Text = T("Branch name", "نام شعبه", "د څانګې نوم"), Margin = new Thickness(0, 8, 0, 0) });
        body.Children.Add(_name);
        _add.Content = T("Add branch", "افزودن شعبه", "څانګه زیاته کړئ");
        _toggle.Content = T("Activate / deactivate selected branch", "فعال / غیرفعال‌سازی شعبه", "ټاکل شوې څانګه فعاله / غیرفعاله کړئ");
        _add.Margin = _toggle.Margin = new Thickness(0, 8, 0, 0);
        body.Children.Add(_add); body.Children.Add(_toggle); body.Children.Add(_status);
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _add.Click += async (_, _) => await RunAsync(async () => { await _branches.CreateAsync(_code.Text, _name.Text); _code.Clear(); _name.Clear(); });
        _toggle.Click += async (_, _) =>
        {
            if (_list.SelectedItem is not Row row) return;
            if (MessageBox.Show(T("Change the active state? Existing records will be retained.",
                "وضعیت فعال تغییر کند؟ معلومات موجود حفظ می‌شود.", "فعال حالت بدل شي؟ شته معلومات ساتل کېږي."),
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                await RunAsync(() => _branches.SetActiveAsync(row.Id, !row.IsActive));
        };
        _list.SelectionChanged += (_, _) => SetButtons();
        Loaded += async (_, _) => await RunAsync(() => Task.CompletedTask);
        Closing += (_, e) => e.Cancel = _busy;
        SetButtons();
    }

    private async Task RunAsync(Func<Task> operation)
    {
        if (_busy) return;
        _busy = true; SetButtons();
        try { await operation(); _status.Text = ""; }
        catch { _status.Text = T("Operation unavailable. Check permission, stock and the licensed branch allowance.",
            "عملیات ممکن نیست. صلاحیت، موجودی و حد مجاز شعبات را بررسی کنید.",
            "عملیات ممکن نه دي. اجازه، موجودي او د څانګو حد وګورئ."); }
        try
        {
            var result = await _branches.ReadAsync();
            _canChange = result.CanChange;
            var active = result.Branches.Count(x => x.IsActive);
            _usage.Text = T("Active branches", "شعبات فعال", "فعالې څانګې") + ": " + active +
                (result.CanChange ? " / " + result.Limit : " — " + T("Read only", "فقط خواندنی", "یوازې لوستل"));
            _list.ItemsSource = result.Branches.Select(x => new Row(x.Id, x.IsActive,
                x.Code + " — " + x.Name + " (" + (x.IsActive ? T("Active", "فعال", "فعال") : T("Inactive", "غیرفعال", "غیرفعال")) + ")")).ToList();
        }
        catch { _canChange = false; _usage.Text = T("Branch management is not authorized.", "مدیریت شعبات مجاز نیست.", "د څانګو مدیریت اجازه نه لري."); }
        finally { _busy = false; SetButtons(); }
    }

    private void SetButtons() { _add.IsEnabled = !_busy && _canChange; _toggle.IsEnabled = !_busy && _canChange && _list.SelectedItem is Row; }
    private string T(string en, string fa, string ps) => _language.Code switch { "fa" => fa, "ps" => ps, _ => en };
    private sealed record Row(string Id, bool IsActive, string Name);
}
