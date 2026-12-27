<#
.SYNOPSIS
    Builds the single authoritative LEO ACCESS release manifest used by the website and updater.
#>
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$ReleaseNotes,
    [string]$ControllerSetupDirectory = "",
    [string]$ControllerPublishDirectory = "",
    [string]$OutputDirectory = "",
    [string]$MinimumOsBuild = "17763",
    [switch]$RequireAuthenticodeSignature,
    [switch]$RequireTimestamp,
    [string]$ExpectedSignerSubject = "",
    [string]$ExpectedSignerThumbprint = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot

$brandingVerifier = Join-Path $repoRoot "scripts\Verify-ControllerBranding.ps1"
if (-not (Test-Path -LiteralPath $brandingVerifier)) {
    throw "Branding verifier not found: $brandingVerifier"
}
& $brandingVerifier

if ([string]::IsNullOrWhiteSpace($ControllerSetupDirectory)) {
    $ControllerSetupDirectory = Join-Path $repoRoot "artifacts\ControllerSetup"
}
if ([string]::IsNullOrWhiteSpace($ControllerPublishDirectory)) {
    $ControllerPublishDirectory = Join-Path $repoRoot "artifacts\Controller"
}
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $repoRoot "src\LeoAccess.Backend\App_Data\Releases"
}

$installer = Join-Path $ControllerSetupDirectory "LeoAccess.Controller.Installer.exe"
$controllerExe = Join-Path $ControllerPublishDirectory "LeoAccess.Controller.exe"
if (-not (Test-Path $installer)) { throw "Controller installer not found: $installer" }
if (-not (Test-Path $controllerExe)) { throw "Controller payload not found: $controllerExe" }
if ([string]::IsNullOrWhiteSpace($ReleaseNotes)) { throw "Release notes are required." }

# The updater compares the installed FileVersion with this manifest. A manifest that
# advertises a different version than the staged binaries causes an endless update loop,
# so fail the release build instead of shipping the mismatch.
$stagedVersionManifest = Join-Path $ControllerSetupDirectory "version-manifest.json"
if (Test-Path $stagedVersionManifest) {
    $staged = Get-Content -LiteralPath $stagedVersionManifest -Raw | ConvertFrom-Json
    if (-not [string]::IsNullOrWhiteSpace($staged.version) -and $staged.version.Trim() -ne $Version.Trim()) {
        throw "Version mismatch: release manifest requests '$Version' but the staged Controller package was built as '$($staged.version)'. Rebuild with -Version $Version."
    }
}
if ($Version -match '^\d+(\.\d+){1,3}$') {
    foreach ($candidate in @($installer, $controllerExe)) {
        $fileVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($candidate).FileVersion
        if (-not [string]::IsNullOrWhiteSpace($fileVersion) -and $fileVersion -notlike "$Version*") {
            throw "Version mismatch: release manifest requests '$Version' but '$candidate' reports FileVersion '$fileVersion'. Rebuild with -Version $Version."
        }
    }
}

New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$updateZip = Join-Path $OutputDirectory "ControllerUpdate.zip"
$updateZipTemp = Join-Path $OutputDirectory ("ControllerUpdate." + [Guid]::NewGuid().ToString("N") + ".tmp.zip")

# The updater replaces the installed application directory from this ZIP. The ZIP root must
# contain LeoAccess.Controller.exe and its complete published payload. Build to a temporary
# file and publish with an atomic rename so clients never observe a partial ZIP.
Compress-Archive -Path (Join-Path $ControllerPublishDirectory "*") -DestinationPath $updateZipTemp -CompressionLevel Optimal
$updateHash = (Get-FileHash -LiteralPath $updateZipTemp -Algorithm SHA256).Hash.ToLowerInvariant()
$updateBytes = (Get-Item -LiteralPath $updateZipTemp).Length
Move-Item -LiteralPath $updateZipTemp -Destination $updateZip -Force

# The public setup download and the manifest advertise the same bytes. Build one clean
# end-user ZIP here so the website never depends on a separately-generated package.
$setupZip = Join-Path $OutputDirectory "ControllerSetup.zip"
$setupZipTemp = Join-Path $OutputDirectory ("ControllerSetup." + [Guid]::NewGuid().ToString("N") + ".tmp.zip")
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::Open($setupZipTemp, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $installer, "Install LEO ACCESS.exe", [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    $readme = @"
LEO ACCESS for Windows ($Version)
==================================
1. Extract the ZIP to a folder.
2. Run ""Install LEO ACCESS.exe"".
3. The installer launches LEO ACCESS and closes automatically after a successful launch.
4. Sign in with your verified LEO ACCESS email address and password.

Keep the ""Supporting Files"" folder next to the installer until installation completes.
Downloading the Controller never grants Host access automatically.
"@
    $readmeEntry = $archive.CreateEntry("README.txt", [System.IO.Compression.CompressionLevel]::Optimal)
    $writer = New-Object System.IO.StreamWriter($readmeEntry.Open(), (New-Object System.Text.UTF8Encoding($false)))
    try { $writer.Write($readme) } finally { $writer.Dispose() }

    $payload = (Resolve-Path -LiteralPath (Join-Path $ControllerSetupDirectory "Payload")).Path
    if (-not (Test-Path $payload)) { throw "Controller setup payload not found: $payload" }
    Get-ChildItem -LiteralPath $payload -Recurse -File | ForEach-Object {
        $relative = $_.FullName.Substring($payload.Length).TrimStart('\', '/').Replace('\', '/')
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $archive,
            $_.FullName,
            "Supporting Files/Payload/$relative",
            [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
    foreach ($metadataName in @("controller-package-manifest.json", "version-manifest.json")) {
        $metadataPath = Join-Path $ControllerSetupDirectory $metadataName
        if (Test-Path $metadataPath) {
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive,
                $metadataPath,
                "Supporting Files/$metadataName",
                [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    }
} finally {
    $archive.Dispose()
}
$installerHash = (Get-FileHash -LiteralPath $setupZipTemp -Algorithm SHA256).Hash.ToLowerInvariant()
$installerBytes = (Get-Item -LiteralPath $setupZipTemp).Length
Move-Item -LiteralPath $setupZipTemp -Destination $setupZip -Force

$manifest = [ordered]@{
    product = "LeoAccess.Controller"
    version = $Version
    minimumOsBuild = $MinimumOsBuild
    downloadUrl = "/api/downloads/controller/update-package"
    sha256 = $updateHash
    expectedBytes = $updateBytes
    releaseNotes = $ReleaseNotes.Trim()
    requireAuthenticodeSignature = [bool]$RequireAuthenticodeSignature
    publishedAtUtc = [DateTimeOffset]::UtcNow.ToString("O")
    expectedSignerSubject = if ([string]::IsNullOrWhiteSpace($ExpectedSignerSubject)) { $null } else { $ExpectedSignerSubject }
    expectedSignerThumbprint = if ([string]::IsNullOrWhiteSpace($ExpectedSignerThumbprint)) { $null } else { $ExpectedSignerThumbprint }
    requireTimestamp = [bool]$RequireTimestamp
    installerDownloadUrl = "/api/downloads/controller/package"
    installerSha256 = $installerHash
    installerExpectedBytes = $installerBytes
}

# Publish both feed files from the same in-memory manifest. Each file is written to a
# temporary sibling and renamed atomically, so a reader never sees a half-written JSON
# document. Both feeds always point at the ZIPs that were published immediately above.
$manifestJson = $manifest | ConvertTo-Json -Depth 5
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$manifestPath = Join-Path $OutputDirectory "latest.json"
$safeManifestPath = Join-Path $OutputDirectory "latest-safe.json"
$manifestTemp = $manifestPath + "." + [Guid]::NewGuid().ToString("N") + ".tmp"
$safeManifestTemp = $safeManifestPath + "." + [Guid]::NewGuid().ToString("N") + ".tmp"
[System.IO.File]::WriteAllText($manifestTemp, $manifestJson, $utf8NoBom)
[System.IO.File]::WriteAllText($safeManifestTemp, $manifestJson, $utf8NoBom)
Move-Item -LiteralPath $manifestTemp -Destination $manifestPath -Force
Move-Item -LiteralPath $safeManifestTemp -Destination $safeManifestPath -Force

# Fail the release build if either published feed or package disagrees with the bytes on disk.
foreach ($feed in @($manifestPath, $safeManifestPath)) {
    $check = Get-Content -LiteralPath $feed -Raw | ConvertFrom-Json
    if ($check.version -ne $Version -or $check.sha256 -ne $updateHash -or $check.installerSha256 -ne $installerHash) {
        throw "Published manifest '$feed' does not match the staged packages."
    }
    if ((Get-Item -LiteralPath $updateZip).Length -ne $check.expectedBytes) {
        throw "Update ZIP size does not match manifest '$feed'."
    }
    if ((Get-Item -LiteralPath $setupZip).Length -ne $check.installerExpectedBytes) {
        throw "Setup ZIP size does not match manifest '$feed'."
    }
}
Write-Host "Release manifests: $manifestPath, $safeManifestPath"
Write-Host "Version: $Version"
Write-Host "Update ZIP: $updateZip ($updateBytes bytes, SHA256=$updateHash)"
Write-Host "Setup ZIP: $setupZip ($installerBytes bytes, SHA256=$installerHash)"
