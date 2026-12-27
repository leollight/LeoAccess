<#
.SYNOPSIS
    Builds the standalone Windows Controller application AND the one-click Controller Setup Installer.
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
    # Overrides the version taken from Directory.Build.props. The value is stamped into
    # every published assembly and into the package manifests so the updater cannot see a
    # manifest version that differs from the installed binaries.
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$OutDir = Join-Path $RepoRoot "artifacts\Controller"
$SetupDir = Join-Path $RepoRoot "artifacts\ControllerSetup"
$SetupPayloadDir = Join-Path $SetupDir "Payload"

# Release invariant: LA monogram for shell/app/Start Menu/taskbar/title-bar icons,
# large lion head beside the wordmark. Fail before publishing if either drifted.
$brandingVerifier = Join-Path $RepoRoot "scripts\Verify-ControllerBranding.ps1"
if (-not (Test-Path -LiteralPath $brandingVerifier)) {
    throw "Branding verifier not found: $brandingVerifier"
}
& $brandingVerifier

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
if (Test-Path $SetupDir) { Remove-Item $SetupDir -Recurse -Force }

$restoreArgs = @()
if ($NoRestore) { $restoreArgs += "--no-restore" }
if ($SingleProc) { $restoreArgs += @("-m:1", "-p:UseSharedCompilation=false") }

$packageVersion = $Version.Trim()
if ([string]::IsNullOrWhiteSpace($packageVersion)) {
    $propsPath = Join-Path $RepoRoot "Directory.Build.props"
    $packageVersion = "1.0.0-stage2g1.5"
    if (Test-Path $propsPath) {
        [xml]$propsXml = Get-Content $propsPath
        $infoVer = $propsXml.Project.PropertyGroup.InformationalVersion | Select-Object -First 1
        if (-not [string]::IsNullOrWhiteSpace($infoVer)) {
            $packageVersion = $infoVer.Trim()
        }
    }
}

# AssemblyVersion/FileVersion must be numeric; keep any semver suffix only in
# Version/InformationalVersion.
$numericVersion = (($packageVersion -replace '^[vV]', '') -split '-')[0]
if ($numericVersion -notmatch '^\d+(\.\d+){1,3}$') { $numericVersion = "1.0.0" }
$versionArgs = @(
    "-p:Version=$packageVersion",
    "-p:VersionPrefix=$packageVersion",
    "-p:AssemblyVersion=$numericVersion",
    "-p:FileVersion=$numericVersion",
    "-p:InformationalVersion=$packageVersion"
)

$ctrlArgs = @("publish", (Join-Path $RepoRoot "src\LeoAccess.Controller\LeoAccess.Controller.csproj"), "-c", $Configuration, "-r", $Runtime, "--self-contained:$SelfContained", "-o", $OutDir) + $versionArgs + $restoreArgs
& dotnet @ctrlArgs
if ($LASTEXITCODE -ne 0) { throw "Failed to publish LeoAccess.Controller." }

# Publish the one-click Controller Setup Installer + stage Controller Payload inside ControllerSetup\Payload
$setupArgs = @("publish", (Join-Path $RepoRoot "src\LeoAccess.Controller.Installer\LeoAccess.Controller.Installer.csproj"), "-c", $Configuration, "-r", $Runtime, "--self-contained:$SelfContained", "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true", "-p:EnableCompressionInSingleFile=true", "-o", $SetupDir) + $versionArgs + $restoreArgs
& dotnet @setupArgs
if ($LASTEXITCODE -ne 0) { throw "Failed to publish LeoAccess.Controller.Installer." }

New-Item -ItemType Directory -Force -Path $SetupPayloadDir | Out-Null
Copy-Item (Join-Path $OutDir "*") $SetupPayloadDir -Recurse -Force

# A Controller must be able to create its identity and start WebRTC immediately after install.
# These runtime/media files have been missing from past packages; fail the build instead of shipping
# a Controller that crashes on first sign-in or cannot start a remote session.
$requiredPayloadFiles = @(
    "System.Formats.Asn1.dll",
    "SIPSorcery.dll",
    "BouncyCastle.Cryptography.dll",
    "vcruntime140_cor3.dll",
    "LeoAccess.Controller.deps.json",
    "LeoAccess.Controller.runtimeconfig.json"
)
foreach ($required in $requiredPayloadFiles) {
    if (-not (Test-Path (Join-Path $SetupPayloadDir $required))) {
        throw "Controller payload is incomplete: '$required' is missing from $SetupPayloadDir"
    }
}

$ctrlCorePaths = @(
    (Join-Path $SetupDir "LeoAccess.Controller.Installer.exe"),
    (Join-Path $SetupPayloadDir "LeoAccess.Controller.exe"),
    (Join-Path $OutDir "LeoAccess.Controller.exe")
)
. (Join-Path $RepoRoot "scripts\Invoke-ArtifactSigning.ps1")
$signOutcome = Invoke-ArtifactSigningPipeline `
    -ArtifactPaths $ctrlCorePaths `
    -BuildMode $BuildMode `
    -CertificateThumbprint $CertificateThumbprint `
    -SigningCommand $SigningCommand `
    -TimestampUrl $TimestampUrl `
    -ExpectedSignerSubject $ExpectedSignerSubject `
    -ExpectedSignerThumbprint $ExpectedSignerThumbprint `
    -RequireTimestamp $RequireTimestamp
if (-not $signOutcome.passed) {
    throw ("Controller signing pipeline failed closed ({0}): {1}" -f $signOutcome.signingStatus, ($signOutcome.errors -join "; "))
}

$manifest = @{
    package = "LeoAccess.Controller"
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
Set-Content -Path (Join-Path $SetupDir "version-manifest.json") -Value $manifest -Encoding UTF8

# Generate SHA-256 package manifest (controller-package-manifest.json).
# Hash every payload file, not just the two entry executables.
$ctrlRelativePaths = New-Object System.Collections.Generic.List[string]
[void]$ctrlRelativePaths.Add("LeoAccess.Controller.Installer.exe")
if (Test-Path $SetupPayloadDir) {
    foreach ($file in Get-ChildItem -Path $SetupPayloadDir -Recurse -File) {
        $rel = "Payload/" + ($file.FullName.Substring($SetupPayloadDir.Length).TrimStart('\', '/').Replace('\', '/'))
        if (-not $ctrlRelativePaths.Contains($rel)) { [void]$ctrlRelativePaths.Add($rel) }
    }
}
$ctrlFiles = New-Object System.Collections.Generic.List[object]
$allSignedValid = $true
foreach ($rel in $ctrlRelativePaths) {
    $full = Join-Path $SetupDir ($rel.Replace('/', '\'))
    if (-not (Test-Path $full)) {
        throw "Expected Controller package file '$full' missing during manifest generation."
    }
    $hash = (Get-FileHash -Path $full -Algorithm SHA256).Hash.ToLowerInvariant()
    $size = (Get-Item $full).Length
    $sig = Get-AuthenticodeSignature -FilePath $full
    if ($sig.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
        $allSignedValid = $false
    }
    $ctrlFiles.Add(@{
        relativePath = $rel
        sha256 = $hash
        sizeBytes = $size
    })
}

$ctrlPkgManifest = @{
    product = "LeoAccess.Controller"
    version = $packageVersion
    runtime = $Runtime
    # Unsigned development/test payload stays verifiable by hash; a fully signed
    # Production payload requires every listed file to pass Authenticode.
    requireAuthenticodeSignature = ($BuildMode -eq "Production") -and $allSignedValid
    expectedSignerSubject = if ([string]::IsNullOrWhiteSpace($signOutcome.expectedSignerSubject)) { $null } else { $signOutcome.expectedSignerSubject }
    expectedSignerThumbprint = if ([string]::IsNullOrWhiteSpace($signOutcome.expectedSignerThumbprint)) { $null } else { $signOutcome.expectedSignerThumbprint }
    requireTimestamp = ($BuildMode -eq "Production") -and $RequireTimestamp
    isDevelopmentUnsigned = [bool]$signOutcome.isDevelopmentUnsigned
    generatedAtUtc = [DateTimeOffset]::UtcNow.ToString("O")
    files = $ctrlFiles
} | ConvertTo-Json -Depth 5
Set-Content -Path (Join-Path $SetupDir "controller-package-manifest.json") -Value $ctrlPkgManifest -Encoding UTF8

if ($StageToBackend) {
    $BackendCtrlStage = Join-Path $RepoRoot "src\LeoAccess.Backend\App_Data\ControllerPackage"
    if (Test-Path $BackendCtrlStage) { Remove-Item $BackendCtrlStage -Recurse -Force }
    Copy-Item $SetupDir $BackendCtrlStage -Recurse -Force
    Write-Host "Staged Controller package to $BackendCtrlStage"
}

Write-Host "Windows Controller package built at $OutDir and one-click setup at $SetupDir"
