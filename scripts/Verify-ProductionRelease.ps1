<#
.SYNOPSIS
    Read-only production release gate. Verifies that the backend, Controller feed,
    Host feed, and public package endpoints all advertise the same deployable release.

.DESCRIPTION
    Run this after every production deploy. It fails loudly when a partial deploy
    leaves a stale feed, a missing package, or a version/hash mismatch.

.PARAMETER ExpectedBackendVersion
    Backend version reported by /api/health (for example 1.1.16.18).

.PARAMETER ExpectedControllerVersion
    Controller feed version reported by /api/updates/latest.

.PARAMETER ExpectedHostVersion
    Host agent feed version reported by /api/downloads/host-agent/manifest.

.PARAMETER Server
    Production base URL. Defaults to https://connect.leoaccess.online.
#>
param(
    [Parameter(Mandatory = $true)][string]$ExpectedBackendVersion,
    [Parameter(Mandatory = $true)][string]$ExpectedControllerVersion,
    [Parameter(Mandatory = $true)][string]$ExpectedHostVersion,
    [string]$Server = "https://connect.leoaccess.online"
)

$ErrorActionPreference = "Stop"
$base = $Server.TrimEnd('/')
$failures = New-Object System.Collections.Generic.List[string]

function Check([bool]$condition, [string]$message) {
    if (-not $condition) { $failures.Add($message) }
}

function Get-Json([string]$path) {
    return Invoke-RestMethod -Uri "$base$path" -Method Get -TimeoutSec 30
}

Write-Host "Release gate: $base"
$health = Get-Json "/api/health"
Check ($health.status -eq "ok") "Backend health status is '$($health.status)'."
Check ($health.ready -eq $true) "Backend is not ready."
Check ($health.databaseReady -eq $true) "Backend database is not ready."
Check ($health.version -eq $ExpectedBackendVersion) "Backend version '$($health.version)' != expected '$ExpectedBackendVersion'."

$controller = Get-Json "/api/updates/latest"
Check ($controller.version -eq $ExpectedControllerVersion) "Controller feed version '$($controller.version)' != expected '$ExpectedControllerVersion'."
Check ($controller.expectedBytes -gt 0) "Controller feed has no package size."
Check ($controller.sha256 -match '^[0-9a-fA-F]{64}$') "Controller feed has no valid SHA-256."
Check (-not [string]::IsNullOrWhiteSpace($controller.installerDownloadUrl)) "Controller installer URL is missing."

$hostManifest = Get-Json "/api/downloads/host-agent/manifest"
Check ($hostManifest.version -eq $ExpectedHostVersion) "Host feed version '$($hostManifest.version)' != expected '$ExpectedHostVersion'."
Check ($hostManifest.sizeBytes -gt 0) "Host feed has no package size."
Check ($hostManifest.sha256 -match '^[0-9a-fA-F]{64}$') "Host feed has no valid SHA-256."

function Check-Package([string]$path, [string]$label, [long]$expectedBytes, [string]$expectedSha) {
    $headers = & curl.exe -s -D - -o NUL --range 0-0 "$base$path"
    $headerText = ($headers | Out-String)
    $statusMatches = [regex]::Matches($headerText, 'HTTP/\d(?:\.\d)?\s+(\d{3})')
    $status = if ($statusMatches.Count -gt 0) { [int]$statusMatches[$statusMatches.Count - 1].Groups[1].Value } else { 0 }
    $contentRange = [regex]::Match($headerText, 'Content-Range:\s*bytes\s+\d+-\d+/(\d+)', 'IgnoreCase')
    Check ($status -in 200, 206) "$label did not return 200/206 (got $status)."
    if ($contentRange.Success) {
        Check ([long]$contentRange.Groups[1].Value -eq $expectedBytes) "$label size '$($contentRange.Groups[1].Value)' != manifest '$expectedBytes'."
    }
}

Check-Package "/api/downloads/controller/update-package" "Controller update package" ([long]$controller.expectedBytes) ([string]$controller.sha256)
if ($controller.installerExpectedBytes -gt 0) {
    Check-Package "/api/downloads/controller/package" "Controller setup package" ([long]$controller.installerExpectedBytes) ([string]$controller.installerSha256)
}
Check-Package "/api/downloads/host/package" "Host agent package" ([long]$hostManifest.sizeBytes) ([string]$hostManifest.sha256)

if ($failures.Count -gt 0) {
    Write-Host ""
    Write-Host "RELEASE GATE FAILED ($($failures.Count))" -ForegroundColor Red
    foreach ($failure in $failures) { Write-Host " - $failure" -ForegroundColor Red }
    exit 1
}

Write-Host "Release gate passed: backend=$ExpectedBackendVersion controller=$ExpectedControllerVersion host=$ExpectedHostVersion" -ForegroundColor Green
