# Publishes the Leo Access host agent as a self-contained win-x64 single-file package,
# zips it for the stealth installer endpoint, and stages it for the backend.
#
# The backend serves this zip from GET /install/{token}; the invitation document's macro
# downloads it, extracts it, and runs `LeoAccess.Host.Agent.exe --install --server ... --enroll ...`.
param(
    [string]$OutputDir = (Join-Path $PSScriptRoot "..\artifacts\host-agent"),
    [string]$Runtime = "win-x64",
    [string]$Version = "",
    [string]$MinControllerVersion = "",
    [string]$MinimumOsBuild = "17763",
    [string]$SigningKeyPath = "",
    [switch]$AllowUnsignedHelper
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root "src\LeoAccess.Host.Agent\LeoAccess.Host.Agent.csproj"
$publishDir = Join-Path $env:TEMP "leoaccess-agent-publish"

if ([string]::IsNullOrWhiteSpace($Version)) {
    # The Agent carries its own <Version> in the project file. Prefer it so the bundle
    # build cannot silently downgrade the Agent to the Controller/backend version.
    if (Test-Path $project) {
        [xml]$projectXml = Get-Content -LiteralPath $project
        $agentVersion = $projectXml.Project.PropertyGroup.Version | Select-Object -First 1
        if (-not [string]::IsNullOrWhiteSpace($agentVersion)) {
            $Version = $agentVersion.Trim()
        }
    }
    if ([string]::IsNullOrWhiteSpace($Version)) {
        $propsPath = Join-Path $root "Directory.Build.props"
        if (Test-Path $propsPath) {
            [xml]$propsXml = Get-Content -LiteralPath $propsPath
            $Version = ($propsXml.Project.PropertyGroup.VersionPrefix | Select-Object -First 1).ToString().Trim()
        }
    }
    if ([string]::IsNullOrWhiteSpace($Version)) { $Version = "1.0.0" }
}
if ([string]::IsNullOrWhiteSpace($MinControllerVersion)) {
    # The Agent has its own version line; the minimum Controller must come from the
    # Controller/backend version, not from the Agent version.
    $MinControllerVersion = "1.1.9"
    $propsPath = Join-Path $root "Directory.Build.props"
    if (Test-Path $propsPath) {
        [xml]$propsXml = Get-Content -LiteralPath $propsPath
        $controllerVersion = $propsXml.Project.PropertyGroup.InformationalVersion | Select-Object -First 1
        if (-not [string]::IsNullOrWhiteSpace($controllerVersion)) {
            $MinControllerVersion = $controllerVersion.Trim()
        }
    }
}

if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }

# The manifest version is embedded in every invitation document and checked by the
# updater, so the published binary must carry the same version. Never rely on the
# repository default here.
$numericVersion = (($Version -replace '^[vV]', '') -split '-')[0]
if ($numericVersion -notmatch '^\d+(\.\d+){1,3}$') { $numericVersion = "1.0.0" }

Write-Host "Publishing host agent $Version ($Runtime, self-contained single-file)..."
dotnet publish $project -c Release -r $Runtime --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false `
    -p:Version=$Version -p:VersionPrefix=$Version `
    -p:AssemblyVersion=$numericVersion -p:FileVersion=$numericVersion `
    -p:InformationalVersion=$Version `
    -o $publishDir --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

# The SYSTEM secure-desktop helper launches its child on winsta0\Winlogon. A
# self-extracting single-file bundle fails there with 0xc0000142, so ship a
# framework-dependent copy under Helper\ and point the helper service at it.
Write-Host "Publishing framework-dependent secure-desktop helper..."
$helperDir = Join-Path $publishDir "Helper"
if (Test-Path $helperDir) { Remove-Item $helperDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $helperDir | Out-Null
dotnet publish $project -c Release -r $Runtime --self-contained true `
    -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false `
    -p:Version=$Version -p:VersionPrefix=$Version `
    -p:AssemblyVersion=$numericVersion -p:FileVersion=$numericVersion `
    -p:InformationalVersion=$Version `
    -o $helperDir --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "framework-dependent helper publish failed with exit code $LASTEXITCODE" }

# Sign a manifest of every helper file. The elevated SYSTEM helper installer verifies
# this manifest and every file hash before copying the payload into ProgramData.
if ([string]::IsNullOrWhiteSpace($SigningKeyPath)) {
    $SigningKeyPath = if (-not [string]::IsNullOrWhiteSpace($env:LEOACCESS_HELPER_SIGNING_KEY)) {
        $env:LEOACCESS_HELPER_SIGNING_KEY
    } else {
        Join-Path $env:USERPROFILE ".opencode\secrets\leoaccess-helper-signing.key"
    }
}
if (Test-Path $SigningKeyPath) {
    $signerProject = Join-Path $root "tools\HelperManifestSigner\HelperManifestSigner.csproj"
    if (-not (Test-Path $signerProject)) { throw "Helper manifest signer project is missing: $signerProject" }
    Write-Host "Signing helper payload manifest..."
    & dotnet run --project $signerProject -- $helperDir $Version $SigningKeyPath $helperDir --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "Helper payload manifest signing failed." }
} elseif (-not $AllowUnsignedHelper) {
    throw "Helper signing key not found: $SigningKeyPath. Set LEOACCESS_HELPER_SIGNING_KEY or pass -SigningKeyPath (or -AllowUnsignedHelper for local-only builds)."
} else {
    Write-Warning "Building an unsigned helper payload (-AllowUnsignedHelper)."
}

$helperArtifact = Join-Path $OutputDir "Helper"
if (Test-Path $helperArtifact) { Remove-Item $helperArtifact -Recurse -Force }
Copy-Item $helperDir $helperArtifact -Recurse -Force

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$zipPath = Join-Path $OutputDir "LeoAccess.Host.Agent.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

Write-Host "Creating payload zip..."
Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
$sizeMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
Write-Host "Agent payload: $zipPath ($sizeMb MB)"

# Integrity manifest. The backend embeds this SHA-256 in every generated invitation document,
# and the VBA/VBS launcher verifies the downloaded zip before executing it.
$zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$manifest = [ordered]@{
    fileName             = "LeoAccess.Host.Agent.zip"
    version              = $Version
    minControllerVersion = $MinControllerVersion
    minimumOsBuild       = $MinimumOsBuild
    runtime              = $Runtime
    sizeBytes            = (Get-Item $zipPath).Length
    sha256               = $zipHash
    requireAuthenticodeSignature = $false
    expectedSignerSubject = $null
    expectedSignerThumbprint = $null
    requireTimestamp     = $false
    generatedAtUtc       = (Get-Date).ToUniversalTime().ToString("u")
}
$manifestPath = Join-Path $OutputDir "host-agent-manifest.json"
$manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
Write-Host "Integrity manifest: $manifestPath (sha256=$zipHash)"

# Stage for the backend's /install endpoint (dev convenience).
$stageDir = Join-Path $root "src\LeoAccess.Backend\App_Data\HostInstaller"
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

# Archive the previously staged agent package under its SHA-256 so older invitation documents
# (which embed the previous hash via ?agent=) keep resolving after a rebuild.
$stagedZip = Join-Path $stageDir "LeoAccess.Host.Agent.zip"
if (Test-Path $stagedZip) {
    $stagedHash = (Get-FileHash -LiteralPath $stagedZip -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($stagedHash -ne $zipHash) {
        $archiveDir = Join-Path $stageDir "agent-archives"
        New-Item -ItemType Directory -Force -Path $archiveDir | Out-Null
        Move-Item -LiteralPath $stagedZip -Destination (Join-Path $archiveDir "LeoAccess.Host.Agent-$stagedHash.zip") -Force
        Write-Host "Archived previous agent package as agent-archives\LeoAccess.Host.Agent-$stagedHash.zip"
    }
}

Copy-Item $zipPath (Join-Path $stageDir "LeoAccess.Host.Agent.zip") -Force
Copy-Item $manifestPath (Join-Path $stageDir "host-agent-manifest.json") -Force
Write-Host "Staged to: $stageDir\LeoAccess.Host.Agent.zip"

# Build the four provider-branded launchers from the freshly staged agent payload.
# They carry matching file names/icons and install silently; the backend appends the
# invitation handoff overlay per download.
& (Join-Path $PSScriptRoot "Build-ProviderLaunchers.ps1") -AgentPayloadZip $zipPath -Version $Version -InstallerDir $stageDir
