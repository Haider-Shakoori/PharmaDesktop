using System.Windows;
using System.Windows.Controls;
using BusinessOS.Pharmacy.Sync;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

internal static class ConnectedAdministrationForm
{
    internal static Task ShowAsync(Window owner, ConnectedWindowsWorkspace workspace, string location,
        Func<string, string, string, string> t)
    {
        var window = new Window { Owner = owner, Title = t("Administration review", "بررسی مدیریت", "د ادارې کتنه"),
            Width = 850, Height = 650, WindowStartupLocation = WindowStartupLocation.CenterOwner, FlowDirection = owner.FlowDirection };
        var panel = new StackPanel { Margin = new Thickness(16) };
        window.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var load = new Button { Content = t("Refresh authorized records", "دریافت اطلاعات مجاز", "اجازه لرونکي معلومات تازه کړئ") };
        var tabs = new TabControl { Height = 460 };
        var users = new DataGrid { IsReadOnly = true, AutoGenerateColumns = true, CanUserAddRows = false, CanUserDeleteRows = false };
        var roles = new DataGrid { IsReadOnly = true, AutoGenerateColumns = true, CanUserAddRows = false, CanUserDeleteRows = false };
        var settings = new DataGrid { IsReadOnly = true, AutoGenerateColumns = true, CanUserAddRows = false, CanUserDeleteRows = false };
        var userTab = new TabItem { Header = t("Users and assignments", "کاربران و شعبات", "کارنان او څانګې"), Content = users };
        var roleTab = new TabItem { Header = t("Roles and permissions", "نقش‌ها و صلاحیت‌ها", "رولونه او اجازې"), Content = roles };
        var settingsTab = new TabItem { Header = t("Pharmacy settings", "تنظیمات دواخانه", "د درملتون تنظیمات"), Content = settings };
        tabs.Items.Add(userTab); tabs.Items.Add(roleTab); tabs.Items.Add(settingsTab);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        foreach (var element in new UIElement[] { new TextBlock { Text = t(
            "Read-only review. Manage users, roles, settings and branch assignments in the authorized web administration.",
            "بررسی فقط خواندنی. کاربران، نقش‌ها، تنظیمات و تخصیص شعبات در مدیریت وب تغییر می‌کنند.",
            "یوازې کتنه. کارنان، رولونه، تنظیمات او څانګې په مجاز وېب اداره کې سمېږي."), TextWrapping = TextWrapping.Wrap },
            load, tabs, status }) panel.Children.Add(element);
        var busy = false;
        void Clear()
        {
            users.ItemsSource = roles.ItemsSource = settings.ItemsSource = null;
            userTab.Visibility = roleTab.Visibility = settingsTab.Visibility = Visibility.Collapsed;
        }
        load.Click += async (_, _) =>
        {
            if (busy) return;
            busy = true;
            panel.IsEnabled = false;
            Clear();
            try
            {
                var data = await workspace.ReadAdministrationAsync(location);
                if (data.CanReviewUsers)
                {
                    users.ItemsSource = data.Users.Select(u => new { u.Name, u.Email, u.Active, u.BranchAccess,
                        Roles = string.Join(", ", u.Roles), Branches = string.Join(", ", u.Branches) }).ToArray();
                    userTab.Visibility = Visibility.Visible;
                }
                if (data.CanReviewRoles)
                {
                    roles.ItemsSource = data.Roles.Select(r => new { r.Code, r.Name, r.System,
                        Permissions = string.Join(", ", r.Permissions) }).ToArray();
                    roleTab.Visibility = Visibility.Visible;
                }
                if (data.CanReviewSettings)
                {
                    settings.ItemsSource = data.Settings.Select(x => new { Setting = x.Key, Value = x.Value }).ToArray();
                    settingsTab.Visibility = Visibility.Visible;
                }
                tabs.SelectedItem = data.CanReviewUsers ? userTab : data.CanReviewRoles ? roleTab : settingsTab;
                status.Text = data.UsersHasMore || data.RolesHasMore
                    ? t("Review is limited to the first 100 records. Use web administration for the full directory.",
                        "نمایش به ۱۰۰ رکورد نخست محدود است. فهرست کامل در وب است.",
                        "کتنه لومړیو ۱۰۰ ریکارډونو پورې محدوده ده. بشپړ لړ په وېب کې وګورئ.")
                    : t("Current records loaded.", "اطلاعات فعلی دریافت شد.", "اوسني معلومات راوړل شول.");
            }
            catch { Clear(); status.Text = t("Administration review unavailable.", "بررسی مدیریت ممکن نیست.", "د ادارې کتنه نشته."); }
            finally { busy = false; panel.IsEnabled = true; }
        };
        window.Closing += (_, e) => { if (busy) e.Cancel = true; else Clear(); };
        Clear();
        window.ShowDialog();
        return Task.CompletedTask;
    }
}
