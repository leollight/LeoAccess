using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace LeoAccess.Controller.Dialogs;

public partial class UnlockCredentialDialog : Window
{
    private readonly TextBox _visibleBox;
    private bool _busy;
    private bool _closed;

    public UnlockCredentialDialog()
    {
        InitializeComponent();
        _visibleBox = new TextBox { Margin = new Thickness(0, 4, 0, 4), Visibility = Visibility.Collapsed };
        if (CredentialBox.Parent is Panel panel)
        {
            var index = panel.Children.IndexOf(CredentialBox);
            panel.Children.Insert(index + 1, _visibleBox);
        }
        Closed += (_, _) => _closed = true;
    }

    /// <summary>
    /// Called by Save. Returns null when the credential unlocked the Host and the dialog
    /// may close, or a user-facing error that keeps the dialog open for another attempt.
    /// </summary>
    public Func<string, bool, Task<string?>>? TrySaveAsync { get; set; }

    public string Credential { get; private set; } = string.Empty;

    public bool BlankPassword => BlankPasswordCheck.IsChecked == true;

    public void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (ShowCredentialCheck.IsChecked == true)
            {
                _visibleBox.Focus();
                _visibleBox.SelectAll();
            }
            else
            {
                CredentialBox.Focus();
                CredentialBox.SelectAll();
            }
        }, DispatcherPriority.Input);
    }

    public void ClearSensitiveInput()
    {
        CredentialBox.Clear();
        _visibleBox.Clear();
        BlankPasswordCheck.IsChecked = false;
        Credential = string.Empty;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        SaveButton.IsEnabled = !busy;
        CancelButton.IsEnabled = !busy;
        SaveButton.Content = busy ? "Unlocking..." : "Save";
    }

    private void BlankPasswordCheck_Changed(object sender, RoutedEventArgs e)
    {
        var blank = BlankPassword;
        CredentialBox.IsEnabled = !blank;
        ShowCredentialCheck.IsEnabled = !blank;
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void ShowCredentialCheck_Changed(object sender, RoutedEventArgs e)
    {
        var show = ShowCredentialCheck.IsChecked == true;
        if (show)
        {
            _visibleBox.Text = CredentialBox.Password;
            _visibleBox.Visibility = Visibility.Visible;
            CredentialBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            CredentialBox.Password = _visibleBox.Text;
            CredentialBox.Visibility = Visibility.Visible;
            _visibleBox.Visibility = Visibility.Collapsed;
        }
    }

    private async void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        var value = ShowCredentialCheck.IsChecked == true ? _visibleBox.Text : CredentialBox.Password;
        if (!BlankPassword && string.IsNullOrEmpty(value))
        {
            ShowError("Enter the current PC PIN/password, or select the blank-password option.");
            return;
        }

        if (TrySaveAsync is null)
        {
            Credential = BlankPassword ? string.Empty : value;
            DialogResult = true;
            return;
        }

        ErrorText.Visibility = Visibility.Collapsed;
        SetBusy(true);
        try
        {
            var error = await TrySaveAsync(BlankPassword ? string.Empty : value, BlankPassword);
            if (_closed)
                return;
            if (error is null)
            {
                Credential = BlankPassword ? string.Empty : value;
                DialogResult = true;
                return;
            }
            ShowError(error);
        }
        catch (Exception ex)
        {
            if (!_closed)
                ShowError(ex.Message);
        }
        finally
        {
            if (!_closed)
                SetBusy(false);
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        DialogResult = false;
    }
}
