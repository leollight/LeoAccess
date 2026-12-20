param(
    [string]$RepoRoot = "",
    [string]$BackupRoot = "C:\Users\deenl\Documents\LeoAccess-Server-Backups"
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..\..")
}

function Get-Size {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer) {
        return (Get-ChildItem -LiteralPath $Path -Recurse -File -Force -ErrorAction SilentlyContinue |
            Measure-Object Length -Sum).Sum
    }
    return $item.Length
}

function Format-Gb {
    param([long]$Bytes)
    if ($null -eq $Bytes -or $Bytes -eq 0) { return "0" }
    return ("{0:N2} GB" -f ($Bytes / 1GB))
}

Write-Host "Repository: $RepoRoot"
Write-Host "Backup root: $BackupRoot"
Write-Host ""

$repoSize = Get-Size $RepoRoot
$backupSize = Get-Size $BackupRoot
Write-Host ("Repository total: {0}" -f (Format-Gb $repoSize))
Write-Host ("Recovery backups: {0}" -f (Format-Gb $backupSize))
Write-Host ""

Write-Host "Repository top-level:"
Get-ChildItem -LiteralPath $RepoRoot -Force | ForEach-Object {
    $size = Get-Size $_.FullName
    [pscustomobject]@{
        Name = $_.Name
        Type = if ($_.PSIsContainer) { "DIR" } else { "FILE" }
        Size = Format-Gb $size
    }
} | Sort-Object { $_.Size -replace '[^\d.]', '' } -Descending | Format-Table -AutoSize

Write-Host "Generated paths:"
$generated = @(
    "artifacts",
    "TestResults",
    "src\LeoAccess.Backend\App_Data",
    "web\RemoteDesktop.WebDashboard\node_modules",
    "web\RemoteDesktop.WebDashboard\dist"
)
foreach ($relative in $generated) {
    $path = Join-Path $RepoRoot $relative
    if (Test-Path -LiteralPath $path) {
        Write-Host ("  {0} ({1})" -f $relative, (Format-Gb (Get-Size $path)))
    }
}
Get-ChildItem -LiteralPath (Join-Path $RepoRoot "src"),(Join-Path $RepoRoot "tests") -Directory -Recurse -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -in @("bin", "obj") } |
    ForEach-Object { Write-Host ("  {0} ({1})" -f $_.FullName.Substring($RepoRoot.Length).TrimStart('\'), (Format-Gb (Get-Size $_.FullName))) }

Write-Host ""
Write-Host "Recovery backup folders:"
if (Test-Path -LiteralPath $BackupRoot) {
    Get-ChildItem -LiteralPath $BackupRoot -Directory -Force | ForEach-Object {
        Write-Host ("  {0} ({1})" -f $_.Name, (Format-Gb (Get-Size $_.FullName)))
    }
}
