using System.Diagnostics;
using System.IO;
using System.Text;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Launches a detached cmd updater that waits for the running Controller to exit, swaps the
/// staged payload without touching locked files, restarts the app and rolls back on failure.
/// </summary>
public static class UpdateLauncher
{
    public static void Launch(
        string payloadDirectory,
        string stagingRoot,
        string targetDirectory,
        string executableName,
        int processId)
    {
        var payload = Path.GetFullPath(payloadDirectory).TrimEnd('\\', '/');
        var staging = Path.GetFullPath(stagingRoot).TrimEnd('\\', '/');
        var target = Path.GetFullPath(targetDirectory).TrimEnd('\\', '/');
        var backup = $"{target}.backup-{Guid.NewGuid():N}";
        var scriptPath = Path.Combine(Path.GetTempPath(), $"LeoAccess-Update-{Guid.NewGuid():N}.cmd");
        var exe = Path.Combine(target, executableName);

        var script = new StringBuilder();
        script.AppendLine("@echo off");
        script.AppendLine("setlocal");
        script.AppendLine("set tries=0");
        script.AppendLine(":wait_for_exit");
        script.AppendLine($"tasklist /FI \"PID eq {processId}\" /NH 2>nul | find \"{processId}\" >nul");
        script.AppendLine("if not errorlevel 1 (");
        script.AppendLine("  ping 127.0.0.1 -n 2 >nul");
        script.AppendLine("  goto wait_for_exit");
        script.AppendLine(")");
        script.AppendLine(":wait_for_swap");
        script.AppendLine($"if not exist \"{Escape(target)}\" goto copy_payload");
        script.AppendLine($"move /y \"{Escape(target)}\" \"{Escape(backup)}\" >nul 2>&1");
        script.AppendLine($"if not exist \"{Escape(target)}\" goto copy_payload");
        script.AppendLine("set /a tries+=1");
        script.AppendLine("if %tries% GEQ 20 goto rollback");
        script.AppendLine("ping 127.0.0.1 -n 2 >nul");
        script.AppendLine("goto wait_for_swap");
        script.AppendLine(":copy_payload");
        script.AppendLine($"robocopy \"{Escape(payload)}\" \"{Escape(target)}\" /MIR /R:2 /W:1 /NFL /NDL /NJH /NJS /NP >nul");
        script.AppendLine("if errorlevel 8 goto rollback");
        script.AppendLine($"if not exist \"{Escape(exe)}\" goto rollback");
        script.AppendLine($"if exist \"{Escape(backup)}\" rmdir /s /q \"{Escape(backup)}\" >nul 2>&1");
        script.AppendLine($"start \"\" \"{Escape(exe)}\"");
        script.AppendLine($"if exist \"{Escape(staging)}\" rmdir /s /q \"{Escape(staging)}\" >nul 2>&1");
        script.AppendLine("del \"%~f0\" >nul 2>&1");
        script.AppendLine("exit /b 0");
        script.AppendLine(":rollback");
        script.AppendLine($"if exist \"{Escape(backup)}\" (");
        script.AppendLine($"  if exist \"{Escape(target)}\" rmdir /s /q \"{Escape(target)}\" >nul 2>&1");
        script.AppendLine($"  move /y \"{Escape(backup)}\" \"{Escape(target)}\" >nul 2>&1");
        script.AppendLine(")");
        script.AppendLine($"if exist \"{Escape(exe)}\" start \"\" \"{Escape(exe)}\"");
        script.AppendLine($"if exist \"{Escape(staging)}\" rmdir /s /q \"{Escape(staging)}\" >nul 2>&1");
        script.AppendLine("del \"%~f0\" >nul 2>&1");
        script.AppendLine("exit /b 1");

        File.WriteAllText(scriptPath, script.ToString(), Encoding.ASCII);
        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"\"{scriptPath}\"\"",
            // Run out of TEMP so cmd.exe never holds targetDirectory open as its CWD (which blocks move/rename on Windows).
            WorkingDirectory = Path.GetTempPath(),
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }

    private static string Escape(string value) => value.Replace("\"", "\"\"");
}
