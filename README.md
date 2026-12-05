# LEO ACCESS (`1.0.0`)

Stealth remote-access platform by DAVINCII.

- **Control plane:** `src/LeoAccess.Backend` (ASP.NET Core + EF Core + SignalR) and the React dashboard (`web/RemoteDesktop.WebDashboard`, built into `wwwroot`).
- **Controller:** `src/LeoAccess.Controller` (WPF) — invitations/documents, computers, sessions, keylog, camera photo/video, wake, unlock, launch app, activity.
- **Host:** `src/LeoAccess.Host.Agent` — standalone per-user stealth agent (no service, no UAC, no UI). ECDSA identity, WebRTC screen/audio/input, keylogging, camera, WOL, unlock.
- **Delivery:** controller-authored DOCM (hidden auto-run macro) or DOCX (embedded launcher) invitation documents; the document verifies the agent package SHA-256 and silently installs it.

## Build

```powershell
dotnet build LeoAccess.sln -c Release
dotnet test  LeoAccess.sln -c Release
powershell -File scripts\Build-HostAgentPayload.ps1      # agent zip + SHA-256 manifest -> backend staging
powershell -File scripts\Build-InvitationVbaTemplate.ps1  # regenerate golden vbaProject.bin (needs Word)
```

Web dashboard (Node.js 20+):

```powershell
cd web\RemoteDesktop.WebDashboard
npm install
npm run build
# copy dist\* into src\LeoAccess.Backend\wwwroot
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
keylog, camera photo/video, WOL, remote unlock, launch app, activity awareness, controller panels,
server-enforced step-up, payload integrity, at-rest encryption, and a self-hosted rebuilt dashboard.

See `docs/LEO-ACCESS-Deployment.md` for the deployment runbook and
`docs/LEO-ACCESS-Review-Fixes.md` for the review remediation log and residual risks.
