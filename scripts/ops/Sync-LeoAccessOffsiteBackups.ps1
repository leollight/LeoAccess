#Requires -Version 5.1
<#
.SYNOPSIS
Pulls the latest restore-verified encrypted Leo Access database backup from the
VPS to this PC, verifies its SHA-256, and applies the retention policy locally.

.DESCRIPTION
Dry-run by default. Use -Apply to download and prune. Use -RegisterTask to
register a daily and at-logon task for the current user.

The VPS backup status file must report status=success and restoreVerified=true.
The encrypted dump and checksum are read through the existing SSH key.
#>
[CmdletBinding()]
param(
    [string]$RemoteHost = 'ubuntu@leoaccess-vps.example.com',
    [string]$KeyPath = "$env:USERPROFILE\.ssh\oracle-remotedesktop.key",
    [string]$RemoteStatusPath = '/var/backups/leoaccess/postgres/backup-status.json',
    [string]$Destination = 'C:\Users\deenl\Documents\LeoAccess-Server-Backups\Automated',
    [int]$DailyDays = 3,
    [int]$WeeklyDays = 14,
    [int]$MonthlyMonths = 2,
    [switch]$Apply,
    [switch]$RegisterTask,
    [string]$TaskName = 'LeoAccess Offsite Backup Sync',
    [string]$TaskTime = '10:30'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

function Invoke-RemoteText {
    param([Parameter(Mandatory)][string]$Command)

    $output = & ssh -i $KeyPath -o BatchMode=yes -o IdentitiesOnly=yes -o ConnectTimeout=15 $RemoteHost $Command 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "SSH command failed ($LASTEXITCODE): $Command`n$($output -join "`n")"
    }
    return ($output -join "`n")
}

function Get-TimestampFromName {
    param([Parameter(Mandatory)][string]$Name)

    if ($Name -match '-(\d{8}T\d{6}Z)\.dump\.enc$') {
        return [DateTime]::ParseExact(
            $Matches[1],
            'yyyyMMddTHHmmssZ',
            [System.Globalization.CultureInfo]::InvariantCulture,
            [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal)
    }
    return $null
}

function Get-IsoWeekKey {
    param([Parameter(Mandatory)][datetime]$Date)

    $calendar = [System.Globalization.CultureInfo]::InvariantCulture.Calendar
    $week = $calendar.GetWeekOfYear(
        $Date,
        [System.Globalization.CalendarWeekRule]::FirstFourDayWeek,
        [DayOfWeek]::Monday)
    $year = $Date.Year
    if ($week -eq 53 -and $Date.Month -eq 1) { $year-- }
    elseif ($week -eq 1 -and $Date.Month -eq 12) { $year++ }
    return "$year-$week"
}

function Read-ExistingStatus {
    $statusPath = Join-Path $Destination 'offsite-status.json'
    if (-not (Test-Path -LiteralPath $statusPath)) {
        return $null
    }

    try {
        $raw = Get-Content -LiteralPath $statusPath -Raw -ErrorAction Stop
        if ([string]::IsNullOrWhiteSpace($raw)) {
            return $null
        }
        return $raw | ConvertFrom-Json
    }
    catch {
        Write-Warning "Could not read existing offsite status: $($_.Exception.Message)"
        return $null
    }
}

function Get-StatusValue {
    param($Object, [string]$Name)

    if ($null -eq $Object) {
        return $null
    }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) {
        return $null
    }
    return $property.Value
}

function Get-LastSuccessStatus {
    param($Existing)

    $lastSuccess = Get-StatusValue -Object $Existing -Name 'lastSuccess'
    if ($null -ne $lastSuccess -and
        -not [string]::IsNullOrWhiteSpace([string](Get-StatusValue -Object $lastSuccess -Name 'syncedAtUtc'))) {
        return $lastSuccess
    }

    if ((Get-StatusValue -Object $Existing -Name 'status') -eq 'success') {
        return [pscustomobject]@{
            syncedAtUtc = (Get-StatusValue -Object $Existing -Name 'syncedAtUtc')
            remoteHost = (Get-StatusValue -Object $Existing -Name 'remoteHost')
            remoteFile = (Get-StatusValue -Object $Existing -Name 'remoteFile')
            localFile = (Get-StatusValue -Object $Existing -Name 'localFile')
            sha256 = (Get-StatusValue -Object $Existing -Name 'sha256')
            verified = (Get-StatusValue -Object $Existing -Name 'verified')
            message = (Get-StatusValue -Object $Existing -Name 'message')
            destination = (Get-StatusValue -Object $Existing -Name 'destination')
        }
    }

    return $null
}

function Write-StatusPayload {
    param([Parameter(Mandatory)]$Payload)

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    $Payload | ConvertTo-Json -Depth 8 |
        Set-Content -Path (Join-Path $Destination 'offsite-status.json') -Encoding UTF8
}

function Write-OffsiteStatus {
    param(
        [string]$Message,
        [string]$RemoteFile,
        [string]$LocalFile,
        [string]$Sha256
    )

    $existing = Read-ExistingStatus
    $lastFailure = Get-StatusValue -Object $existing -Name 'lastFailure'
    $now = [DateTime]::UtcNow.ToString('o')
    $successDetails = [pscustomobject]@{
        syncedAtUtc = $now
        remoteHost = $RemoteHost
        remoteFile = $RemoteFile
        localFile = $LocalFile
        sha256 = $Sha256
        verified = $true
        message = $Message
        destination = $Destination
    }

    $payload = [pscustomobject]@{
        status = 'success'
        message = $Message
        syncedAtUtc = $now
        attemptedAtUtc = $now
        remoteHost = $RemoteHost
        remoteFile = $RemoteFile
        localFile = $LocalFile
        sha256 = $Sha256
        verified = $true
        destination = $Destination
        lastSuccess = $successDetails
        lastFailure = $lastFailure
    }
    Write-StatusPayload -Payload $payload
}

function Write-OffsiteFailureStatus {
    param([Parameter(Mandatory)][string]$Message)

    $existing = Read-ExistingStatus
    $lastSuccess = Get-LastSuccessStatus -Existing $existing
    $now = [DateTime]::UtcNow.ToString('o')
    $syncedAtUtc = $null
    $remoteHost = $RemoteHost
    $remoteFile = $null
    $localFile = $null
    $sha256 = $null
    $verified = $false

    if ($null -ne $lastSuccess) {
        $syncedAtUtc = Get-StatusValue -Object $lastSuccess -Name 'syncedAtUtc'
        $remoteHost = Get-StatusValue -Object $lastSuccess -Name 'remoteHost'
        $remoteFile = Get-StatusValue -Object $lastSuccess -Name 'remoteFile'
        $localFile = Get-StatusValue -Object $lastSuccess -Name 'localFile'
        $sha256 = Get-StatusValue -Object $lastSuccess -Name 'sha256'
        $verified = Get-StatusValue -Object $lastSuccess -Name 'verified'
    }

    $failureDetails = [pscustomobject]@{
        attemptedAtUtc = $now
        message = $Message
        remoteHost = $RemoteHost
        remoteFile = $remoteFile
        localFile = $localFile
        sha256 = $sha256
    }

    $payload = [pscustomobject]@{
        status = 'failure'
        message = $Message
        attemptedAtUtc = $now
        syncedAtUtc = $syncedAtUtc
        remoteHost = $remoteHost
        remoteFile = $remoteFile
        localFile = $localFile
        sha256 = $sha256
        verified = $verified
        destination = $Destination
        lastSuccess = $lastSuccess
        lastFailure = $failureDetails
    }
    Write-StatusPayload -Payload $payload
}

try {
if (-not (Test-Path -LiteralPath $KeyPath)) {
    throw "SSH key not found: $KeyPath"
}
if (-not (Get-Command ssh -ErrorAction SilentlyContinue)) {
    throw 'OpenSSH ssh.exe was not found on PATH.'
}

Write-Host "Reading verified backup status from $RemoteHost ..."
$statusJson = Invoke-RemoteText -Command "cat '$RemoteStatusPath'"
$status = $statusJson | ConvertFrom-Json
if ($status.status -ne 'success' -or $status.restoreVerified -ne $true) {
    throw "Remote backup is not restore-verified: status=$($status.status), restoreVerified=$($status.restoreVerified), message=$($status.message)"
}

$remoteFile = [string]$status.lastValidBackup
if ([string]::IsNullOrWhiteSpace($remoteFile)) {
    $remoteFile = [string]$status.backupFile
}
if ([string]::IsNullOrWhiteSpace($remoteFile)) {
    throw 'Remote status does not name a last valid backup file.'
}
$remoteFile = $remoteFile.Replace('\', '/')
if ($remoteFile -notmatch '^/var/backups/leoaccess/postgres/[^/]+\.dump\.enc$') {
    throw "Unexpected remote backup path: $remoteFile"
}

$remoteShaFile = "$remoteFile.sha256"
$localFile = Join-Path $Destination (Split-Path $remoteFile -Leaf)
$localShaFile = "$localFile.sha256"

Write-Host "Remote verified backup: $remoteFile"
Write-Host "Local destination:      $localFile"

if (-not $Apply) {
    Write-Host 'DRY-RUN: pass -Apply to download and verify the backup.'
    return
}

New-Item -ItemType Directory -Path $Destination -Force | Out-Null

$needsDownload = $true
if (Test-Path -LiteralPath $localFile) {
    $existingHash = (Get-FileHash -LiteralPath $localFile -Algorithm SHA256).Hash
    if ($existingHash -eq ([string]$status.sha256).ToUpperInvariant()) {
        $needsDownload = $false
        Write-Host 'Local copy already matches the remote hash; skipping download.'
    }
}

if ($needsDownload) {
    Write-Host 'Downloading encrypted backup through sudo base64 ...'
    $encoded = Invoke-RemoteText -Command "sudo -n base64 -w0 '$remoteFile'"
    $bytes = [Convert]::FromBase64String(($encoded -replace '\s', ''))
    [System.IO.File]::WriteAllBytes($localFile, $bytes)

    $remoteShaText = Invoke-RemoteText -Command "sudo -n cat '$remoteShaFile'"
    Set-Content -LiteralPath $localShaFile -Value $remoteShaText -Encoding ASCII
}

$localHash = (Get-FileHash -LiteralPath $localFile -Algorithm SHA256).Hash
$expectedHash = ([string]$status.sha256).ToUpperInvariant()
if ($localHash -ne $expectedHash) {
    throw "SHA-256 mismatch: local=$localHash expected=$expectedHash"
}

$shaLine = (Get-Content -LiteralPath $localShaFile -ErrorAction SilentlyContinue | Select-Object -First 1)
if ($shaLine -and ($shaLine -notmatch "^$localHash\s+")) {
    throw "Checksum file does not match the downloaded backup: $shaLine"
}

Write-Host "SHA-256 verified: $localHash"
Write-OffsiteStatus -Message 'Verified offsite copy stored on this PC.' `
    -RemoteFile $remoteFile -LocalFile $localFile -Sha256 $localHash

# Local retention: keep the union of daily, weekly, monthly, newest and last valid.
$files = @(Get-ChildItem -LiteralPath $Destination -File -Filter '*.dump.enc' |
    ForEach-Object {
        $stamp = Get-TimestampFromName -Name $_.Name
        if ($null -ne $stamp) {
            [pscustomobject]@{ File = $_; Stamp = $stamp }
        }
    } |
    Sort-Object Stamp -Descending)

if ($files.Count -gt 0) {
    $keep = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    [void]$keep.Add($files[0].File.FullName)
    [void]$keep.Add($localFile)

    $now = [DateTime]::UtcNow
    $dailyCutoff = $now.AddDays(-$DailyDays)
    $weeklyCutoff = $now.AddDays(-$WeeklyDays)
    $monthlyKeys = @()
    for ($offset = 0; $offset -lt $MonthlyMonths; $offset++) {
        $month = $now.AddMonths(-$offset)
        $monthlyKeys += ('{0:D4}-{1:D2}' -f $month.Year, $month.Month)
    }

    $weeklySeen = [System.Collections.Generic.HashSet[string]]::new()
    $monthlySeen = [System.Collections.Generic.HashSet[string]]::new()

    foreach ($item in $files) {
        if ($item.Stamp -ge $dailyCutoff) {
            [void]$keep.Add($item.File.FullName)
        }

        $weekKey = Get-IsoWeekKey -Date $item.Stamp
        if ($item.Stamp -ge $weeklyCutoff -and $weeklySeen.Add($weekKey)) {
            [void]$keep.Add($item.File.FullName)
        }

        $monthKey = '{0:D4}-{1:D2}' -f $item.Stamp.Year, $item.Stamp.Month
        if ($monthlyKeys -contains $monthKey -and $monthlySeen.Add($monthKey)) {
            [void]$keep.Add($item.File.FullName)
        }
    }

    foreach ($item in $files) {
        if ($keep.Contains($item.File.FullName)) {
            Write-Host "KEEP   $($item.File.Name)"
            continue
        }

        $shaPath = "$($item.File.FullName).sha256"
        Write-Host "DELETE $($item.File.Name)"
        Remove-Item -LiteralPath $item.File.FullName -Force
        Remove-Item -LiteralPath $shaPath -Force -ErrorAction SilentlyContinue
    }
}

if ($RegisterTask) {
    $taskCommand = 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"' +
        $PSCommandPath.Replace('"', '\"') + '\" -Apply'
    & schtasks.exe /Create /TN $TaskName /TR $taskCommand /SC DAILY /ST $TaskTime /F | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Could not register the daily task '$TaskName' (exit $LASTEXITCODE)."
    }

    # Laptops on battery would otherwise queue the daily pull indefinitely.
    $task = Get-ScheduledTask -TaskName $TaskName
    $task.Settings.DisallowStartIfOnBatteries = $false
    $task.Settings.StopIfGoingOnBatteries = $false
    $task.Settings.StartWhenAvailable = $true
    Set-ScheduledTask -TaskName $TaskName -Settings $task.Settings | Out-Null

    $startup = [Environment]::GetFolderPath('Startup')
    $shortcutPath = Join-Path $startup 'LeoAccess Offsite Backup Sync.lnk'
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = 'powershell.exe'
    $shortcut.Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$PSCommandPath`" -Apply"
    $shortcut.WorkingDirectory = Split-Path -Parent $PSCommandPath
    $shortcut.Description = 'Pull and verify the latest Leo Access encrypted backup from the VPS.'
    $shortcut.Save()

    Write-Host "Registered scheduled task '$TaskName' (daily $TaskTime) and startup shortcut '$shortcutPath'."
}

Write-Host 'Offsite sync complete.'
}
catch {
    if ($Apply) {
        try {
            Write-OffsiteFailureStatus -Message $_.Exception.Message
        }
        catch {
            Write-Warning "Could not record offsite failure status: $($_.Exception.Message)"
        }
    }
    throw
}
