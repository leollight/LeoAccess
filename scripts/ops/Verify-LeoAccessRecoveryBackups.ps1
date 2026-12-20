param(
    [string]$BackupRoot = "C:\Users\deenl\Documents\LeoAccess-Server-Backups"
)

$ErrorActionPreference = "Stop"
$manifestPath = Join-Path $BackupRoot "SHA256SUMS.txt"
if (-not (Test-Path -LiteralPath $manifestPath)) {
    throw "Missing checksum manifest: $manifestPath"
}

$root = (Resolve-Path -LiteralPath $BackupRoot).Path
$checked = 0
$failed = 0
$missing = 0

foreach ($line in Get-Content -LiteralPath $manifestPath) {
    if ($line -notmatch '^([0-9a-fA-F]{64})\s+\*?(.+)$') { continue }
    $expected = $matches[1].ToLowerInvariant()
    $relative = $matches[2].Trim()
    $path = Join-Path $root $relative
    if (-not (Test-Path -LiteralPath $path)) {
        Write-Host "MISSING $relative"
        $missing++
        continue
    }

    $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $expected) {
        Write-Host "FAILED  $relative"
        $failed++
    } else {
        $checked++
    }
}

Write-Host ("Checked={0} Failed={1} Missing={2}" -f $checked, $failed, $missing)
if ($failed -gt 0 -or $missing -gt 0) {
    throw "Recovery backup verification failed."
}
