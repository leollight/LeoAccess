using System.Diagnostics;
using System.IO;
using System.Security.Principal;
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
        var payloadHelper = Path.Combine(payload, "Helper");
        var payloadIcon = Path.Combine(payload, "Assets", "blank.ico");
        var safeServerUrl = NormalizeServerUrl(serverUrl);
        // $null (not an empty array) so Start-Process is never given an empty
        // -ArgumentList, which PowerShell rejects.
        var launchArgs = safeServerUrl is null
            ? "$null"
            : $"@('--server', '{PowerShellEscape(safeServerUrl)}')";
        var recoveryState = string.IsNullOrWhiteSpace(recoveryStatePath)
            ? string.Empty
            : PowerShellEscape(Path.GetFullPath(recoveryStatePath));
        var recoveryScript = string.IsNullOrWhiteSpace(recoveryScriptPath)
            ? string.Empty
            : PowerShellEscape(Path.GetFullPath(recoveryScriptPath));
        var pin = string.IsNullOrWhiteSpace(packageSha256) || packageSha256.Trim().Length != 64
            ? string.Empty
            : packageSha256.Trim();

        var script = new StringBuilder();
        script.AppendLine("$ErrorActionPreference = 'Stop'");
        script.AppendLine($"$targetDir = '{PowerShellEscape(target)}'");
        script.AppendLine($"$targetExe = '{PowerShellEscape(targetExe)}'");
        script.AppendLine($"$payloadDir = '{PowerShellEscape(payload)}'");
        script.AppendLine($"$payloadExe = '{PowerShellEscape(payloadExe)}'");
        script.AppendLine($"$staging = '{PowerShellEscape(staging)}'");
        script.AppendLine($"$backupExe = '{PowerShellEscape(backupExe)}'");
        script.AppendLine($"$oldPid = {processId}");
        script.AppendLine($"$recoveryState = '{recoveryState}'");
        script.AppendLine($"$recoveryScript = '{recoveryScript}'");
        script.AppendLine($"$pin = '{PowerShellEscape(pin)}'");
        script.AppendLine($"$launchArgs = {launchArgs}");
        script.AppendLine("$heartbeat = Join-Path $env:LOCALAPPDATA 'LeoAccess\\agent-heartbeat.json'");
        script.AppendLine("$updateLock = Join-Path $env:LOCALAPPDATA 'LeoAccess\\host-update.lock'");
        script.AppendLine("function Touch-UpdateLock { try { Set-Content -LiteralPath $updateLock -Value ([DateTimeOffset]::UtcNow.ToString('o')) -ErrorAction SilentlyContinue } catch { } }");
        script.AppendLine("$taskNames = @('Zaccess Agent Watchdog', 'LeoAccess Host Agent Watchdog', 'LeoAccessInteractiveAgent', 'LeoAccess Host Recovery Watchdog')");
        script.AppendLine("function Enable-Supervision {");
        script.AppendLine("  foreach ($name in $taskNames) { & schtasks.exe /Change /TN $name /ENABLE *> $null }");
        script.AppendLine("  & schtasks.exe /Run /TN 'Zaccess Agent Watchdog' *> $null");
        script.AppendLine("}");
        script.AppendLine("function Disable-Supervision {");
        script.AppendLine("  foreach ($name in $taskNames) { & schtasks.exe /End /TN $name *> $null; & schtasks.exe /Change /TN $name /DISABLE *> $null }");
        script.AppendLine("}");
        script.AppendLine("function Stop-TargetProcess {");
        script.AppendLine("  param([int]$id)");
        script.AppendLine("  if ($id -gt 0) { $p = Get-Process -Id $id -ErrorAction SilentlyContinue; if ($p) { Stop-Process -Id $id -Force -ErrorAction SilentlyContinue; try { $p.WaitForExit(5000) | Out-Null } catch { } } }");
        script.AppendLine("}");
        script.AppendLine("$updated = $false");
        script.AppendLine("try {");
        script.AppendLine("  Touch-UpdateLock");
        script.AppendLine("  Disable-Supervision");
        script.AppendLine("  $deadline = (Get-Date).AddSeconds(30)");
        script.AppendLine("  while ((Get-Process -Id $oldPid -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }");
        script.AppendLine("  if (Get-Process -Id $oldPid -ErrorAction SilentlyContinue) { Stop-TargetProcess $oldPid }");
        script.AppendLine("  if (Test-Path -LiteralPath $targetExe) { Move-Item -LiteralPath $targetExe -Destination $backupExe -Force }");
        script.AppendLine("  if (Test-Path -LiteralPath $targetExe) { throw 'The installed Agent is still locked.' }");
        script.AppendLine("  Copy-Item -LiteralPath $payloadExe -Destination $targetExe -Force");
        script.AppendLine("  foreach ($file in Get-ChildItem -LiteralPath $payloadDir -Recurse -File) {");
        script.AppendLine("    $relative = $file.FullName.Substring($payloadDir.Length).TrimStart('\\', '/')");
        script.AppendLine("    if ($relative -eq 'Helper' -or $relative.StartsWith('Helper\\') -or $relative -eq 'Assets\\blank.ico') { continue }");
        script.AppendLine("    $destination = Join-Path $targetDir $relative");
        script.AppendLine("    $directory = Split-Path -Parent $destination");
        script.AppendLine("    if ($directory) { New-Item -ItemType Directory -Force -Path $directory | Out-Null }");
        script.AppendLine("    Copy-Item -LiteralPath $file.FullName -Destination $destination -Force");
        script.AppendLine("  }");
        script.AppendLine($"  if (Test-Path -LiteralPath '{PowerShellEscape(payloadHelper)}') {{");
        script.AppendLine("    $helperNext = Join-Path $targetDir 'Helper.next'");
        script.AppendLine("    if (Test-Path -LiteralPath $helperNext) { Remove-Item -LiteralPath $helperNext -Recurse -Force }");
        script.AppendLine($"    Copy-Item -LiteralPath '{PowerShellEscape(payloadHelper)}' -Destination $helperNext -Recurse -Force");
        script.AppendLine("  }");
        script.AppendLine($"  if (Test-Path -LiteralPath '{PowerShellEscape(payloadIcon)}') {{");
        script.AppendLine("    New-Item -ItemType Directory -Force -Path (Join-Path $targetDir 'Assets') | Out-Null");
        script.AppendLine($"    Copy-Item -LiteralPath '{PowerShellEscape(payloadIcon)}' -Destination (Join-Path $targetDir 'Assets\\blank.ico') -Force");
        script.AppendLine("  }");
        script.AppendLine("  $warm = Start-Process -FilePath $targetExe -ArgumentList '--bundle-warmup' -WindowStyle Hidden -PassThru");
        script.AppendLine("  if (-not $warm.WaitForExit(45000)) { Stop-Process -Id $warm.Id -Force -ErrorAction SilentlyContinue }");
        script.AppendLine("  $startArgs = @{ FilePath = $targetExe; WindowStyle = 'Hidden'; PassThru = $true }");
        script.AppendLine("  if ($launchArgs) { $startArgs['ArgumentList'] = $launchArgs }");
        script.AppendLine("  $new = Start-Process @startArgs");
        script.AppendLine("  $started = [DateTimeOffset]::UtcNow");
        script.AppendLine("  $verified = $false");
        script.AppendLine("  Touch-UpdateLock");
        script.AppendLine("  for ($i = 0; $i -lt 90; $i++) {");
        script.AppendLine("    Touch-UpdateLock");
        script.AppendLine("    Start-Sleep -Seconds 1");
        script.AppendLine("    $new.Refresh()");
        script.AppendLine("    if ($new.HasExited) { break }");
        script.AppendLine("    if (Test-Path -LiteralPath $heartbeat) {");
        script.AppendLine("      try {");
        script.AppendLine("        $h = Get-Content -LiteralPath $heartbeat -Raw | ConvertFrom-Json");
        script.AppendLine("        $at = [DateTimeOffset]$h.At");
        script.AppendLine("        $ack = if ($h.LastServerAckAt) { [DateTimeOffset]$h.LastServerAckAt } else { $null }");
        script.AppendLine("        if ($at -gt $started.AddSeconds(-2) -and $ack -and $ack -gt $started.AddSeconds(-2)) { $verified = $true; break }");
        script.AppendLine("      } catch { }");
        script.AppendLine("    }");
        script.AppendLine("  }");
        script.AppendLine("  if (-not $verified) { throw 'The updated Agent did not produce a fresh server-acknowledged heartbeat.' }");
        script.AppendLine("  if (Test-Path -LiteralPath $backupExe) { Remove-Item -LiteralPath $backupExe -Force }");
        script.AppendLine("  if ($pin.Length -eq 64) { Set-Content -LiteralPath (Join-Path $targetDir 'agent-pin.txt') -Value $pin -Encoding ASCII }");
        script.AppendLine("  $updated = $true");
        script.AppendLine("} catch {");
        script.AppendLine("  $failure = $_");
        script.AppendLine("  Touch-UpdateLock");
        script.AppendLine("  try {");
        script.AppendLine("    Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($targetExe)) -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $targetExe } | Stop-Process -Force -ErrorAction SilentlyContinue");
        script.AppendLine("    if (Test-Path -LiteralPath $targetExe) { Remove-Item -LiteralPath $targetExe -Force }");
        script.AppendLine("    if (Test-Path -LiteralPath $backupExe) { Move-Item -LiteralPath $backupExe -Destination $targetExe -Force }");
        script.AppendLine("    if (Test-Path -LiteralPath $targetExe) { $restoreArgs = @{ FilePath = $targetExe; WindowStyle = 'Hidden' }; if ($launchArgs) { $restoreArgs['ArgumentList'] = $launchArgs }; Start-Process @restoreArgs }");
        script.AppendLine("  } catch { }");
        script.AppendLine("  Write-Output $failure");
        script.AppendLine("} finally {");
        script.AppendLine("  Enable-Supervision");
        // Run recovery before deleting its script; the recovery script removes itself.
        script.AppendLine("  if (-not $updated -and $recoveryScript -and (Test-Path -LiteralPath $recoveryScript)) { & powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File $recoveryScript -Force }");
        script.AppendLine("  if ($recoveryState) { Remove-Item -LiteralPath $recoveryState -Force -ErrorAction SilentlyContinue }");
        script.AppendLine("  if ($recoveryScript) { Remove-Item -LiteralPath $recoveryScript -Force -ErrorAction SilentlyContinue }");
        script.AppendLine("  & schtasks.exe /Delete /F /TN 'LeoAccessHostUpdateRecovery' *> $null");
        script.AppendLine("  & schtasks.exe /Delete /F /TN 'LeoAccessHostUpdate' *> $null");
        script.AppendLine("  if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue }");
        script.AppendLine("  Remove-Item -LiteralPath $updateLock -Force -ErrorAction SilentlyContinue");
        script.AppendLine("  Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue");
        script.AppendLine("}");
        script.AppendLine("if ($updated) { exit 0 } else { exit 1 }");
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
        // $null (not an empty array) so Start-Process is never given an empty
        // -ArgumentList, which PowerShell rejects.
        var launchArgs = safeServerUrl is null
            ? "$null"
            : $"@('--server', '{PowerShellEscape(safeServerUrl)}')";

        var script = new StringBuilder();
        // -Force is used by the updater's own finally block, where the updater task
        // is still "Running" and would otherwise skip recovery.
        script.AppendLine("param([switch]$Force)");
        script.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        script.AppendLine($"$targetExe = '{PowerShellEscape(targetExe)}'");
        script.AppendLine($"$backupExe = '{PowerShellEscape(backupExe)}'");
        script.AppendLine($"$launchArgs = {launchArgs}");
        script.AppendLine("$taskNames = @('Zaccess Agent Watchdog', 'LeoAccess Host Agent Watchdog', 'LeoAccessInteractiveAgent', 'LeoAccess Host Recovery Watchdog')");
        script.AppendLine("function Enable-Supervision {");
        script.AppendLine("  foreach ($name in $taskNames) { & schtasks.exe /Change /TN $name /ENABLE *> $null }");
        script.AppendLine("  & schtasks.exe /Run /TN 'Zaccess Agent Watchdog' *> $null");
        script.AppendLine("}");
        script.AppendLine("if (-not $Force) {");
        // Never race a still-running updater: it owns the swap and heartbeat check.
        script.AppendLine("  try { $q = & schtasks.exe /Query /TN 'LeoAccessHostUpdate' /FO LIST 2>$null; if ($q -match 'Running') { exit 0 } } catch { }");
        script.AppendLine("  $updateLock = Join-Path $env:LOCALAPPDATA 'LeoAccess\\host-update.lock'");
        script.AppendLine("  if (Test-Path -LiteralPath $updateLock) { try { $age = ((Get-Date).ToUniversalTime() - ([DateTimeOffset](Get-Content -LiteralPath $updateLock -Raw)).ToUniversalTime()).TotalSeconds; if ($age -ge 0 -and $age -lt 240) { exit 0 } } catch { } }");
        script.AppendLine("}");
        script.AppendLine("$process = Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($targetExe)) -ErrorAction SilentlyContinue | Where-Object { try { $_.Path -eq $targetExe } catch { $false } }");
        script.AppendLine("if (-not $process) {");
        script.AppendLine("  if (Test-Path -LiteralPath $backupExe) {");
        script.AppendLine("    if (Test-Path -LiteralPath $targetExe) { Remove-Item -LiteralPath $targetExe -Force }");
        script.AppendLine("    Move-Item -LiteralPath $backupExe -Destination $targetExe -Force");
        script.AppendLine("  }");
        script.AppendLine("  if (Test-Path -LiteralPath $targetExe) { $restoreArgs = @{ FilePath = $targetExe; WindowStyle = 'Hidden' }; if ($launchArgs) { $restoreArgs['ArgumentList'] = $launchArgs }; Start-Process @restoreArgs }");
        script.AppendLine("}");
        script.AppendLine("Enable-Supervision");
        script.AppendLine("& schtasks.exe /Delete /F /TN 'LeoAccessHostUpdateRecovery' *> $null");
        script.AppendLine("Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue");
        script.AppendLine("exit 0");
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

            // The task command points at this fixed script path, so an existing
            // registration needs no replacement. Replacing a task while its previous
            // instance is running can fail and would abort an otherwise healthy update.
            if (ScheduledTaskRegistration.Exists(RecoveryTaskName))
            {
                ScheduledTaskRegistration.Enable(RecoveryTaskName);
                return true;
            }

            var arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"";
            var created = ScheduledTaskRegistration.CreateOrUpdate(
                RecoveryTaskName,
                new ScheduledTaskDefinition(
                    "Restores the Zaccess Host Agent if an update leaves it missing, hung or offline.",
                    "powershell.exe",
                    arguments,
                    root,
                    LogonTrigger: true,
                    MinuteTrigger: true,
                    OneShotStartAt: null,
                    ExecutionTimeLimit: TimeSpan.Zero,
                    RunAsSystem: false,
                    HighestAvailable: IsProcessElevated()));
            return created && ScheduledTaskRegistration.Exists(RecoveryTaskName);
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
        var launchArgs = safeServerUrl.Length == 0
            ? "$null"
            : $"@('--server', '{PowerShellEscape(safeServerUrl)}')";
        var heartbeat = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LeoAccess",
            "agent-heartbeat.json");
        return $$"""
$ErrorActionPreference = 'SilentlyContinue'
$target = '{{PowerShellEscape(target)}}'
$statePath = '{{PowerShellEscape(Path.GetFullPath(statePath))}}'
$heartbeat = '{{PowerShellEscape(heartbeat)}}'
$updateLock = Join-Path $env:LOCALAPPDATA 'LeoAccess\host-update.lock'
$launchArgs = {{launchArgs}}
$taskNames = @('Zaccess Agent Watchdog', 'LeoAccess Host Agent Watchdog', 'LeoAccessInteractiveAgent', 'LeoAccess Host Recovery Watchdog')
function Enable-Supervision {
  foreach ($name in $taskNames) { & schtasks.exe /Change /TN $name /ENABLE *> $null }
  & schtasks.exe /Run /TN 'Zaccess Agent Watchdog' *> $null
}
function Get-TargetProcesses {
  Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($target)) -ErrorAction SilentlyContinue |
    Where-Object { try { $_.Path -eq $target } catch { $false } }
}
Enable-Supervision

$started = $null
$backup = $null
if (Test-Path -LiteralPath $statePath) {
  try {
    $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
    if ($state.StartedUtc) { $started = [DateTimeOffset]$state.StartedUtc }
    if ($state.BackupExe) { $backup = [string]$state.BackupExe }
  } catch { }
}
function Test-UpdateRunning {
  try {
    $query = & schtasks.exe /Query /TN 'LeoAccessHostUpdate' /FO LIST 2>$null
    return [bool]($query -match 'Running')
  } catch { return $false }
}
# A live updater task owns the swap; never restore the backup underneath it.
if (Test-UpdateRunning) { exit 0 }
# The updater refreshes this lock while it copies/verifies. Fallback updaters have
# no scheduled task, so the lock is their only protection.
if (Test-Path -LiteralPath $updateLock) {
  try {
    $lockAge = ((Get-Date).ToUniversalTime() - ([DateTimeOffset](Get-Content -LiteralPath $updateLock -Raw)).ToUniversalTime()).TotalSeconds
    if ($lockAge -ge 0 -and $lockAge -lt 240) { exit 0 }
  } catch { }
}
# No lock and no task: bounded state-file grace period.
if ($started -and ((Get-Date).ToUniversalTime() - $started.ToUniversalTime()).TotalSeconds -lt 300) {
  exit 0
}

$processes = @(Get-TargetProcesses)
$heartbeatFresh = $false
if (Test-Path -LiteralPath $heartbeat) {
  try {
    $h = Get-Content -LiteralPath $heartbeat -Raw | ConvertFrom-Json
    if ($h.At) {
      $age = ((Get-Date).ToUniversalTime() - ([DateTimeOffset]$h.At).ToUniversalTime()).TotalSeconds
      $heartbeatFresh = $age -ge 0 -and $age -lt 180
    }
  } catch { }
}
if ($processes.Count -gt 0 -and $heartbeatFresh) { exit 0 }

foreach ($process in $processes) {
  try { Stop-Process -Id $process.Id -Force } catch { }
}
Start-Sleep -Seconds 1

if (-not $backup) {
  $parent = Split-Path -Parent $target
  $leaf = Split-Path -Leaf $target
  $candidate = Get-ChildItem -LiteralPath $parent -Filter ($leaf + '.backup-*') -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
  if ($candidate) { $backup = $candidate.FullName }
}

if ($backup -and (Test-Path -LiteralPath $backup)) {
  if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Force }
  Move-Item -LiteralPath $backup -Destination $target -Force
}

if (Test-Path -LiteralPath $target) {
  $startArgs = @{ FilePath = $target; WindowStyle = 'Hidden' }
  if ($launchArgs) { $startArgs['ArgumentList'] = $launchArgs }
  Start-Process @startArgs
}
Remove-Item -LiteralPath $statePath -Force -ErrorAction SilentlyContinue
exit 0
""";
    }

    private static string PowerShellEscape(string value) => value.Replace("'", "''");

    /// <summary>
    /// Task Scheduler denies non-elevated callers a HighestAvailable principal
    /// ("Access is denied"). The updater runs as the interactive user, so only ask for
    /// highest privileges when the process already has them.
    /// </summary>
    private static bool IsProcessElevated()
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

    public static void Launch(
        string payloadDirectory,
        string stagingRoot,
        string targetProgramDirectory,
        string executableName,
        int processId,
        string? serverUrl = null,
        string? packageSha256 = null)
    {
        var scriptPath = Path.Combine(Path.GetTempPath(), $"LeoAccess-HostUpdate-{Guid.NewGuid():N}.ps1");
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
            recoveryScriptPath = Path.Combine(Path.GetTempPath(), $"LeoAccess-HostUpdateRecovery-{Guid.NewGuid():N}.ps1");
            var recoveryContent = BuildRecoveryScript(
                normalizedTargetDir,
                executableName,
                backupExe,
                serverUrl);
            File.WriteAllText(
                recoveryScriptPath,
                recoveryContent,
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

        // UTF-8 without BOM keeps non-ASCII profile paths intact for PowerShell.
        File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // Run the swap outside the Agent's process tree. The script ends the
        // watchdog task, and the running Agent is often a child of that task; a
        // plain powershell child would be killed with the task before it can swap
        // the executable. Task Scheduler owns the updater independently.
        if (TryLaunchScheduledUpdater(scriptPath))
            return;

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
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
            return ScheduledTaskRegistration.CreateOrUpdate(
                taskName,
                new ScheduledTaskDefinition(
                    "One-shot recovery for a stalled Zaccess Host update.",
                    "powershell.exe",
                    $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{recoveryScriptPath}\"",
                    Path.GetDirectoryName(recoveryScriptPath),
                    LogonTrigger: false,
                    MinuteTrigger: false,
                    OneShotStartAt: DateTimeOffset.Now.AddMinutes(5),
                    ExecutionTimeLimit: TimeSpan.FromMinutes(15),
                    RunAsSystem: false,
                    HighestAvailable: IsProcessElevated()));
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
            var created = ScheduledTaskRegistration.CreateOrUpdate(
                taskName,
                new ScheduledTaskDefinition(
                    "Swaps a staged Zaccess Host Agent package and verifies its heartbeat.",
                    "powershell.exe",
                    $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                    Path.GetDirectoryName(scriptPath),
                    LogonTrigger: false,
                    MinuteTrigger: false,
                    OneShotStartAt: DateTimeOffset.Now.AddSeconds(5),
                    ExecutionTimeLimit: TimeSpan.FromMinutes(15),
                    RunAsSystem: false,
                    HighestAvailable: IsProcessElevated()));
            if (!created)
                return false;

            return ScheduledTaskRegistration.Run(taskName);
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
