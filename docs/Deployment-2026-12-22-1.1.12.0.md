# Deployment Record - 22 December 2026 (`1.1.12.0` / Agent `1.3.34`)

## Result

Production is live on `https://connect.leoaccess.online`:

- Backend: `1.1.12.0` (`linux-arm64`, framework-dependent on .NET 10)
- Controller package: `1.1.12.0` (`win-x64`, development-unsigned)
- Host package and installer: `1.1.12.0` (`win-x64`)
- Per-user Host Agent: `1.3.34` (`win-x64`)
- Database: `leoaccess_prod`, `databaseReady=true`
- Migration: `20261222091827_Phase2PricingAndAccountCodes` applied
- Account codes: zero invalid rows; exactly one `001AB` for the primary administrator

## Source and verification

- Application commit: `c1cbdca`
- Branch: `antigravity-remote-fixes`
- Full local suite before packaging: 542 passed / 7 skipped / 0 failed
- Debug and Release solution builds: 0 warnings / 0 errors
- Migration tested against a disposable PostgreSQL 17 database before deployment: applied, rolled back, re-applied with seeded seven-character accounts; `001AB` and unique five-character codes were produced and the permanent-code trigger remained enforced.
- External health: `status=ok`, `ready=true`, `databaseReady=true`, version `1.1.12.0`
- External Controller update and setup downloads returned HTTP 200.
- Downloaded bytes matched the published SHA-256 values below.
- No backend error/exception entries were logged after the deploy switch.

## Published files

- Controller update ZIP: 84,674,740 bytes,
  SHA-256 `7126c4ad05d0a8e52b8d0054c56980aa23340dea0031dcef563b9e6e79700f58`
- Controller setup ZIP: 152,206,257 bytes,
  SHA-256 `366afbd529954b91b94daba0f74b6cf6bbd72518182a5aa54d5f3c65709d0db3`
- Host installer: 152,694,990 bytes,
  SHA-256 `6d424dcd58d4a3bedd7231263371dca1029c0bddac1a9bf2926dc620c2438b26`
- Host Agent ZIP: 73,319,388 bytes,
  SHA-256 `c65fbb6841b8566888d108ede1877f8923d991a6249974b045113353d1f6fb58`

The package files on the server were re-hashed and matched the published release
manifest. The update, setup, Host manifest and Host Agent manifest endpoints returned HTTP 200.

## Backups and rollback

Before the switch:

- Database: `/var/backups/leoaccess/leoaccess_prod-pre-1112-20261222T113616Z.dump`
  (7,350,426 bytes plus `.sha256`)
- Previous full application tree: `/opt/leoaccess/app-pre-1112-20261222T113616Z`
- Previous package directories: `ControllerPackage.bak-1112-20261222T113616Z`,
  `HostInstaller.bak-1112-20261222T113616Z`, `Releases.bak-1112-20261222T113616Z`
  inside `/opt/leoaccess/app/App_Data`

Rollback:

```bash
sudo systemctl stop leoaccess-backend
sudo mv /opt/leoaccess/app /opt/leoaccess/app-failed-1.1.12.0
sudo mv /opt/leoaccess/app-pre-1112-20261222T113616Z /opt/leoaccess/app
sudo systemctl reset-failed leoaccess-backend
sudo systemctl start leoaccess-backend
```

Because the migration rewrites AccountCodes and adds schema columns, a full
database rollback requires restoring the dump above while the backend is stopped.
Application-only rollback is suitable only for a quick service recovery; old binaries
must not create new accounts while the five-character constraint is active.

## Notes

- `Relay__PublicBaseUrl=https://connect.leoaccess.online` remains set in
  `/etc/leoaccess/leoaccess.env`.
- Packages remain development-unsigned. SHA-256 manifests and byte counts are the
  integrity mechanism until a code-signing certificate is available.
- Privacy Mode still needs the documented physical two-computer acceptance test for
  hardware-cursor and third-party capture-path isolation.
