<#
.SYNOPSIS
    Developer-only helper for building and running the local ASP.NET Core backend during development.
    End-user Windows Host and Controller machines do not need this script or the .NET SDK.
#>
param(
    [Parameter(Mandatory = $false)]
    [ValidateSet("Development", "Production")]
    [string]$EnvironmentName = "Development"
)

$ErrorActionPreference = "Stop"
$env:ASPNETCORE_ENVIRONMENT = $EnvironmentName

$RepoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
Set-Location $RepoRoot

Write-Host "Building LeoAccess.sln..."
dotnet build .\LeoAccess.sln --configuration Debug
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE." }

Write-Host "Starting LeoAccess.Backend ($EnvironmentName profile)..."
dotnet run --project .\src\LeoAccess.Backend\LeoAccess.Backend.csproj
