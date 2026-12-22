using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Controller.Services;

namespace LeoAccess.Controller.Dialogs;

public partial class TopUpDialog : Window
{
    private readonly string _username;
    private readonly string _accountId;
    private readonly AdministratorContactDto _contact;

    public TopUpDialog(string username, string? accountId, IClipboardService clipboard, AdministratorContactDto contact)
    {
        _ = clipboard;
        _username = AccountIdentity.DisplayUsername(string.IsNullOrWhiteSpace(username) ? "Leo Access user" : username.Trim());
        _accountId = string.IsNullOrWhiteSpace(accountId) ? "-" : accountId.Trim().ToUpperInvariant();
        _contact = contact;
        InitializeComponent();
        WhatsAppAdminTopUpButton.IsEnabled = !string.IsNullOrWhiteSpace(_contact.WhatsAppNumber);
        WhatsAppAdminTopUpButton.ToolTip = WhatsAppAdminTopUpButton.IsEnabled
            ? $"Open WhatsApp for {_contact.WhatsAppNumber}"
            : "The primary administrator has not configured a WhatsApp number.";
    }

    private string BuildSubject() => $"{_username} Requesting Top Up";

    private string BuildBody() =>
        $"Username: {_username}{Environment.NewLine}" +
        $"Account ID: {_accountId}{Environment.NewLine}{Environment.NewLine}" +
        $"Requested Leon amount:{Environment.NewLine}";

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

        var text = Uri.EscapeDataString(BuildBody());
        try
        {
            Process.Start(new ProcessStartInfo($"whatsapp://send?phone={digits}&text={text}") { UseShellExecute = true });
            ShowStatus("Opened WhatsApp.", isError: false);
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo($"https://wa.me/{digits}?text={text}") { UseShellExecute = true });
                ShowStatus("Opened WhatsApp in the web browser.", isError: false);
            }
            catch (Exception ex)
            {
                ShowStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex), isError: true);
            }
        }
    }

    private void ShowStatus(string message, bool isError)
    {
        TopUpStatusText.Text = message;
        TopUpStatusText.Foreground = (Brush)FindResource(isError ? "DangerBrush" : "SuccessBrush");
        TopUpStatusText.Visibility = Visibility.Visible;
    }
}
