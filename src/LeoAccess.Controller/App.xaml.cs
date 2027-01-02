using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LeoAccess.Controller.Services;
using LeoAccess.Media.WebRtc;

namespace LeoAccess.Controller;

public partial class App : Application
{
    private static Mutex? _singleInstanceMutex;
    private DeepLinkService? _deepLinkService;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // WPF's default word-wise double-click is surprising in search, nickname,
        // filename and invitation fields. Select the entire editable value instead;
        // single-click caret placement and drag selection remain unchanged.
        EventManager.RegisterClassHandler(
            typeof(TextBox),
            UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler(SelectAllOnDoubleClick));
        EventManager.RegisterClassHandler(
            typeof(PasswordBox),
            UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler(SelectAllOnDoubleClick));
        _ = StartAsync(e).ContinueWith(
            task =>
            {
                var ex = task.Exception?.GetBaseException();
                if (ex is null)
                    return;
                DiagnosticLogBuffer.RecordError("App.Startup", ex.Message, ex);
                try
                {
                    Dispatcher.Invoke(() => Shutdown(1));
                }
                catch
                {
                    // The dispatcher may already be shutting down.
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    private static void SelectAllOnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2)
            return;

        switch (sender)
        {
            case TextBox textBox when !textBox.AcceptsReturn && !textBox.IsReadOnly:
                textBox.Focus();
                textBox.SelectAll();
                e.Handled = true;
                break;
            case PasswordBox passwordBox:
                passwordBox.Focus();
                passwordBox.SelectAll();
                e.Handled = true;
                break;
        }
    }

    internal static bool IsFatalDispatcherException(Exception exception)
    {
        exception = exception is AggregateException aggregate
            ? aggregate.GetBaseException()
            : exception;

        return exception is OutOfMemoryException
            or AccessViolationException
            or BadImageFormatException
            or TypeInitializationException
            or SEHException
            or StackOverflowException
            || (exception is InvalidOperationException invalidOperation
                && invalidOperation.Message.Contains(
                    "visual tree",
                    StringComparison.OrdinalIgnoreCase));
    }

    private async Task StartAsync(StartupEventArgs e)
    {
        // Decode VP8 in a disposable child process. Vpx.Net can raise an uncatchable
        // AccessViolationException on some frames; isolating it keeps the Controller alive.
        if (e.Args.Any(arg => string.Equals(arg, "--vp8-decoder-host", StringComparison.OrdinalIgnoreCase)))
        {
            Shutdown(Vp8DecoderHost.Run());
            return;
        }
        Vp8VideoDecoderAdapter.UseProcessIsolation = true;

        DispatcherUnhandledException += (_, args) =>
        {
            DiagnosticLogBuffer.RecordError("WPF.Dispatcher", args.Exception.Message, args.Exception);

            if (IsFatalDispatcherException(args.Exception))
            {
                // Let WPF shut the Controller down for a clean restart instead of
                // continuing with a corrupted visual tree, exhausted memory, or an
                // invalid runtime state.
                DiagnosticLogBuffer.RecordError(
                    "WPF.DispatcherFatal",
                    "Fatal UI exception; allowing the Controller to shut down.",
                    args.Exception);
                args.Handled = false;
                return;
            }

            // Known recoverable UI failures (network, IO, permissions, transient COM,
            // validation) must not terminate the Controller. Async-void handlers are
            // covered here even before they are migrated to RunUiActionAsync.
            args.Handled = true;
            if (Current.MainWindow is MainWindow window)
                window.ReportUiException(args.Exception, "Dispatcher");
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                DiagnosticLogBuffer.RecordError("AppDomain", ex.Message, ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            DiagnosticLogBuffer.RecordError("TaskScheduler", args.Exception.Message, args.Exception);
            args.SetObserved();
        };
        DiagnosticLogBuffer.RecordInfo("App", "Leo Access Controller starting.");

        var incomingDeepLink = e.Args.FirstOrDefault(
            arg => arg.StartsWith("leoaccess://", StringComparison.OrdinalIgnoreCase));

        var instanceSuffix = ControllerConfigStore.ResolveIsolatedInstanceSuffix();
        var mutexName = $@"Local\LeoAccess.Controller.SingleInstance{instanceSuffix}";
        _singleInstanceMutex = new Mutex(true, mutexName, out var createdNew);
        if (!createdNew)
        {
            if (!string.IsNullOrWhiteSpace(incomingDeepLink))
                DeepLinkService.ForwardToRunningInstance(incomingDeepLink);
            ActivateExistingWindow(string.IsNullOrWhiteSpace(instanceSuffix) ? null : Environment.ProcessPath);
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

        var updateHealthFile = ReadArgValue(e.Args, "--update-health-file");
        var updateHealthVersion = ReadArgValue(e.Args, "--update-health-version");
        if (!string.IsNullOrWhiteSpace(updateHealthFile))
            _ = WriteUpdateHealthMarkerAsync(updateHealthFile, updateHealthVersion, mainWindow);
        if (!string.IsNullOrWhiteSpace(updateHealthVersion))
        {
            // The updater only supplies this after a verified restart onto the new build.
            _ = mainWindow.Dispatcher.BeginInvoke(
                () => mainWindow.ShowPostUpdateConfirmation(updateHealthVersion),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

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

    private static string? ReadArgValue(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static async Task WriteUpdateHealthMarkerAsync(
        string path,
        string? expectedVersion,
        Window mainWindow)
    {
        try
        {
            // A partial/broken payload can start the process but never create a
            // visible main window. Only report healthy after the window is actually
            // loaded and visible, otherwise the updater must roll back the swap.
            var deadline = DateTime.UtcNow.AddSeconds(20);
            var visible = false;
            while (DateTime.UtcNow < deadline)
            {
                visible = await mainWindow.Dispatcher.InvokeAsync(
                    () => mainWindow.IsLoaded && mainWindow.IsVisible);
                if (visible)
                    break;
                await Task.Delay(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
            }

            if (!visible)
                return;

            // Give the first layout/render pass a moment to complete.
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            var version = string.IsNullOrWhiteSpace(expectedVersion)
                ? "ready"
                : expectedVersion.Trim();
            await File.WriteAllTextAsync(path, version).ConfigureAwait(false);
        }
        catch
        {
            // The updater will roll back when the marker is missing.
        }
    }

    private static void ActivateExistingWindow(string? requiredExecutablePath = null)
    {
        foreach (var process in Process.GetProcessesByName("LeoAccess.Controller"))
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(requiredExecutablePath))
                {
                    var processPath = process.MainModule?.FileName;
                    if (!string.Equals(processPath, requiredExecutablePath, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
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
