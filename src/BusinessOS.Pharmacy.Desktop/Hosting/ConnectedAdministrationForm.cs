using System.Windows;
using System.Windows.Controls;
using BusinessOS.Pharmacy.Sync;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

internal static class ConnectedAdministrationForm
{
    internal static Task ShowAsync(Window owner, ConnectedWindowsWorkspace workspace, ProtectedConnectedPurchaseJournal journal, BranchSyncScope scope, string location,
        Func<string, string, string, string> t)
    {
        var window = new Window { Owner = owner, Title = t("Administration review", "بررسی مدیریت", "د ادارې کتنه"),
            Width = 850, Height = 650, WindowStartupLocation = WindowStartupLocation.CenterOwner, FlowDirection = owner.FlowDirection };
        var panel = new StackPanel { Margin = new Thickness(16) };
        window.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var load = new Button { Content = t("Refresh authorized records", "دریافت اطلاعات مجاز", "اجازه لرونکي معلومات تازه کړئ") };
        var edit = new Button { Content = t("Edit pharmacy profile", "ویرایش مشخصات دواخانه", "د درملتون پېژندنه سمه کړئ"), IsEnabled = false };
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
            "Review current records and edit basic pharmacy profile when authorized. Manage users, roles, policies and branches in web administration.",
            "بررسی اطلاعات و ویرایش مشخصات دواخانه با اجازه. مدیریت کاربران، نقش‌ها، پالیسی‌ها و شعبات در وب.",
            "معلومات وګورئ او په اجازه د درملتون پېژندنه سمه کړئ. کارنان، رولونه، پالیسۍ او څانګې په وېب کې اداره کړئ."), TextWrapping = TextWrapping.Wrap },
            load, edit, tabs, status }) panel.Children.Add(element);
        var busy = false;
        var locked = false;
        ConnectedAdministration? current = null;
        void Clear()
        {
            current = null;
            edit.IsEnabled = false;
            users.ItemsSource = roles.ItemsSource = settings.ItemsSource = null;
            userTab.Visibility = roleTab.Visibility = settingsTab.Visibility = Visibility.Collapsed;
        }
        load.Click += async (_, _) =>
        {
            if (busy || locked) return;
            busy = true;
            panel.IsEnabled = false;
            Clear();
            try
            {
                var data = await workspace.ReadAdministrationAsync(location);
                current = data;
                edit.IsEnabled = data.CanEditProfile && data.Profile is not null;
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
        edit.Click += async (_, _) =>
        {
            if (busy || locked || current is not { CanEditProfile: true, Profile: { } original }) return;
            var dialog = new Window { Owner = window, Title = t("Edit pharmacy profile", "ویرایش مشخصات دواخانه", "د درملتون پېژندنه سمه کړئ"),
                Width = 480, Height = 390, WindowStartupLocation = WindowStartupLocation.CenterOwner, FlowDirection = window.FlowDirection };
            var form = new StackPanel { Margin = new Thickness(16) };
            dialog.Content = new ScrollViewer { Content = form };
            var name = new TextBox { Text = original.Name, MaxLength = 160 };
            var phone = new TextBox { Text = original.Phone ?? "", MaxLength = 40 };
            var address = new TextBox { Text = original.Address ?? "", MaxLength = 500 };
            var footer = new TextBox { Text = original.ReceiptFooter ?? "", MaxLength = 500 };
            var save = new Button { Content = t("Review and save", "بررسی و ذخیره", "وګورئ او خوندي کړئ") };
            foreach (var control in new UIElement[] { new TextBlock { Text = t("Name", "نام", "نوم") }, name,
                new TextBlock { Text = t("Phone", "تلفن", "تلیفون") }, phone,
                new TextBlock { Text = t("Address", "آدرس", "پته") }, address,
                new TextBlock { Text = t("Receipt footer", "پایان رسید", "د رسید پای") }, footer, save }) form.Children.Add(control);
            save.Click += (_, _) => { if (!string.IsNullOrWhiteSpace(name.Text)) dialog.DialogResult = true; };
            if (dialog.ShowDialog() != true) return;
            busy = true;
            panel.IsEnabled = false;
            try
            {
                var fresh = await workspace.ReadAdministrationAsync(location);
                if (!fresh.CanEditProfile || fresh.Profile != original) throw new InvalidOperationException("Profile changed.");
                string? Optional(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                var updated = new ConnectedEditableProfile(name.Text.Trim(), Optional(phone.Text), Optional(address.Text), Optional(footer.Text));
                if (MessageBox.Show(window, updated.Name + Environment.NewLine + updated.Phone + Environment.NewLine + updated.Address + Environment.NewLine + updated.ReceiptFooter,
                    dialog.Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                var command = NativePurchaseCommand.ProfileSettings(scope.TenantId, scope.UserId, scope.Revision, Guid.NewGuid(),
                    location, original, updated, DateTimeOffset.UtcNow);
                locked = true;
                var result = await journal.SubmitAsync(command.Event);
                Clear();
                status.Text = result.ServerId is not null ? t("Profile update accepted.", "مشخصات ذخیره شد.", "پېژندنه خوندي شوه.") :
                    t("Original request retained. Retry from review.", "درخواست اصلی محفوظ است؛ از بررسی دوباره بفرستید.", "اصلي غوښتنه ساتل شوې؛ له کتنې بیا ولېږئ.");
            }
            catch { Clear(); status.Text = t("Update unavailable; review current profile and retained requests.", "تغییر ممکن نیست؛ مشخصات و درخواست محفوظ را بررسی کنید.", "بدلون نشته؛ اوسني معلومات او ساتل شوې غوښتنې وګورئ."); }
            finally { busy = false; panel.IsEnabled = !locked; }
        };
        window.Closing += (_, e) => { if (busy) e.Cancel = true; else Clear(); };
        Clear();
        window.ShowDialog();
        return Task.CompletedTask;
    }
}
