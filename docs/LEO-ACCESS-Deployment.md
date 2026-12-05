# LEO ACCESS — Deployment & Release Runbook

## 1. Backend (control plane)

Requirements: Ubuntu 22.04+ / Windows Server, .NET 10 ASP.NET runtime, PostgreSQL 16+.

1. Publish: `dotnet publish src/LeoAccess.Backend -c Release -r linux-x64 --self-contained -o app`
2. Configure `appsettings.Production.json` (see `deployment/vps/server.production.example.json`):
   - `ConnectionStrings__DefaultConnection` (PostgreSQL)
   - `Security__SessionSecret` (>= 32 chars, random, server-only)
   - `Relay__Host/Realm/SharedSecret`, `Relay__PublicBaseUrl` (https)
   - `Security__RequireEmailVerification`, SMTP settings
3. Run behind nginx with HTTPS; forward `X-Forwarded-For/Proto` and set
   `ReverseProxy__KnownProxies` (or `TrustLoopback=true`).
4. Apply migrations: `Database__AutoMigrateOnStartup=true` on first boot.

## 2. TURN (media relay, cross-network sessions)

1. Install coturn; `turnserver.conf` from `deployment/vps/turnserver.conf.template`.
2. `use-auth-secret`, `static-auth-secret=<32+ chars>` — the same value on the backend
   (`Relay__SharedSecret`).
3. Open UDP/TCP 3478 and TLS 5349; set `Relay__TlsPort` and cert paths (Let's Encrypt).
4. Verify: `scripts/Test-ExternalDeploymentReadiness.ps1` and a two-network session test.

## 3. Host agent payload

1. `powershell -File scripts\Build-HostAgentPayload.ps1`
2. Copy `src\LeoAccess.Backend\App_Data\HostInstaller\LeoAccess.Host.Agent.zip` to the
   server's staging folder (`HostPackage__Directory`).
3. The invitation document macro downloads `GET /install/{token}` → zip → extracts →
   runs `LeoAccess.Host.Agent.exe --install --server <https> --enroll <token>`.

## 4. Controller installer

Build/publish `src/LeoAccess.Controller.Installer` (per-user), distribute with the
`/download/controller` page or directly. Controllers activate with Administrator-issued
activation keys.

## 5. Code signing (when the EV/OV certificate is available)

1. Install the certificate in the `CurrentUser\My` store on the build machine.
2. `powershell -File scripts\Invoke-ArtifactSigning.ps1 -Mode Production -Thumbprint <thumb>`
   — signs and RFC3161-timestamps the controller installer and host agent payload.
3. Set `HostBuilder__RequireSigning=true` in the backend staging config so downloads
   enforce signatures.
4. Until then, builds are `Development`/unsigned — SmartScreen may appear for browsers;
   the document→PowerShell path usually avoids MOTW prompts.

## 6. Acceptance checklist (two PCs)

1. Admin setup, controller activation, credits visible.
2. Generate a DOCM invitation with document content; send it to PC B.
3. PC B opens the document → enables content → agent installs silently (no UAC).
4. PC B appears Online; activity switches Active↔Idle.
5. Controller: screen view, mouse/keyboard, launch app, keylog retrieval, camera photo,
   Wake-on-LAN from sleep, remote unlock, uninstall via Settings → Apps.
6. Revoke the invitation/device; verify immediate disconnect and offline status.

## 7. Known limitations

- Camera hardware LED cannot be suppressed in software.
- Word shows its "Enable Content" bar for DOCM (by design).
- Cross-internet Wake-on-LAN needs router UDP 9/7 forwarding or same-LAN presence.
- Web dashboard bundle rebuild requires Node.js (`npm ci && npm run build` in
  `web/RemoteDesktop.WebDashboard`) and copying `dist/` into `wwwroot/`.
