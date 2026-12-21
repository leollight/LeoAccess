# Deployment Record — 21 December 2026 (`1.1.11.0` / Agent `1.3.34`)

## Result

Production is live on `https://connect.leoaccess.online`:

- Backend: `1.1.11.0` (`linux-arm64`, framework-dependent on .NET 10)
- Controller package: `1.1.11.0` (`win-x64`, development-unsigned)
- Host package and installer: `1.1.11.0` (`win-x64`)
- Per-user Host Agent: `1.3.34` (`win-x64`)
- Database: `leoaccess_prod`, `databaseReady=true`
- Server migration signing key: provisioned at
  `/opt/leoaccess/app/App_Data/server-migration-signing.key`, mode `0600`,
  owner/group `leoaccess:leoaccess`

## Source and verification

- Application commit: `c72acf1`
- Branch: `antigravity-remote-fixes`
- Full local suite before packaging: 542 passed / 7 skipped / 0 failed
- Debug and Release solution builds: 0 warnings / 0 errors
- GitHub Actions CI run `50885883408` passed on the application commit `c72acf1`
- External health: `status=ok`, `ready=true`, `databaseReady=true`, version `1.1.11.0`
- Migration signing log: `Loaded the dedicated server migration signing key from ...`
- Anonymous storage endpoints: `/api/health/storage` and
  `/api/health/storage/dashboard` return HTTP 401; administrator authorization is enforced.
- Administrator contact endpoint returns the configured default contact details.

## Published files

- Controller update ZIP: 84,660,915 bytes,
  SHA-256 `26133980187d3dcf58989ef72eaa78bc3d7246de499c66b816bfd755ee4d1620`
- Controller setup ZIP: 152,188,737 bytes,
  SHA-256 `285d8256d67a0bb15a0219999953b8f71493f0b422b9d6055d618749ee1151e8`
- Host Agent ZIP: 73,315,805 bytes,
  SHA-256 `1e4fc0887bc74d39fb0d60389042792b077155627ab8e95c47fa01108ac1af00`
- Host installer: 152,689,380 bytes,
  SHA-256 `62871b4c9b0526f87299ba27c73a2b917473a745511551aa1b89bc099b1fd104`

The package files on the server were re-hashed and matched the published release
manifest. The update download endpoint and Host Agent manifest returned HTTP 200.

## Backups and rollback

Before the switch:

- Database: `/var/backups/leoaccess/leoaccess_prod-pre-1111-20261221T192410Z.dump`
- Previous binaries: `/var/backups/leoaccess/app-bin-pre-1111-20261221T192410Z.tar.gz`
- Previous full application tree:
  `/opt/leoaccess/app-pre-1111-20261221T192410Z`
- Previous package directories were replaced under `App_Data`; the full pre-deploy tree
  retains the previous Controller, Host and Releases directories.

Rollback:

```bash
sudo systemctl stop leoaccess-backend
sudo mv /opt/leoaccess/app /opt/leoaccess/app-failed-1.1.11.0
sudo mv /opt/leoaccess/app-pre-1111-20261221T192410Z /opt/leoaccess/app
sudo systemctl reset-failed leoaccess-backend
sudo systemctl start leoaccess-backend
```

The database restore is only required if a future schema change makes it necessary.
No user data, administrator contact settings, or existing Host data was deleted.

## Notes

- `Relay__PublicBaseUrl=https://connect.leoaccess.online` is already set in
  `/etc/leoaccess/leoaccess.env`; public links, update downloads and contact endpoints use
  the domain rather than the raw server IP.
- Packages remain development-unsigned. SHA-256 manifests and byte counts are the
  integrity mechanism until a code-signing certificate is available.
- Privacy Screen still needs the documented physical two-computer acceptance test for
  hardware-cursor and third-party capture-path isolation.

## Rollback path to previous release

The previous release remains available through the pre-deploy full tree and database dump.
The previous published feed is preserved in the pre-deploy `App_Data/Releases` directory.
