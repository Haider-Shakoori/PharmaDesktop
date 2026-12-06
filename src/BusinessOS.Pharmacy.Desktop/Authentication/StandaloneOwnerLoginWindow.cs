using System.Windows;
using System.Windows.Controls;
using BusinessOS.Pharmacy.Desktop.Localization;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.Desktop.Authentication;

internal sealed class StandaloneOwnerLoginWindow : Window
{
    public StandaloneOwnerLoginWindow(UiLanguage language, StandaloneOwnerSessionService sessions, StandaloneRuntimeLicense runtime)
    {
        string T(string en, string fa, string ps) => language.Code switch { "fa" => fa, "ps" => ps, _ => en };
        Title = T("Local pharmacy sign-in", "ورود محلی دواخانه", "د درملتون ځايي ننوتل");
        Width = 490;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FlowDirection = language.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        var panel = new StackPanel { Margin = new Thickness(28) };
        var heading = new TextBlock { Text = Title, FontSize = 23, Margin = new Thickness(0, 0, 0, 14) };
        var username = new TextBox { MaxLength = 255, Margin = new Thickness(0, 6, 0, 12) };
        var password = new PasswordBox { MaxLength = 128, Margin = new Thickness(0, 6, 0, 12) };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        var signIn = new Button { Content = T("Sign in", "ورود", "ننوتل"), IsDefault = true, Margin = new Thickness(0, 0, 0, 8) };
        var verify = new Button { Content = T("Verify / renew license", "بررسی / تمدید جواز", "جواز وګورئ / تمدید کړئ") };
        var busy = false;
        void State() => status.Text = runtime.CanWrite
            ? T("License verified. Use your local account.", "جواز تأیید شد. از حساب محلی استفاده کنید.", "جواز تایید شو. ځايي حساب وکاروئ.")
            : T("Read-only access. Renew or verify the subscription to resume operations.",
                "دسترسی فقط خواندنی. برای ادامه عملیات جواز را بررسی یا تمدید کنید.",
                "یوازې لوستل. د عملیاتو لپاره جواز وګورئ یا تمدید کړئ.");
        void Busy(bool value)
        {
            busy = value;
            signIn.IsEnabled = verify.IsEnabled = username.IsEnabled = password.IsEnabled = !value;
        }
        panel.Children.Add(heading);
        panel.Children.Add(new TextBlock { Text = T("Local username or staff email", "نام کاربری یا ایمیل کارمند", "ځايي کارن نوم یا د کارکوونکي برېښنالیک") });
        panel.Children.Add(username);
        panel.Children.Add(new TextBlock { Text = T("Password", "رمز عبور", "پټنوم") });
        panel.Children.Add(password);
        panel.Children.Add(signIn);
        panel.Children.Add(verify);
        panel.Children.Add(status);
        Content = panel;
        State();
        Loaded += (_, _) => username.Focus();
        Closing += (_, args) => { if (busy) args.Cancel = true; else password.Clear(); };
        verify.Click += async (_, _) =>
        {
            if (busy) return;
            Busy(true);
            try { await runtime.StartAsync(); State(); }
            catch { status.Text = T("Verification failed.", "بررسی ناموفق بود.", "کتنه ناکامه شوه."); }
            finally { Busy(false); }
        };
        signIn.Click += async (_, _) =>
        {
            if (busy) return;
            var secret = password.Password;
            password.Clear();
            Busy(true);
            try
            {
                var name = username.Text;
                await Task.Run(() => sessions.LoginAsync(name, secret, true));
                Busy(false);
                DialogResult = true;
            }
            catch { status.Text = T("Sign-in failed. Check the local credentials and retry.",
                "ورود ناموفق بود. معلومات حساب محلی را بررسی کنید.", "ننوتل ناکام شول. ځايي معلومات وګورئ."); }
            finally { Busy(false); }
        };
    }
}
