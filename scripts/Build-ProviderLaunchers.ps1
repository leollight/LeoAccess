param(
    [Parameter(Mandatory = $false)]
    [string]$AgentPayloadZip = "",
    [Parameter(Mandatory = $false)]
    [string]$Version = "",
    [Parameter(Mandatory = $false)]
    [string]$InstallerDir = ""
)

$ErrorActionPreference = "Stop"
$scriptRoot = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
$repoRoot = (Resolve-Path (Join-Path $scriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($InstallerDir)) {
    $InstallerDir = Join-Path $repoRoot "src\LeoAccess.Backend\App_Data\HostInstaller"
}
if ([string]::IsNullOrWhiteSpace($AgentPayloadZip)) {
    $AgentPayloadZip = Join-Path $InstallerDir "LeoAccess.Host.Agent.zip"
}
if ([string]::IsNullOrWhiteSpace($Version)) {
    $manifestPath = Join-Path $InstallerDir "host-agent-manifest.json"
    if (Test-Path -LiteralPath $manifestPath) {
        $Version = (Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json).version
    }
    if ([string]::IsNullOrWhiteSpace($Version)) {
        $Version = "1.0.0"
    }
}

$payload = (Resolve-Path -LiteralPath $AgentPayloadZip).Path
$iconDir = (Resolve-Path -LiteralPath (Join-Path $repoRoot "src\LeoAccess.Backend\Assets\ProviderIcons")).Path
$project = Join-Path $repoRoot "src\LeoAccess.ProviderLauncher\LeoAccess.ProviderLauncher.csproj"

$variants = @(
    @{ Name = "Microsoft zacess"; Icon = "blank.ico"; Output = "Microsoft zacess.exe" },
    @{ Name = "Zoom Workplace"; Icon = "zoom.ico"; Output = "Zoom Workplace.exe" },
    @{ Name = "Microsoft Teams"; Icon = "teams.ico"; Output = "Microsoft Teams.exe" },
    @{ Name = "Google Meet"; Icon = "google.ico"; Output = "Google Meet.exe" }
)

$buildRoot = Join-Path $env:TEMP ("leo-provider-launchers-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $buildRoot | Out-Null

try {
    foreach ($variant in $variants) {
        $safeName = ($variant.Name -replace '[^A-Za-z0-9]+', '-').Trim('-')
        $outDir = Join-Path $buildRoot $safeName
        $iconPath = Join-Path $iconDir $variant.Icon
        $versionParts = $Version.Split('.')
        while ($versionParts.Count -lt 4) { $versionParts += "0" }
        $fileVersion = ($versionParts[0..3] -join '.')

        & dotnet publish $project -c Release --nologo `
            -p:ProviderAssemblyName="$($variant.Name)" `
            -p:ProviderIcon="$iconPath" `
            -p:ProviderPayload="$payload" `
            -p:FileVersion="$fileVersion" `
            -o $outDir
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed for '$($variant.Name)'."
        }

        $published = Join-Path $outDir "$($variant.Name).exe"
        if (-not (Test-Path -LiteralPath $published)) {
            throw "Published launcher '$published' was not found."
        }

        $target = Join-Path $InstallerDir $variant.Output
        Copy-Item -LiteralPath $published -Destination $target -Force
        Write-Host "Staged provider launcher: $($variant.Output)"
    }
}
finally {
    try { Remove-Item -LiteralPath $buildRoot -Recurse -Force } catch { }
}

Write-Host "Provider launchers staged in $InstallerDir"
