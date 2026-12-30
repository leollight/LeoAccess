<#
.SYNOPSIS
    Builds and stages the single-file Windows Unattended Host installer (LeoAccessHost-Setup.exe)
    alongside its portable binaries and integrity manifest (host-package-manifest.json).
#>
param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [switch]$SelfContained = $true,
    [switch]$StageToBackend = $true,
    [switch]$NoRestore = $false,
    [ValidateSet("Development", "Production")]
    [string]$BuildMode = "Development",
    [string]$CertificateThumbprint = "",
    [string]$SigningCommand = "",
    [string]$TimestampUrl = "http://timestamp.digicert.com",
    [string]$ExpectedSignerSubject = "",
    [string]$ExpectedSignerThumbprint = "",
    [bool]$RequireTimestamp = $true,
    [switch]$SingleProc = $false,
    [string]$SetupOutputPath = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$OutDir = Join-Path $RepoRoot "artifacts\HostInstaller"
$PayloadDir = Join-Path $OutDir "Payload"

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw ".NET SDK (dotnet) was not found on PATH."
}

$dotnetVersion = (& dotnet --version).Trim()
if ([string]::IsNullOrWhiteSpace($dotnetVersion)) {
    throw "Unable to determine .NET SDK version."
}
if (-not $dotnetVersion.StartsWith("10.")) {
    Write-Warning "Expected .NET 10 SDK; detected '$dotnetVersion'."
}

if (Test-Path $OutDir) { Remove-Item $OutDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $PayloadDir | Out-Null

$restoreArgs = @()
if ($NoRestore) { $restoreArgs += "--no-restore" }
if ($SingleProc) { $restoreArgs += @("-m:1", "-p:UseSharedCompilation=false") }

Write-Host "Publishing LeoAccess.Host.Service..."
$svcArgs = @("publish", (Join-Path $RepoRoot "src\LeoAccess.Host.Service\LeoAccess.Host.Service.csproj"), "-c", $Configuration, "-r", $Runtime, "--self-contained:$SelfContained", "-o", $PayloadDir) + $restoreArgs
& dotnet @svcArgs
if ($LASTEXITCODE -ne 0) { throw "Failed to publish LeoAccess.Host.Service." }

Write-Host "Publishing LeoAccess.Host.Agent..."
$agArgs = @("publish", (Join-Path $RepoRoot "src\LeoAccess.Host.Agent\LeoAccess.Host.Agent.csproj"), "-c", $Configuration, "-r", $Runtime, "--self-contained:$SelfContained", "-o", $PayloadDir) + $restoreArgs
& dotnet @agArgs
if ($LASTEXITCODE -ne 0) { throw "Failed to publish LeoAccess.Host.Agent." }

$helperSource = Join-Path $RepoRoot "artifacts\host-agent\Helper"
if (Test-Path $helperSource) {
    $helperPayload = Join-Path $PayloadDir "Helper"
    if (Test-Path $helperPayload) { Remove-Item $helperPayload -Recurse -Force }
    Copy-Item $helperSource $helperPayload -Recurse -Force
    Write-Host "Included signed secure-desktop Helper payload in Host package."
} else {
    Write-Warning "Signed helper payload was not found at $helperSource; Host package will use the Service executable as its secure-desktop helper."
}

Write-Host "Publishing LeoAccess.Host.Installer (single-file Windows Setup base)..."
$instArgs = @(
    "publish",
    (Join-Path $RepoRoot "src\LeoAccess.Host.Installer\LeoAccess.Host.Installer.csproj"),
    "-c", $Configuration,
    "-r", $Runtime,
    "--self-contained:$SelfContained",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:EnableCompressionInSingleFile=true",
    "-o", $OutDir
) + $restoreArgs
& dotnet @instArgs
if ($LASTEXITCODE -ne 0) { throw "Failed to publish LeoAccess.Host.Installer." }

$propsPath = Join-Path $RepoRoot "Directory.Build.props"
$packageVersion = "1.0.0-stage2g1.5"
if (Test-Path $propsPath) {
    [xml]$propsXml = Get-Content $propsPath
    $infoVer = $propsXml.Project.PropertyGroup.InformationalVersion | Select-Object -First 1
    if (-not [string]::IsNullOrWhiteSpace($infoVer)) {
        $packageVersion = $infoVer.Trim()
    }
}

$coreRelativePaths = @(
    "LeoAccess.Host.Installer.exe",
    "Payload/LeoAccess.Host.Service.exe",
    "Payload/LeoAccess.Host.Agent.exe"
)
$coreFullPaths = @($coreRelativePaths | ForEach-Object { Join-Path $OutDir ($_.Replace('/', '\')) })

. (Join-Path $RepoRoot "scripts\Invoke-ArtifactSigning.ps1")
$signOutcome = Invoke-ArtifactSigningPipeline `
    -ArtifactPaths $coreFullPaths `
    -BuildMode $BuildMode `
    -CertificateThumbprint $CertificateThumbprint `
    -SigningCommand $SigningCommand `
    -TimestampUrl $TimestampUrl `
    -ExpectedSignerSubject $ExpectedSignerSubject `
    -ExpectedSignerThumbprint $ExpectedSignerThumbprint `
    -RequireTimestamp $RequireTimestamp
if (-not $signOutcome.passed) {
    throw ("Host signing pipeline failed closed ({0}): {1}" -f $signOutcome.signingStatus, ($signOutcome.errors -join "; "))
}

$manifest = @{
    package = "LeoAccess.Host"
    version = $packageVersion
    configuration = $Configuration
    runtime = $Runtime
    selfContained = [bool]$SelfContained
    buildMode = $BuildMode
    isDevelopmentUnsigned = [bool]$signOutcome.isDevelopmentUnsigned
    dotnetSdk = $dotnetVersion
    builtAtUtc = [DateTimeOffset]::UtcNow.ToString("O")
} | ConvertTo-Json -Depth 4
Set-Content -Path (Join-Path $OutDir "version-manifest.json") -Value $manifest -Encoding UTF8

# Hash every file the installer copies, not just the three main executables. The payload
# contains hundreds of managed/native DLLs; hashing only the EXEs let an attacker replace a
# dependency without failing the package integrity check.
$manifestRelativePaths = New-Object System.Collections.Generic.List[string]
foreach ($rel in $coreRelativePaths) { [void]$manifestRelativePaths.Add($rel) }
if (Test-Path $PayloadDir) {
    foreach ($file in Get-ChildItem -Path $PayloadDir -Recurse -File) {
        $rel = "Payload/" + ($file.FullName.Substring($PayloadDir.Length).TrimStart('\', '/').Replace('\', '/'))
        if (-not $manifestRelativePaths.Contains($rel)) { [void]$manifestRelativePaths.Add($rel) }
    }
}

$pkgFiles = New-Object System.Collections.Generic.List[object]
$allSignedValid = $true
foreach ($rel in $manifestRelativePaths) {
    $full = Join-Path $OutDir ($rel.Replace('/', '\'))
    if (-not (Test-Path $full)) {
        throw "Expected Host package file '$full' missing during manifest generation."
    }
    $hash = (Get-FileHash -Path $full -Algorithm SHA256).Hash.ToLowerInvariant()
    $size = (Get-Item $full).Length
    $sig = Get-AuthenticodeSignature -FilePath $full
    if ($sig.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
        $allSignedValid = $false
    }
    $pkgFiles.Add(@{
        relativePath = $rel
        sha256 = $hash
        sizeBytes = $size
    })
}

$pkgManifest = @{
    product = "LeoAccess.Host"
    version = $packageVersion
    runtime = $Runtime
    # Every manifest file must verify under the configured signature policy. Unsigned
    # development/test builds keep this false; a fully signed Production payload sets it true.
    requireAuthenticodeSignature = ($BuildMode -eq "Production") -and $allSignedValid
    expectedSignerSubject = if ([string]::IsNullOrWhiteSpace($signOutcome.expectedSignerSubject)) { $null } else { $signOutcome.expectedSignerSubject }
    expectedSignerThumbprint = if ([string]::IsNullOrWhiteSpace($signOutcome.expectedSignerThumbprint)) { $null } else { $signOutcome.expectedSignerThumbprint }
    requireTimestamp = ($BuildMode -eq "Production") -and $RequireTimestamp
    isDevelopmentUnsigned = [bool]$signOutcome.isDevelopmentUnsigned
    generatedAtUtc = [DateTimeOffset]::UtcNow.ToString("O")
    files = $pkgFiles
} | ConvertTo-Json -Depth 5
Set-Content -Path (Join-Path $OutDir "host-package-manifest.json") -Value $pkgManifest -Encoding UTF8

# Pack the primary standalone self-extracting Windows installer: LeoAccessHost-Setup.exe
$baseInstallerExe = Join-Path $OutDir "LeoAccess.Host.Installer.exe"
$setupExePath = Join-Path $OutDir "LeoAccessHost-Setup.exe"
Write-Host "Packing standalone Windows installer: $setupExePath ..."
& $baseInstallerExe --pack-setup $OutDir $setupExePath --exclude-root "LeoAccess.Host.Installer.exe"
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $setupExePath)) {
    throw "Failed to pack standalone Windows Setup executable '$setupExePath'."
}

# Sign the final standalone LeoAccessHost-Setup.exe itself when Production mode or signing credentials are provided.
if ($BuildMode -eq "Production" -or -not [string]::IsNullOrWhiteSpace($CertificateThumbprint) -or -not [string]::IsNullOrWhiteSpace($SigningCommand)) {
    Write-Host "Authenticode-signing standalone Windows installer: $setupExePath ..."
    $setupSignOutcome = Invoke-ArtifactSigningPipeline `
        -ArtifactPaths @($setupExePath) `
        -BuildMode $BuildMode `
        -CertificateThumbprint $CertificateThumbprint `
        -SigningCommand $SigningCommand `
        -TimestampUrl $TimestampUrl `
        -ExpectedSignerSubject $ExpectedSignerSubject `
        -ExpectedSignerThumbprint $ExpectedSignerThumbprint `
        -RequireTimestamp $RequireTimestamp
    if (-not $setupSignOutcome.passed) {
        throw ("Standalone Setup.exe signing failed closed ({0}): {1}" -f $setupSignOutcome.signingStatus, ($setupSignOutcome.errors -join "; "))
    }
    Write-Host "Verified Authenticode signature on $setupExePath (status=$($setupSignOutcome.signingStatus))"
}

$setupVerOut = (& $setupExePath --version | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or -not $setupVerOut.Contains($packageVersion)) {
    throw "Standalone Setup executable --version check failed: '$setupVerOut' (exit=$LASTEXITCODE)"
}
$setupSize = (Get-Item $setupExePath).Length
$setupSha = (Get-FileHash -Path $setupExePath -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "Verified standalone Windows installer: $setupExePath ($setupSize bytes, SHA256=$setupSha)"

if (-not [string]::IsNullOrWhiteSpace($SetupOutputPath)) {
    $setupOutParent = Split-Path -Parent $SetupOutputPath
    if (-not [string]::IsNullOrWhiteSpace($setupOutParent)) {
        New-Item -ItemType Directory -Force -Path $setupOutParent | Out-Null
    }
    Copy-Item -Path $setupExePath -Destination $SetupOutputPath -Force
    Write-Host "Copied standalone Windows installer to $SetupOutputPath"
}

if ($StageToBackend) {
    $BackendStage = Join-Path $RepoRoot "src\LeoAccess.Backend\App_Data\HostInstaller"

    # Preserve the stealth agent payload (staged by scripts\Build-HostAgentPayload.ps1) and its
    # archived older packages, which this script's artifact wipe would otherwise destroy.
    $preservedItems = @()
    $stagingBackup = Join-Path $env:TEMP "leoaccess-staged-agent-$(Get-Random)"
    if (Test-Path $BackendStage) {
        foreach ($keep in @("LeoAccess.Host.Agent.zip", "host-agent-manifest.json", "agent-archives", "Microsoft zacess.exe", "Zoom Workplace.exe", "Microsoft Teams.exe", "Google Meet.exe")) {
            $keepPath = Join-Path $BackendStage $keep
            if (Test-Path $keepPath) {
                if (-not (Test-Path $stagingBackup)) { New-Item -ItemType Directory -Force -Path $stagingBackup | Out-Null }
                Copy-Item -LiteralPath $keepPath -Destination (Join-Path $stagingBackup $keep) -Recurse -Force
                $preservedItems += $keep
            }
        }
    }

    if (Test-Path $BackendStage) { Remove-Item $BackendStage -Recurse -Force }
    Copy-Item $OutDir $BackendStage -Recurse -Force
    foreach ($keep in $preservedItems) {
        Copy-Item -LiteralPath (Join-Path $stagingBackup $keep) -Destination (Join-Path $BackendStage $keep) -Recurse -Force
    }
    if (Test-Path $stagingBackup) { Remove-Item $stagingBackup -Recurse -Force }
    Write-Host "Staged Host installer (including LeoAccessHost-Setup.exe) to $BackendStage"
}

Write-Host "Host installer built at $OutDir"
