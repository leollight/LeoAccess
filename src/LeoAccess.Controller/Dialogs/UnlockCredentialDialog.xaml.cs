using System.Windows;
using System.Windows.Controls;

namespace LeoAccess.Controller.Dialogs;

public partial class UnlockCredentialDialog : Window
{
    private readonly TextBox _visibleBox;

    public UnlockCredentialDialog()
    {
        InitializeComponent();
        _visibleBox = new TextBox { Margin = new Thickness(0, 4, 0, 4), Visibility = Visibility.Collapsed };
        if (CredentialBox.Parent is Panel panel)
        {
            var index = panel.Children.IndexOf(CredentialBox);
            panel.Children.Insert(index + 1, _visibleBox);
        }
    }

    public string Credential { get; private set; } = string.Empty;

    public bool BlankPassword => BlankPasswordCheck.IsChecked == true;

    public void ClearSensitiveInput()
    {
        CredentialBox.Clear();
        _visibleBox.Clear();
        BlankPasswordCheck.IsChecked = false;
        Credential = string.Empty;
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

    private void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        if (BlankPassword)
        {
            Credential = string.Empty;
            DialogResult = true;
            return;
        }

        var value = ShowCredentialCheck.IsChecked == true ? _visibleBox.Text : CredentialBox.Password;
        if (string.IsNullOrEmpty(value))
        {
            ErrorText.Text = "Enter the Host's Windows password or PIN, or select the blank-password option.";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        Credential = value;
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
