# Deployment Record - 22 December 2026 (`1.1.13.0` / Agent `1.3.34`)

## Result

Production is live on `https://connect.leoaccess.online`:

- Backend: `1.1.13.0` (`linux-arm64`, framework-dependent on .NET 10)
- Controller package: `1.1.13.0` (`win-x64`, development-unsigned)
- Host package and installer: `1.1.12.0` (`win-x64`, unchanged)
- Per-user Host Agent: `1.3.34` (`win-x64`, unchanged)
- Database: `leoaccess_prod`, `databaseReady=true`
- Schema: unchanged; no EF migration was applied
- External health: `status=ok`, `ready=true`, `databaseReady=true`, version `1.1.13.0`
- No backend error/exception entries were logged after the switch

## Source and verification

- Application commit: `7acee71`
- Branch: `antigravity-remote-fixes`
- Full local verification: 544 passed / 7 skipped / 0 failed
- Debug and Release solution builds: 0 warnings / 0 errors
- Windows integration suite passed in full on rerun: 222 passed / 3 skipped
- Controller update and setup endpoints returned HTTP 200 and matched the published byte counts and SHA-256 values

## Published files

- Controller update ZIP: 84,680,682 bytes,
  SHA-256 `43283eb6db84b36fdf2b426eb241cb4b3b66119ca0c6229fc0ad19a2a3c123ec`
- Controller setup ZIP: 152,212,075 bytes,
  SHA-256 `066e40390edba606bb05e5cac5aeb57252acfd88b6f51b008ec3f08b6e8f1823`
- Host installer: 152,694,990 bytes, unchanged from `1.1.12.0`
- Host Agent ZIP: 73,319,388 bytes,
  SHA-256 `c65fbb6841b8566888d108ede1877f8923d991a6249974b045113353d1f6fb58`

The Host package/Agent were deliberately left at `1.1.12.0` / `1.3.34` so this
Controller/backend release does not restart existing Hosts or change Host trust.

## Backups and rollback

Before the switch:

- Database: `/var/backups/leoaccess/leoaccess_prod-pre-1113-20261222T181243Z.dump`
  (7,200,576 bytes plus `.sha256`)
- Previous full application tree: `/opt/leoaccess/app-pre-1113-20261222T181243Z`
- Previous package directories: `ControllerPackage.bak-1113-20261222T181243Z`,
  `HostInstaller.bak-1113-20261222T181243Z`, `Releases.bak-1113-20261222T181243Z`

Rollback:

```bash
sudo systemctl stop leoaccess-backend
sudo mv /opt/leoaccess/app /opt/leoaccess/app-failed-1.1.13.0
sudo mv /opt/leoaccess/app-pre-1113-20261222T181243Z /opt/leoaccess/app
sudo systemctl reset-failed leoaccess-backend
sudo systemctl start leoaccess-backend
```

No database restore is required for an application rollback because the schema is
unchanged.

## Notes

- `Relay__PublicBaseUrl=https://connect.leoaccess.online` remains set in
  `/etc/leoaccess/leoaccess.env`.
- Packages remain development-unsigned and rely on SHA-256 manifests.
- Existing Host access is preserved; the Host Agent auto-update path remains enabled.
- Privacy Mode still needs the documented physical two-computer hardware-cursor test.
