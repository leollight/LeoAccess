# LEO ACCESS — Deployment & Release Runbook

## 1. Backend (control plane)

Requirements: Ubuntu 22.04+ / Windows Server, .NET 10 ASP.NET runtime, PostgreSQL 16+.

1. Publish: `dotnet publish src/LeoAccess.Backend -c Release -r linux-x64 --self-contained -o app`
2. Configure `appsettings.Production.json` (see `deployment/vps/server.production.example.json`):
   - `ConnectionStrings__DefaultConnection` (PostgreSQL)
   - `Security__SessionSecret` (>= 32 chars, random, server-only)
   - `Security__RequireStepUpForSensitiveOperations=true` (default) — sensitive REST actions
     require `X-Step-Up-Token` from `POST /api/auth/reauthenticate`; hub device commands
     (camera, unlock, launch app) require the grant token too.
   - `DataProtection__KeysPath` — **persistent** directory for the data-protection key ring.
     The key ring encrypts captured keystrokes and camera media at rest; losing it makes
     existing keylogs/photos unreadable. Back it up with the database.
   - `Relay__Host/Realm/SharedSecret`, `Relay__PublicBaseUrl` (https)
   - `Security__RequireEmailVerification`, SMTP settings
   - `Keystrokes__RetentionDays` (default 30; `0` keeps forever)
3. The backend now serves the React dashboard from `wwwroot` itself
   (`UseDefaultFiles` + `UseStaticFiles` + SPA fallback that excludes `/api` and `/hubs`).
   Running nginx in front is still recommended for TLS; it can either proxy `/` to the
   backend or serve `wwwroot` statically.
4. Run behind nginx with HTTPS; forward `X-Forwarded-For/Proto` and set
   `ReverseProxy__KnownProxies` (or `TrustLoopback=true`).
5. Apply migrations: `Database__AutoMigrateOnStartup=true` on first boot (or `dotnet ef database update`).
   New tables in this release: `device_camera_media`, `step_up_grants`; `keystrokes.WindowTitle`
   widened to `text`; camera blobs moved out of `devices`.
6. Security headers (nosniff, frame deny, referrer policy, CSP, HSTS outside Development) are set by the backend.

## 2. TURN (media relay, cross-network sessions)

1. Install coturn; `turnserver.conf` from `deployment/vps/turnserver.conf.template`.
2. `use-auth-secret`, `static-auth-secret=<32+ chars>` — the same value on the backend
   (`Relay__SharedSecret`).
3. Open UDP/TCP 3478 and TLS 5349; set `Relay__TlsPort` and cert paths (Let's Encrypt).
4. Verify: `scripts/Test-ExternalDeploymentReadiness.ps1` and a two-network session test.

## 3. Host agent payload (with integrity manifest)

1. `powershell -File scripts\Build-HostAgentPayload.ps1`
   - Produces `artifacts\host-agent\LeoAccess.Host.Agent.zip` and
     `host-agent-manifest.json` (SHA-256, size, runtime).
2. Copy **both** files to the server's staging folder (`HostPackage__Directory`).
3. The invitation document embeds the staged SHA-256 in its hidden payload; the VBA/VBS
   launcher verifies the downloaded zip before extracting. `/install/{token}` also refuses
   to serve a zip that does not match the manifest.
4. Regenerate the golden macro only when `LeoAccessLauncher.bas` changes:
   `powershell -File scripts\Build-InvitationVbaTemplate.ps1` (needs Word + AccessVBOM).

## 4. Web dashboard build (Node.js 20+)

The committed `wwwroot` bundle is current (LEO ACCESS branding). To rebuild after React changes:

```powershell
cd web\RemoteDesktop.WebDashboard
npm install
npm run build
Remove-Item ..\..\src\LeoAccess.Backend\wwwroot\assets -Recurse -Force
Copy-Item dist\* ..\..\src\LeoAccess.Backend\wwwroot -Recurse -Force
```

## 5. Controller installer

Build/publish `src/LeoAccess.Controller.Installer` (per-user), distribute with the
`/download/controller` page or directly. Controllers activate with Administrator-issued
activation keys. Sensitive actions prompt for the account password (step-up) every 5 minutes.

## 6. Code signing (when the EV/OV certificate is available)

1. Install the certificate in the `CurrentUser\My` store on the build machine.
2. `powershell -File scripts\Invoke-ArtifactSigning.ps1 -Mode Production -Thumbprint <thumb>`
   — signs and RFC3161-timestamps the controller installer and host agent payload.
3. Set `HostBuilder__RequireSigning=true` in the backend staging config so downloads
   enforce signatures.
4. Until then, builds are unsigned — SmartScreen may appear for browsers; the
   document→PowerShell path usually avoids MOTW prompts. Defender/EDR may still flag the
   unsigned agent; test on a Defender-enabled VM and sign before wide distribution.

## 7. Acceptance checklist (two PCs)

1. Admin setup, controller device approval, credits visible.
2. Generate a DOCM invitation with pasted/uploaded document content; send it to PC B.
3. PC B opens the document → **Enable Editing** (if Protected View) → **Enable Content** →
   agent installs silently (no UAC, no browser, no window/tray).
4. PC B appears Online; activity switches Active ↔ Idle (and Locked at Win+L).
5. Controller device panel:
   - **Camera Photo…** takes a fresh silent snapshot (step-up prompt)
   - **Camera Video…** records 3–60 s and opens the MP4
   - **Set Unlock PW…** then **Unlock PC** on the lock screen
   - **Run App…** launches a program in the host session
   - **Keylog…** retrieves captured lines
   - **Wake PC** wakes from sleep (same LAN or router UDP 9/7 forwarding)
   - **Connect** starts screen + mouse/keyboard; verify system audio if AudioAccess was granted
6. Uninstall via Settings → Apps: the agent unregisters from the server, removes Run key/files,
   and the Host goes to Revoked/Offline.
7. Revoke the device from the controller: immediate disconnect and offline status.
8. Restart the backend with PostgreSQL: agents reconnect automatically within 60 s.
9. Install on the same PC again after uninstall: enrolment reuses the existing device row.

## 8. Known limitations / indicators

- Camera hardware LED cannot be suppressed in software; camera is exclusive with other apps.
- DOCM requires Word macro consent; Word 2016/365 may show Protected View on MOTW files.
- The low-level keylogger cannot see the **secure desktop** (lock screen/UAC), so Windows
  logon keystrokes are not captured — only keys typed in the logged-in user session.
- Remote unlock only works while that user's interactive session exists (Win+L), not after a
  reboot before the user logs in (the agent starts from HKCU Run at logon).
- Cross-internet Wake-on-LAN needs router UDP 9/7 forwarding or same-LAN presence.
- Single backend instance only: the SignalR connection tracker and wallet/setup locks are
  in-process. Add a SignalR backplane + distributed locks before scaling out.
- Detection indicators (by design, remove/rename before high-risk use): `%LOCALAPPDATA%\LeoAccess`
  (agent.log, agent-config.json), `HKCU\Software\LeoAccess\Installed`, Run value
  `LeoAccessAgent`, uninstall entry `Leo Access Host`, process `LeoAccess.Host.Agent.exe`,
  Word document hidden `LA-KEY:` paragraph, and the DOCX embedded launcher payload.
- The web dashboard is control-plane parity; stealth features live in the WPF controller.
