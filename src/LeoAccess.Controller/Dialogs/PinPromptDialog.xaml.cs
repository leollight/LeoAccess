using System.Windows;

namespace LeoAccess.Controller.Dialogs;

public partial class PinPromptDialog : Window
{
    public string Pin => PinBox.Password;

    public PinPromptDialog(string message)
    {
        InitializeComponent();
        MessageText.Text = message;
        Loaded += (_, _) => PinBox.Focus();
    }

    private void UnlockButton_Click(object sender, RoutedEventArgs e)
    {
        if (PinBox.Password.Length != 4 || !PinBox.Password.All(char.IsAsciiDigit))
        {
            ErrorText.Text = "Enter exactly four digits.";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
