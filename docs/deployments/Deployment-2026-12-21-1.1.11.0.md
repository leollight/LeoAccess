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

- Application commit: `f85aa50`
- Branch: `antigravity-remote-fixes`
- Full local suite before packaging: 542 passed / 7 skipped / 0 failed
- Debug and Release solution builds: 0 warnings / 0 errors
- GitHub Actions CI run `50891077224` passed on the final application commit `f85aa50`
- External health: `status=ok`, `ready=true`, `databaseReady=true`, version `1.1.11.0`
- Migration signing log: `Loaded the dedicated server migration signing key from ...`
- Anonymous storage endpoints: `/api/health/storage` and
  `/api/health/storage/dashboard` return HTTP 401; administrator authorization is enforced.
- Administrator contact endpoint returns the configured default contact details.

## Published files

- Controller update ZIP: 84,660,957 bytes,
  SHA-256 `3f474faa184cf0628744ba5c3d61a4d232ab22d8726d88397a32176c89902a61`
- Controller setup ZIP: 152,188,636 bytes,
  SHA-256 `24d0378676f2d21b018b31ad1791106cf59e202c1bba5c7da89c3fa491a89c65`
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
