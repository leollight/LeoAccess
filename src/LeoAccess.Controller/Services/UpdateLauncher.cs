using System.Diagnostics;
using System.IO;
using System.Text;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Launches a detached PowerShell updater that waits for the running Controller to exit,
/// swaps the staged payload without touching locked files, restarts the app and rolls back on
/// failure. PowerShell (UTF-8 script + argument list) replaces the old ASCII .cmd script so
/// Unicode paths, spaces, quotes, ampersands and percent signs cannot corrupt the command.
/// </summary>
public static class UpdateLauncher
{
    internal static readonly TimeSpan ProcessExitTimeout = TimeSpan.FromMinutes(2);
    internal const int MaxSwapAttempts = 20;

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
        var scriptPath = Path.Combine(Path.GetTempPath(), $"LeoAccess-Update-{Guid.NewGuid():N}.ps1");
        var logPath = Path.Combine(Path.GetTempPath(), $"LeoAccess-Update-{Guid.NewGuid():N}.log");

        var script = BuildScript();
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetTempPath()
        };
        foreach (var argument in BuildArguments(
                     scriptPath, payload, staging, target, backup, executableName, processId, logPath))
        {
            psi.ArgumentList.Add(argument);
        }

        Process.Start(psi);
    }

    internal static IReadOnlyList<string> BuildArguments(
        string scriptPath,
        string payload,
        string staging,
        string target,
        string backup,
        string executableName,
        int processId,
        string logPath) =>
        [
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy", "Bypass",
            "-File", scriptPath,
            "-Payload", payload,
            "-Staging", staging,
            "-Target", target,
            "-Backup", backup,
            "-ExecutableName", executableName,
            "-ProcessId", processId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-LogPath", logPath
        ];

    internal static string BuildScript() => """
        param(
            [Parameter(Mandatory = $true)][string]$Payload,
            [Parameter(Mandatory = $true)][string]$Staging,
            [Parameter(Mandatory = $true)][string]$Target,
            [Parameter(Mandatory = $true)][string]$Backup,
            [Parameter(Mandatory = $true)][string]$ExecutableName,
            [Parameter(Mandatory = $true)][int]$ProcessId,
            [Parameter(Mandatory = $true)][string]$LogPath
        )

        $ErrorActionPreference = 'Stop'
        function Write-UpdateLog([string]$Message) {
            try { Add-Content -LiteralPath $LogPath -Value ("{0:o} {1}" -f (Get-Date), $Message) } catch { }
        }

        try {
            Write-UpdateLog "Updater started (payload=$Payload, target=$Target, pid=$ProcessId)"
            $deadline = (Get-Date).AddMinutes(2)
            while ((Get-Date) -lt $deadline) {
                $running = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
                if ($null -eq $running) { break }
                Start-Sleep -Milliseconds 500
            }
            if ($null -ne (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)) {
                Write-UpdateLog 'Timed out waiting for Controller exit; aborting update.'
                exit 2
            }

            $moved = $false
            for ($attempt = 1; $attempt -le 20; $attempt++) {
                if (-not (Test-Path -LiteralPath $Target)) { $moved = $true; break }
                try {
                    Move-Item -LiteralPath $Target -Destination $Backup -Force -ErrorAction Stop
                    $moved = $true
                    break
                } catch {
                    Write-UpdateLog ("Swap attempt {0} failed: {1}" -f $attempt, $_.Exception.Message)
                    Start-Sleep -Milliseconds 500
                }
            }
            if (-not $moved) { throw 'Could not move the installed application directory out of the way.' }

            New-Item -ItemType Directory -Path $Target -Force | Out-Null
            Copy-Item -Path (Join-Path $Payload '*') -Destination $Target -Recurse -Force
            # Explicitly refresh every packaged brand/tray icon so an update can never keep
            # an old cached icon file beside the new executable.
            $targetAssets = Join-Path $Target 'Assets'
            foreach ($iconName in @('leo-access.ico', 'zaccess.ico', 'leo-access-icon-256.png')) {
                $sourceIcon = Join-Path (Join-Path $Payload 'Assets') $iconName
                if (Test-Path -LiteralPath $sourceIcon) {
                    New-Item -ItemType Directory -Path $targetAssets -Force | Out-Null
                    Copy-Item -LiteralPath $sourceIcon -Destination (Join-Path $targetAssets $iconName) -Force
                }
            }
            $exe = Join-Path $Target $ExecutableName
            if (-not (Test-Path -LiteralPath $exe)) { throw "Updated executable is missing: $exe" }

            Start-Process -FilePath $exe -WorkingDirectory $Target | Out-Null
            Write-UpdateLog 'Updated application started.'
            if (Test-Path -LiteralPath $Backup) { Remove-Item -LiteralPath $Backup -Recurse -Force -ErrorAction SilentlyContinue }
            if (Test-Path -LiteralPath $Staging) { Remove-Item -LiteralPath $Staging -Recurse -Force -ErrorAction SilentlyContinue }
            exit 0
        }
        catch {
            Write-UpdateLog ("Update failed: {0}" -f $_.Exception.Message)
            try {
                if (Test-Path -LiteralPath $Backup) {
                    if (Test-Path -LiteralPath $Target) {
                        Remove-Item -LiteralPath $Target -Recurse -Force -ErrorAction SilentlyContinue
                    }
                    Move-Item -LiteralPath $Backup -Destination $Target -Force
                }
                $exe = Join-Path $Target $ExecutableName
                if (Test-Path -LiteralPath $exe) { Start-Process -FilePath $exe -WorkingDirectory $Target | Out-Null }
            } catch {
                Write-UpdateLog ("Rollback failed: {0}" -f $_.Exception.Message)
            }
            if (Test-Path -LiteralPath $Staging) { Remove-Item -LiteralPath $Staging -Recurse -Force -ErrorAction SilentlyContinue }
            exit 1
        }
        finally {
            try { Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue } catch { }
        }
        """;
}
