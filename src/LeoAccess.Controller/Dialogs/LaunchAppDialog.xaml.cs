using System.Windows;

namespace LeoAccess.Controller.Dialogs;

public partial class LaunchAppDialog : Window
{
    public LaunchAppDialog()
    {
        InitializeComponent();
    }

    public string Executable { get; private set; } = string.Empty;
    public string? Arguments { get; private set; }

    private void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        var executable = ExecutableBox.Text.Trim();
        if (executable.Length == 0)
        {
            ErrorText.Text = "Enter the executable (for example notepad.exe) or a document path.";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        Executable = executable;
        var arguments = ArgumentsBox.Text.Trim();
        Arguments = arguments.Length == 0 ? null : arguments;
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
