# Verifies the Controller branding split that is now a release invariant:
#   * app / Start Menu / taskbar / title-bar / installer icon = LA monogram
#   * header emblem beside the wordmark = large lion head
# Run this before every Controller package or release-manifest build.
param()

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$failures = [System.Collections.Generic.List[string]]::new()

function Assert-Hash {
    param(
        [string]$Path,
        [string]$Expected,
        [string]$Label
    )
    if (-not (Test-Path -LiteralPath $Path)) {
        $failures.Add("$Label is missing: $Path")
        return
    }
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $Expected.ToLowerInvariant()) {
        $failures.Add("$Label changed unexpectedly: $Path (expected $Expected, got $actual)")
    }
}

$master = Join-Path $repoRoot "brand-new\la-monogram-master.png"
$canonicalIco = Join-Path $repoRoot "src\LeoAccess.Controller\Assets\leo-access.ico"
$iconPng = Join-Path $repoRoot "src\LeoAccess.Controller\Assets\leo-access-icon-256.png"
$lionEmblem = Join-Path $repoRoot "src\LeoAccess.Controller\Assets\leo-access-emblem.png"

# The attached LA-monogram master and the generated canonical assets.
Assert-Hash $master "ac0d93343467181dcfe5656b7b26ac2023ca9743c037a7a60ad9760495c503e3" "LA-monogram master"
Assert-Hash $canonicalIco "bf85682709b96d088b37137e1e6218f6fedc7fbf561ccbbbBDDCE64D6928FD9B" "Controller LA-monogram ICO"
Assert-Hash $iconPng "ad7ca3bf376137b5857139f2c83b658891b78156ea13c556676b772623dfae71" "Controller LA-monogram 256 PNG"
Assert-Hash $lionEmblem "a46a21701c6ae8f22fd9ce03301a553badf1cb0c09f5c89ff8ede19a8be88858" "Header lion emblem"

$iconCopies = @(
    "brand-new\leo-access.ico",
    "src\LeoAccess.Controller.Installer\Assets\leo-access.ico",
    "src\LeoAccess.Backend\Assets\leo-access.ico",
    "src\LeoAccess.Backend\wwwroot\brand\leo-access.ico",
    "src\LeoAccess.Host.Agent\Assets\leo-access.ico",
    "src\LeoAccess.Host.Installer\Assets\leo-access.ico",
    "src\LeoAccess.Host.Service\Assets\leo-access.ico",
    "web\RemoteDesktop.WebDashboard\public\brand\leo-access.ico"
)
foreach ($relative in $iconCopies) {
    Assert-Hash (Join-Path $repoRoot $relative) "bf85682709b96d088b37137e1e6218f6fedc7fbf561ccbbbBDDCE64D6928FD9B" "LA-monogram icon copy ($relative)"
}

$headerXamlPath = Join-Path $repoRoot "src\LeoAccess.Controller\MainWindow.xaml"
if (-not (Test-Path -LiteralPath $headerXamlPath)) {
    $failures.Add("Controller MainWindow.xaml is missing.")
} else {
    $xaml = Get-Content -LiteralPath $headerXamlPath -Raw
    $start = $xaml.IndexOf('<Image x:Name="HeaderEmblemImage"', [StringComparison]::Ordinal)
    $end = if ($start -ge 0) { $xaml.IndexOf("/>", $start, [StringComparison]::Ordinal) } else { -1 }
    if ($start -lt 0 -or $end -lt 0) {
        $failures.Add("HeaderEmblemImage was not found in MainWindow.xaml.")
    } else {
        $header = $xaml.Substring($start, $end - $start)
        if ($header -notmatch 'Assets/leo-access-emblem\.png') {
            $failures.Add("Header emblem is no longer the lion artwork (leo-access-emblem.png).")
        }
        if ($header -notmatch 'Width="198"' -or $header -notmatch 'Height="108"') {
            $failures.Add("Header lion emblem is no longer the required large 198x108 size.")
        }
        if ($header -match 'leo-access-icon-256\.png') {
            $failures.Add("Header emblem still points at the LA-monogram app icon.")
        }
    }
}

$controllerProjectPath = Join-Path $repoRoot "src\LeoAccess.Controller\LeoAccess.Controller.csproj"
if (Test-Path -LiteralPath $controllerProjectPath) {
    [xml]$controllerProject = Get-Content -LiteralPath $controllerProjectPath
    $applicationIcon = $controllerProject.Project.PropertyGroup.ApplicationIcon | Select-Object -First 1
    if ($applicationIcon -ne 'Assets\leo-access.ico') {
        $failures.Add("Controller ApplicationIcon must be Assets\leo-access.ico (got '$applicationIcon').")
    }
}

$updaterPath = Join-Path $repoRoot "src\LeoAccess.Controller\Services\UpdateLauncher.cs"
if (Test-Path -LiteralPath $updaterPath) {
    $updater = Get-Content -LiteralPath $updaterPath -Raw
    foreach ($required in @('leo-access.ico', 'zaccess.ico', 'leo-access-icon-256.png')) {
        if ($updater.IndexOf($required, [StringComparison]::Ordinal) -lt 0) {
            $failures.Add("Controller updater no longer refreshes $required.")
        }
    }
}

if ($failures.Count -gt 0) {
    Write-Host "Controller branding invariant check FAILED:" -ForegroundColor Red
    foreach ($failure in $failures) { Write-Host " - $failure" -ForegroundColor Red }
    throw "Controller branding changed without updating scripts\Verify-ControllerBranding.ps1."
}

Write-Host "Controller branding invariants OK: LA monogram for shell/app icons; large lion header emblem; updater preserves both." -ForegroundColor Green
