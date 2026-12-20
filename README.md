# LEO ACCESS (`1.1.10.0`, audit remediation branch; Host Agent `1.3.33`)

Stealth remote-access platform by DAVINCII — **CONNECT • ACCESS • STEALTH**.

- **Website (`/`):** premium download-only landing page for the Windows controller. No web dashboard; all administration and stealth controls live in the desktop app.
- **Control plane:** `src/LeoAccess.Backend` (ASP.NET Core + EF Core + SignalR); serves the landing page and the controller package.
- **Controller:** `src/LeoAccess.Controller` (WPF) — luminous blue glass UI, invitations/documents, computers, sessions, dedicated keylog and camera panels, wake, unlock, launch app, activity.
- **Host:** `src/LeoAccess.Host.Agent` — supported per-user Host and sole media/input owner. ECDSA identity, WebRTC screen/audio/input, keylogging, camera, WOL, unlock. The legacy machine service is supervisor-only (no signalling, no Session-0 capture).
- **Delivery:** controller-authored DOCM (hidden auto-run macro) or DOCX (embedded launcher) invitation documents; the document verifies the agent package SHA-256 and silently installs it.
- **Capabilities:** first-class permissions for screen, input, audio, clipboard, files, camera, keylog, unlock, launch and Wake-on-LAN. Full-stealth is the default invitation preset.
- **UI changes:** see `docs/UiUsabilityImprovements-2026-12-20.md` for the controller selection, status, camera, microphone, Host Devices, search and storage-dashboard updates.
- **Deployment:** see `docs/Deployment-2026-12-20-1.1.10.0.md` for the live `1.1.10.0` / Agent `1.3.33` rollout, artifact hashes and rollback paths.

## Build

```powershell
dotnet build LeoAccess.sln -c Release
dotnet test  LeoAccess.sln -c Release
powershell -File scripts\Build-HostAgentPayload.ps1      # agent zip + SHA-256 manifest -> backend staging (version from the Agent csproj)
powershell -File installer\Build-ControllerPackage.ps1 -StageToBackend  # controller package for the website (version from Directory.Build.props)
powershell -File installer\Build-ReleaseManifest.ps1 -Version 1.1.10.0 -ReleaseNotes "..."  # latest.json + latest-safe.json + update/setup ZIPs
# Optional signing (never required for development builds):
#   add -RequireAuthenticodeSignature -ExpectedSignerThumbprint <thumbprint> ...
powershell -File scripts\Build-InvitationVbaTemplate.ps1  # regenerate golden vbaProject.bin (needs Word)
```

Website (Node.js 20+):

```powershell
cd web\RemoteDesktop.WebDashboard
npm install
npm run build
# copy dist\* into src\LeoAccess.Backend\wwwroot
```

## CI

GitHub Actions CI is active in the `leollight/LeoAccess` repository at `.github/workflows/ci.yml`
(source copy: `ci/github-actions-ci.yml`). It builds the full solution in Release, runs every test
project, checks NuGet advisories, and runs the WebDashboard typecheck/tests/audit. It is build/test
only and never deploys to production; run
[50660964454](https://github.com/leollight/LeoAccess/actions/runs/50660964454) passed both jobs.
`leollight/LeoConnect` is retained as the legacy repository.
Wake-on-LAN uses an authenticated online Host on the target's LAN as a relay; the backend's direct
broadcast remains a same-LAN fallback.

Brand assets (legacy generator — the corrected wordmark in `artifacts/brand` and production
`wwwroot` is canonical; only re-run when the master logo itself changes):

```powershell
python scripts\Build-BrandAssets.py --source "C:\Users\deenl\Downloads\Leo Access Logo.png"
```

Local backend (no PostgreSQL needed):

```powershell
$env:Testing__UseInMemoryDatabase="true"
$env:Security__SessionSecret="local-dev-signing-key-with-more-than-32-characters"
$env:Security__RequireEmailVerification="false"
$env:ASPNETCORE_URLS="http://localhost:5080"
dotnet run --project src\LeoAccess.Backend -c Release
```

## Status

All stages implemented: stealth documents, silent agent, media (screen + system audio + input),
keylog, camera photo/video, WOL, remote unlock, launch app, activity awareness, permission-enforced
stealth controls, controller panels, server-enforced step-up, payload integrity, at-rest encryption,
the luminous blue brand system and a self-hosted download-only website.

See:
- `docs/LEO-ACCESS-Deployment.md` — deployment runbook
- `docs/LEO-ACCESS-Design.md` — brand, palette, UI system
- `docs/LEO-ACCESS-Review-Fixes.md` — review remediation and residual risks

