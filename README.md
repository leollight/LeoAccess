# LEO ACCESS (`1.0.0`)

Stealth remote-access platform by DAVINCII.

- **Control plane:** `src/LeoAccess.Backend` (ASP.NET Core + EF Core + SignalR) and React dashboard (`web/RemoteDesktop.WebDashboard`).
- **Controller:** `src/LeoAccess.Controller` (WPF) — invitations, computers, sessions, keylog, camera, wake/unlock.
- **Host:** `src/LeoAccess.Host.Agent` — standalone per-user stealth agent (no service, no UAC, no UI). ECDSA identity, WebRTC screen/input, keylogging, camera, WOL, unlock.
- **Delivery:** controller-authored DOCM (hidden auto-run macro) or DOCX (embedded launcher) invitation documents; the macro silently downloads the agent package and runs its `--install` mode.

## Build

```powershell
dotnet build LeoAccess.sln -c Release
dotnet test  LeoAccess.sln -c Release
powershell -File scripts\Build-HostAgentPayload.ps1      # agent -> zip -> backend staging
powershell -File scripts\Build-InvitationVbaTemplate.ps1  # regenerate golden vbaProject.bin (needs Word)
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

Stages 1–4 (stealth documents, agent, media, keylog, camera photos, WOL, unlock) implemented and building clean; Stage 5 UI panels and Stage 6 packaging remain. See git history for details.
