using System.Diagnostics;
using System.IO;
using System.Text;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Safely swaps the Host agent's binary directory (<c>Programs</c>) without modifying
/// <c>%LocalAppData%\LeoAccess\agent-config.json</c>, <c>HostSecrets\device-identity.dat</c>,
/// Run-at-logon registrations, permissions, or any user files.
/// </summary>
public static class HostUpdateLauncher
{
    public static string BuildUpdaterScript(
        string payloadDirectory,
        string stagingRoot,
        string targetProgramDirectory,
        string executableName,
        int processId,
        string? serverUrl = null)
    {
        var payload = Path.GetFullPath(payloadDirectory).TrimEnd('\\', '/');
        var staging = Path.GetFullPath(stagingRoot).TrimEnd('\\', '/');
        var target = Path.GetFullPath(targetProgramDirectory).TrimEnd('\\', '/');
        var backup = $"{target}.backup-{Guid.NewGuid():N}";
        var exe = Path.Combine(target, executableName);
        var safeServerUrl = NormalizeServerUrl(serverUrl);
        var relaunchArgs = safeServerUrl is null
            ? string.Empty
            : $" --server \"{Escape(safeServerUrl)}\"";

        var script = new StringBuilder();
        script.AppendLine("@echo off");
        script.AppendLine("setlocal");
        script.AppendLine("set waitTries=0");
        script.AppendLine(":wait_for_exit");
        script.AppendLine($"tasklist /FI \"PID eq {processId}\" /NH 2>nul | find \"{processId}\" >nul");
        script.AppendLine("if not errorlevel 1 (");
        script.AppendLine("  set /a waitTries+=1");
        script.AppendLine("  if %waitTries% GEQ 30 goto swap_start");
        script.AppendLine("  timeout /t 1 /nobreak >nul");
        script.AppendLine("  goto wait_for_exit");
        script.AppendLine(")");
        script.AppendLine(":swap_start");
        script.AppendLine("set tries=0");
        script.AppendLine(":wait_for_swap");
        script.AppendLine($"if not exist \"{Escape(target)}\" goto copy_payload");
        script.AppendLine($"move /y \"{Escape(target)}\" \"{Escape(backup)}\" >nul 2>&1");
        script.AppendLine($"if not exist \"{Escape(target)}\" goto copy_payload");
        script.AppendLine("set /a tries+=1");
        script.AppendLine("if %tries% GEQ 20 goto rollback");
        script.AppendLine("timeout /t 1 /nobreak >nul");
        script.AppendLine("goto wait_for_swap");
        script.AppendLine(":copy_payload");
        script.AppendLine($"robocopy \"{Escape(payload)}\" \"{Escape(target)}\" /MIR /R:2 /W:1 /NFL /NDL /NJH /NJS /NP >nul");
        script.AppendLine("if errorlevel 8 goto rollback");
        script.AppendLine($"if not exist \"{Escape(exe)}\" goto rollback");
        script.AppendLine($"if exist \"{Escape(backup)}\" rmdir /s /q \"{Escape(backup)}\" >nul 2>&1");
        script.AppendLine($"start \"\" \"{Escape(exe)}\"{relaunchArgs}");
        script.AppendLine($"if exist \"{Escape(staging)}\" rmdir /s /q \"{Escape(staging)}\" >nul 2>&1");
        script.AppendLine("schtasks /Delete /F /TN \"LeoAccessHostUpdate\" >nul 2>&1");
        script.AppendLine("del \"%~f0\" >nul 2>&1");
        script.AppendLine("exit /b 0");
        script.AppendLine(":rollback");
        script.AppendLine($"if exist \"{Escape(target)}\" rmdir /s /q \"{Escape(target)}\" >nul 2>&1");
        script.AppendLine($"if exist \"{Escape(backup)}\" move /y \"{Escape(backup)}\" \"{Escape(target)}\" >nul 2>&1");
        script.AppendLine($"if exist \"{Escape(exe)}\" start \"\" \"{Escape(exe)}\"{relaunchArgs}");
        script.AppendLine($"if exist \"{Escape(staging)}\" rmdir /s /q \"{Escape(staging)}\" >nul 2>&1");
        script.AppendLine("schtasks /Delete /F /TN \"LeoAccessHostUpdate\" >nul 2>&1");
        script.AppendLine("del \"%~f0\" >nul 2>&1");
        script.AppendLine("exit /b 1");
        return script.ToString();
    }

    /// <summary>
    /// File-level updater for the per-user single-file agent. The agent's ProgramDir is
    /// shared with the Controller installation (%LOCALAPPDATA%\Programs\LeoAccess\Controller),
    /// so the legacy directory-level /MIR swap would delete the Controller. This script only
    /// replaces the agent executable and never touches sibling directories.
    /// </summary>
    public static string BuildFileUpdaterScript(
        string payloadDirectory,
        string stagingRoot,
        string targetProgramDirectory,
        string executableName,
        int processId,
        string? serverUrl = null)
    {
        var payload = Path.GetFullPath(payloadDirectory).TrimEnd('\\', '/');
        var staging = Path.GetFullPath(stagingRoot).TrimEnd('\\', '/');
        var target = Path.GetFullPath(targetProgramDirectory).TrimEnd('\\', '/');
        var targetExe = Path.Combine(target, executableName);
        var payloadExe = Path.Combine(payload, executableName);
        if (!File.Exists(payloadExe))
            payloadExe = Path.Combine(payload, AgentConfigStore.LegacyAgentExecutableName);
        var backupExe = $"{targetExe}.backup-{Guid.NewGuid():N}";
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
        script.AppendLine("set waitTries=0");
        script.AppendLine(":wait_for_exit");
        script.AppendLine($"tasklist /FI \"PID eq {processId}\" /NH 2>nul | find \"{processId}\" >nul");
        script.AppendLine("if not errorlevel 1 (");
        script.AppendLine("  set /a waitTries+=1");
        script.AppendLine("  if %waitTries% GEQ 30 goto swap_start");
        script.AppendLine("  timeout /t 1 /nobreak >nul");
        script.AppendLine("  goto wait_for_exit");
        script.AppendLine(")");
        script.AppendLine(":swap_start");
        script.AppendLine($"if exist \"{Escape(targetExe)}\" move /y \"{Escape(targetExe)}\" \"{Escape(backupExe)}\" >nul 2>&1");
        script.AppendLine($"if exist \"{Escape(targetExe)}\" goto rollback");
        script.AppendLine($"copy /y \"{Escape(payloadExe)}\" \"{Escape(targetExe)}\" >nul 2>&1");
        script.AppendLine("if errorlevel 1 goto rollback");
        script.AppendLine($"if not exist \"{Escape(targetExe)}\" goto rollback");
        if (File.Exists(payloadIcon))
        {
            script.AppendLine($"if not exist \"{Escape(targetAssets)}\" mkdir \"{Escape(targetAssets)}\" >nul 2>&1");
            script.AppendLine($"copy /y \"{Escape(payloadIcon)}\" \"{Escape(targetIcon)}\" >nul 2>&1");
        }
        script.AppendLine($"if exist \"{Escape(backupExe)}\" del /f /q \"{Escape(backupExe)}\" >nul 2>&1");
        // Warm the fresh single-file bundle once before Run/watchdog can race another start.
        script.AppendLine($"start \"\" /wait \"{Escape(targetExe)}\" --bundle-warmup");
        script.AppendLine($"start \"\" \"{Escape(targetExe)}\"{relaunchArgs}");
        script.AppendLine("schtasks /Change /TN \"Zaccess Agent Watchdog\" /ENABLE >nul 2>&1");
        script.AppendLine("schtasks /Change /TN \"LeoAccess Host Agent Watchdog\" /ENABLE >nul 2>&1");
        script.AppendLine("ie4uinit.exe -show >nul 2>&1");
        script.AppendLine($"if exist \"{Escape(staging)}\" rmdir /s /q \"{Escape(staging)}\" >nul 2>&1");
        script.AppendLine("schtasks /Delete /F /TN \"LeoAccessHostUpdate\" >nul 2>&1");
        script.AppendLine("del \"%~f0\" >nul 2>&1");
        script.AppendLine("exit /b 0");
        script.AppendLine(":rollback");
        script.AppendLine($"if exist \"{Escape(backupExe)}\" move /y \"{Escape(backupExe)}\" \"{Escape(targetExe)}\" >nul 2>&1");
        script.AppendLine($"if exist \"{Escape(targetExe)}\" start \"\" \"{Escape(targetExe)}\"{relaunchArgs}");
        script.AppendLine("schtasks /Change /TN \"Zaccess Agent Watchdog\" /ENABLE >nul 2>&1");
        script.AppendLine("schtasks /Change /TN \"LeoAccess Host Agent Watchdog\" /ENABLE >nul 2>&1");
        script.AppendLine("ie4uinit.exe -show >nul 2>&1");
        script.AppendLine($"if exist \"{Escape(staging)}\" rmdir /s /q \"{Escape(staging)}\" >nul 2>&1");
        script.AppendLine("schtasks /Delete /F /TN \"LeoAccessHostUpdate\" >nul 2>&1");
        script.AppendLine("del \"%~f0\" >nul 2>&1");
        script.AppendLine("exit /b 1");
        return script.ToString();
    }

    public static void Launch(
        string payloadDirectory,
        string stagingRoot,
        string targetProgramDirectory,
        string executableName,
        int processId,
        string? serverUrl = null)
    {
        var scriptPath = Path.Combine(Path.GetTempPath(), $"LeoAccess-HostUpdate-{Guid.NewGuid():N}.cmd");
        var scriptContent = BuildFileUpdaterScript(
            payloadDirectory,
            stagingRoot,
            targetProgramDirectory,
            executableName,
            processId,
            serverUrl);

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
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return null;
        }

        return uri.ToString().TrimEnd('/');
    }

    private static string Escape(string value) => value.Replace("\"", "\"\"");
}
