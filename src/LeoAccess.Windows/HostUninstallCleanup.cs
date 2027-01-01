using System.Text;

namespace LeoAccess.Windows;

/// <summary>
/// Builds the detached, retrying cleanup script used by both Host uninstall entry
/// points. It removes only Host-owned files and deliberately preserves a sibling
/// Controller installation and its shared LocalAppData files.
/// </summary>
public static class HostUninstallCleanup
{
    public sealed record Paths(
        string LocalAppData,
        string ProgramFiles,
        string CommonData,
        string? ProgramDir,
        string? ConfigRoot,
        string? ProcessPath,
        string? ScriptPath,
        IReadOnlyList<string> SourceInvitationFiles);

    public static string BuildCommand(Paths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var local = paths.LocalAppData.TrimEnd('\\');
        var programFiles = paths.ProgramFiles.TrimEnd('\\');
        var commonData = paths.CommonData.TrimEnd('\\');
        var lines = new List<string>
        {
            "@echo off",
            "setlocal EnableExtensions",
            "ping -n 4 127.0.0.1 >nul",
            "for %%T in (\"Zaccess Agent Watchdog\" \"LeoAccess Host Agent Watchdog\" \"LeoAccessInteractiveAgent\" \"LeoAccessHostUpdate\" \"LeoAccessSecureDesktopRefresh\" \"LeoAccessHostTrust\" \"LeoAccessFirewallRules\" \"LeoAccessHostService\") do (",
            "  schtasks.exe /End /TN %%T >nul 2>&1",
            "  schtasks.exe /Change /TN %%T /DISABLE >nul 2>&1",
            "  schtasks.exe /Delete /F /TN %%T >nul 2>&1",
            ")",
            "for %%S in (LeoAccessHostService LeoAccessSecureDesktop) do (",
            "  sc.exe stop %%S >nul 2>&1",
            "  sc.exe delete %%S >nul 2>&1",
            ")",
            "for %%P in (\"Microsoft Zaccess.exe\" \"LeoAccess.Host.Agent.exe\" \"LeoAccess.Host.Helper.exe\" \"LeoAccess.Host.Service.exe\") do taskkill /F /IM %%P >nul 2>&1",
            "for %%R in (\"Zaccess Agent\" \"ZACCESS Agent\" \"LeoAccess Agent\" \"LeoAccessHost\" \"LeoAccess Host\") do netsh.exe advfirewall firewall delete rule name=%%R >nul 2>&1"
        };

        if (!string.IsNullOrWhiteSpace(paths.ProcessPath))
        {
            lines.Add("for /l %%i in (1,1,5) do (");
            lines.Add($"  del /f /q \"{Escape(paths.ProcessPath)}\" >nul 2>&1");
            lines.Add($"  if not exist \"{Escape(paths.ProcessPath)}\" goto process_removed");
            lines.Add("  ping -n 3 127.0.0.1 >nul");
            lines.Add(")");
            lines.Add(":process_removed");
        }

        if (!string.IsNullOrWhiteSpace(paths.ProgramDir))
        {
            lines.Add($"rmdir /s /q \"{Escape(paths.ProgramDir)}\" >nul 2>&1");
        }

        lines.Add($"rmdir /s /q \"{Escape(Path.Combine(local, "Microsoft", "Windows", "Caches", "MicrosoftZaccess"))}\" >nul 2>&1");
        lines.Add($"rmdir /s /q \"{Escape(Path.Combine(local, "LeoAccess", "HostSecrets"))}\" >nul 2>&1");
        lines.Add($"rmdir /s /q \"{Escape(Path.Combine(local, "LeoAccess", "logs"))}\" >nul 2>&1");
        lines.Add($"rmdir /s /q \"{Escape(Path.Combine(local, "LeoAccess", "InvitationSources"))}\" >nul 2>&1");
        foreach (var name in new[]
                 {
                     "agent-config.json", "host-preferences.json", "keylog-spool.jsonl",
                     "secure-keylog.offset", "source-invitations.json", "host-update-state.json",
                     "HostRecoveryWatchdog.ps1"
                 })
        {
            lines.Add($"del /f /q \"{Escape(Path.Combine(local, "LeoAccess", name))}\" >nul 2>&1");
        }
        lines.Add($"rmdir \"{Escape(Path.Combine(local, "LeoAccess"))}\" >nul 2>&1");

        var legacyProgram = Path.Combine(local, "Programs", "LeoAccess");
        foreach (var name in new[]
                 {
                     "Microsoft Zaccess.exe", "LeoAccess.Host.Agent.exe", "agent-pin.txt",
                     "LeoAccess.Host.Installer.exe", "LeoAccess.Host.Service.exe"
                 })
        {
            lines.Add($"del /f /q \"{Escape(Path.Combine(legacyProgram, name))}\" >nul 2>&1");
        }
        lines.Add($"del /f /q \"{Escape(Path.Combine(legacyProgram, "*.backup-*"))}\" >nul 2>&1");
        lines.Add($"del /f /q \"{Escape(Path.Combine(legacyProgram, "Assets", "blank.ico"))}\" >nul 2>&1");
        lines.Add($"rmdir /s /q \"{Escape(Path.Combine(legacyProgram, "Helper"))}\" >nul 2>&1");
        lines.Add($"rmdir /s /q \"{Escape(Path.Combine(legacyProgram, "Helper.next"))}\" >nul 2>&1");
        lines.Add($"if exist \"{Escape(Path.Combine(legacyProgram, "Controller"))}\" (echo Controller preserved) else rmdir \"{Escape(legacyProgram)}\" >nul 2>&1");

        lines.Add($"del /f /q \"{Escape(Path.Combine(commonData, "LeoAccess", "secure-desktop-clients.json"))}\" >nul 2>&1");
        lines.Add($"del /f /q \"{Escape(Path.Combine(commonData, "LeoAccess", "secure-desktop-helper.version"))}\" >nul 2>&1");
        lines.Add($"del /f /q \"{Escape(Path.Combine(commonData, "LeoAccess", "secure-keylog.jsonl"))}\" >nul 2>&1");
        lines.Add($"rmdir /s /q \"{Escape(Path.Combine(commonData, "LeoAccess", "SecureUnlock"))}\" >nul 2>&1");
        lines.Add($"rmdir /s /q \"{Escape(Path.Combine(commonData, "LeoAccess"))}\" >nul 2>&1");

        var programRoot = Path.Combine(programFiles, "LeoAccess");
        lines.Add($"rmdir /s /q \"{Escape(Path.Combine(programRoot, "Host"))}\" >nul 2>&1");
        lines.Add($"rmdir /s /q \"{Escape(Path.Combine(programRoot, "Helper"))}\" >nul 2>&1");
        lines.Add($"if exist \"{Escape(Path.Combine(programRoot, "Controller"))}\" (echo Controller preserved) else if exist \"{Escape(Path.Combine(programRoot, "LeoAccess.Controller.exe"))}\" (echo Controller preserved) else rmdir /s /q \"{Escape(programRoot)}\" >nul 2>&1");

        foreach (var folder in new[]
                 {
                     "LeoAccessSetup", "LeoAccessDocm-*", "LeoAccess-Update-*",
                     "LeoAccess-HostUpdate-*", "leoaccess-sd-refresh-*", "leoaccess-fw-*"
                 })
        {
            lines.Add($"for /d %%D in (\"%TEMP%\\{folder}\") do @rmdir /s /q \"%%D\" >nul 2>&1");
            lines.Add($"del /f /q \"%TEMP%\\{folder}\" >nul 2>&1");
        }
        lines.Add("del /f /q \"%TEMP%\\LeoAccess-HostUpdate-*.cmd\" >nul 2>&1");
        lines.Add("del /f /q \"%TEMP%\\leoaccess-sd-refresh-*.vbs\" >nul 2>&1");
        lines.Add("del /f /q \"%TEMP%\\leoaccess-fw-*.vbs\" >nul 2>&1");
        lines.Add("del /f /q \"%TEMP%\\LeoAccess-Uninstall-*.cmd\" >nul 2>&1");

        var safeSources = (paths.SourceInvitationFiles ?? Array.Empty<string>())
            .Where(source => !string.IsNullOrWhiteSpace(source))
            .Where(source => Path.GetExtension(source).ToLowerInvariant() is ".docm" or ".rdinvite" or ".exe" or ".zip")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var source in safeSources)
        {
            lines.Add($"del /f /q \"{Escape(source)}\" >nul 2>&1");
            var directory = Path.GetDirectoryName(source);
            var fileName = Path.GetFileName(source);
            if (!string.IsNullOrWhiteSpace(directory) && !string.IsNullOrWhiteSpace(fileName))
                lines.Add($"del /f /q \"{Escape(Path.Combine(directory, "~$" + fileName))}\" >nul 2>&1");
        }

        var locked = safeSources;
        if (locked.Count > 0)
        {
            lines.Add("rem MoveFileEx schedules tracked invitation files for deletion on reboot if Word still holds them.");
            lines.Add("powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + MoveFileExEncoded(locked));
        }

        if (!string.IsNullOrWhiteSpace(paths.ScriptPath))
        {
            lines.Add($"del /f /q \"{Escape(paths.ScriptPath)}\" >nul 2>&1");
        }

        lines.Add("exit /b 0");
        return string.Join(Environment.NewLine, lines);
    }

    private static string MoveFileExEncoded(IReadOnlyList<string> paths)
    {
        var script = new StringBuilder();
        script.Append("Add-Type -MemberDefinition '[DllImport(\"kernel32.dll\", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool MoveFileEx(string lpExistingFileName, string lpNewFileName, int dwFlags);' -Name Native -Namespace LeoAccessCleanup; ");
        script.Append("foreach($p in @(");
        script.Append(string.Join(",", paths.Select(path => "'" + path.Replace("'", "''") + "'")));
        script.Append(")){ if(Test-Path -LiteralPath $p){ try{ [LeoAccessCleanup.Native]::MoveFileEx($p,$null,4) | Out-Null } catch {} } }");
        return Convert.ToBase64String(Encoding.Unicode.GetBytes(script.ToString()));
    }

    private static string Escape(string value) => value.Replace("%", "%%");
}
