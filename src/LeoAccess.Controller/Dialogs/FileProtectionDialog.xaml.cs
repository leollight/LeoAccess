using System.Windows;
using LeoAccess.Controller.Services;

namespace LeoAccess.Controller.Dialogs;

public partial class FileProtectionDialog : Window
{
    private readonly LocalFileProtection _protection;
    private readonly LocalGalleryService _gallery;
    private readonly LocalKeylogService? _keylogs;
    private readonly Guid _hostId;
    private readonly string _hostName;

    public string ResultMessage { get; private set; } = "File protection closed.";

    public FileProtectionDialog(
        LocalFileProtection protection,
        LocalGalleryService gallery,
        Guid hostId,
        string hostName,
        LocalKeylogService? keylogs = null)
    {
        InitializeComponent();
        _protection = protection;
        _gallery = gallery;
        _keylogs = keylogs;
        _hostId = hostId;
        _hostName = hostName;
        HostText.Text = $"Host: {hostName}. Protection is isolated per Host identity and AccountCode. " +
                        "Protected files open transparently for this signed-in Windows user; the PIN is the recovery key on another PC/profile.";
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        var status = _protection.GetStatus(_hostId, _hostName);
        StatusText.Text = status.Detail;
        AutoUnlockText.Text = status.Configured
            ? status.AutoUnlockAvailable
                ? "Windows DPAPI auto-unlock is available for the current signed-in user."
                : "DPAPI auto-unlock is unavailable. The PIN is required each time."
            : "No vault exists for this Host yet.";
        AuditText.Text = $"Local audit log: {_protection.AuditLogPath}";
        SetPinButton.Content = status.Configured ? "Change PIN" : "Set PIN";
        UnlockButton.IsEnabled = status.Configured && !status.Unlocked;
        LockButton.IsEnabled = status.Configured && status.Unlocked;
        ProtectExistingButton.IsEnabled = status.Configured && status.Unlocked;
    }

    private void SetPinButton_Click(object sender, RoutedEventArgs e)
    {
        var pin = PinBox.Password;
        if (pin != ConfirmPinBox.Password)
        {
            SetResult("The new PIN and confirmation do not match.", isError: true);
            return;
        }

        var status = _protection.GetStatus(_hostId, _hostName);
        var currentPin = status.Configured && !status.Unlocked ? CurrentPinBox.Password : null;
        var result = _protection.SetPin(_hostId, _hostName, pin, currentPin);
        SetResult(result.Success ? result.Message : result.Error ?? "Could not configure the PIN.", !result.Success);
        if (!result.Success)
            return;

        PinBox.Clear();
        ConfirmPinBox.Clear();
        CurrentPinBox.Clear();
        ResultMessage = result.Message;
        RefreshStatus();
    }

    private void UnlockButton_Click(object sender, RoutedEventArgs e)
    {
        var result = _protection.Unlock(_hostId, _hostName, PinBox.Password);
        SetResult(result.Success ? result.Message : result.Error ?? "Could not unlock file protection.", !result.Success);
        if (result.Success)
        {
            PinBox.Clear();
            ResultMessage = result.Message;
            RefreshStatus();
        }
    }

    private void LockButton_Click(object sender, RoutedEventArgs e)
    {
        var result = _protection.Lock(_hostId, _hostName);
        ResultMessage = result.Message;
        SetResult(result.Message, isError: false);
        RefreshStatus();
    }

    private void ProtectExistingButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var result = _gallery.ProtectExistingFiles(_hostId, _hostName);
            var keylogResult = _keylogs?.ProtectExistingFiles(
                _gallery.AccountCode, _hostId, _hostName);
            var message = keylogResult is null
                ? result.Message
                : $"{result.Message} {keylogResult.Message}";
            ResultMessage = message;
            SetResult(message, isError: result.Failed > 0 || keylogResult?.Failed > 0);
            RefreshStatus();
        }
        catch (Exception ex)
        {
            SetResult($"Could not protect existing files: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}", isError: true);
        }
    }

    private void SetResult(string message, bool isError)
    {
        ResultText.Text = message;
        ResultText.Foreground = isError
            ? System.Windows.Media.Brushes.IndianRed
            : (System.Windows.Media.Brush)FindResource("MutedTextBrush");
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
