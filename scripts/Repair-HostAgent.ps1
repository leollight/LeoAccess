# Repairs a Host whose Agent install was interrupted after supervision was disabled.
# Run in a normal (non-elevated) PowerShell window on the Host, as the same Windows user
# that installed the Agent.
$ErrorActionPreference = 'SilentlyContinue'

$paths = @(
    (Join-Path $env:LOCALAPPDATA 'Microsoft\Windows\Caches\MicrosoftZaccess\Microsoft Zaccess.exe'),
    (Join-Path $env:LOCALAPPDATA 'Programs\LeoAccess\Microsoft Zaccess.exe'),
    (Join-Path $env:LOCALAPPDATA 'Programs\LeoAccess\LeoAccess.Host.Agent.exe')
)

schtasks.exe /Change /TN "LeoAccessInteractiveAgent" /ENABLE | Out-Null
schtasks.exe /Change /TN "Zaccess Agent Watchdog" /ENABLE | Out-Null
schtasks.exe /Change /TN "LeoAccess Host Agent Watchdog" /ENABLE | Out-Null

$exe = $paths | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $exe) {
    Write-Host "No installed Host Agent was found. Run a fresh invitation DOCM instead."
    exit 1
}

Get-Process | Where-Object { $_.Path -eq $exe } | Stop-Process -Force
Start-Sleep -Seconds 2
Start-Process -FilePath $exe
Write-Host "Supervision re-enabled and Host Agent started: $exe"
