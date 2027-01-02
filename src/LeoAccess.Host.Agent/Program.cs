using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using LeoAccess.Host.Agent;
using LeoAccess.Windows;

namespace LeoAccess.Host.Agent;

internal static class Program
{
    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);

    private static void ReconnectDisconnectedConsole()
    {
        try
        {
            using var query = Process.Start(new ProcessStartInfo("qwinsta.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (query is null)
                return;

            var output = query.StandardOutput.ReadToEnd();
            query.WaitForExit(3000);
            var currentSession = Process.GetCurrentProcess().SessionId;
            foreach (var line in output.Split('\n'))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 4)
                    continue;
                var stateIndex = Array.FindIndex(parts, part => part.Equals("Disc", StringComparison.OrdinalIgnoreCase));
                if (stateIndex < 2 || !int.TryParse(parts[stateIndex - 1], out var sessionId) || sessionId <= 0)
                    continue;
                if (sessionId == currentSession)
                    continue;

                using var reconnect = Process.Start(new ProcessStartInfo("tscon.exe", $"{sessionId} /dest:console")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                reconnect?.WaitForExit(5000);
                try
                {
                    File.AppendAllText(
                        @"C:\ProgramData\LeoAccess\console-reconnect.log",
                        $"{DateTimeOffset.UtcNow:O} tscon {sessionId} exit={reconnect?.ExitCode}{Environment.NewLine}");
                }
                catch { }
                break;
            }
        }
        catch
        {
            // Best-effort recovery; the lock-screen helper still unlocks normally.
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        // A failed Winlogon child must never put a modal hard-error dialog over the
        // sign-in field. The dialog hides LogonUI from UI Automation and swallows the
        // credential injection. Suppress every native error box in helper modes.
        SetErrorMode(0x0001 | 0x0002 | 0x8000);

        // A crash must leave evidence for the next watchdog restart instead of dying
        // silently in a WinExe with no console.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try { new AgentLogger().Error($"Unhandled exception: {e.ExceptionObject}"); } catch { }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            try { new AgentLogger().Warn($"Unobserved task exception: {e.Exception}"); } catch { }
            e.SetObserved();
        };

        // The secure sign-in desktop exposes its credential box through UI Automation.
        // Wire it for every helper path, including the SYSTEM service child.
        SecureDesktopInput.PasswordFieldAutomation = SecureDesktopAutomation.TrySetPassword;

        if (args.Length >= 2 && string.Equals(args[0], "--secure-desktop-relay", StringComparison.OrdinalIgnoreCase))
        {
            return SecureDesktopPipeClient.RunRelay(args[1]);
        }

        if (args.Length >= 1 && string.Equals(args[0], "--install-secure-desktop-helper", StringComparison.OrdinalIgnoreCase))
        {
            var helperArgument = args.Length >= 2 ? args[1] : null;
            if (helperArgument is not null && SecureDesktopClientTrust.IsValidSha256(helperArgument))
                helperArgument = null; // legacy expected-hash argument is no longer trusted
            return AgentInstaller.InstallSecureDesktopHelperNext(helperArgument);
        }

        if (args.Length >= 1 && string.Equals(args[0], "--refresh-secure-desktop-service", StringComparison.OrdinalIgnoreCase))
            return AgentInstaller.RefreshSecureDesktopServiceFromCommandLine();

        if (args.Length >= 3 && string.Equals(args[0], "--install-secure-desktop-service", StringComparison.OrdinalIgnoreCase))
            return AgentInstaller.InstallSecureDesktopServiceFromCommandLine(args[1], args[2]);

        if (args.Length >= 2 && string.Equals(args[0], "--provision-firewall-rules", StringComparison.OrdinalIgnoreCase))
            return AgentInstaller.ProvisionFirewallRulesFromCommandLine(args[1]);

        if (args.Length >= 1 && string.Equals(args[0], "--secure-desktop-helper", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Any(argument => string.Equals(argument, "--service", StringComparison.OrdinalIgnoreCase)))
                return SecureDesktopHelperService.Run();

            using var helperCts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                helperCts.Cancel();
            };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => helperCts.Cancel();
            return SecureDesktopHelper.RunPipeServerAsync(helperCts.Token).GetAwaiter().GetResult();
        }

        if (args.Length >= 1 && string.Equals(args[0], "--register-secure-desktop-client", StringComparison.OrdinalIgnoreCase))
        {
            // Registers only the process image that is already running. The optional
            // argument is the expected SHA-256 (or a legacy path, which is validated
            // against the current image) so an elevated refresh task cannot register
            // an arbitrary file under the user-writable install root.
            var expectedHash = args.Length >= 2 && SecureDesktopClientTrust.IsValidSha256(args[1])
                ? args[1]
                : null;
            var expectedPath = args.Length >= 2 && expectedHash is null ? args[1] : null;
            var image = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(image) || !File.Exists(image))
                return 1;
            if (!string.IsNullOrWhiteSpace(expectedPath)
                && !string.Equals(
                    Path.GetFullPath(expectedPath),
                    Path.GetFullPath(image),
                    StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }
            if (!string.IsNullOrWhiteSpace(expectedHash)
                && !string.Equals(
                    SecureDesktopClientTrust.ComputeSha256(image),
                    expectedHash,
                    StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }

            return SecureDesktopClientTrust.TryWriteManifest(image) ? 0 : 1;
        }

        if (args.Length >= 3 && string.Equals(args[0], "--winlogon-type-pipe", StringComparison.OrdinalIgnoreCase))
        {
            return SecureDesktopHelper.RunWinlogonTypeFromPipe(args[1], args[2]);
        }

        if (args.Length >= 3 && string.Equals(args[0], "--winlogon-type-file", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return SecureDesktopHelper.RunWinlogonType(File.ReadAllText(args[1]).Trim(), args[2]);
            }
            finally
            {
                try { File.Delete(args[1]); } catch { }
            }
        }

        if (args.Length >= 3 && string.Equals(args[0], "--winlogon-type", StringComparison.OrdinalIgnoreCase))
        {
            return SecureDesktopHelper.RunWinlogonType(args[1], args[2]);
        }

        if (args.Length >= 2 && string.Equals(args[0], "--winlogon-keylog", StringComparison.OrdinalIgnoreCase))
        {
            // The service launches this child in the active console session. If the
            // console is sitting on a fresh logon screen while the user's session is
            // disconnected (tsdiscon/RDP), reconnect that session first so remote
            // unlock and the interactive Agent work again.
            ReconnectDisconnectedConsole();
            return SecureDesktopKeylog.Run(args[1], args.Length >= 3 ? args[2] : "Winlogon");
        }

        if (args.Length >= 1 && string.Equals(args[0], "--watchdog", StringComparison.OrdinalIgnoreCase))
        {
            return RunWatchdog();
        }

        // Apphost-only warm-up: the single-file bundle has already extracted its native
        // dependencies by the time Main runs. The installer/updater calls this once before
        // Run/logon/watchdog can start two agents at the same moment, avoiding 0xc0000142.
        if (args.Length >= 1 && string.Equals(args[0], "--bundle-warmup", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (args.Length >= 2 && string.Equals(args[0], "--lock-capture", StringComparison.OrdinalIgnoreCase))
        {
            return SecureDesktopCapture.Run(args[1]) ? 0 : 1;
        }

        if (args.Length >= 3 && string.Equals(args[0], "--secure-input-pump", StringComparison.OrdinalIgnoreCase))
        {
            return SecureDesktopInputPump.Run(args[1], args[2]);
        }

        if (args.Length >= 2 && string.Equals(args[0], "--ice-test", StringComparison.OrdinalIgnoreCase))
        {
            return IceProbe.Run(args[1], args.Length >= 3 ? args[2] : null);
        }

        if (args.Length >= 4 && string.Equals(args[0], "--unlock-helper", StringComparison.OrdinalIgnoreCase))
        {
            var ok = UnlockManager.RunWinlogonHelper(args[1], args[2] == "1", args[3]);
            return ok ? 0 : 1;
        }

        var options = AgentOptions.Parse(args);
        var log = new AgentLogger();

        // Host installer bootstrap path: enrol the per-user Agent and exit without
        // starting the long-running control loop, tray icon or media pipeline.
        if (options.EnrolOnly)
        {
            var enrolmentRuntime = new AgentRuntime(options, log);
            return enrolmentRuntime.EnrolOnlyAsync(CancellationToken.None).GetAwaiter().GetResult() ? 0 : 1;
        }

        if (options.AdoptInvite)
            return AgentInstaller.AdoptInvite(options, log) ? 0 : 2;

        // A crashed Privacy Screen session can leave blank system cursors behind.
        // Restore them before any UI/agent work and again if this process exits
        // while an overlay is active.
        PrivacyScreenController.RecoverAbandonedCursorState(log);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => PrivacyScreenController.RecoverAbandonedCursorState(log);

        if (!options.Install
            && !options.Uninstall
            && AgentInstaller.TryMigrateLegacyInstallation(log))
        {
            return 0;
        }

        if (options.Uninstall)
        {
            AgentRuntime.UninstallAsync(log, options.ElevatedAttempt).GetAwaiter().GetResult();
            return 0;
        }

        if (options.Install)
        {
            return AgentInstaller.Install(options, log);
        }

        AgentInstaller.EnsureSupervisionEnabled(log);

        using var mutex = new Mutex(
            initiallyOwned: false,
            name: BuildInstanceMutexName());

        var ownsMutex = false;
        try
        {
            // Allow up to 5 seconds for an older agent instance shutting down during --install
            // or auto-update to release the single-instance mutex so enrolment is never silently dropped.
            ownsMutex = mutex.WaitOne(TimeSpan.FromSeconds(5), exitContext: false);
        }
        catch (AbandonedMutexException)
        {
            ownsMutex = true;
        }

        if (!ownsMutex)
        {
            log.Warn("Another LeoAccess.Host.Agent instance is already running; exiting duplicate instance.");
            return 0;
        }

        try
        {
            var runtime = new AgentRuntime(options, log);
            AgentRuntime.Instance = runtime;
            runtime.RunAsync().GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex)
        {
            log.Error($"Agent crashed: {ex}");
            return 1;
        }
        finally
        {
            if (ownsMutex)
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch
                {
                    // Already released.
                }
            }
        }
    }

    /// <summary>
    /// Silent per-user watchdog entry point (scheduled every minute). It only starts the
    /// real Agent when the single-instance mutex is free; otherwise it exits in milliseconds.
    /// </summary>
    private static int RunWatchdog()
    {
        // The logon task and a per-minute watchdog tick could otherwise start two
        // single-file agents simultaneously; the losing bundle load fails with
        // 0xc0000142. Give the logon task time to start and win the instance mutex.
        Thread.Sleep(TimeSpan.FromSeconds(12));

        var log = new AgentLogger();
        var store = new AgentConfigStore();
        var now = DateTimeOffset.UtcNow;
        var running = GetRunningAgentProcesses()
            .Where(process => process.Id != Environment.ProcessId)
            .ToList();
        try
        {
            if (running.Count > 0)
            {
                AgentHeartbeat.TryRead(store, out var heartbeat);
                if (heartbeat is not null && !running.Any(process => process.Id == heartbeat.ProcessId))
                {
                    // The beacon belongs to a process that already exited; do not let a
                    // stale file make a healthy, freshly started Agent look hung.
                    heartbeat = null;
                }

                DateTimeOffset processStartedAt;
                try
                {
                    processStartedAt = running.Min(process => process.StartTime.ToUniversalTime());
                }
                catch
                {
                    processStartedAt = now;
                }

                if (!AgentHeartbeat.ShouldRestartStaleAgent(
                        now,
                        processStartedAt,
                        heartbeat,
                        staleAfter: TimeSpan.FromMinutes(3),
                        hubDisconnectedAfter: TimeSpan.FromMinutes(5)))
                {
                    return 0;
                }

                log.Warn(
                    "Agent process is present but unresponsive/disconnected; restarting it automatically " +
                    $"(heartbeat={heartbeat?.At:O}, hub={heartbeat?.HubState ?? "none"}, pid={running[0].Id}).");
                foreach (var process in running)
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                        // The process may exit while we are stopping it.
                    }
                }

                foreach (var process in running)
                {
                    try { process.WaitForExit(3000); } catch { }
                }
            }
        }
        finally
        {
            foreach (var process in running)
                process.Dispose();
        }

        using var mutex = new Mutex(initiallyOwned: false, name: BuildInstanceMutexName());
        var ownsMutex = false;
        try
        {
            ownsMutex = mutex.WaitOne(TimeSpan.FromSeconds(3));
        }
        catch (AbandonedMutexException)
        {
            ownsMutex = true;
        }

        if (!ownsMutex)
        {
            // A healthy Agent won the race; the next minute's watchdog tick re-checks it.
            return 0;
        }

        try
        {
            mutex.ReleaseMutex();
        }
        catch
        {
        }

        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe))
                return 1;

            if (AgentInstaller.TryRunElevatedInteractiveTask(out var taskStarted) && taskStarted)
                return 0;

            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory
            });
            return 0;
        }
        catch
        {
            return 1;
        }
    }

    private static List<Process> GetRunningAgentProcesses() =>
        AgentProcessLocator.FindInteractiveAgentProcesses().ToList();

    private static string BuildInstanceMutexName()
    {
        var instance = Environment.GetEnvironmentVariable("LEOACCESS_AGENT_INSTANCE");
        if (string.IsNullOrWhiteSpace(instance))
            return @"Local\LeoAccess.Host.Agent.SingleInstance";

        var safe = new string(instance.Where(char.IsLetterOrDigit).ToArray());
        return string.IsNullOrEmpty(safe)
            ? @"Local\LeoAccess.Host.Agent.SingleInstance"
            : $@"Local\LeoAccess.Host.Agent.SingleInstance.{safe}";
    }
}
