using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Controller.Services;

namespace LeoAccess.Controller.Dialogs;

public partial class TopUpDialog : Window
{
    private readonly string _username;
    private readonly AdministratorContactDto _contact;

    public TopUpDialog(string username, IClipboardService clipboard, AdministratorContactDto contact)
    {
        _ = clipboard;
        _username = string.IsNullOrWhiteSpace(username) ? "Leo Access user" : username.Trim();
        _contact = contact;
        InitializeComponent();
        TopUpIntroText.Text =
            $"Request Leon from your administrator. Email Admin or WhatsApp opens a prepared message for {_username}.";
        TopUpSubjectText.Text = BuildSubject();
        AdminContactEmailText.Text = string.IsNullOrWhiteSpace(_contact.Email)
            ? "Not configured"
            : _contact.Email;
        WhatsAppAdminTopUpButton.IsEnabled = !string.IsNullOrWhiteSpace(_contact.WhatsAppNumber);
        WhatsAppAdminTopUpButton.ToolTip = WhatsAppAdminTopUpButton.IsEnabled
            ? $"Open WhatsApp for {_contact.WhatsAppNumber}"
            : "The primary administrator has not configured a WhatsApp number.";
    }

    private string BuildSubject() => $"{_username.ToUpperInvariant()} Requesting Top Up";

    private string BuildBody() =>
        $"Username: {_username}{Environment.NewLine}{Environment.NewLine}Requested Leon amount:{Environment.NewLine}";

    private void EmailAdminTopUpButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_contact.Email))
        {
            ShowStatus("The administrator email address is not configured.", isError: true);
            return;
        }

        var url = $"mailto:{_contact.Email}?subject={Uri.EscapeDataString(BuildSubject())}&body={Uri.EscapeDataString(BuildBody())}";
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            ShowStatus("Opened Email Admin.", isError: false);
        }
        catch (Exception ex)
        {
            ShowStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex), isError: true);
        }
    }

    private void WhatsAppAdminTopUpButton_Click(object sender, RoutedEventArgs e)
    {
        var digits = new string((_contact.WhatsAppNumber ?? string.Empty).Where(char.IsDigit).ToArray());
        if (string.IsNullOrWhiteSpace(digits))
        {
            ShowStatus("The administrator WhatsApp number is not configured.", isError: true);
            return;
        }

        var url = $"https://wa.me/{digits}?text={Uri.EscapeDataString(BuildBody())}";
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            ShowStatus("Opened WhatsApp.", isError: false);
        }
        catch (Exception ex)
        {
            ShowStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex), isError: true);
        }
    }

    private void ShowStatus(string message, bool isError)
    {
        TopUpStatusText.Text = message;
        TopUpStatusText.Foreground = (Brush)FindResource(isError ? "DangerBrush" : "SuccessBrush");
        TopUpStatusText.Visibility = Visibility.Visible;
    }
}
