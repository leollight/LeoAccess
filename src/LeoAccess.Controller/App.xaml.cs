using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using LeoAccess.Controller.Services;

namespace LeoAccess.Controller;

public partial class App : Application
{
    private static Mutex? _singleInstanceMutex;
    private DeepLinkService? _deepLinkService;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var incomingDeepLink = e.Args.FirstOrDefault(
            arg => arg.StartsWith("leoaccess://", StringComparison.OrdinalIgnoreCase));

        _singleInstanceMutex = new Mutex(true, @"Local\LeoAccess.Controller.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            if (!string.IsNullOrWhiteSpace(incomingDeepLink))
                DeepLinkService.ForwardToRunningInstance(incomingDeepLink);
            ActivateExistingWindow();
            Shutdown(0);
            return;
        }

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

        if (e.Args.Any(a => string.Equals(a, "--test-email-designer", StringComparison.OrdinalIgnoreCase)))
        {
            var testStore = new ControllerConfigStore();
            var testWindow = new MainWindow(
                sessionClient: null,
                configStore: testStore,
                clipboardService: null,
                confirmationService: null,
                stepUpAuthPrompt: null);
            testWindow.Show();
            var result = await testWindow.TestEmailDesignerAsync();
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "leoaccess-designer-result.txt"), result);
            testWindow.Close();
            Shutdown(result.StartsWith("ready", StringComparison.Ordinal) ? 0 : 1);
            return;
        }

        var configStore = new ControllerConfigStore();
        var cfg = configStore.Load();
        ThemeManager.ApplyTheme(ThemeManager.ParseTheme(cfg.Theme));

        var mainWindow = new MainWindow(
            sessionClient: null,
            configStore: configStore,
            clipboardService: null,
            confirmationService: null,
            stepUpAuthPrompt: null);
        MainWindow = mainWindow;
        mainWindow.Show();

        _deepLinkService = new DeepLinkService();
        _deepLinkService.Start(target => mainWindow.Dispatcher.BeginInvoke(
            () => mainWindow.HandleDeepLinkTarget($"leoaccess://open?target={target}")));
        if (!string.IsNullOrWhiteSpace(incomingDeepLink))
            mainWindow.HandleDeepLinkTarget(incomingDeepLink);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _deepLinkService?.Dispose();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static void ActivateExistingWindow()
    {
        foreach (var process in Process.GetProcessesByName("LeoAccess.Controller"))
        {
            try
            {
                if (process.MainWindowHandle == IntPtr.Zero)
                    continue;
                ShowWindow(process.MainWindowHandle, 9); // SW_RESTORE
                SetForegroundWindow(process.MainWindowHandle);
                return;
            }
            catch
            {
                // Ignore races while the other instance is closing.
            }
        }
    }
}
