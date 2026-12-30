# Deployment Record - 23 December 2026 (`1.1.14.0` / Agent `1.3.34`)

## Result

Production is live on `https://connect.leoaccess.online`:

- Backend: `1.1.14.0` (`linux-arm64`, framework-dependent on .NET 10)
- Controller package: `1.1.14.0` (`win-x64`, development-unsigned)
- Host package and installer: `1.1.12.0` (`win-x64`, unchanged)
- Per-user Host Agent: `1.3.34` (`win-x64`, unchanged)
- Database: `leoaccess_prod`, `databaseReady=true`
- Schema: unchanged; no EF migration was applied
- External health: `status=ok`, `ready=true`, `databaseReady=true`, version `1.1.14.0`
- No backend error/exception entries were logged after the switch

## Source and verification

- Application commit: `da210d1`
- Branch: `antigravity-remote-fixes`
- Full local verification: 545 passed / 7 skipped / 0 failed
- Debug and Release solution builds: 0 warnings / 0 errors
- Windows integration suite passed in full on rerun: 223 passed / 3 skipped
- Controller update and setup endpoints returned HTTP 200 and matched the published byte counts and SHA-256 values

## Published files

- Controller update ZIP: 84,691,637 bytes,
  SHA-256 `af9c03da0c4a6381ae3175a6bb20d2d2b99011a6c2edb85178418ff04ea97608`
- Controller setup ZIP: 152,223,249 bytes,
  SHA-256 `9682bcc0443e93ad755ebb272c5f14d9608b45be1bb14ccb8148024315b5143b`
- Backend deployment tarball: 30,451,460 bytes,
  SHA-256 `253c8ba90e3d693f7cf6696c511ef7b4bd5142e8360a556d4f87ce450cb8bf9f`
- Controller package tarball: 151,426,752 bytes,
  SHA-256 `6964326f08908c84958283815df6caafdf462400cf77e4ef94cd7f8cb7f06b6d`

The Host package/Agent were deliberately left at `1.1.12.0` / `1.3.34` so this
Controller/backend release does not restart existing Hosts or change Host trust.

## Backups and rollback

Before the switch:

- Database: `/var/backups/leoaccess/leoaccess_prod-pre-1114-20261223T000504Z.dump`
  (6.8 MB plus `.sha256`; SHA-256
  `72b11c8d9538a5a0b067284c7ecd0c6000b690dec3a9842dc2fd6641c30a6b23`)
- Previous backend binaries: `/opt/leoaccess/app-pre-1114-20261223T000504Z`
- Previous Controller package: `App_Data/ControllerPackage.bak-1114-20261223T000504Z`
- Previous release feed: `App_Data/Releases.bak-1114-20261223T000504Z`
- Live `App_Data` was preserved in place on the new backend tree.

Rollback:

```bash
sudo systemctl stop leoaccess-backend
sudo mv /opt/leoaccess/app /opt/leoaccess/app-failed-1.1.14.0
sudo mv /opt/leoaccess/app-pre-1114-20261223T000504Z /opt/leoaccess/app
sudo mv /opt/leoaccess/app-failed-1.1.14.0/App_Data /opt/leoaccess/app/App_Data
sudo rm -rf /opt/leoaccess/app/App_Data/ControllerPackage
sudo mv /opt/leoaccess/app/App_Data/ControllerPackage.bak-1114-20261223T000504Z /opt/leoaccess/app/App_Data/ControllerPackage
sudo rm -rf /opt/leoaccess/app/App_Data/Releases
sudo mv /opt/leoaccess/app/App_Data/Releases.bak-1114-20261223T000504Z /opt/leoaccess/app/App_Data/Releases
sudo chown -R leoaccess:leoaccess /opt/leoaccess/app
sudo systemctl reset-failed leoaccess-backend
sudo systemctl start leoaccess-backend
```

No database restore is required for an application rollback because the schema is
unchanged.

## Notes

- `Relay__PublicBaseUrl=https://connect.leoaccess.online` remains set in
  `/etc/leoaccess/leoaccess.env`.
- Packages remain development-unsigned and rely on SHA-256 manifests.
- File encryption is now account-wide and PIN-gated in every user's Settings; existing
  per-Host vault files remain readable for backward compatibility.
- Existing Host access is preserved; the Host Agent auto-update path remains enabled.
