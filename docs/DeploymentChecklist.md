# Production Deployment, Upgrade, Rollback & Security Checklist

> **Release Decision Gate:** Stage 2E build is **`READY WITH DOCUMENTED LIMITATIONS`**. Complete Section 6 and [TwoPcAndCoturnTestChecklist.md](TwoPcAndCoturnTestChecklist.md) on your staging/target hosts before marking a live rollout `VERIFIED`.
>
> **2026-12-19 development release (Controller/backend/Host `1.1.9.9`, Agent `1.3.32`, unsigned):** Backend, Controller package/update feed, Host package and Agent ZIP are staged/hash-verified; the production backend is healthy. The deterministic suites must be recorded from the latest run; the reference Host `DESKTOP-619J3PN` was offline overnight, so the final live lock-screen and Windows-shortcut pass remains pending. Lock-screen frames were captured live on Agent `1.3.19`; the real Agent/WebRTC/SendInput loopback Notepad keyboard/mouse pass is recorded in the release notes. Do not mark two-computer acceptance verified until the Host is awake.

## 1. Pre-Deployment Configuration & Infrastructure
- [ ] PostgreSQL 16/17+ provisioned with least-privilege application role (not superuser). See [ConfigurationReference.md](ConfigurationReference.md).
- [ ] Signing key pre-provisioned (`SESSION_SIGNING_KEY_PATH` / `/var/lib/leoaccess/session-signing.key`, mode `0600`, >= 32 random bytes; live keys are never bundled in archives).
- [ ] `/etc/leoaccess/leoaccess.env` (mode `0600`) sets `ASPNETCORE_ENVIRONMENT=Production`, `REMOTEDESKTOP_DB`, `Relay__Host`, `Relay__Realm`, and `Relay__SharedSecret` (>= 32 chars).
- [ ] Coturn configured with matching `static-auth-secret`, TLS cert, `3478` UDP/TCP, `5349` TLS (if used), and UDP relay range open in cloud/host firewall.

## 2. Backend & Web Deployment
1. [ ] Back up existing DB before schema updates:
   - Linux VPS: `sudo bash deployment/vps/backup-postgres.sh /var/backups/leoaccess`
   - Windows DB host: `powershell -File .\scripts\Backup-Postgres.ps1 -Database leoaccess_prod -Username rd_app`
2. [ ] Build Release artifacts (`LeoAccess.Backend` + `web/LeoAccess.WebDashboard` `npm install && npm run build`).
3. [ ] Deploy the backend with the staged, rollback-safe script (publish, pre-migration backup, migrations, atomic tree swap, health probe):
   - Linux VPS: `sudo bash deployment/vps/deploy-backend.sh <backend-domain>`
   - The script preserves an existing Certbot-managed HTTPS site; `LEOACCESS_FORCE_NGINX=1` is required to intentionally replace it.
4. [ ] Verify `GET https://<domain>/api/health` returns `200 OK`, `databaseReady: true`, the expected build `version`, and `turnConfigured: true`. Verify HTTPS is still active when the site was previously Certbot-managed.
5. [ ] Complete first-run admin setup and enable TOTP MFA + save recovery codes offline.

## 3. Host & Controller Packaging and Upgrade
1. [ ] Build self-contained packages (online NuGet restore required on clean machine):
   ```powershell
   # Preferred: one bundle build stages the per-user Agent, machine supervisor package,
   # Controller, backend, and verifies all manifests.
   pwsh ./installer/Build-DistributionBundle.ps1 -Configuration Release -Runtime win-x64 -BuildMode Development
   # Or individually (the per-user Agent ZIP is required by the invitation macro):
   pwsh ./scripts/Build-HostAgentPayload.ps1
   pwsh ./installer/Build-HostPackage.ps1 -Configuration Release -Runtime win-x64 -SelfContained -StageToBackend
   pwsh ./installer/Build-ControllerPackage.ps1 -Configuration Release -Runtime win-x64 -SelfContained
   ```
   Verify the Agent manifest reports 1.3.0 and the Controller/backend report 1.1.9.2.
2. [ ] Verify non-UAC version flags:
   ```powershell
   .\LeoAccess.Host.Installer.exe --version
   .\Payload\LeoAccess.Host.Service.exe --version
   ```
3. [ ] `[Administrator PowerShell]` Run staged fresh/upgrade install on staging Windows PC:
   ```powershell
   .\LeoAccess.Host.Installer.exe --bootstrap .\enrolment-bootstrap.json --silent
   .\scripts\Verify-WindowsHostInstall.ps1 -Action Check
   ```

## 4. Database & Service Rollback
1. [ ] Stop Backend before restoring DB (`sudo systemctl stop leoaccess-backend`).
2. [ ] Restore previous backend release artifacts.
   - Rollback trees under `/opt/leoaccess/app-pre-*` contain an `App_Data` symlink to `/var/lib/leoaccess/App_Data`; live packages, release feeds and storage history are outside the binary tree and need no manual move. `deploy-backend.sh` performs this rollback automatically after a failed start or health probe.
3. [ ] Only when schema/data rollback is needed, verify checksum and pass explicit force flag:
   - Linux VPS: `sudo bash deployment/vps/restore-postgres.sh /var/backups/leoaccess/<file>.dump --force`
   - Windows DB host: `powershell -File .\scripts\Restore-Postgres.ps1 -BackupFile <file>.dump -Database leoaccess_prod -Username rd_app -Force`
4. [ ] Start Backend and re-verify `/api/health`.

## 5. Security Verification
- [ ] Unauthenticated requests to `/api/devices`, `/api/audit`, `/api/sessions` return `401`.
- [ ] `Viewer` accounts get `403` on `/api/audit`, `/api/users`, and `/api/devices/enrolment-packages`.
- [ ] Invalid role (`SuperRoot`) in `POST /api/users` returns `400 BadRequest`.
- [ ] Untrusted (`PendingApproval`) or `Revoked` Controller workstations cannot start sessions.
- [ ] `%ProgramData%\LeoAccess\HostSecrets` restricts NTFS permissions exclusively to `SYSTEM` and `Administrators`.
- [ ] Installer logs (`%ProgramData%\LeoAccess\Logs\host-*.log`) contain zero raw JWTs, passwords, `enrolmentToken`, or `sharedSecret`.
