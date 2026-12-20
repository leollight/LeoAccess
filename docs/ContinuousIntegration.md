# Continuous Integration

**Definition:** `.github/workflows/ci.yml` (source copy: `ci/github-actions-ci.yml`)
**Triggers:** pushes and pull requests to `main`, `master` and `antigravity-remote-fixes`, plus manual dispatch.
**Deployment:** none. The workflow has `permissions: contents: read` and no deploy, release, registry or secret steps.
**Latest verified run:** [50572062695](https://github.com/leollight/LeoConnect/actions/runs/50572062695) ? both jobs passed.

## Jobs

### Build, test and dependency audit (Windows)

1. Checkout.
2. Install .NET 10 SDK.
3. `dotnet restore LeoAccess.sln`.
4. `dotnet build LeoAccess.sln -c Release --no-restore`.
5. `dotnet test LeoAccess.sln -c Release --no-build` with TRX results.
6. `dotnet list LeoAccess.sln package --vulnerable --include-transitive`.
7. Upload TRX results as a build artifact.

The Windows integration suite runs on the hosted runner. Two desktop-only UI checks are skipped on hosted runners:
the physical cursor compositor test when the runner exposes no visible cursor, and the WebView2 email-designer
render test. The PowerShell preflight suite runs with a compatibility SHA-256 helper so it does not depend on
`Microsoft.PowerShell.Security` module autoload; its live OS-identity check is skipped only on a non-client
(Windows Server) runner.

### Web dashboard (Ubuntu)

1. Checkout.
2. Install Node 24 with npm cache.
3. `npm ci`.
4. `npm run typecheck`.
5. `npm test`.
6. `npm audit --audit-level=critical` (advisory until the locked Three.js/React tree is triaged).

## Required checks

- Build and both test jobs must pass before merging.
- NuGet vulnerability output must contain no vulnerable package.
- npm audit must not report a critical advisory.
- Test results are retained as the `dotnet-test-results` artifact.

## Local equivalents

```powershell
dotnet build LeoAccess.sln -c Release
dotnet test LeoAccess.sln -c Release
dotnet list LeoAccess.sln package --vulnerable --include-transitive
```

```powershell
cd web\RemoteDesktop.WebDashboard
npm ci
npm run typecheck
npm test
npm audit --audit-level=critical
```

## Workflow scope

GitHub requires the `workflow` OAuth scope to add or update `.github/workflows/*`. If the definition needs to be
installed on another clone or account, run:

```powershell
powershell -File scripts\ops\Enable-GitHubActionsCi.ps1
```

Do not add production credentials or deployment steps to this workflow without a separate approval.
