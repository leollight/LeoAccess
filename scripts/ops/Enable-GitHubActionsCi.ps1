param(
    [string]$Branch = "antigravity-remote-fixes"
)

$ErrorActionPreference = "Stop"
$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "..\..")
$workflow = Join-Path $repoRoot ".github\workflows\ci.yml"

if (-not (Test-Path $workflow)) {
    throw "CI definition not found: $workflow"
}

$status = (& gh auth status 2>&1 | Out-String)
if ($status -notmatch "workflow") {
    Write-Host "GitHub CLI needs the 'workflow' scope. Approve the browser prompt once..."
    & gh auth refresh -h github.com -s workflow
    if ($LASTEXITCODE -ne 0) {
        throw "gh auth refresh did not grant the workflow scope."
    }
}

Push-Location $repoRoot
try {
    & git add .github/workflows/ci.yml
    $pending = (& git status --porcelain -- .github/workflows/ci.yml)
    if ([string]::IsNullOrWhiteSpace($pending)) {
        Write-Host "GitHub Actions CI is already installed."
        return
    }

    & git commit -m "Enable GitHub Actions CI"
    if ($LASTEXITCODE -ne 0) {
        throw "git commit failed."
    }

    & git push origin $Branch
    if ($LASTEXITCODE -ne 0) {
        throw "git push failed. Ensure the token has the workflow scope and the branch is current."
    }

    Write-Host "GitHub Actions CI installed on '$Branch'."
}
finally {
    Pop-Location
}
