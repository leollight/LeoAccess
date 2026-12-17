# Production Deployment, Upgrade, Rollback & Security Checklist

> **Release Decision Gate:** Stage 2E build is **`READY WITH DOCUMENTED LIMITATIONS`**. Complete Section 6 and [TwoPcAndCoturnTestChecklist.md](TwoPcAndCoturnTestChecklist.md) on your staging/target hosts before marking a live rollout `VERIFIED`.
>
> **2026-12-17 development release (Controller/backend `1.1.9.2`, Agent `1.3.0`, unsigned):** Backend deployed to production with pre-deploy database and app backups; Controller package, update feed, and per-user Agent ZIP staged and hash-verified; database permissions restored to `5951`; temporary upload endpoint and diagnostic scripts removed. Automated Contracts/Security/Backend suites pass (35/35, 70/70, 146/150 with 4 skips). Windows integration suite passes 201/205 (3 external/Coturn skips) with one order-dependent VP8-decode flake (`NextUpdateFeatureTests.TestRemoteControl...`) that passes in isolation and when its class runs alone. **Two-computer acceptance is still BLOCKED** because the reference Host `DESKTOP-619J3PN` is powered off/offline; do not mark that section verified until it runs.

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
3. [ ] Apply EF Core migrations (`dotnet ef database update --project src/LeoAccess.Infrastructure --startup-project src/LeoAccess.Backend`).
4. [ ] Deploy binaries, restart `leoaccess-backend`, verify `GET https://<domain>/api/health` returns `200 OK`, `version: "1.0.0-stage2e"`, `databaseReady: true`, `turnConfigured: true`.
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
