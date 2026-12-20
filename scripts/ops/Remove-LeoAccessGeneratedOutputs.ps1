param(
    [string]$RepoRoot = "",
    [switch]$Apply
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..\..")
}
$RepoRoot = (Resolve-Path -LiteralPath $RepoRoot).Path

$targets = New-Object System.Collections.Generic.List[string]
foreach ($relative in @(
    "artifacts",
    "TestResults",
    "src\LeoAccess.Backend\App_Data",
    "web\RemoteDesktop.WebDashboard\node_modules",
    "web\RemoteDesktop.WebDashboard\dist",
    "LeoAccess-Stage2G1.5-Windows-Distribution.zip",
    "LeoAccessHost-Setup.exe"
)) {
    $targets.Add((Join-Path $RepoRoot $relative))
}

foreach ($root in @((Join-Path $RepoRoot "src"), (Join-Path $RepoRoot "tests"))) {
    if (Test-Path -LiteralPath $root) {
        Get-ChildItem -LiteralPath $root -Directory -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -in @("bin", "obj", "TestResults") } |
            ForEach-Object { $targets.Add($_.FullName) }
    }
}

$existing = $targets | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -Unique
if ($existing.Count -eq 0) {
    Write-Host "No generated outputs found."
    return
}

Write-Host "Generated outputs selected:"
foreach ($path in $existing) {
    $item = Get-Item -LiteralPath $path -Force
    $size = if ($item.PSIsContainer) {
        (Get-ChildItem -LiteralPath $path -Recurse -File -Force -ErrorAction SilentlyContinue |
            Measure-Object Length -Sum).Sum
    } else { $item.Length }
    Write-Host ("  {0} ({1:N2} MB)" -f $path, ($size / 1MB))
}

if (-not $Apply) {
    Write-Host ""
    Write-Host "Dry run only. Re-run with -Apply to remove these generated paths."
    return
}

foreach ($path in $existing) {
    $full = [System.IO.Path]::GetFullPath($path)
    if ($full -eq $RepoRoot -or $full -notlike "$RepoRoot\*") {
        throw "Refusing to remove path outside repository: $full"
    }
    if ($full -match '\\\.git(\\|$)') {
        throw "Refusing to remove .git path: $full"
    }
}

foreach ($path in $existing) {
    Write-Host "Removing $path"
    Remove-Item -LiteralPath $path -Recurse -Force
}

Write-Host "Generated output cleanup complete."
