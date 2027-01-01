using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Safely swaps the Host agent's binary directory (<c>Programs</c>) without modifying
/// <c>%LocalAppData%\LeoAccess\agent-config.json</c>, <c>HostSecrets\device-identity.dat</c>,
/// Run-at-logon registrations, permissions, or any user files.
/// </summary>
public static class HostUpdateLauncher
{
    /// <summary>
    /// File-level updater for the per-user single-file agent. The agent's ProgramDir is
    /// shared with the Controller installation (%LOCALAPPDATA%\Programs\LeoAccess\Controller),
    /// so a directory-level /MIR swap would delete the Controller. This script only
    /// replaces the agent executable and never touches sibling directories.
    /// </summary>
    public static string BuildFileUpdaterScript(
        string payloadDirectory,
        string stagingRoot,
        string targetProgramDirectory,
        string executableName,
        int processId,
        string? serverUrl = null,
        string? recoveryScriptPath = null,
        string? backupExecutablePath = null,
        string? recoveryStatePath = null,
        string? packageSha256 = null)
    {
        var payload = Path.GetFullPath(payloadDirectory).TrimEnd('\\', '/');
        var staging = Path.GetFullPath(stagingRoot).TrimEnd('\\', '/');
        var target = Path.GetFullPath(targetProgramDirectory).TrimEnd('\\', '/');
        var targetExe = Path.Combine(target, executableName);
        var payloadExe = Path.Combine(payload, executableName);
        if (!File.Exists(payloadExe))
            payloadExe = Path.Combine(payload, AgentConfigStore.LegacyAgentExecutableName);
        var backupExe = string.IsNullOrWhiteSpace(backupExecutablePath)
            ? $"{targetExe}.backup-{Guid.NewGuid():N}"
            : Path.GetFullPath(backupExecutablePath);
        var payloadIcon = Path.Combine(payload, "Assets", "blank.ico");
        var targetAssets = Path.Combine(target, "Assets");
        var targetIcon = Path.Combine(targetAssets, "blank.ico");
        var safeServerUrl = NormalizeServerUrl(serverUrl);
        var relaunchArgs = safeServerUrl is null
            ? string.Empty
            : $" --server \"{Escape(safeServerUrl)}\"";

        var script = new StringBuilder();
        script.AppendLine("@echo off");
        script.AppendLine("setlocal");
        // The per-minute watchdog and the logon task used to start a second agent
        // while the single-file bundle was still extracting, producing 0xc0000142.
        // Pause the watchdog for the whole file swap and the first agent start.
        script.AppendLine("schtasks /End /TN \"Zaccess Agent Watchdog\" >nul 2>&1");
        script.AppendLine("schtasks /Change /TN \"Zaccess Agent Watchdog\" /DISABLE >nul 2>&1");
        script.AppendLine("schtasks /End /TN \"LeoAccess Host Agent Watchdog\" >nul 2>&1");
        script.AppendLine("schtasks /Change /TN \"LeoAccess Host Agent Watchdog\" /DISABLE >nul 2>&1");
        script.AppendLine("schtasks /End /TN \"LeoAccessInteractiveAgent\" >nul 2>&1");
        script.AppendLine("schtasks /Change /TN \"LeoAccessInteractiveAgent\" /DISABLE >nul 2>&1");
        script.AppendLine("set waitTries=0");
        script.AppendLine(":wait_for_exit");
        script.AppendLine($"tasklist /FI \"PID eq {processId}\" /NH 2>nul | find \"{processId}\" >nul");
        script.AppendLine("if not errorlevel 1 (");
        script.AppendLine("  set /a waitTries+=1");
        script.AppendLine("  if %waitTries% GEQ 30 (taskkill /F /PID " + processId + " >nul 2>&1 & timeout /t 2 /nobreak >nul & goto swap_start)");
        script.AppendLine("  timeout /t 1 /nobreak >nul");
        script.AppendLine("  goto wait_for_exit");
        script.AppendLine(")");
        script.AppendLine(":swap_start");
        script.AppendLine($"if exist \"{Escape(targetExe)}\" move /y \"{Escape(targetExe)}\" \"{Escape(backupExe)}\" >nul 2>&1");
        script.AppendLine($"if exist \"{Escape(targetExe)}\" goto rollback");
        script.AppendLine($"copy /y \"{Escape(payloadExe)}\" \"{Escape(targetExe)}\" >nul 2>&1");
        script.AppendLine("if errorlevel 1 goto rollback");
        script.AppendLine($"if not exist \"{Escape(targetExe)}\" goto rollback");
        // Stage the framework-dependent secure-desktop helper beside the Agent.
        // The elevated helper installer replaces the live Helper folder only
        // after stopping the SYSTEM service, so locked DLLs never block the swap.
        var payloadHelper = Path.Combine(payload, "Helper");
        if (Directory.Exists(payloadHelper))
        {
            var targetHelperNext = Path.Combine(target, "Helper.next");
            script.AppendLine($"if exist \"{Escape(targetHelperNext)}\" rmdir /s /q \"{Escape(targetHelperNext)}\" >nul 2>&1");
            script.AppendLine($"xcopy /e /i /y /q \"{Escape(payloadHelper)}\" \"{Escape(targetHelperNext)}\" >nul 2>&1");
        }
        if (File.Exists(payloadIcon))
        {
            script.AppendLine($"if not exist \"{Escape(targetAssets)}\" mkdir \"{Escape(targetAssets)}\" >nul 2>&1");
            script.AppendLine($"copy /y \"{Escape(payloadIcon)}\" \"{Escape(targetIcon)}\" >nul 2>&1");
        }
        // Copy every other staged payload file, except the Helper directory which
        // is promoted separately through Helper.next during the service refresh.
        if (Directory.Exists(payload))
        {
            foreach (var stagedFile in Directory.EnumerateFiles(payload, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(payload, stagedFile);
                if (relative.StartsWith("Helper" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || relative.Equals("Helper", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFullPath(stagedFile), Path.GetFullPath(payloadExe), StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFullPath(stagedFile), Path.GetFullPath(payloadIcon), StringComparison.OrdinalIgnoreCase))
                    continue;
                var destination = Path.Combine(target, relative);
                var destinationDir = Path.GetDirectoryName(destination);
                if (!string.IsNullOrWhiteSpace(destinationDir))
                    script.AppendLine($"if not exist \"{Escape(destinationDir)}\" mkdir \"{Escape(destinationDir)}\" >nul 2>&1");
                script.AppendLine($"copy /y \"{Escape(stagedFile)}\" \"{Escape(destination)}\" >nul 2>&1");
            }
        }
        // Warm the single-file bundle, but never wait forever. Older updaters used an
        // unbounded `start /wait --bundle-warmup`; if extraction stalled, the watchdog
        // stayed disabled and the Host never came back online. Bound the warm-up and
        // always fall through to the real start/verification below.
        script.AppendLine($"start \"\" /b \"{Escape(targetExe)}\" --bundle-warmup");
        script.AppendLine("timeout /t 30 /nobreak >nul");
        script.AppendLine($"taskkill /F /IM \"{Escape(executableName)}\" >nul 2>&1");
        script.AppendLine("timeout /t 2 /nobreak >nul");
        script.AppendLine($"start \"\" \"{Escape(targetExe)}\"{relaunchArgs}");
        script.AppendLine("timeout /t 45 /nobreak >nul");
        script.AppendLine($"tasklist /FI \"IMAGENAME eq {Escape(executableName)}\" /NH 2>nul | find /I \"{Escape(executableName)}\" >nul");
        script.AppendLine("if errorlevel 1 goto rollback");
        // Only discard the previous good binary after the replacement is confirmed running.
        script.AppendLine($"if exist \"{Escape(backupExe)}\" del /f /q \"{Escape(backupExe)}\" >nul 2>&1");
        if (!string.IsNullOrWhiteSpace(packageSha256) && packageSha256.Trim().Length == 64)
            script.AppendLine($"echo {Escape(packageSha256.Trim())}> \"{Escape(Path.Combine(target, "agent-pin.txt"))}\"");
        if (!string.IsNullOrWhiteSpace(recoveryStatePath))
            script.AppendLine($"if exist \"{Escape(recoveryStatePath)}\" del /f /q \"{Escape(recoveryStatePath)}\" >nul 2>&1");
        script.AppendLine("schtasks /Delete /F /TN \"LeoAccessHostUpdateRecovery\" >nul 2>&1");
        if (!string.IsNullOrWhiteSpace(recoveryScriptPath))
            script.AppendLine($"if exist \"{Escape(recoveryScriptPath)}\" del /f /q \"{Escape(recoveryScriptPath)}\" >nul 2>&1");
        script.AppendLine("schtasks /Change /TN \"Zaccess Agent Watchdog\" /ENABLE >nul 2>&1");
        script.AppendLine("schtasks /Change /TN \"LeoAccess Host Agent Watchdog\" /ENABLE >nul 2>&1");
        script.AppendLine("schtasks /Change /TN \"LeoAccessInteractiveAgent\" /ENABLE >nul 2>&1");
        script.AppendLine("ie4uinit.exe -show >nul 2>&1");
        script.AppendLine($"if exist \"{Escape(staging)}\" rmdir /s /q \"{Escape(staging)}\" >nul 2>&1");
        script.AppendLine("schtasks /Delete /F /TN \"LeoAccessHostUpdate\" >nul 2>&1");
        script.AppendLine("del \"%~f0\" >nul 2>&1");
        script.AppendLine("exit /b 0");
        script.AppendLine(":rollback");
        // A failed post-start check may leave the new process running and locking the
        // target executable, so stop it before restoring the previous good binary.
        script.AppendLine($"taskkill /F /IM \"{Escape(executableName)}\" >nul 2>&1");
        script.AppendLine("timeout /t 2 /nobreak >nul");
        script.AppendLine($"if exist \"{Escape(Path.Combine(target, "Helper.next"))}\" rmdir /s /q \"{Escape(Path.Combine(target, "Helper.next"))}\" >nul 2>&1");
        script.AppendLine($"if exist \"{Escape(backupExe)}\" move /y \"{Escape(backupExe)}\" \"{Escape(targetExe)}\" >nul 2>&1");
        script.AppendLine($"if exist \"{Escape(targetExe)}\" start \"\" \"{Escape(targetExe)}\"{relaunchArgs}");
        if (!string.IsNullOrWhiteSpace(recoveryStatePath))
            script.AppendLine($"if exist \"{Escape(recoveryStatePath)}\" del /f /q \"{Escape(recoveryStatePath)}\" >nul 2>&1");
        script.AppendLine("schtasks /Delete /F /TN \"LeoAccessHostUpdateRecovery\" >nul 2>&1");
        if (!string.IsNullOrWhiteSpace(recoveryScriptPath))
            script.AppendLine($"if exist \"{Escape(recoveryScriptPath)}\" del /f /q \"{Escape(recoveryScriptPath)}\" >nul 2>&1");
        script.AppendLine("schtasks /Change /TN \"Zaccess Agent Watchdog\" /ENABLE >nul 2>&1");
        script.AppendLine("schtasks /Change /TN \"LeoAccess Host Agent Watchdog\" /ENABLE >nul 2>&1");
        script.AppendLine("schtasks /Change /TN \"LeoAccessInteractiveAgent\" /ENABLE >nul 2>&1");
        script.AppendLine("ie4uinit.exe -show >nul 2>&1");
        script.AppendLine($"if exist \"{Escape(staging)}\" rmdir /s /q \"{Escape(staging)}\" >nul 2>&1");
        script.AppendLine("schtasks /Delete /F /TN \"LeoAccessHostUpdate\" >nul 2>&1");
        script.AppendLine("del \"%~f0\" >nul 2>&1");
        script.AppendLine("exit /b 1");
        return script.ToString();
    }

    /// <summary>
    /// One-shot recovery script scheduled before the swap. If the updater stalls or
    /// leaves no running Agent, it restores the previous executable, starts it, and
    /// re-enables both watchdogs. It also removes its scheduled task.
    /// </summary>
    public static string BuildRecoveryScript(
        string targetProgramDirectory,
        string executableName,
        string backupExecutablePath,
        string? serverUrl = null)
    {
        var target = Path.GetFullPath(targetProgramDirectory).TrimEnd('\\', '/');
        var targetExe = Path.Combine(target, executableName);
        var backupExe = Path.GetFullPath(backupExecutablePath);
        var safeServerUrl = NormalizeServerUrl(serverUrl);
        var relaunchArgs = safeServerUrl is null
            ? string.Empty
            : $" --server \"{Escape(safeServerUrl)}\"";

        var script = new StringBuilder();
        script.AppendLine("@echo off");
        script.AppendLine("setlocal");
        script.AppendLine($"tasklist /FI \"IMAGENAME eq {Escape(executableName)}\" /NH 2>nul | find /I \"{Escape(executableName)}\" >nul");
        script.AppendLine("if not errorlevel 1 goto running");
        script.AppendLine($"if exist \"{Escape(targetExe)}\" del /f /q \"{Escape(targetExe)}\" >nul 2>&1");
        script.AppendLine($"if exist \"{Escape(backupExe)}\" move /y \"{Escape(backupExe)}\" \"{Escape(targetExe)}\" >nul 2>&1");
        script.AppendLine($"if exist \"{Escape(targetExe)}\" start \"\" \"{Escape(targetExe)}\"{relaunchArgs}");
        script.AppendLine(":running");
        script.AppendLine("schtasks /Change /TN \"Zaccess Agent Watchdog\" /ENABLE >nul 2>&1");
        script.AppendLine("schtasks /Change /TN \"LeoAccess Host Agent Watchdog\" /ENABLE >nul 2>&1");
        script.AppendLine("schtasks /Run /TN \"Zaccess Agent Watchdog\" >nul 2>&1");
        script.AppendLine("schtasks /Run /TN \"LeoAccess Host Agent Watchdog\" >nul 2>&1");
        script.AppendLine("schtasks /Delete /F /TN \"LeoAccessHostUpdateRecovery\" >nul 2>&1");
        script.AppendLine("del \"%~f0\" >nul 2>&1");
        script.AppendLine("exit /b 0");
        return script.ToString();
    }

    public const string RecoveryTaskName = "LeoAccess Host Recovery Watchdog";

    /// <summary>
    /// Installs a permanent per-user task that restores the last good Agent if an
    /// update leaves no running process. Unlike the one-shot updater task, this task
    /// is never disabled by an update and runs every minute.
    /// </summary>
    public static bool EnsurePermanentRecoveryWatchdog(
        string targetProgramDirectory,
        string executableName,
        string? serverUrl = null)
    {
        try
        {
            var targetDir = Path.GetFullPath(targetProgramDirectory).TrimEnd('\\', '/');
            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LeoAccess");
            Directory.CreateDirectory(root);
            var scriptPath = Path.Combine(root, "HostRecoveryWatchdog.ps1");
            var statePath = Path.Combine(root, "host-update-state.json");
            var script = BuildPermanentRecoveryWatchdogScript(targetDir, executableName, serverUrl, statePath);
            File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var action = $"powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"";
            var arguments =
                $"/Create /F /TN \"{RecoveryTaskName}\" /SC MINUTE /MO 1 /IT /TR \"{action}\"";
            return RunProcess("schtasks.exe", arguments) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string BuildPermanentRecoveryWatchdogScript(
        string targetProgramDirectory,
        string executableName,
        string? serverUrl,
        string statePath)
    {
        var target = Path.GetFullPath(Path.Combine(targetProgramDirectory, executableName));
        var safeServerUrl = NormalizeServerUrl(serverUrl) ?? string.Empty;
        var psTarget = PowerShellEscape(target);
        var psState = PowerShellEscape(Path.GetFullPath(statePath));
        var psServer = PowerShellEscape(safeServerUrl);
        return $$"""
$ErrorActionPreference = 'SilentlyContinue'
$target = '{{psTarget}}'
$statePath = '{{psState}}'
$procName = [IO.Path]::GetFileNameWithoutExtension($target)
if (Get-Process -Name $procName -ErrorAction SilentlyContinue) { exit 0 }

$started = $null
$backup = $null
if (Test-Path -LiteralPath $statePath) {
  try {
    $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
    if ($state.StartedUtc) { $started = [datetime]$state.StartedUtc }
    if ($state.BackupExe) { $backup = [string]$state.BackupExe }
  } catch { }
}
# Give the updater time to finish copying/warming before restoring the old binary.
if ($started -ne $null -and ((Get-Date).ToUniversalTime() - $started.ToUniversalTime()).TotalSeconds -lt 180) { exit 0 }

if ([string]::IsNullOrWhiteSpace($backup) -or -not (Test-Path -LiteralPath $backup)) {
  $parent = Split-Path -Parent $target
  $leaf = Split-Path -Leaf $target
  $candidate = Get-ChildItem -LiteralPath $parent -Filter ($leaf + '.backup-*') -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
  if ($candidate) { $backup = $candidate.FullName }
}

if ($backup -and (Test-Path -LiteralPath $backup)) {
  Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue
  Move-Item -LiteralPath $backup -Destination $target -Force -ErrorAction SilentlyContinue
}

if (Test-Path -LiteralPath $target) {
  if ('{{psServer}}'.Length -gt 0) {
    Start-Process -FilePath $target -ArgumentList '--server', '{{psServer}}' -WindowStyle Hidden
  } else {
    Start-Process -FilePath $target -WindowStyle Hidden
  }
}
Remove-Item -LiteralPath $statePath -Force -ErrorAction SilentlyContinue
exit 0
""";
    }

    private static string PowerShellEscape(string value) => value.Replace("'", "''");

    public static void Launch(
        string payloadDirectory,
        string stagingRoot,
        string targetProgramDirectory,
        string executableName,
        int processId,
        string? serverUrl = null,
        string? packageSha256 = null)
    {
        var scriptPath = Path.Combine(Path.GetTempPath(), $"LeoAccess-HostUpdate-{Guid.NewGuid():N}.cmd");
        var normalizedTargetDir = Path.GetFullPath(targetProgramDirectory).TrimEnd('\\', '/');
        var backupExe = Path.Combine(normalizedTargetDir, executableName) + $".backup-{Guid.NewGuid():N}";
        var recoveryStatePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LeoAccess",
            "host-update-state.json");
        string? recoveryScriptPath = null;

        // This task is independent of the update task and survives the Agent/updater
        // process. If it cannot be created, abort before stopping the running Agent.
        if (!EnsurePermanentRecoveryWatchdog(normalizedTargetDir, executableName, serverUrl))
            throw new InvalidOperationException("Could not register the permanent Host recovery watchdog; the update was not started.");

        File.WriteAllText(
            recoveryStatePath,
            JsonSerializer.Serialize(new
            {
                TargetExe = Path.Combine(normalizedTargetDir, executableName),
                BackupExe = backupExe,
                ServerUrl = NormalizeServerUrl(serverUrl),
                StartedUtc = DateTimeOffset.UtcNow
            }),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        try
        {
            recoveryScriptPath = Path.Combine(Path.GetTempPath(), $"LeoAccess-HostUpdateRecovery-{Guid.NewGuid():N}.cmd");
            var recoveryContent = BuildRecoveryScript(
                normalizedTargetDir,
                executableName,
                backupExe,
                serverUrl);
            File.WriteAllText(
                recoveryScriptPath,
                "chcp 65001 >nul\r\n" + recoveryContent,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            TryScheduleRecovery(recoveryScriptPath);
        }
        catch
        {
            // The permanent watchdog and bounded updater still work without the extra task.
        }

        var scriptContent = BuildFileUpdaterScript(
            payloadDirectory,
            stagingRoot,
            targetProgramDirectory,
            executableName,
            processId,
            serverUrl,
            recoveryScriptPath,
            backupExe,
            recoveryStatePath,
            packageSha256);

        // UTF-8 without BOM + chcp keeps non-ASCII profile paths intact.
        File.WriteAllText(scriptPath, "chcp 65001 >nul\r\n" + scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // Run the swap outside the Agent's process tree. The script ends the
        // watchdog task, and the running Agent is often a child of that task; a
        // plain cmd.exe child would be killed with the task before it can swap
        // the executable. Task Scheduler owns the updater independently.
        if (TryLaunchScheduledUpdater(scriptPath))
            return;

        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/d /c \"\"{scriptPath}\"\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }

    private static bool TryScheduleRecovery(string recoveryScriptPath)
    {
        const string taskName = "LeoAccessHostUpdateRecovery";
        try
        {
            var runAt = DateTime.Now.AddMinutes(5);
            var action = $"cmd.exe /c \"{recoveryScriptPath}\"";
            var args =
                $"/Create /F /TN \"{taskName}\" /SC ONCE /ST {runAt:HH:mm} /SD {runAt:MM/dd/yyyy} /IT /TR \"{action}\"";
            return RunProcess("schtasks.exe", args) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryLaunchScheduledUpdater(string scriptPath)
    {
        const string taskName = "LeoAccessHostUpdate";
        try
        {
            var action = $"cmd.exe /c \"{scriptPath}\"";
            var create = RunProcess(
                "schtasks.exe",
                $"/Create /F /TN \"{taskName}\" /SC ONCE /ST 00:00 /IT /TR \"{action}\"");
            if (create != 0)
                return false;

            return RunProcess("schtasks.exe", $"/Run /TN \"{taskName}\"") == 0;
        }
        catch
        {
            return false;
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

            // Drain both redirected pipes while the process runs; waiting first can
            // deadlock once an unread pipe buffer fills.
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { Task.WaitAll(new[] { stdout, stderr }, 1000); } catch { }
                return -1;
            }

            try { Task.WaitAll(new[] { stdout, stderr }, 1000); } catch { }
            return process.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// Synchronously swaps <paramref name="targetProgramDirectory"/> with <paramref name="payloadDirectory"/>
    /// with atomic backup and rollback, leaving sibling data/config directories untouched.
    /// Used for automated verification of safe Host payload replacement.
    /// </summary>
    public static (bool Success, bool RolledBack, string Message) ApplyStagedPayloadWithRollback(
        string payloadDirectory,
        string targetProgramDirectory,
        string executableName,
        Action<string>? beforeFinalizeHook = null)
    {
        var payload = Path.GetFullPath(payloadDirectory).TrimEnd('\\', '/');
        var target = Path.GetFullPath(targetProgramDirectory).TrimEnd('\\', '/');
        var backup = $"{target}.backup-{Guid.NewGuid():N}";

        try
        {
            if (Directory.Exists(target))
                Directory.Move(target, backup);

            CopyDirectoryRecursive(payload, target);
            beforeFinalizeHook?.Invoke(target);

            var targetExe = Path.Combine(target, executableName);
            if (!File.Exists(targetExe))
                throw new FileNotFoundException($"Missing updated executable {executableName}.", targetExe);

            if (Directory.Exists(backup))
                Directory.Delete(backup, recursive: true);

            return (true, false, "Host binary directory updated cleanly without altering config, keys, or user files.");
        }
        catch (Exception ex)
        {
            try
            {
                if (Directory.Exists(target))
                    Directory.Delete(target, recursive: true);
                if (Directory.Exists(backup))
                    Directory.Move(backup, target);
                return (false, true, $"Host update rolled back cleanly: {ex.Message}");
            }
            catch (Exception rbEx)
            {
                return (false, false, $"Host update and rollback failed: {ex.Message} / {rbEx.Message}");
            }
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var destFile = Path.Combine(destinationDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
        {
            var destSub = Path.Combine(destinationDir, Path.GetFileName(dir));
            CopyDirectoryRecursive(dir, destSub);
        }
    }

    private static string? NormalizeServerUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrWhiteSpace(uri.UserInfo)
            || !string.IsNullOrWhiteSpace(uri.Query)
            || !string.IsNullOrWhiteSpace(uri.Fragment))
        {
            return null;
        }

        // Emit only the HTTPS origin/path. cmd.exe expands %VAR% even inside quotes,
        // and &, |, ^, <, > and newlines can break out of the relaunch command line.
        var normalized = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (normalized.IndexOfAny(['%', '"', '&', '|', '<', '>', '^', '\r', '\n']) >= 0)
            return null;

        return normalized;
    }

    private static string Escape(string value) => value.Replace("\"", "\"\"");
}
