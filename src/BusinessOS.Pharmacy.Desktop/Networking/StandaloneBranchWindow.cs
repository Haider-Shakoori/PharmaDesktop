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
    private readonly ListBox _list = new() { MinHeight = 180 };
    private readonly Button _refresh = new();
    private bool _busy;

    internal StandaloneBranchWindow(IStandaloneBranchService branches, UiLanguage language)
    {
        _branches = branches;
        _language = language;
        Title = T("Pharmacy branches", "شعبات دواخانه", "د درملتون څانګې");
        Width = 530; SizeToContent = SizeToContent.Height; MaxHeight = 720;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FlowDirection = language.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        var body = new StackPanel { Margin = new Thickness(24) };
        body.Children.Add(new TextBlock
        {
            Text = T("Branches are created, assigned and managed in the Darmaltoon web app. This local list is read-only.",
                "ایجاد، تخصیص و مدیریت شعبات در برنامه وب درملتون انجام می‌شود. این فهرست محلی فقط خواندنی است.",
                "څانګې په درملتون وېب اپلېکېشن کې جوړېږي، ټاکل کېږي او اداره کېږي. دا ځايي لېست یوازې د لوستلو لپاره دی."),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        });
        body.Children.Add(_usage);
        body.Children.Add(_list);
        _refresh.Content = T("Refresh local list", "تازه‌سازی فهرست محلی", "ځايي لېست تازه کړئ");
        _refresh.Margin = new Thickness(0, 8, 0, 0);
        body.Children.Add(_refresh);
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _refresh.Click += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) => await RefreshAsync();
        Closing += (_, e) => e.Cancel = _busy;
    }

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        _refresh.IsEnabled = false;
        try
        {
            var result = await _branches.ReadAsync();
            var active = result.Branches.Count(x => x.IsActive);
            _usage.Text = T("Active branches", "شعبات فعال", "فعالې څانګې") + ": " + active
                + " — " + T("Read only", "فقط خواندنی", "یوازې لوستل");
            _list.ItemsSource = result.Branches.Select(x =>
                x.Code + " — " + x.Name + " (" + (x.IsActive ? T("Active", "فعال", "فعال") : T("Inactive", "غیرفعال", "غیرفعال")) + ")").ToList();
        }
        catch
        {
            _list.ItemsSource = null;
            _usage.Text = T("Branch access is not authorized.", "دسترسی به شعبات مجاز نیست.", "د څانګو لاسرسی اجازه نه لري.");
        }
        finally { _busy = false; _refresh.IsEnabled = true; }
    }

    private string T(string en, string fa, string ps) => _language.Code switch { "fa" => fa, "ps" => ps, _ => en };
}
