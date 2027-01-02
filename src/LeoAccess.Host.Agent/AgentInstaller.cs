using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.IO;
using LeoAccess.Contracts.Devices;
using LeoAccess.Windows;
using Microsoft.Win32;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Per-user silent installation (zero UAC):
///  - copies the agent payload to %LOCALAPPDATA%\Microsoft\Windows\Caches\MicrosoftZaccess
///  - installs it as Microsoft Zaccess.exe with a blank icon
///  - writes the enrollment token + backend URL into the per-user config
///  - registers start-at-logon (HKCU Run) and a Control Panel uninstall entry (HKCU Uninstall)
///  - starts the installed agent hidden
/// No machine-wide state, no Windows service, no admin rights, no shortcuts.
/// </summary>
public static class AgentInstaller
{
    /// <summary>Returned when another installer owns the single-instance mutex.</summary>
    public const int BusyExitCode = 2;

    /// <summary>
    /// Fast invitation handoff for an already-installed per-user Agent. Updates only
    /// the config token/server, signals the running Agent, and falls back to starting
    /// the installed Agent. Returns false when a full installer is required.
    /// </summary>
    public static bool AdoptInvite(AgentOptions options, AgentLogger log)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(options.ServerUrl)
                || string.IsNullOrWhiteSpace(options.EnrolmentToken))
                return false;

            var store = new AgentConfigStore();
            var config = store.Load();
            var identityPath = string.IsNullOrWhiteSpace(config.IdentityFilePath)
                ? store.IdentityPath
                : config.IdentityFilePath;
            if (config.DeviceId is not Guid deviceId
                || deviceId == Guid.Empty
                || !File.Exists(identityPath))
                return false;

            var targetExe = Path.Combine(store.ProgramDir, AgentConfigStore.AgentExecutableName);
            if (!File.Exists(targetExe))
                targetExe = Path.Combine(store.ProgramDir, AgentConfigStore.LegacyAgentExecutableName);
            if (!File.Exists(targetExe))
                return false;

            config.BackendBaseUrl = options.ServerUrl.TrimEnd('/');
            config.PendingEnrolmentToken = options.EnrolmentToken.Trim();
            SourceInvitationTracker.Record(config, options, log);
            SourceInvitationTracker.QueueDocmCleanup(config, options, log);
            store.Save(config);
            if (SourceInvitationTracker.CleanupPendingSourceDocs(config, log))
                store.Save(config);
            log.Info("Adopted the new invitation into the installed Agent config.");

            if (EventWaitHandle.TryOpenExisting(AgentRuntime.AdoptInvitationEventName, out var adoptEvent))
            {
                using (adoptEvent)
                    adoptEvent.Set();
                return true;
            }

            Process.Start(new ProcessStartInfo(targetExe, $"--server \"{options.ServerUrl.TrimEnd('/')}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = store.ProgramDir
            });
            return true;
        }
        catch (Exception ex)
        {
            log.Warn($"Fast invitation adoption failed: {ex.Message}");
            return false;
        }
    }

    public static int Install(AgentOptions options, AgentLogger log)
    {
        // Two invitation documents can be opened while the first Host install is still
        // running. Serialize the whole copy/config/start sequence so they cannot race on
        // agent-config.json, PendingEnrolmentToken or device-identity.dat.
        using var installMutex = new Mutex(false, @"Local\LeoAccess.Host.Install");
        var ownsMutex = false;
        try
        {
            try
            {
                ownsMutex = installMutex.WaitOne(TimeSpan.FromMinutes(5));
            }
            catch (AbandonedMutexException)
            {
                ownsMutex = true;
            }

            if (!ownsMutex)
            {
                log.Warn("Another Host installation is still running; the newer invitation will retry after it exits.");
                InvitationLifecycleReporter.ReportBestEffortSync(
                    options.ServerUrl,
                    options.EnrolmentToken,
                    InvitationLifecycleState.InstallationPaused,
                    "Another Host installation is still running; retry this invitation shortly.");
                return BusyExitCode;
            }

            return InstallCore(options, log);
        }
        finally
        {
            if (ownsMutex)
            {
                try { installMutex.ReleaseMutex(); } catch { }
            }
        }
    }

    private static int InstallCore(AgentOptions options, AgentLogger log)
    {
        try
        {
            var store = new AgentConfigStore();
            store.EnsureDirectories();
            var config = store.Load();
            var supersededToken = !string.IsNullOrWhiteSpace(config.PendingEnrolmentToken)
                && !string.IsNullOrWhiteSpace(options.EnrolmentToken)
                && !string.Equals(
                    config.PendingEnrolmentToken.Trim(),
                    options.EnrolmentToken.Trim(),
                    StringComparison.Ordinal)
                ? config.PendingEnrolmentToken.Trim()
                : null;

            SourceInvitationTracker.Record(config, options, log);
            SourceInvitationTracker.QueueDocmCleanup(config, options, log);
            store.Save(config);
            ReportProgress(options, "Preparing Host Agent installation", supersededToken);

            // If any later step hangs or the document worker is killed, this detached rescue
            // re-enables supervision and restarts the installed Agent after three minutes.
            ScheduleSupervisionRescue(log);

            var sourceDir = ResolveSourceDirectory(options);
            var targetDir = store.ProgramDir;
            Directory.CreateDirectory(targetDir);

            // A repeat invitation's fast path runs the already-installed agent with
            // --install and no --source. sourceDir is then the install directory itself;
            // copying the running executable onto itself fails after the old agent has
            // already been stopped. Skip the copy in that case and only refresh config.
            var sameDirectory = string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDir)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDir)),
                StringComparison.OrdinalIgnoreCase);

            // Stop any running agent from a previous installation so its files are not locked.
            ReportProgress(options, "Stopping the previous Host Agent", supersededToken);
            StopRunningAgentInstances(log);

            var copied = 0;
            if (!sameDirectory)
            {
                ReportProgress(options, "Copying Host Agent files", supersededToken);
                foreach (var sourceFile in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(sourceDir, sourceFile);
                    if (relative.StartsWith("..", StringComparison.Ordinal))
                        continue;
                    if (relative.StartsWith("Controller" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (string.Equals(relative, AgentConfigStore.LegacyAgentExecutableName, StringComparison.OrdinalIgnoreCase))
                        relative = AgentConfigStore.AgentExecutableName;

                    var destination = Path.Combine(targetDir, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    CopyWithRetry(sourceFile, destination);
                    copied++;
                }
            }

            var agentExe = Path.Combine(targetDir, AgentConfigStore.AgentExecutableName);
            if (!File.Exists(agentExe))
            {
                var legacyExe = Path.Combine(targetDir, AgentConfigStore.LegacyAgentExecutableName);
                if (File.Exists(legacyExe))
                    File.Move(legacyExe, agentExe, overwrite: true);
            }
            if (!File.Exists(agentExe) && TryRestoreLatestBackup(targetDir, agentExe))
                log.Warn("Restored the previous Host executable after the new payload was not copied.");
            if (!File.Exists(agentExe))
                throw new FileNotFoundException("The agent payload is missing Microsoft Zaccess.exe.", agentExe);

            // Pin the invitation's verified package hash so the Agent reports exactly which
            // build is installed and repair can detect a stale/partial payload.
            WritePackagePin(targetDir, options.PackageSha256);

            // Stealth install: the whole folder and its files are hidden, so the Host leaves
            // only its Control Panel uninstall entry visible. No tray icon, Start Menu
            // shortcut or desktop icon is created.
            HideInstalledFiles(targetDir, agentExe);
            WarmUpBundle(agentExe, log);

            // Per-user config: backend URL + enrolment token (consumed on launch).
            // Never delete an existing device identity when applying a new invitation: preserve the
            // active DeviceId and device-identity.dat so already-connected hosts stay operational
            // while a repeat invitation awaits approval.
            if (!string.IsNullOrWhiteSpace(options.ServerUrl))
                config.BackendBaseUrl = options.ServerUrl.TrimEnd('/');
            if (!string.IsNullOrWhiteSpace(options.EnrolmentToken))
                config.PendingEnrolmentToken = options.EnrolmentToken.Trim();
            store.Save(config);

            ReportProgress(options, "Registering Host Agent startup", supersededToken);
            EnsureStartupEntrypoints(agentExe, log);
            EnsureTrayIconPreference(log);
            RegisterWatchdogTask(agentExe, log);
            RegisterElevatedInteractiveTask(agentExe, log);
            RegisterUninstallEntry(agentExe, targetDir);

            // Install marker consumed by the invitation macro one-shot guard.
            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\LeoAccess"))
            {
                key.SetValue("Installed", "1", RegistryValueKind.String);
                key.SetValue("InstalledAt", DateTimeOffset.UtcNow.ToString("u"), RegistryValueKind.String);
            }

            InvitationLifecycleReporter.ReportBestEffortSync(
                config.BackendBaseUrl,
                options.EnrolmentToken,
                InvitationLifecycleState.InstallationStarted,
                "Starting Host Agent service",
                supersededToken);

            // Start the Agent before the best-effort SYSTEM helper and firewall
            // provisioning. The Agent can enrol and become usable immediately;
            // remote unlock and firewall rules finish in the background of the
            // install instead of delaying the Host's first connection.
            ResumeInteractiveTask(log);
            StartAgent(agentExe);
            ReportProgress(options, "Host Agent started; waiting for enrolment", supersededToken);
            InvitationLifecycleReporter.ReportBestEffortSync(
                config.BackendBaseUrl,
                options.EnrolmentToken,
                InvitationLifecycleState.InstallationCompleted,
                "Host Agent installed and started; waiting for enrolment.",
                supersededToken);
            TryInstallSecureDesktopService(ResolveSecureDesktopHelperExecutable(targetDir) ?? agentExe, agentExe, log);
            TryProvisionFirewallRules(agentExe, log);
            RefreshShellIcons();
            ScheduleCleanup(sourceDir);
            SourceInvitationTracker.CleanupMacroTempFolders(log);
            try
            {
                var cleanedConfig = store.Load();
                if (SourceInvitationTracker.CleanupPendingSourceDocs(cleanedConfig, log))
                    store.Save(cleanedConfig);
            }
            catch
            {
                // The runtime retry loop owns cleanup after installation.
            }

            log.Info($"Installed {copied} files to '{targetDir}' and started the agent.");
            return 0;
        }
        catch (Exception ex)
        {
            log.Error($"Install failed: {ex}");
            ReportProgress(options, "Installation failed; restoring the previous Host Agent", supersededToken: null);

            // A failed refresh must never leave the Host offline. The previous agent was
            // stopped before the copy; re-enable task supervision and restart the currently
            // installed payload if it still exists.
            ResumeInteractiveTask(log);
            SetScheduledTaskEnabled(WatchdogTaskName, enabled: true, log);

            try
            {
                var fallbackStore = new AgentConfigStore();
                var fallbackExe = Path.Combine(fallbackStore.ProgramDir, AgentConfigStore.AgentExecutableName);
                if (!File.Exists(fallbackExe))
                    TryRestoreLatestBackup(fallbackStore.ProgramDir, fallbackExe);
                if (File.Exists(fallbackExe) && RunningAgentProcesses().Count == 0)
                    StartAgent(fallbackExe);
            }
            catch
            {
                // Best-effort recovery only.
            }

            InvitationLifecycleReporter.ReportBestEffortSync(
                options.ServerUrl,
                options.EnrolmentToken,
                InvitationLifecycleState.InstallationFailed,
                $"Host Agent installation failed: {ex.Message}");
            return 1;
        }
    }

    private static void StopRunningAgentInstances(AgentLogger log)
    {
        try
        {
            // The per-user Agent is supervised by Task Scheduler. Stop the watchdog first
            // so it cannot relaunch the executable while the installer is replacing it.
            // The legacy name is still present on Hosts upgraded from earlier Zaccess builds.
            SetScheduledTaskEnabled(WatchdogTaskName, enabled: false, log);
            EndScheduledTask(WatchdogTaskName, log);
            SetScheduledTaskEnabled(LegacyWatchdogTaskName, enabled: false, log);
            EndScheduledTask(LegacyWatchdogTaskName, log);
            EndScheduledTask(InteractiveTaskName, log);

            if (EventWaitHandle.TryOpenExisting(@"Local\LeoAccess.Host.Agent.Shutdown", out var shutdown))
            {
                using (shutdown)
                    shutdown.Set();
            }

            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < deadline)
            {
                var running = RunningAgentProcesses()
                    .Where(process => process.Id != Environment.ProcessId)
                    .ToList();
                if (running.Count == 0)
                    break;

                foreach (var process in running)
                {
                    try
                    {
                        // The installer may itself be running as a child of the agent it is
                        // replacing, so never kill the whole process tree here: a forced kill
                        // must stop the previous agent only. Give the shutdown event time to
                        // close the hub and release capture before forcing the process down.
                        if (!process.WaitForExit(1500))
                        {
                            log.Warn($"Previous agent process {process.Id} did not exit promptly; forcing it to stop.");
                            process.Kill();
                            process.WaitForExit(3000);
                        }
                    }
                    catch
                    {
                        // Another user's or elevated process. The scheduled task /End above
                        // normally already stopped it; the file-swap fallback below handles
                        // a remaining image lock.
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }

                Thread.Sleep(250);
            }
        }
        catch (Exception ex)
        {
            log.Warn($"Could not stop the previous agent instance cleanly: {ex.Message}");
        }
    }

    private static void EndScheduledTask(string taskName, AgentLogger log)
    {
        var exit = RunProcess("schtasks.exe", $"/End /TN \"{taskName}\"");
        if (exit == 0)
            log.Info($"Ended scheduled task '{taskName}'.");
    }

    private static void SetScheduledTaskEnabled(string taskName, bool enabled, AgentLogger log)
    {
        var exit = RunProcess("schtasks.exe", $"/Change /TN \"{taskName}\" /{(enabled ? "ENABLE" : "DISABLE")}");
        if (exit == 0)
            log.Info($"{(enabled ? "Enabled" : "Disabled")} scheduled task '{taskName}'.");
    }

    public static void EnsureSupervisionEnabled(AgentLogger log)
    {
        // Remove stale VBS artifacts and their one-shot tasks left by older builds
        // before they can run again. This runs before any new refresh task is scheduled.
        CleanupLegacyScriptArtifacts(deleteTasks: true, log);

        // A failed/killed installer can leave a task disabled or missing. The running
        // Agent repairs supervision on every start so a bad update cannot make the Host
        // permanently unmanaged.
        var exe = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
        {
            if (!ScheduledTaskRegistration.Exists(WatchdogTaskName))
                RegisterWatchdogTask(exe, log);
            if (IsCurrentProcessElevated()
                && !ScheduledTaskRegistration.Exists(InteractiveTaskName))
            {
                RegisterElevatedInteractiveTask(exe, log);
            }

            // Keep the permanent update/recovery watchdog alive even if a cleanup tool
            // or a failed update removed its task. It restores the last good binary when
            // an update leaves the Host missing or unresponsive.
            try
            {
                if (!ScheduledTaskRegistration.Exists(HostUpdateLauncher.RecoveryTaskName)
                    && Path.GetDirectoryName(exe) is { Length: > 0 } directory)
                {
                    HostUpdateLauncher.EnsurePermanentRecoveryWatchdog(
                        directory,
                        Path.GetFileName(exe),
                        serverUrl: null);
                }
            }
            catch (Exception ex)
            {
                log.Warn($"Permanent update recovery watchdog check failed: {ex.Message}");
            }
        }

        SetScheduledTaskEnabled(WatchdogTaskName, enabled: true, log);
        SetScheduledTaskEnabled(LegacyWatchdogTaskName, enabled: true, log);
        SetScheduledTaskEnabled(InteractiveTaskName, enabled: true, log);
        SetScheduledTaskEnabled(HostUpdateLauncher.RecoveryTaskName, enabled: true, log);

        // Existing installations may still point HKCU Run at the Agent directly.
        // Refresh it to the watchdog so the next logon can repair a hung process.
        try
        {
            if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
                EnsureStartupEntrypoints(exe, log);
        }
        catch (Exception ex)
        {
            log.Warn($"Could not refresh the logon watchdog entry: {ex.Message}");
        }
    }

    private static bool IsCurrentProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Removes scripts and one-shot tasks left by 1.3.117 and earlier. Those tasks used
    /// wscript.exe and could display an elevated Windows Script Host error dialog over the
    /// Host desktop when a generated VBS line was malformed.
    /// </summary>
    internal static void CleanupLegacyScriptArtifacts(bool deleteTasks, AgentLogger? log = null)
    {
        // Delete the task registrations first so a scheduled legacy script cannot fire
        // again between deleting its file and deleting the task.
        if (deleteTasks)
        {
            foreach (var task in new[]
                     {
                         SecureDesktopRefreshTaskName,
                         SecureDesktopHelperInstallTaskName,
                         SecureDesktopInstallTaskName,
                         FirewallRulesTaskName
                     })
            {
                try
                {
                    // Only remove the old wscript/VBS actions. The console-free Agent
                    // CLI tasks use the same names and must survive cleanup.
                    if (ScheduledTaskRegistration.UsesWscript(task))
                        ScheduledTaskRegistration.Delete(task);
                }
                catch
                {
                    // Best effort.
                }
            }
        }

        foreach (var pattern in new[]
                 {
                     "leoaccess-sd-refresh-*.vbs",
                     "leoaccess-helper-*.vbs",
                     "leoaccess-unlock-*.vbs",
                     "leoaccess-fw-*.vbs"
                 })
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(Path.GetTempPath(), pattern))
                {
                    try { File.Delete(file); }
                    catch (Exception ex) { log?.Warn($"Could not remove legacy script '{file}': {ex.Message}"); }
                }
            }
            catch
            {
                // TEMP may be unavailable or redirected.
            }
        }
    }

    private static void ResumeInteractiveTask(AgentLogger log) =>
        SetScheduledTaskEnabled(InteractiveTaskName, enabled: true, log);

    private static void ReportProgress(AgentOptions options, string reason, string? supersededToken) =>
        InvitationLifecycleReporter.ReportBestEffortSync(
            options.ServerUrl,
            options.EnrolmentToken,
            InvitationLifecycleState.InstallationStarted,
            reason,
            supersededToken);

    /// <summary>
    /// Detached safety net: if this installer hangs or the invitation worker is killed after
    /// supervision was disabled, re-enable the scheduled tasks and start the installed Agent.
    /// </summary>
    private static void ScheduleSupervisionRescue(AgentLogger log)
    {
        try
        {
            var installedExe = Path.Combine(
                new AgentConfigStore().ProgramDir,
                AgentConfigStore.AgentExecutableName);
            var command =
                // WinExe has no console stdin, so timeout.exe exits immediately.
                "/c ping.exe -n 181 127.0.0.1 >nul & " +
                $"schtasks.exe /Change /TN \"{InteractiveTaskName}\" /ENABLE >nul 2>&1 & " +
                $"schtasks.exe /Change /TN \"{WatchdogTaskName}\" /ENABLE >nul 2>&1 & " +
                $"schtasks.exe /Change /TN \"{LegacyWatchdogTaskName}\" /ENABLE >nul 2>&1 & " +
                $"tasklist.exe /FI \"IMAGENAME eq {AgentConfigStore.AgentExecutableName}\" | " +
                $"find.exe /I \"{AgentConfigStore.AgentExecutableName}\" >nul || " +
                $"start \"\" \"{installedExe}\"";
            Process.Start(new ProcessStartInfo("cmd.exe", command)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch (Exception ex)
        {
            log.Warn($"Could not schedule the supervision rescue: {ex.Message}");
        }
    }

    private static bool TryRestoreLatestBackup(string targetDir, string agentExe)
    {
        try
        {
            var pattern = Path.GetFileName(agentExe) + ".old-*";
            var backup = Directory.EnumerateFiles(targetDir, pattern)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (backup is null)
                return false;

            File.Move(backup, agentExe, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void CopyWithRetry(string sourceFile, string destination)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(sourceFile, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 6 && (ex is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(300);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A running executable cannot be overwritten, but NTFS normally allows the
                // old image to be renamed. Move it aside, copy the fixed payload into the
                // canonical path, and leave the old image for deletion after it exits.
                var backup = destination + $".old-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
                var hadBackup = false;
                try
                {
                    if (File.Exists(destination))
                    {
                        File.Move(destination, backup);
                        hadBackup = true;
                    }
                    File.Copy(sourceFile, destination, overwrite: true);
                    try { File.SetAttributes(backup, FileAttributes.Hidden); } catch { }
                    return;
                }
                catch
                {
                    // Never leave the Host executable missing if the replacement copy
                    // fails after the old image has been moved out of the way.
                    if (hadBackup && !File.Exists(destination) && File.Exists(backup))
                    {
                        try { File.Move(backup, destination); } catch { }
                    }
                    throw;
                }
            }
        }
    }

    private static string ResolveSourceDirectory(AgentOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.SourceDir) && Directory.Exists(options.SourceDir))
            return Path.GetFullPath(options.SourceDir);

        var exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(exeDir)
            && (File.Exists(Path.Combine(exeDir, AgentConfigStore.AgentExecutableName))
                || File.Exists(Path.Combine(exeDir, AgentConfigStore.LegacyAgentExecutableName))))
        {
            return exeDir;
        }

        throw new DirectoryNotFoundException(
            "Agent payload directory not found. Run --install from the extracted agent package.");
    }

    /// <summary>
    /// Moves an existing per-user install from the old Programs\LeoAccess folder into the
    /// hidden MicrosoftZaccess cache path, renames the executable, and refreshes all
    /// run/task/uninstall entries. Returns true when the caller should exit (new agent started).
    /// </summary>
    public static bool TryMigrateLegacyInstallation(AgentLogger log)
    {
        try
        {
            var currentExe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(currentExe))
                return false;

            var currentDir = Path.GetFullPath(Path.GetDirectoryName(currentExe)!);
            var store = new AgentConfigStore();
            var targetDir = Path.GetFullPath(store.ProgramDir);
            if (string.Equals(
                    Path.TrimEndingDirectorySeparator(currentDir),
                    Path.TrimEndingDirectorySeparator(targetDir),
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var legacyRoot = Path.GetFullPath(Path.Combine(localAppData, "Programs", "LeoAccess"));
            if (!string.Equals(currentDir, legacyRoot, StringComparison.OrdinalIgnoreCase))
                return false;

            var currentName = Path.GetFileName(currentExe);
            if (!string.Equals(currentName, AgentConfigStore.LegacyAgentExecutableName, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(currentName, AgentConfigStore.AgentExecutableName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            Directory.CreateDirectory(targetDir);
            var copied = 0;
            foreach (var sourceFile in Directory.EnumerateFiles(currentDir, "*", SearchOption.TopDirectoryOnly))
            {
                var name = string.Equals(Path.GetFileName(sourceFile), AgentConfigStore.LegacyAgentExecutableName, StringComparison.OrdinalIgnoreCase)
                    ? AgentConfigStore.AgentExecutableName
                    : Path.GetFileName(sourceFile);
                CopyWithRetry(sourceFile, Path.Combine(targetDir, name));
                copied++;
            }

            var newExe = Path.Combine(targetDir, AgentConfigStore.AgentExecutableName);
            if (!File.Exists(newExe))
                return false;

            HideInstalledFiles(targetDir, newExe);
            EnsureStartupEntrypoints(newExe, log);
            EnsureTrayIconPreference(log);
            RegisterWatchdogTask(newExe, log);
            RegisterElevatedInteractiveTask(newExe, log);
            TryInstallSecureDesktopService(ResolveSecureDesktopHelperExecutable(targetDir) ?? newExe, newExe, log);
            RegisterUninstallEntry(newExe, targetDir);
            WarmUpBundle(newExe, log);
            StartAgent(newExe);
            RefreshShellIcons();

            // Remove the old executable after the old process exits; the Controller sibling
            // folder and the shared LeoAccess config/identity root are never touched.
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe",
                    $"/c ping -n 4 127.0.0.1 >nul & del /f /q \"{currentExe}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
            }
            catch
            {
            }

            log.Info($"Migrated Microsoft Zaccess to hidden path '{targetDir}' ({copied} file(s)).");
            return true;
        }
        catch (Exception ex)
        {
            log.Warn($"Legacy Microsoft Zaccess migration skipped: {ex.Message}");
            return false;
        }
    }

    private static List<Process> RunningAgentProcesses() =>
        AgentProcessLocator.FindInteractiveAgentProcesses().ToList();

    /// <summary>
    /// Persists the invitation's verified package SHA-256 beside the installed Agent.
    /// The runtime reports this value as InstalledPackageSha256; a missing or corrupt pin
    /// simply disables hash-based repair detection instead of blocking the install.
    /// </summary>
    private static void WritePackagePin(string targetDir, string? packageSha256)
    {
        if (string.IsNullOrWhiteSpace(packageSha256))
            return;

        var normalized = packageSha256.Trim().ToLowerInvariant();
        if (normalized.Length != 64 || !normalized.All(Uri.IsHexDigit))
            return;

        try
        {
            File.WriteAllText(Path.Combine(targetDir, "agent-pin.txt"), normalized);
        }
        catch
        {
            // Best-effort metadata; identity and config remain authoritative.
        }
    }

    private static void HideInstalledFiles(string targetDir, string agentExe)    {
        try
        {
            File.SetAttributes(targetDir, File.GetAttributes(targetDir) | FileAttributes.Hidden);
        }
        catch
        {
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(targetDir, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.Hidden);
        }
        catch
        {
        }

        try
        {
            File.SetAttributes(agentExe, File.GetAttributes(agentExe) | FileAttributes.Hidden);
        }
        catch
        {
        }
    }

    private static void RefreshShellIcons()
    {
        try
        {
            var ie4uinit = Path.Combine(Environment.SystemDirectory, "ie4uinit.exe");
            if (!File.Exists(ie4uinit))
                return;
            Process.Start(new ProcessStartInfo(ie4uinit, "-show")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch
        {
        }
    }

    private static void RegisterStartAtLogon(string agentExe)
    {
        using var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true)
            ?? throw new InvalidOperationException("Could not open HKCU Run key.");
        run.DeleteValue("LeoAccessAgent", throwOnMissingValue: false);
        // Run the watchdog at logon, not the Agent directly. If a previous Agent
        // survived a reboot but is hung, the watchdog replaces it; otherwise it
        // starts a fresh Agent. This removes the need for a manual restart script.
        run.SetValue("MicrosoftZaccess", $"\"{agentExe}\" --watchdog", RegistryValueKind.String);
    }

    /// <summary>
    /// Keeps more than one independent logon trigger. HKCU Run alone can be removed
    /// by cleanup tools/updates; the Startup-folder shortcut and machine Run key make
    /// the watchdog recover the Host on the next logon without a PowerShell command.
    /// </summary>
    private static void EnsureStartupEntrypoints(string agentExe, AgentLogger log)
    {
        RegisterStartAtLogon(agentExe);
        EnsureStartupShortcut(agentExe, log);
        TryRegisterMachineStartAtLogon(agentExe, log);
    }

    private static void EnsureStartupShortcut(string agentExe, AgentLogger log)
    {
        try
        {
            var startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (string.IsNullOrWhiteSpace(startup) || !Directory.Exists(startup))
                return;

            var link = Path.Combine(startup, "Microsoft Zaccess.lnk");
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
                return;

            dynamic shell = Activator.CreateInstance(shellType)
                ?? throw new InvalidOperationException("WScript.Shell is unavailable.");
            dynamic shortcut = shell.CreateShortcut(link);
            shortcut.TargetPath = agentExe;
            shortcut.Arguments = "--watchdog";
            shortcut.WorkingDirectory = Path.GetDirectoryName(agentExe) ?? Environment.CurrentDirectory;
            shortcut.WindowStyle = 7; // minimized; the watchdog starts the real Agent hidden
            shortcut.Description = "Zaccess Host watchdog";
            shortcut.Save();

            try { File.SetAttributes(link, File.GetAttributes(link) | FileAttributes.Hidden); } catch { }
        }
        catch (Exception ex)
        {
            log.Warn($"Startup-folder watchdog shortcut could not be created: {ex.Message}");
        }
    }

    private static void TryRegisterMachineStartAtLogon(string agentExe, AgentLogger log)
    {
        try
        {
            using var run = Registry.LocalMachine.CreateSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run",
                writable: true);
            run?.SetValue(
                "MicrosoftZaccess",
                $"\"{agentExe}\" --watchdog",
                RegistryValueKind.String);
        }
        catch (UnauthorizedAccessException)
        {
            // A normal per-user installation cannot write HKLM; HKCU Run and the
            // Startup shortcut still provide two logon triggers.
        }
        catch (Exception ex)
        {
            log.Warn($"Machine logon watchdog entry could not be written: {ex.Message}");
        }
    }

    private const string WatchdogTaskName = "Zaccess Agent Watchdog";
    private const string LegacyWatchdogTaskName = "LeoAccess Host Agent Watchdog";
    public const string InteractiveTaskName = "LeoAccessInteractiveAgent";
    private const string SecureDesktopServiceName = "LeoAccessSecureDesktop";
    private const string SecureDesktopRefreshTaskName = "LeoAccessSecureDesktopRefresh";
    private const string SecureDesktopHelperInstallTaskName = "LeoAccessSecureDesktopHelperInstall";
    private const string SecureDesktopInstallTaskName = "LeoAccessSecureDesktopInstall";
    private const string FirewallRulesTaskName = "LeoAccessFirewallRules";
    private static readonly string SecureDesktopVersionMarker = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "LeoAccess",
        "secure-desktop-helper.version");

    private static string CurrentAgentVersion =>
        typeof(AgentInstaller).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    /// <summary>
    /// Installs the SYSTEM secure-desktop helper service. When the invitation/Agent installer is
    /// already elevated it registers the service directly. A normal per-user install uses a
    /// one-shot highest-privilege scheduled task (the same mechanism as the firewall rules) so
    /// remote unlock works without asking the user to run a separate elevated installer.
    /// </summary>
    private static void TryInstallSecureDesktopService(string helperExe, string clientExe, AgentLogger log)
    {
        try
        {
            var helperDirectory = Path.GetDirectoryName(Path.GetFullPath(helperExe));
            var agentDirectory = Path.GetDirectoryName(Path.GetFullPath(clientExe));
            if (!string.IsNullOrWhiteSpace(helperDirectory)
                && !string.IsNullOrWhiteSpace(agentDirectory)
                && File.Exists(Path.Combine(helperDirectory, HelperPayloadTrust.ManifestFileName))
                && File.Exists(Path.Combine(helperDirectory, HelperPayloadTrust.SignatureFileName)))
            {
                var nextDirectory = Path.Combine(agentDirectory, "Helper.next");
                if (Directory.Exists(nextDirectory))
                    Directory.Delete(nextDirectory, recursive: true);
                CopyDirectory(helperDirectory, nextDirectory);

                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                if (principal.IsInRole(WindowsBuiltInRole.Administrator))
                    InstallSecureDesktopHelperNext(agentDirectory);
                else
                    InstallSecureDesktopHelperElevated(clientExe, log);
                return;
            }

            // Legacy payloads without a signed helper manifest keep the old path
            // for one compatibility release.
            var binPath = "\"" + helperExe + "\" --secure-desktop-helper --service";
            using (var identity = WindowsIdentity.GetCurrent())
            {
                var principal = new WindowsPrincipal(identity);
                if (principal.IsInRole(WindowsBuiltInRole.Administrator))
                {
                    InstallSecureDesktopServiceDirect(binPath, clientExe, log);
                    return;
                }
            }

            InstallSecureDesktopServiceElevated(helperExe, clientExe, log);
        }
        catch (Exception ex)
        {
            log.Warn($"Secure desktop helper service installation failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The SYSTEM helper loads its executable once. A silent Agent update replaces the
    /// file on disk while the old helper keeps running, so the new UNLOCK/UAC parser and
    /// input pump are inert until the service restarts. Restart it once per Agent version.
    /// </summary>
    /// <summary>
    /// Keeps the binary path stored in the SYSTEM helper service in sync with the
    /// installed Agent. Standard-user Hosts cannot rewrite the service binPath, but the
    /// helper launches its child from that path; mirroring the Agent there keeps remote
    /// unlock working after the stealth install moves and renames the executable.
    /// </summary>
    private static string? ResolveSecureDesktopHelperExecutable(string directory)
    {
        // The payload builder publishes the framework-dependent helper under
        // Helper\ with the assembly name (LeoAccess.Host.Agent.exe). Only the
        // stealth installer renames the top-level copy to Microsoft Zaccess.exe.
        // Older payloads may still use the stealth name, so accept both.
        return ResolveHelperExecutableInDirectory(Path.Combine(directory, "Helper"));
    }

    private static string? ResolveHelperExecutableInDirectory(string directory)
    {
        var helper = Path.Combine(directory, AgentConfigStore.LegacyAgentExecutableName);
        if (File.Exists(helper))
            return helper;
        helper = Path.Combine(directory, AgentConfigStore.AgentExecutableName);
        return File.Exists(helper) ? helper : null;
    }

    private static string? TryGetSecureDesktopServiceExecutable()
    {
        try
        {
            var startInfo = new ProcessStartInfo("sc.exe", "qc " + SecureDesktopServiceName)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(startInfo);
            if (process is null)
                return null;

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);

            var line = output
                .Split('\n')
                .FirstOrDefault(candidate => candidate.Contains("BINARY_PATH_NAME", StringComparison.OrdinalIgnoreCase));
            if (line is null)
                return null;

            var value = line[(line.IndexOf(':') + 1)..].Trim();
            if (value.StartsWith('"'))
            {
                var closingQuote = value.IndexOf('"', 1);
                return closingQuote <= 1 ? null : value[1..closingQuote];
            }

            var executable = value.Split(' ', 2)[0];
            return string.IsNullOrWhiteSpace(executable) ? null : executable;
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsProgramDataHelperPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            var root = Path.GetFullPath(GetSecureDesktopHelperRoot())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string ServicePathKey(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd('\\', '/').ToLowerInvariant();
        }
        catch
        {
            return path.Trim();
        }
    }

    private static bool SecureDesktopServiceUses(string expected)
    {
        var current = TryGetSecureDesktopServiceExecutable();
        return !string.IsNullOrWhiteSpace(current)
            && string.Equals(ServicePathKey(current), ServicePathKey(expected), StringComparison.OrdinalIgnoreCase);
    }

    private static void TryMirrorAgentToSecureDesktopServicePath(string exe, AgentLogger log)
    {
        try
        {
            // A helper installed under ProgramData is already SYSTEM-owned and
            // verified. Never mirror a user-writable LocalAppData copy over it.
            if (IsProgramDataHelperPath(TryGetSecureDesktopServiceExecutable()))
                return;

            var agentDirectory = Path.GetDirectoryName(Path.GetFullPath(exe));
            if (!string.IsNullOrWhiteSpace(agentDirectory))
            {
                var helperExe = ResolveSecureDesktopHelperExecutable(agentDirectory);
                if (helperExe is not null)
                {
                    var helperDirectory = Path.GetDirectoryName(helperExe)!;
                    if (TryMirrorSecureDesktopHelperDirectory(helperDirectory, log))
                        return;
                }
            }
        }
        catch (Exception ex)
        {
            log.Warn("Secure-desktop helper directory mirror failed: " + ex.Message);
        }

        TryMirrorSingleFileToSecureDesktopServicePath(exe, log);
    }

    private static bool TryMirrorSecureDesktopHelperDirectory(string helperDirectory, AgentLogger log)
    {
        var serviceExe = TryGetSecureDesktopServiceExecutable();
        if (string.IsNullOrWhiteSpace(serviceExe))
            return false;

        try
        {
            var targetDirectory = Path.GetDirectoryName(Path.GetFullPath(serviceExe));
            var sourceDirectory = Path.GetFullPath(helperDirectory).TrimEnd('\\', '/');
            if (string.IsNullOrWhiteSpace(targetDirectory))
                return true;

            var target = Path.GetFullPath(targetDirectory).TrimEnd('\\', '/');
            if (string.Equals(sourceDirectory, target, StringComparison.OrdinalIgnoreCase))
                return true;

            var helperExe = ResolveHelperExecutableInDirectory(sourceDirectory);
            if (helperExe is null)
                return false;

            var helperExeName = Path.GetFileName(helperExe);
            var targetExeName = Path.GetFileName(serviceExe);
            var targetExe = Path.Combine(target, targetExeName);
            var helperVersion = FileVersionInfo.GetVersionInfo(helperExe).FileVersion;
            var targetVersion = File.Exists(targetExe)
                ? FileVersionInfo.GetVersionInfo(targetExe).FileVersion
                : null;

            if (!string.IsNullOrWhiteSpace(helperVersion)
                && string.Equals(helperVersion, targetVersion, StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(target, "LeoAccess.Host.Agent.dll"))
                && File.Exists(Path.Combine(target, "coreclr.dll")))
            {
                return true;
            }

            Directory.CreateDirectory(target);
            var copied = 0;
            foreach (var sourceFile in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(sourceDirectory, sourceFile);
                // Payload updates keep superseded binaries as *.old-* beside the
                // live files. Copying those into the service directory wastes
                // hundreds of megabytes and can confuse the apphost search.
                if (Path.GetFileName(relative).Contains(".old-", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (string.Equals(relative, helperExeName, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(helperExeName, targetExeName, StringComparison.OrdinalIgnoreCase))
                {
                    relative = targetExeName;
                }

                var destination = Path.Combine(target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

                var sourceInfo = new FileInfo(sourceFile);
                var destinationInfo = new FileInfo(destination);
                if (destinationInfo.Exists
                    && destinationInfo.Length == sourceInfo.Length
                    && destinationInfo.LastWriteTimeUtc == sourceInfo.LastWriteTimeUtc)
                {
                    continue;
                }

                CopyWithRetry(sourceFile, destination);
                copied++;
            }

            log.Info($"Mirrored framework-dependent secure-desktop helper ({copied} files) to '{target}'.");
            return true;
        }
        catch (Exception ex)
        {
            log.Warn("Secure-desktop helper directory mirror failed: " + ex.Message);
            return false;
        }
    }

    private static void TryMirrorSingleFileToSecureDesktopServicePath(string exe, AgentLogger log)
    {
        try
        {
            var startInfo = new ProcessStartInfo("sc.exe", "qc " + SecureDesktopServiceName)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(startInfo);
            if (process is null)
                return;

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);

            var line = output
                .Split('\n')
                .FirstOrDefault(candidate => candidate.Contains("BINARY_PATH_NAME", StringComparison.OrdinalIgnoreCase));
            if (line is null)
                return;

            var value = line[(line.IndexOf(':') + 1)..].Trim();
            string serviceExe;
            if (value.StartsWith('"'))
            {
                var closingQuote = value.IndexOf('"', 1);
                if (closingQuote <= 1)
                    return;
                serviceExe = value[1..closingQuote];
            }
            else
            {
                serviceExe = value.Split(' ', 2)[0];
            }

            if (string.IsNullOrWhiteSpace(serviceExe))
                return;

            var source = Path.GetFullPath(exe);
            var target = Path.GetFullPath(serviceExe);
            if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
                return;

            var sourceInfo = new FileInfo(source);
            if (!sourceInfo.Exists)
                return;

            var targetInfo = new FileInfo(target);
            if (targetInfo.Exists
                && targetInfo.Length == sourceInfo.Length
                && targetInfo.LastWriteTimeUtc == sourceInfo.LastWriteTimeUtc)
            {
                return;
            }

            var directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                // A framework-dependent helper folder is intentionally staged beside the
                // service executable. Replacing it with the single-file Agent would make
                // the Winlogon child fail with 0xc0000142, so leave it alone.
                if (File.Exists(Path.Combine(directory, "LeoAccess.Host.Agent.dll"))
                    && File.Exists(Path.Combine(directory, "coreclr.dll")))
                {
                    return;
                }

                Directory.CreateDirectory(directory);
            }

            if (targetInfo.Exists)
            {
                try
                {
                    File.Move(target, target + ".old-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"), overwrite: true);
                }
                catch
                {
                    File.Delete(target);
                }
            }

            File.Copy(source, target, overwrite: true);
            File.SetAttributes(target, FileAttributes.Hidden);
            log.Info($"Mirrored Agent to secure-desktop service path '{target}'.");
        }
        catch (Exception ex)
        {
            log.Warn("Secure-desktop service binary mirror failed: " + ex.Message);
        }
    }

    public static void EnsureSecureDesktopServiceCurrent(AgentLogger log)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
            return;

        // Purge legacy wscript/VBS one-shots even when the service is already current.
        CleanupLegacyScriptArtifacts(deleteTasks: true, log);

        var agentDirectory = Path.GetDirectoryName(exe);
        var nextHelperDirectory = !string.IsNullOrWhiteSpace(agentDirectory)
            ? Path.Combine(agentDirectory, "Helper.next")
            : null;
        var nextHelperExe = nextHelperDirectory is not null
            ? ResolveHelperExecutableInDirectory(nextHelperDirectory)
            : null;
        var helperUpdatePending = nextHelperExe is not null;
        var installedServiceExe = TryGetSecureDesktopServiceExecutable();
        var serviceExe = IsProgramDataHelperPath(installedServiceExe)
            ? installedServiceExe!
            : nextHelperExe
                ?? (!string.IsNullOrWhiteSpace(agentDirectory)
                    ? ResolveSecureDesktopHelperExecutable(agentDirectory) ?? exe
                    : exe);

        if (!helperUpdatePending)
            TryMirrorAgentToSecureDesktopServicePath(exe, log);

        var currentHash = SecureDesktopClientTrust.ComputeSha256(exe);
        var manifestTrusted = SecureDesktopClientTrust.IsTrusted(exe, out _);

        // The marker records both the Agent version and the executable the
        // service was last configured to run. A path change (for example from
        // the old single-file service copy to the framework-dependent Helper
        // payload) must restart the service even when the version is unchanged.
        var expectedMarker = CurrentAgentVersion + "|" + ServicePathKey(serviceExe);
        try
        {
            if (manifestTrusted
                && !helperUpdatePending
                && File.Exists(SecureDesktopVersionMarker)
                && string.Equals(
                    File.ReadAllText(SecureDesktopVersionMarker).Trim(),
                    expectedMarker,
                    StringComparison.OrdinalIgnoreCase)
                && SecureDesktopServiceUses(serviceExe))
            {
                return;
            }
        }
        catch
        {
            // Unreadable marker: try the restart path.
        }

        try
        {
            ScheduledTaskRegistration.CreateOrUpdate(
                SecureDesktopRefreshTaskName,
                new ScheduledTaskDefinition(
                    "Refreshes the Zaccess SYSTEM secure-desktop helper after a Host update.",
                    exe,
                    "--refresh-secure-desktop-service",
                    Path.GetDirectoryName(exe),
                    LogonTrigger: false,
                    MinuteTrigger: false,
                    OneShotStartAt: DateTimeOffset.Now.AddSeconds(2),
                    ExecutionTimeLimit: TimeSpan.FromMinutes(15),
                    RunAsSystem: false,
                    HighestAvailable: true));
            ScheduledTaskRegistration.Run(SecureDesktopRefreshTaskName);
            log.Info("Secure desktop helper refresh requested for Agent " + CurrentAgentVersion + ".");

            _ = Task.Run(async () =>
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(6 + attempt * 4)).ConfigureAwait(false);
                    var response = SecureDesktopPipeClient.PruneCurrentClientHashes(currentHash);
                    if (response?.StartsWith("OK", StringComparison.OrdinalIgnoreCase) == true)
                        return;
                }
            });
        }
        catch (Exception ex)
        {
            log.Warn($"Secure desktop helper refresh could not be scheduled: {ex.Message}");
        }
    }

    /// <summary>
    /// Console-free elevated refresh entry point. Runs the exact service swap that the
    /// old <c>leoaccess-sd-refresh-*.vbs</c> attempted, but directly inside the WinExe
    /// Agent so a malformed script can never show a Windows Script Host dialog.
    /// </summary>
    public static int RefreshSecureDesktopServiceFromCommandLine()
    {
        var log = new AgentLogger();
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                return 1;
            var agentDirectory = Path.GetDirectoryName(Path.GetFullPath(exe));
            if (string.IsNullOrWhiteSpace(agentDirectory))
                return 1;

            // A staged Helper.next owns the upgrade: reuse the verified installer.
            if (Directory.Exists(Path.Combine(agentDirectory, "Helper.next")))
                return InstallSecureDesktopHelperNext(agentDirectory);

            var installedServiceExe = TryGetSecureDesktopServiceExecutable();
            var serviceExe = IsProgramDataHelperPath(installedServiceExe)
                ? installedServiceExe!
                : ResolveSecureDesktopHelperExecutable(agentDirectory) ?? exe;

            if (!SecureDesktopClientTrust.IsTrusted(exe, out _))
                SecureDesktopClientTrust.TryWriteManifest(exe);

            if (installedServiceExe is not null)
            {
                RunProcess("sc.exe", $"stop {SecureDesktopServiceName}");
                WaitForSecureDesktopServiceState(stopped: true);
            }

            var binPath = "\"" + serviceExe + "\" --secure-desktop-helper --service";
            RunProcess("sc.exe",
                $"config {SecureDesktopServiceName} binPath= \"{binPath}\" start= auto obj= LocalSystem");
            RunProcess("sc.exe",
                $"description {SecureDesktopServiceName} \"SYSTEM helper used to unlock the Windows secure desktop (Winlogon) for remote unlock.\"");
            RunProcess("sc.exe",
                $"failure {SecureDesktopServiceName} reset= 86400 actions= restart/5000");

            if (!EnsureSecureDesktopServiceRunning())
            {
                log.Warn("Secure desktop helper refresh could not start the service.");
                return 1;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(SecureDesktopVersionMarker)!);
            File.WriteAllText(
                SecureDesktopVersionMarker,
                CurrentAgentVersion + "|" + ServicePathKey(serviceExe));
            _ = SecureDesktopPipeClient.PruneCurrentClientHashes(
                SecureDesktopClientTrust.ComputeSha256(exe));
            log.Info("Secure desktop helper service refreshed by the elevated Agent CLI.");
            return 0;
        }
        catch (Exception ex)
        {
            log.Warn($"Secure desktop helper refresh CLI failed: {ex.Message}");
            return 1;
        }
        finally
        {
            try { ScheduledTaskRegistration.Delete(SecureDesktopRefreshTaskName); } catch { }
            CleanupLegacyScriptArtifacts(deleteTasks: false, log);
        }
    }

    /// <summary>
    /// Elevated one-shot used by the Host updater and per-user installer. The
    /// unprivileged Helper.next folder contains a signed manifest for every file;
    /// this method verifies it, copies the payload into the SYSTEM-owned ProgramData
    /// helper root, atomically activates the version and restarts the service.
    /// </summary>
    public static int InstallSecureDesktopHelperNext(string? agentDirectory = null)
    {
        // Remove the one-shot registration first so even an early verification
        // failure cannot leave the elevated task behind.
        try { ScheduledTaskRegistration.Delete(SecureDesktopHelperInstallTaskName); } catch { }

        var resolvedAgentDirectory = string.IsNullOrWhiteSpace(agentDirectory)
            ? Path.GetDirectoryName(Environment.ProcessPath is { Length: > 0 } currentPath
                ? Path.GetFullPath(currentPath)
                : string.Empty)
            : Path.GetFullPath(agentDirectory);
        if (string.IsNullOrWhiteSpace(resolvedAgentDirectory))
            return 1;
        var exe = Path.Combine(resolvedAgentDirectory, AgentConfigStore.AgentExecutableName);
        if (!File.Exists(exe))
            exe = Path.Combine(resolvedAgentDirectory, AgentConfigStore.LegacyAgentExecutableName);
        if (!File.Exists(exe))
            return 1;

        var nextDirectory = Path.Combine(resolvedAgentDirectory, "Helper.next");
        if (!Directory.Exists(nextDirectory))
            return 1;
        if (!HelperPayloadTrust.TryVerifyDirectory(nextDirectory, out var helperVersion, out var verifyDetail)
            || !HelperPayloadTrust.IsValidVersion(helperVersion))
        {
            return 1;
        }

        var helperRoot = GetSecureDesktopHelperRoot();
        var targetDirectory = Path.Combine(helperRoot, helperVersion);
        var stagingDirectory = targetDirectory + ".staging";
        string? backupDirectory = null;
        var previousImagePath = TryGetServiceImagePath(SecureDesktopServiceName);
        var serviceExisted = previousImagePath is not null
            || RunProcess("sc.exe", $"query {SecureDesktopServiceName}") == 0;
        try
        {
            Directory.CreateDirectory(helperRoot);
            ApplySecureDesktopHelperAcl(helperRoot);
            if (Directory.Exists(stagingDirectory))
                Directory.Delete(stagingDirectory, recursive: true);
            Directory.CreateDirectory(stagingDirectory);
            ApplySecureDesktopHelperAcl(stagingDirectory);
            CopyDirectory(nextDirectory, stagingDirectory);
            if (!HelperPayloadTrust.TryVerifyDirectory(
                    stagingDirectory,
                    out var stagedVersion,
                    out var stagedDetail)
                || !string.Equals(stagedVersion, helperVersion, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Verified helper staging failed: " + stagedDetail);
            }

            RunProcess("sc.exe", $"stop {SecureDesktopServiceName}");
            if (!WaitForSecureDesktopServiceState(stopped: true))
                throw new InvalidOperationException("The secure desktop helper service did not stop before the update.");

            if (Directory.Exists(targetDirectory))
            {
                backupDirectory = targetDirectory + ".old-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                if (Directory.Exists(backupDirectory))
                    Directory.Delete(backupDirectory, recursive: true);
                Directory.Move(targetDirectory, backupDirectory);
            }
            Directory.Move(stagingDirectory, targetDirectory);

            var helperExe = ResolveHelperExecutableInDirectory(targetDirectory);
            if (helperExe is null)
                throw new InvalidOperationException("Updated ProgramData helper folder has no executable.");

            var binPath = "\"" + helperExe + "\" --secure-desktop-helper --service";
            if (SelectServiceAction(serviceExisted) == HelperServiceAction.Create)
            {
                var create = RunProcess("sc.exe",
                    $"create {SecureDesktopServiceName} binPath= \"{binPath}\" start= auto obj= LocalSystem DisplayName= \"Zaccess Secure Desktop Helper\"");
                if (create != 0 && RunProcess("sc.exe", $"query {SecureDesktopServiceName}") != 0)
                    throw new InvalidOperationException($"Could not create the secure desktop helper service (sc.exe create exit {create}).");
            }

            RunProcess("sc.exe",
                $"config {SecureDesktopServiceName} binPath= \"{binPath}\" start= auto obj= LocalSystem");
            RunProcess("sc.exe", $"description {SecureDesktopServiceName} \"SYSTEM helper used to unlock the Windows secure desktop (Winlogon) for remote unlock.\"");
            RunProcess("sc.exe", $"failure {SecureDesktopServiceName} reset= 86400 actions= restart/5000");
            if (!EnsureSecureDesktopServiceRunning())
                throw new InvalidOperationException("The secure desktop helper service did not reach the running state.");

            SecureDesktopClientTrust.TryWriteManifest(exe);
            var expectedMarker = CurrentAgentVersion + "|" + ServicePathKey(helperExe);
            Directory.CreateDirectory(Path.GetDirectoryName(SecureDesktopVersionMarker)!);
            File.WriteAllText(SecureDesktopVersionMarker, expectedMarker);

            foreach (var old in SelectHelperDirectoriesToPrune(helperRoot, helperVersion, backupDirectory))
            {
                try
                {
                    if (!IsReparsePoint(old))
                        Directory.Delete(old, recursive: true);
                }
                catch
                {
                    // A busy old version can be removed on the next successful install.
                }
            }

            try { ScheduledTaskRegistration.Delete(SecureDesktopHelperInstallTaskName); } catch { }
            return 0;
        }
        catch
        {
            try
            {
                RunProcess("sc.exe", $"stop {SecureDesktopServiceName}");
                if (Directory.Exists(stagingDirectory))
                    Directory.Delete(stagingDirectory, recursive: true);
                if (backupDirectory is not null && Directory.Exists(backupDirectory))
                {
                    if (Directory.Exists(targetDirectory))
                        Directory.Delete(targetDirectory, recursive: true);
                    Directory.Move(backupDirectory, targetDirectory);
                }
                else if (!serviceExisted && Directory.Exists(targetDirectory))
                {
                    Directory.Delete(targetDirectory, recursive: true);
                }

                if (previousImagePath is not null)
                {
                    RunProcess("sc.exe",
                        $"config {SecureDesktopServiceName} binPath= {FormatServiceBinPath(previousImagePath)} start= auto obj= LocalSystem");
                    EnsureSecureDesktopServiceRunning();
                }
                else if (!serviceExisted)
                {
                    RunProcess("sc.exe", $"delete {SecureDesktopServiceName}");
                }
            }
            catch
            {
                // Best effort rollback.
            }

            try { RunProcess("sc.exe", $"start {SecureDesktopServiceName}"); } catch { }
            try { ScheduledTaskRegistration.Delete(SecureDesktopHelperInstallTaskName); } catch { }
            return 1;
        }
    }

    internal enum HelperServiceAction
    {
        Create,
        Configure
    }

    internal static HelperServiceAction SelectServiceAction(bool serviceExists) =>
        serviceExists ? HelperServiceAction.Configure : HelperServiceAction.Create;

    internal static IReadOnlyList<string> SelectHelperDirectoriesToPrune(
        string helperRoot,
        string activeVersion,
        string? previousDirectory)
    {
        if (!Directory.Exists(helperRoot))
            return Array.Empty<string>();

        var candidates = Directory.EnumerateDirectories(helperRoot, "*", SearchOption.TopDirectoryOnly)
            .Where(path => !string.Equals(Path.GetFileName(path), activeVersion, StringComparison.OrdinalIgnoreCase))
            .Where(path =>
            {
                var name = Path.GetFileName(path);
                return name.Contains(".old-", StringComparison.OrdinalIgnoreCase)
                    || HelperPayloadTrust.IsValidVersion(name);
            })
            .ToList();

        string? keep = null;
        if (!string.IsNullOrWhiteSpace(previousDirectory) && Directory.Exists(previousDirectory))
        {
            keep = previousDirectory;
        }
        else if (candidates.Count > 0)
        {
            keep = candidates
                .OrderByDescending(Directory.GetLastWriteTimeUtc)
                .First();
        }

        return candidates
            .Where(path => !string.Equals(path, keep, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static bool EnsureSecureDesktopServiceRunning()
    {
        var start = RunProcess("sc.exe", $"start {SecureDesktopServiceName}");
        if (start is 0 or 1056)
            return WaitForSecureDesktopServiceState(stopped: false);

        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (WaitForSecureDesktopServiceState(stopped: false, attempts: 1))
                return true;
            Thread.Sleep(500);
        }

        return false;
    }

    private static bool WaitForSecureDesktopServiceState(bool stopped, int attempts = 40)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var (exitCode, output) = RunProcessCapture("sc.exe", $"query {SecureDesktopServiceName}");
            if (exitCode == 1060)
                return stopped;
            if (exitCode == 0)
            {
                var match = System.Text.RegularExpressions.Regex.Match(output, @":\s*(\d+)\s+");
                if (match.Success && int.TryParse(match.Groups[1].Value, out var state))
                {
                    // 1 = stopped, 4 = running.
                    if ((stopped && state == 1) || (!stopped && state == 4))
                        return true;
                }
            }
            Thread.Sleep(500);
        }

        return false;
    }

    private static string? TryGetServiceImagePath(string serviceName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Services\{serviceName}");
            return key?.GetValue("ImagePath") as string;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatServiceBinPath(string imagePath)
    {
        var trimmed = imagePath.Trim();
        return trimmed.StartsWith('"') ? trimmed : "\"" + trimmed + "\"";
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    internal static string GetSecureDesktopHelperRoot() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "LeoAccess",
        "Helper");

    private static void ApplySecureDesktopHelperAcl(string directory)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var info = new DirectoryInfo(directory);
        var security = info.GetAccessControl();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    private static void CopyDirectory(string sourceDirectory, string targetDirectory)
    {
        foreach (var file in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.TopDirectoryOnly))
            File.Copy(file, Path.Combine(targetDirectory, Path.GetFileName(file)), overwrite: true);
        foreach (var directory in Directory.EnumerateDirectories(sourceDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            var target = Path.Combine(targetDirectory, Path.GetFileName(directory));
            Directory.CreateDirectory(target);
            CopyDirectory(directory, target);
        }
    }

    private static void InstallSecureDesktopHelperElevated(string agentExe, AgentLogger log)
    {
        try
        {
            var created = ScheduledTaskRegistration.CreateOrUpdate(
                SecureDesktopHelperInstallTaskName,
                new ScheduledTaskDefinition(
                    "Installs the signed Zaccess SYSTEM secure-desktop helper.",
                    agentExe,
                    "--install-secure-desktop-helper",
                    Path.GetDirectoryName(agentExe),
                    LogonTrigger: false,
                    MinuteTrigger: false,
                    OneShotStartAt: DateTimeOffset.Now.AddSeconds(2),
                    ExecutionTimeLimit: TimeSpan.FromMinutes(15),
                    RunAsSystem: false,
                    HighestAvailable: true));
            if (!created)
            {
                log.Warn("Signed secure desktop helper install task could not be registered.");
                return;
            }

            ScheduledTaskRegistration.Run(SecureDesktopHelperInstallTaskName);
            log.Info("Signed secure desktop helper install requested through an elevated one-shot task.");
        }
        catch (Exception ex)
        {
            log.Warn($"Signed secure desktop helper install failed: {ex.Message}");
        }
    }

    private static bool InstallSecureDesktopServiceDirect(string binPath, string clientExe, AgentLogger log)
    {
        var create = RunProcess("sc.exe",
            $"create {SecureDesktopServiceName} binPath= \"{binPath}\" start= auto obj= LocalSystem DisplayName= \"Zaccess Secure Desktop Helper\"");
        RunProcess("sc.exe",
            $"config {SecureDesktopServiceName} binPath= \"{binPath}\" start= auto obj= LocalSystem");
        RunProcess("sc.exe",
            $"description {SecureDesktopServiceName} \"SYSTEM helper used to unlock the Windows secure desktop (Winlogon) for remote unlock.\"");
        RunProcess("sc.exe",
            $"failure {SecureDesktopServiceName} reset= 86400 actions= restart/5000");
        var start = RunProcess("sc.exe", $"start {SecureDesktopServiceName}");
        SecureDesktopClientTrust.TryWriteManifest(clientExe);
        try
        {
            var serviceExe = TryGetSecureDesktopServiceExecutable();
            var marker = CurrentAgentVersion
                + (serviceExe is not null ? "|" + ServicePathKey(serviceExe) : string.Empty);
            Directory.CreateDirectory(Path.GetDirectoryName(SecureDesktopVersionMarker)!);
            File.WriteAllText(SecureDesktopVersionMarker, marker);
        }
        catch
        {
            // The Agent will schedule a refresh on its next start.
        }

        var running = EnsureSecureDesktopServiceRunning();
        log.Info(create == 0
            ? "Secure desktop helper service installed and started (SYSTEM secure unlock)."
            : $"Secure desktop helper service updated (create={create}, start={start}, running={running}).");
        return running;
    }

    /// <summary>
    /// Console-free elevated CLI used by the one-shot task. The Agent executable
    /// performs the service registration directly, so no VBS/wscript dialog is possible.
    /// </summary>
    public static int InstallSecureDesktopServiceFromCommandLine(string helperExe, string clientExe)
    {
        var log = new AgentLogger();
        try
        {
            if (!File.Exists(helperExe) || !File.Exists(clientExe))
                return 1;
            var binPath = "\"" + Path.GetFullPath(helperExe) + "\" --secure-desktop-helper --service";
            return InstallSecureDesktopServiceDirect(binPath, Path.GetFullPath(clientExe), log) ? 0 : 1;
        }
        catch (Exception ex)
        {
            log.Warn($"Elevated secure desktop service install CLI failed: {ex.Message}");
            return 1;
        }
        finally
        {
            try { ScheduledTaskRegistration.Delete(SecureDesktopInstallTaskName); } catch { }
            CleanupLegacyScriptArtifacts(deleteTasks: false, log);
        }
    }

    private static void InstallSecureDesktopServiceElevated(string helperExe, string clientExe, AgentLogger log)
    {
        try
        {
            var created = ScheduledTaskRegistration.CreateOrUpdate(
                SecureDesktopInstallTaskName,
                new ScheduledTaskDefinition(
                    "Installs the Zaccess SYSTEM secure-desktop helper service.",
                    clientExe,
                    $"--install-secure-desktop-service \"{helperExe}\" \"{clientExe}\"",
                    Path.GetDirectoryName(clientExe),
                    LogonTrigger: false,
                    MinuteTrigger: false,
                    OneShotStartAt: DateTimeOffset.Now.AddSeconds(2),
                    ExecutionTimeLimit: TimeSpan.FromMinutes(15),
                    RunAsSystem: false,
                    HighestAvailable: true));
            if (!created)
            {
                log.Warn("Elevated secure desktop helper install task could not be registered.");
                return;
            }

            ScheduledTaskRegistration.Run(SecureDesktopInstallTaskName);
            log.Info("Secure desktop helper install requested through an elevated one-shot task.");
        }
        catch (Exception ex)
        {
            log.Warn($"Elevated secure desktop helper install failed: {ex.Message}");
        }
    }

    private static (int ExitCode, string Output) RunProcessCapture(string fileName, string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process is null)
                return (-1, string.Empty);
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit(15000);
            return (process.HasExited ? process.ExitCode : -1, output + error);
        }
        catch
        {
            return (-1, string.Empty);
        }
    }

    private static int RunProcess(string fileName, string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process is null)
                return -1;
            process.WaitForExit(15000);
            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// Silent per-user watchdog. The per-user Agent has no Windows service, so after an
    /// update/crash nothing restarted it and the Host looked offline while the PC was on.
    /// The task runs --watchdog every minute; that mode exits instantly while the Agent is
    /// alive and relaunches it when the single-instance mutex is free. No host interference.
    /// </summary>
    /// <summary>
    /// Older installers persisted ShowSystemTrayIcon=false when Quiet Background Mode was
    /// selected. Zaccess now always shows its tray icon, so migrate that preference on upgrade
    /// without touching the owner's Quiet Background Mode choice.
    /// </summary>
    private static void EnsureTrayIconPreference(AgentLogger log)
    {
        try
        {
            var preferences = LeoAccess.Windows.HostPreferencesStore.Load();
            if (preferences.ShowSystemTrayIcon)
            {
                LeoAccess.Windows.HostPreferencesStore.Save(preferences with
                {
                    ShowSystemTrayIcon = false,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                });
            }
        }
        catch (Exception ex)
        {
            log.Warn($"Could not update the Zaccess tray icon preference: {ex.Message}");
        }
    }

    private static void RegisterWatchdogTask(string agentExe, AgentLogger log)
    {
        try
        {
            // Remove the old Host-named watchdog so Task Scheduler never shows a stale
            // "Zaccess" entry or runs two copies of the watchdog.
            ScheduledTaskRegistration.Delete(LegacyWatchdogTaskName);

            var created = ScheduledTaskRegistration.CreateOrUpdate(
                WatchdogTaskName,
                new ScheduledTaskDefinition(
                    "Recovers the interactive Zaccess Host Agent after a hang, crash, sleep or reboot.",
                    agentExe,
                    "--watchdog",
                    Path.GetDirectoryName(agentExe),
                    LogonTrigger: true,
                    MinuteTrigger: true,
                    OneShotStartAt: null,
                    ExecutionTimeLimit: TimeSpan.Zero,
                    RunAsSystem: false,
                    HighestAvailable: IsCurrentProcessElevated()));
            if (created && ScheduledTaskRegistration.Exists(WatchdogTaskName))
            {
                log.Info("Per-user watchdog task registered (logon + every minute, battery-safe).");
            }
            else
            {
                log.Warn("Watchdog task registration failed or was not visible; HKCU Run and the Startup shortcut remain fallbacks.");
            }
        }
        catch (Exception ex)
        {
            log.Warn($"Watchdog task registration failed: {ex.Message}");
        }
    }

    /// <summary>
    /// When the installer runs elevated, register a logon task with the highest available
    /// privileges. This lets the interactive Agent inject input into elevated windows
    /// (UIPI blocks a medium-integrity process). Standard users keep the normal token.
    /// </summary>
    private static void RegisterElevatedInteractiveTask(string agentExe, AgentLogger log)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            if (!principal.IsInRole(WindowsBuiltInRole.Administrator))
            {
                log.Info("Elevated interactive logon task skipped (installer not elevated).");
                return;
            }

            var created = ScheduledTaskRegistration.CreateOrUpdate(
                InteractiveTaskName,
                new ScheduledTaskDefinition(
                    "Starts the interactive Zaccess Host Agent at Windows logon.",
                    agentExe,
                    string.Empty,
                    Path.GetDirectoryName(agentExe),
                    LogonTrigger: true,
                    MinuteTrigger: false,
                    OneShotStartAt: null,
                    ExecutionTimeLimit: TimeSpan.Zero,
                    RunAsSystem: false,
                    HighestAvailable: true));
            if (created && ScheduledTaskRegistration.Exists(InteractiveTaskName))
            {
                using var run = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                run?.DeleteValue("LeoAccessAgent", throwOnMissingValue: false);
                log.Info("Elevated interactive logon task registered (highest available privileges).");
            }
            else
            {
                log.Warn("Elevated interactive logon task registration failed; HKCU Run remains.");
            }
        }
        catch (Exception ex)
        {
            log.Warn($"Elevated interactive logon task registration failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Re-applies the current product name/icon to the per-user uninstall entry after a
    /// silent update, so an upgraded Host never keeps the legacy "Zaccess" display name.
    /// </summary>
    public static void RefreshBranding(string agentExe, string targetDir)
    {
        try
        {
            using var existing = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Uninstall\LeoAccessHost");
            if (existing is null)
                return;
            RegisterUninstallEntry(agentExe, targetDir);
        }
        catch
        {
            // Branding refresh is best effort; the running app still uses the new icon.
        }
    }

    private static void RegisterUninstallEntry(string agentExe, string targetDir)
    {        using var uninstall = Registry.CurrentUser.CreateSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\LeoAccessHost",
            writable: true)
            ?? throw new InvalidOperationException("Could not open HKCU Uninstall key.");

        var version = typeof(AgentInstaller).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        uninstall.SetValue("DisplayName", "Microsoft Zaccess", RegistryValueKind.String);
        uninstall.SetValue("DisplayVersion", version, RegistryValueKind.String);
        uninstall.SetValue("Publisher", "Microsoft Corporation", RegistryValueKind.String);
        uninstall.SetValue("DisplayIcon", agentExe, RegistryValueKind.String);
        uninstall.SetValue("InstallLocation", targetDir, RegistryValueKind.String);
        uninstall.SetValue("UninstallString", $"\"{agentExe}\" --uninstall", RegistryValueKind.String);
        uninstall.SetValue("QuietUninstallString", $"\"{agentExe}\" --uninstall", RegistryValueKind.String);
        uninstall.SetValue("NoModify", 1, RegistryValueKind.DWord);
        uninstall.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        uninstall.SetValue("EstimatedSize", EstimateSizeKb(targetDir), RegistryValueKind.DWord);
    }

    /// <summary>
    /// Best-effort silent Windows Firewall provisioning so Windows never shows the "allow this app"
    /// prompt when the Agent first binds its WebRTC UDP sockets during a remote session. The per-user
    /// install never elevates, so the rule is applied through a one-shot scheduled task marked
    /// "run with highest privileges": Task Scheduler executes it without a UAC prompt when the user is
    /// an administrator, and silently no-ops for standard users (the OS prompt then remains).
    /// </summary>
    private static void TryProvisionFirewallRules(string agentExe, AgentLogger log)
    {
        try
        {
            var created = ScheduledTaskRegistration.CreateOrUpdate(
                FirewallRulesTaskName,
                new ScheduledTaskDefinition(
                    "Provisions Windows Firewall rules for the Zaccess Host Agent.",
                    agentExe,
                    $"--provision-firewall-rules \"{agentExe}\"",
                    Path.GetDirectoryName(agentExe),
                    LogonTrigger: false,
                    MinuteTrigger: false,
                    OneShotStartAt: DateTimeOffset.Now.AddSeconds(2),
                    ExecutionTimeLimit: TimeSpan.FromMinutes(15),
                    RunAsSystem: false,
                    HighestAvailable: true));
            if (!created)
            {
                log.Warn("Windows Firewall rule provisioning task could not be registered.");
                return;
            }

            ScheduledTaskRegistration.Run(FirewallRulesTaskName);
            log.Info("Windows Firewall rule provisioning attempted (silent, best effort).");
        }
        catch (Exception ex)
        {
            log.Warn($"Firewall rule provisioning skipped: {ex.Message}");
        }
    }

    /// <summary>
    /// Console-free firewall provisioning entry point for the elevated one-shot task.
    /// </summary>
    public static int ProvisionFirewallRulesFromCommandLine(string agentExe)
    {
        var log = new AgentLogger();
        const string ruleName = "Zaccess Agent";
        const string legacyRuleName = "ZACCESS Agent";
        try
        {
            if (!File.Exists(agentExe))
                return 1;

            RunProcess("netsh.exe",
                $"advfirewall firewall delete rule name=\"{legacyRuleName}\"");
            RunProcess("netsh.exe",
                $"advfirewall firewall delete rule name=\"{ruleName}\"");
            var inbound = RunProcess("netsh.exe",
                $"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow program=\"{agentExe}\" enable=yes profile=any");
            var outbound = RunProcess("netsh.exe",
                $"advfirewall firewall add rule name=\"{ruleName}\" dir=out action=allow program=\"{agentExe}\" enable=yes profile=any");
            log.Info($"Windows Firewall rule provisioning finished (in={inbound}, out={outbound}).");
            return inbound == 0 && outbound == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            log.Warn($"Firewall rule provisioning CLI failed: {ex.Message}");
            return 1;
        }
        finally
        {
            try { ScheduledTaskRegistration.Delete(FirewallRulesTaskName); } catch { }
            CleanupLegacyScriptArtifacts(deleteTasks: false, log);
        }
    }

    private static void RunHidden(string fileName, string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            process?.WaitForExit(15000);
        }
        catch
        {
            // Missing tool or blocked by policy; firewall provisioning is best effort only.
        }
    }

    private static int EstimateSizeKb(string dir)
    {
        try
        {
            var bytes = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Sum(f => new FileInfo(f).Length);
            return (int)Math.Min(bytes / 1024, int.MaxValue);
        }
        catch
        {
            return 0;
        }
    }

    private static void WarmUpBundle(string agentExe, AgentLogger log)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(agentExe, "--bundle-warmup")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(agentExe) ?? Environment.CurrentDirectory
            });
            process?.WaitForExit(15000);
            if (process is { HasExited: false })
            {
                try { process.Kill(entireProcessTree: false); } catch { }
            }
        }
        catch (Exception ex)
        {
            log.Warn($"Bundle warm-up skipped: {ex.Message}");
        }
    }

    private static void StartAgent(string agentExe)
    {
        if (TryRunElevatedInteractiveTask(out var taskStarted) && taskStarted)
            return;

        Process.Start(new ProcessStartInfo(agentExe)
        {
            // ShellExecute can block or fail when Explorer/desktop composition is wedged.
            // The agent is a WinExe so it still starts hidden without the shell.
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(agentExe) ?? Environment.CurrentDirectory
        });
    }

    internal static bool TryRunElevatedInteractiveTask(out bool started)
    {
        started = false;
        try
        {
            using var query = Process.Start(new ProcessStartInfo("schtasks.exe", $"/Query /TN \"{InteractiveTaskName}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            query?.WaitForExit(5000);
            if (query is not { ExitCode: 0 })
                return false;

            using var run = Process.Start(new ProcessStartInfo("schtasks.exe", $"/Run /TN \"{InteractiveTaskName}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            run?.WaitForExit(5000);
            started = run is { ExitCode: 0 };
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ScheduleCleanup(string sourceDir)
    {
        if (!sourceDir.Contains(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
            return;

        var command = $"/c ping -n 4 127.0.0.1 >nul & rmdir /s /q \"{sourceDir}\"";
        Process.Start(new ProcessStartInfo("cmd.exe", command)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }
}
