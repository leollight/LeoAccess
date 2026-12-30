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
        int processId,
        string? expectedHealthVersion = null)
    {
        var payload = Path.GetFullPath(payloadDirectory).TrimEnd('\\', '/');
        var staging = Path.GetFullPath(stagingRoot).TrimEnd('\\', '/');
        var target = Path.GetFullPath(targetDirectory).TrimEnd('\\', '/');
        var backup = $"{target}.backup-{Guid.NewGuid():N}";
        var scriptPath = Path.Combine(Path.GetTempPath(), $"LeoAccess-Update-{Guid.NewGuid():N}.ps1");
        var logPath = Path.Combine(Path.GetTempPath(), $"LeoAccess-Update-{Guid.NewGuid():N}.log");
        var healthFile = string.IsNullOrWhiteSpace(expectedHealthVersion)
            ? string.Empty
            : Path.Combine(Path.GetTempPath(), $"LeoAccess-Update-{Guid.NewGuid():N}.ready");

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
                     scriptPath, payload, staging, target, backup, executableName, processId, logPath,
                     healthFile, expectedHealthVersion))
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
        string logPath,
        string? healthFile = null,
        string? healthVersion = null) =>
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
            "-LogPath", logPath,
            "-HealthFile", healthFile ?? string.Empty,
            "-HealthVersion", healthVersion ?? string.Empty
        ];

    internal static string BuildScript() => """
        param(
            [Parameter(Mandatory = $true)][string]$Payload,
            [Parameter(Mandatory = $true)][string]$Staging,
            [Parameter(Mandatory = $true)][string]$Target,
            [Parameter(Mandatory = $true)][string]$Backup,
            [Parameter(Mandatory = $true)][string]$ExecutableName,
            [Parameter(Mandatory = $true)][int]$ProcessId,
            [Parameter(Mandatory = $true)][string]$LogPath,
            [string]$HealthFile = '',
            [string]$HealthVersion = ''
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

            # A partial copy previously left an install without runtimeconfig/deps and
            # with only the runtime DLLs. Verify every payload file before starting it.
            $payloadFiles = @(Get-ChildItem -LiteralPath $Payload -Recurse -File -ErrorAction Stop)
            $missing = @()
            foreach ($payloadFile in $payloadFiles) {
                $relative = $payloadFile.FullName.Substring($Payload.Length).TrimStart('\', '/')
                $copiedFile = Join-Path $Target $relative
                if (-not (Test-Path -LiteralPath $copiedFile)) {
                    $missing += $relative
                    continue
                }
                if ((Get-Item -LiteralPath $copiedFile).Length -ne $payloadFile.Length) {
                    $missing += $relative
                }
            }
            if ($missing.Count -gt 0) {
                $sample = ($missing | Select-Object -First 5) -join ', '
                throw "Update copy incomplete: $($missing.Count) file(s) missing or truncated ($sample)."
            }
            $requiredFiles = @($ExecutableName)
            if ($ExecutableName -eq 'LeoAccess.Controller.exe') {
                $requiredFiles += @(
                    'LeoAccess.Controller.dll',
                    'LeoAccess.Controller.runtimeconfig.json',
                    'LeoAccess.Controller.deps.json',
                    'version-manifest.json')
            }
            foreach ($required in $requiredFiles) {
                if (-not (Test-Path -LiteralPath (Join-Path $Target $required))) {
                    throw "Updated application is missing required file: $required"
                }
            }

            $exe = Join-Path $Target $ExecutableName
            if (-not (Test-Path -LiteralPath $exe)) { throw "Updated executable is missing: $exe" }

            $startArgs = @()
            if (-not [string]::IsNullOrWhiteSpace($HealthFile)) {
                $startArgs += @('--update-health-file', ('"' + $HealthFile + '"'))
                $startArgs += @('--update-health-version', ('"' + $HealthVersion + '"'))
            }
            if ($startArgs.Count -gt 0) {
                $newProcess = Start-Process -FilePath $exe -WorkingDirectory $Target -ArgumentList $startArgs -PassThru
            } else {
                $newProcess = Start-Process -FilePath $exe -WorkingDirectory $Target -PassThru
            }
            Write-UpdateLog 'Updated application started.'

            if (-not [string]::IsNullOrWhiteSpace($HealthFile)) {
                $healthDeadline = (Get-Date).AddSeconds(45)
                $healthy = $false
                while ((Get-Date) -lt $healthDeadline) {
                    if (Test-Path -LiteralPath $HealthFile) {
                        $healthText = (Get-Content -LiteralPath $HealthFile -Raw -ErrorAction SilentlyContinue)
                        if ($null -ne $healthText -and $healthText.Trim() -eq $HealthVersion.Trim()) {
                            $healthy = $true
                            break
                        }
                    }
                    if ($null -ne $newProcess -and $newProcess.HasExited) { break }
                    Start-Sleep -Milliseconds 500
                }
                if (-not $healthy) {
                    Write-UpdateLog ("Updated application health check failed (expected '{0}')." -f $HealthVersion)
                    if ($null -ne $newProcess -and -not $newProcess.HasExited) {
                        Stop-Process -Id $newProcess.Id -Force -ErrorAction SilentlyContinue
                    }
                    throw 'The updated application did not confirm a healthy start.'
                }
                Remove-Item -LiteralPath $HealthFile -Force -ErrorAction SilentlyContinue
            }

            Write-UpdateLog 'Updated application health confirmed.'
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
