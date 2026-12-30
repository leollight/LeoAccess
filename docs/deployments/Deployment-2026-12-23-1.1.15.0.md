# Deployment Record - 23 December 2026 (`1.1.15.0` / Agent `1.3.34`)

## Result

Production is live on `https://connect.leoaccess.online`:

- Backend: `1.1.15.0` (`linux-arm64`, framework-dependent on .NET 10)
- Controller package: `1.1.15.0` (`win-x64`, development-unsigned)
- Host package and installer: `1.1.12.0` (`win-x64`, unchanged)
- Per-user Host Agent: `1.3.34` (`win-x64`, unchanged)
- Database: `leoaccess_prod`, `databaseReady=true`
- Schema: unchanged; no EF migration was applied
- External health: `status=ok`, `ready=true`, `databaseReady=true`, version `1.1.15.0`
- No backend error/exception entries were logged after the switch

## Source and verification

- Application commit: `a7ba3f3`
- Branch: `antigravity-remote-fixes`
- Full local verification: 545 passed / 7 skipped / 0 failed
- Debug and Release solution builds: 0 warnings / 0 errors
- Windows integration suite passed in full: 223 passed / 3 skipped
- Controller update and setup endpoints returned HTTP 200 and matched the published byte counts and SHA-256 values

## Published files

- Controller update ZIP: 84,695,304 bytes,
  SHA-256 `6ea618eb3c6f646a0c647c9af427df7c88f884562a6b305feddfe8ae1421567f`
- Controller setup ZIP: 152,226,745 bytes,
  SHA-256 `64ad9361c382508f89c0b78059c2bf030ddaaaebd9fb72cd151cf38ef1a1b8a2`
- Backend deployment tarball: 30,451,479 bytes,
  SHA-256 `ed27106f58de12ac04d620451bc6c528e12ea17854713659851644d235f03b1f`
- Controller package tarball: 151,429,160 bytes,
  SHA-256 `6c03763bf6983806332cf868bb205ac8107a189268e958c08db1aab5d84fedc8`

The Host package/Agent were deliberately left at `1.1.12.0` / `1.3.34` so this
Controller/backend release does not restart existing Hosts or change Host trust.

## Backups and rollback

Before the switch:

- Database: `/var/backups/leoaccess/leoaccess_prod-pre-1115-20261223T023020Z.dump`
  (6.8 MB plus `.sha256`; SHA-256
  `0eb74d46ca7638a25483d30009939d25004d60f0775460fd1c99c0e55898a1bc`)
- Previous backend binaries: `/opt/leoaccess/app-pre-1115-20261223T023020Z`
- Previous Controller package: `App_Data/ControllerPackage.bak-1115-20261223T023020Z`
- Previous release feed: `App_Data/Releases.bak-1115-20261223T023020Z`
- Live `App_Data` was preserved in place on the new backend tree.

Rollback:

```bash
sudo systemctl stop leoaccess-backend
sudo mv /opt/leoaccess/app /opt/leoaccess/app-failed-1.1.15.0
sudo mv /opt/leoaccess/app-pre-1115-20261223T023020Z /opt/leoaccess/app
sudo mv /opt/leoaccess/app-failed-1.1.15.0/App_Data /opt/leoaccess/app/App_Data
sudo rm -rf /opt/leoaccess/app/App_Data/ControllerPackage
sudo mv /opt/leoaccess/app/App_Data/ControllerPackage.bak-1115-20261223T023020Z /opt/leoaccess/app/App_Data/ControllerPackage
sudo rm -rf /opt/leoaccess/app/App_Data/Releases
sudo mv /opt/leoaccess/app/App_Data/Releases.bak-1115-20261223T023020Z /opt/leoaccess/app/App_Data/Releases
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
- File encryption still uses the account-wide vault from `1.1.14.0`; `1.1.15.0`
  adds current-PIN verification for changes and disabling, and resets to **Set PIN**
  after encryption is turned off.
- Existing Host access is preserved; the Host Agent auto-update path remains enabled.
