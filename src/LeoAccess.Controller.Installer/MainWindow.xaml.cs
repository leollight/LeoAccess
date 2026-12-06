using System.Windows;

namespace LeoAccess.Controller.Installer;

public partial class MainWindow : Window
{
    private readonly string _payloadDir;
    private readonly bool _isUninstall;
    private bool _finished;

    public MainWindow()
        : this(
            ControllerInstallationEngine.GetDefaultInstallDirectory(),
            ControllerInstallationEngine.ResolveDefaultPayloadDirectory(),
            isUninstall: false)
    {
    }

    public MainWindow(string installDir, string payloadDir, bool isUninstall)
    {
        InitializeComponent();
        _payloadDir = payloadDir;
        _isUninstall = isUninstall;

        InstallDirBox.Text = installDir;
        VersionFooterText.Text = $"Version {ControllerInstallationEngine.GetInstallerVersionString()}";

        if (_isUninstall)
        {
            SetupTitleText.Text = "Uninstall Leo Access";
            SetupSubtitleText.Text = "Removes shortcuts and program files cleanly. Your saved configuration will be preserved.";
            DesktopShortcutCheck.Visibility = Visibility.Collapsed;
            LaunchAfterInstallCheck.Content = "Also remove saved user settings and device identity";
            LaunchAfterInstallCheck.IsChecked = false;
            PrimaryActionButton.Content = "Uninstall";
        }
    }

    private async void PrimaryActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_finished)
        {
            Close();
            return;
        }

        PrimaryActionButton.IsEnabled = false;
        CancelOrCloseButton.IsEnabled = false;
        OptionsPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;

        var engine = new ControllerInstallationEngine();
        var progress = new Progress<ControllerInstallProgress>(p =>
        {
            InstallProgressBar.Value = p.PercentComplete;
            ProgressStatusText.Text = p.PlainEnglishMessage;
        });

        ControllerInstallResult result;
        if (_isUninstall)
        {
            result = await engine.UninstallAsync(
                new ControllerUninstallOptions(InstallDirBox.Text.Trim(), LaunchAfterInstallCheck.IsChecked == true, Silent: false),
                progress,
                CancellationToken.None);
        }
        else
        {
            result = await engine.InstallOrUpgradeAsync(
                new ControllerInstallOptions(
                    _payloadDir,
                    InstallDirBox.Text.Trim(),
                    DesktopShortcutCheck.IsChecked == true,
                    LaunchAfterInstallCheck.IsChecked == true,
                    Silent: false),
                progress,
                CancellationToken.None);
        }

        _finished = true;

        if (result.Success && result.LaunchedSuccessfully)
        {
            ProgressStatusText.Text = "Completed! LEO ACCESS is starting...";
            ResultDetailText.Text = result.UserMessage;
            PrimaryActionButton.IsEnabled = false;
            CancelOrCloseButton.Visibility = Visibility.Collapsed;
            await Task.Delay(1200);
            Close();
            return;
        }

        ProgressStatusText.Text = result.Success ? "Completed!" : "Could not finish setup";
        ResultDetailText.Text = result.UserMessage;
        CancelOrCloseButton.Visibility = Visibility.Collapsed;
        PrimaryActionButton.Content = "Finish";
        PrimaryActionButton.IsEnabled = true;
    }

    private void CancelOrCloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
