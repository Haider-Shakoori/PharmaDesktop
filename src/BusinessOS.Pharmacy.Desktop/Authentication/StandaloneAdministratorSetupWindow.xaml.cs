using System.ComponentModel;
using System.Windows;
using BusinessOS.Pharmacy.Desktop.Localization;

namespace BusinessOS.Pharmacy.Desktop.Authentication;

/// <summary>First-owner entry view. The caller must provide a signed-authorized provisioning service.</summary>
internal partial class StandaloneAdministratorSetupWindow : Window
{
    private readonly Func<string, string, Task> _provision;
    private readonly UiLanguage _language;
    private bool _busy;

    internal StandaloneAdministratorSetupWindow(UiLanguage language, Func<string, string, Task> provision)
    {
        _language = language;
        _provision = provision ?? throw new ArgumentNullException(nameof(provision));
        InitializeComponent();
        FlowDirection = language.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        Title = Heading.Text = Copy("Create a local administrator", "ایجاد مدیر محلی", "ځايي مدیر جوړ کړئ");
        Intro.Text = Copy(
            "This account is for this pharmacy on this PC. Use a new password of at least 12 characters.",
            "این حساب برای همین دواخانه در همین کمپیوتر است. یک رمز جدید با حداقل ۱۲ کاراکتر انتخاب کنید.",
            "دا حساب په همدې کمپیوټر کې د همدې درملتون لپاره دی. لږ تر لږه د ۱۲ تورو نوی پټنوم وکاروئ.");
        UserLabel.Text = Copy("Local username", "نام کاربری محلی", "ځايي کارن نوم");
        PasswordLabel.Text = Copy("New password", "رمز جدید", "نوی پټنوم");
        ConfirmLabel.Text = Copy("Confirm password", "تأیید رمز", "پټنوم بیا ولیکئ");
        CancelButton.Content = Copy("Cancel", "لغو", "لغوه");
        CreateButton.Content = Copy("Create account", "ایجاد حساب", "حساب جوړ کړئ");
        Loaded += (_, _) => UsernameInput.Focus();
    }

    private async void OnCreateClick(object sender, RoutedEventArgs e) => await SubmitAsync();

    internal async Task SubmitAsync()
    {
        if (_busy) return;
        var username = UsernameInput.Text.Trim();
        var password = PasswordInput.Password;
        var confirmation = ConfirmationInput.Password;
        PasswordInput.Clear();
        ConfirmationInput.Clear();

        if (username.Length < 3 || password.Length < 12 || !string.Equals(password, confirmation, StringComparison.Ordinal))
        {
            Status.Text = Copy(
                "Enter a username of at least 3 characters and two matching passwords of at least 12 characters.",
                "نام کاربری حداقل ۳ کاراکتر و دو رمز یکسان با حداقل ۱۲ کاراکتر وارد کنید.",
                "لږ تر لږه د ۳ تورو کارن نوم او دوه یو شان پټنومونه، هر یو لږ تر لږه ۱۲ توري، ولیکئ.");
            return;
        }

        _busy = true;
        Editor.IsEnabled = false;
        Status.Text = Copy("Creating the local account…", "حساب محلی در حال ایجاد است…", "ځايي حساب جوړېږي…");
        try
        {
            await Task.Run(() => _provision(username, password));
        }
        catch (Exception)
        {
            // Never surface grant contents, paths, or database exception text.
            Status.Text = Copy("Setup could not be completed. Verify the license and try again.",
                "راه‌اندازی تکمیل نشد. جواز را بررسی کنید و دوباره تلاش کنید.",
                "جوړونه بشپړه نه شوه. جواز وګورئ او بیا هڅه وکړئ.");
            return;
        }
        finally
        {
            _busy = false;
            Editor.IsEnabled = true;
        }

        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (!_busy) DialogResult = false;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_busy) e.Cancel = true;
        else
        {
            PasswordInput.Clear();
            ConfirmationInput.Clear();
        }
        base.OnClosing(e);
    }

    private string Copy(string en, string fa, string ps) =>
        _language.Code switch { "fa" => fa, "ps" => ps, _ => en };
}
