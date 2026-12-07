using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.Desktop.Updates;

internal static class MigrationConsentDialog
{
    internal static (string Username, string Password)? Credentials(
        Func<string, string, string, string> t)
    {
        var window = Create(t("Confirm local pharmacy owner", "تأیید مالک محلی دواخانه", "د ځايي درملتون مالک تایید کړئ"), 440, 300);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = t("Local username", "نام کاربری محلی", "ځايي کارن نوم"),
            Margin = new Thickness(0, 0, 0, 5),
        });
        var username = new TextBox { MaxLength = 200, Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(username);
        panel.Children.Add(new TextBlock
        {
            Text = t("Local password", "رمز عبور محلی", "ځايي پټنوم"),
            Margin = new Thickness(0, 0, 0, 5),
        });
        var password = new PasswordBox { MaxLength = 200, Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(password);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var confirm = Button(t("Confirm", "تأیید", "تایید"), () =>
        {
            if (string.IsNullOrWhiteSpace(username.Text) || password.SecurePassword.Length == 0) return;
            window.DialogResult = true;
        });
        confirm.IsDefault = true;
        actions.Children.Add(confirm);
        actions.Children.Add(Button(t("Cancel", "لغو", "لغوه"), () => window.DialogResult = false));
        panel.Children.Add(actions);
        window.Content = panel;
        try
        {
            return window.ShowDialog() == true ? (username.Text.Trim(), password.Password) : null;
        }
        finally { password.Clear(); }
    }

    internal static bool? Decide(StandaloneMigrationReview review, Func<string, string, string, string> t)
    {
        var window = Create(t("Review subscription transition", "بررسی تغییر اشتراک", "د ګډون بدلون وڅېړئ"), 720, 660);
        var root = new DockPanel { Margin = new Thickness(20) };
        var notice = new TextBlock
        {
            Text = t(
                "Review both policies below. Consent records your decision about this exact snapshot only. No pharmacy records are uploaded, no edition changes, and no license rights change.",
                "هر دو شرایط زیر را بررسی کنید. رضایت فقط تصمیم شما درباره همین نسخه داده را ثبت می‌کند. هیچ اطلاعات دواخانه ارسال نمی‌شود و نوع اشتراک یا حقوق جواز تغییر نمی‌کند.",
                "لاندې دواړه پالیسۍ وګورئ. رضایت یوازې د همدې معلوماتي نسخې په اړه پرېکړه ثبتوي. د درملتون معلومات نه لېږل کېږي او د ګډون یا جواز حقونه نه بدلېږي."),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        };
        DockPanel.SetDock(notice, Dock.Top);
        root.Children.Add(notice);
        bool? decision = null;
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(Button(t("Consent", "رضایت", "رضایت"), () => { decision = true; window.DialogResult = true; }));
        actions.Children.Add(Button(t("Withdraw", "پس‌گرفتن رضایت", "رضایت بېرته واخلئ"), () => { decision = false; window.DialogResult = true; }));
        actions.Children.Add(Button(t("Cancel", "لغو", "لغوه"), () => window.DialogResult = false));
        DockPanel.SetDock(actions, Dock.Bottom);
        root.Children.Add(actions);
        var options = new JsonSerializerOptions { WriteIndented = true };
        var policies = new TextBox
        {
            Text = t("Current policy", "شرایط فعلی", "اوسنۍ پالیسي") + "\n" +
                JsonSerializer.Serialize(review.Current, options) + "\n\n" +
                t("Proposed policy", "شرایط پیشنهادی", "وړاندیز شوې پالیسي") + "\n" +
                JsonSerializer.Serialize(review.Proposed, options) + "\n\n" +
                t("Source digest", "شناسه داده", "د معلوماتو پېژند") + ": " + review.SourceDigest,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 0, 0, 12),
        };
        root.Children.Add(policies);
        window.Content = root;
        return window.ShowDialog() == true ? decision : null;
    }

    private static Button Button(string text, Action click)
    {
        var button = new Button { Content = text, Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(6, 0, 0, 0) };
        button.Click += (_, _) => click();
        return button;
    }

    private static Window Create(string title, double width, double height)
    {
        var window = new Window
        {
            Title = title, Width = width, Height = height, MinWidth = 380, MinHeight = 250,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        if (System.Windows.Application.Current?.MainWindow is { IsVisible: true } owner)
            window.Owner = owner;
        return window;
    }
}
