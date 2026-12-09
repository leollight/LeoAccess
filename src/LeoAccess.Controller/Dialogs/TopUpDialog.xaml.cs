using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Controller.Services;

namespace LeoAccess.Controller.Dialogs;

public partial class TopUpDialog : Window
{
    private const string AdminEmail = "Leoaccess.online@gmail.com";
    private readonly string _username;
    private readonly IClipboardService _clipboard;

    public TopUpDialog(string username, IClipboardService clipboard)
    {
        InitializeComponent();
        _username = string.IsNullOrWhiteSpace(username) ? "User" : AccountIdentity.DisplayUsername(username);
        _clipboard = clipboard;
        TopUpIntroText.Text = $"Send a top-up request for {_username}. This does not credit the account automatically.";
        TopUpSubjectText.Text = $"{_username} Requesting Top Up";
    }

    private void TopUpBackButton_Click(object sender, RoutedEventArgs e) => Close();

    private void ContactAdminTopUpButton_Click(object sender, RoutedEventArgs e)
    {
        var subject = $"{_username} Requesting Top Up";
        var body = $"Username: {_username}{Environment.NewLine}{Environment.NewLine}Requested Leon amount:{Environment.NewLine}";
        var url = $"mailto:{AdminEmail}?subject={Uri.EscapeDataString(subject)}&body={Uri.EscapeDataString(body)}";
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            TopUpStatusText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            TopUpStatusText.Text = $"Could not open the mail application: {ex.Message}";
            TopUpStatusText.Visibility = Visibility.Visible;
        }
    }

    private void CopyAdminEmailButton_Click(object sender, RoutedEventArgs e)
    {
        _clipboard.SetText(AdminEmail);
        TopUpStatusText.Foreground = (System.Windows.Media.Brush)FindResource("SuccessBrush");
        TopUpStatusText.Text = "Copied.";
        TopUpStatusText.Visibility = Visibility.Visible;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            TopUpStatusText.Text = string.Empty;
            TopUpStatusText.Visibility = Visibility.Collapsed;
        };
        timer.Start();
    }
}
