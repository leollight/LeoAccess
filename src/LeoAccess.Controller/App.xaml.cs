using System.Windows;
using LeoAccess.Controller.Services;

namespace LeoAccess.Controller;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => string.Equals(a, "--uninstall-self", StringComparison.OrdinalIgnoreCase)))
        {
            var silent = e.Args.Any(a => string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase));
            var removeConfig = e.Args.Any(a => string.Equals(a, "--remove-config", StringComparison.OrdinalIgnoreCase));
            if (!silent)
            {
                var confirm = MessageBox.Show(
                    "Remove Leo Access (by DAVINCII) from this computer?\n\nThis removes the desktop shortcut, Start Menu entry, and Control Panel registration.",
                    "Uninstall Leo Access",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes)
                {
                    Shutdown(0);
                    return;
                }
            }

            ControllerSelfInstaller.UninstallSelfAndScheduleCleanup(removeConfig);
            if (!silent)
            {
                MessageBox.Show(
                    "Leo Access has been uninstalled.",
                    "Uninstall Leo Access",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            Shutdown(0);
            return;
        }

        var configStore = new ControllerConfigStore();
        var cfg = configStore.Load();
        ThemeManager.ApplyTheme(ThemeManager.ParseTheme(cfg.Theme));

        var skipWizard = e.Args.Any(a => string.Equals(a, "--skip-wizard", StringComparison.OrdinalIgnoreCase));
        var mainWindow = new MainWindow(
            sessionClient: null,
            configStore: configStore,
            clipboardService: null,
            confirmationService: null,
            stepUpAuthPrompt: null);
        MainWindow = mainWindow;
        mainWindow.Show();

        if (!skipWizard && !cfg.FirstRunCompleted)
        {
            mainWindow.OpenFirstRunWizardIfNeeded();
        }
    }
}
