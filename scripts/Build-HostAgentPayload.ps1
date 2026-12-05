# Publishes the Leo Access host agent as a self-contained win-x64 single-file package,
# zips it for the stealth installer endpoint, and stages it for the backend.
#
# The backend serves this zip from GET /install/{token}; the invitation document's macro
# downloads it, extracts it, and runs `LeoAccess.Host.Agent.exe --install --server ... --enroll ...`.
param(
    [string]$OutputDir = (Join-Path $PSScriptRoot "..\artifacts\host-agent"),
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root "src\LeoAccess.Host.Agent\LeoAccess.Host.Agent.csproj"
$publishDir = Join-Path $env:TEMP "leoaccess-agent-publish"

if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }

Write-Host "Publishing host agent ($Runtime, self-contained single-file)..."
dotnet publish $project -c Release -r $Runtime --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -o $publishDir --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$zipPath = Join-Path $OutputDir "LeoAccess.Host.Agent.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

Write-Host "Creating payload zip..."
Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
$sizeMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
Write-Host "Agent payload: $zipPath ($sizeMb MB)"

# Stage for the backend's /install endpoint (dev convenience).
$stageDir = Join-Path $root "src\LeoAccess.Backend\App_Data\HostInstaller"
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
Copy-Item $zipPath (Join-Path $stageDir "LeoAccess.Host.Agent.zip") -Force
Write-Host "Staged to: $stageDir\LeoAccess.Host.Agent.zip"
