using System.Windows;
using System.Windows.Input;
using LeoAccess.Controller.Services;
using LeoAccess.Security;

namespace LeoAccess.Controller.Dialogs;

public partial class ForgotPasswordDialog : Window
{
    private readonly SessionClient _sessionClient;
    private readonly string _serverUrl;

    public ForgotPasswordDialog(SessionClient sessionClient, string? initialServerUrl = null, string? initialEmail = null)
    {
        InitializeComponent();
        _sessionClient = sessionClient ?? throw new ArgumentNullException(nameof(sessionClient));
        _serverUrl = string.IsNullOrWhiteSpace(initialServerUrl)
            ? _sessionClient.BackendBaseUrl
            : initialServerUrl.Trim();
        ResetEmailBox.Text = initialEmail?.Trim() ?? string.Empty;
    }

    public bool PasswordWasReset { get; private set; }

    private async void SendResetEmailButton_Click(object sender, RoutedEventArgs e)
    {
        ResetErrorText.Visibility = Visibility.Collapsed;
        ResetRequestStatusText.Visibility = Visibility.Collapsed;

        var identifier = ResetEmailBox.Text.Trim();
        if (identifier.Length == 0)
        {
            ShowError("Enter your account email address or username.");
            return;
        }

        SendResetEmailButton.IsEnabled = false;
        SendResetEmailButton.Style = (Style)FindResource("PrimaryButtonStyle");
        try
        {
            var res = await _sessionClient.RequestPasswordResetAsync(_serverUrl, identifier);
            ResetRequestStatusText.Text = res.Message;
            ResetRequestStatusText.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            ShowError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
        finally
        {
            SendResetEmailButton.IsEnabled = true;
            SendResetEmailButton.Style = (Style)FindResource("SecondaryButtonStyle");
        }
    }

    private void ResetEmailBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            SendResetEmailButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        }
    }

    private void ShowError(string message)
    {
        ResetErrorText.Text = message;
        ResetErrorText.Visibility = Visibility.Visible;
    }
}
