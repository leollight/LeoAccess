# Deployment Record - 20 December 2026 (`1.1.10.0` / Agent `1.3.33`)

## Result

Production is live on `https://connect.leoaccess.online`:

- Backend: `1.1.10.0` (`linux-arm64`, framework-dependent on .NET 10)
- Controller package: `1.1.10.0` (`win-x64`, development-unsigned)
- Host package and installer: `1.1.10.0` (`win-x64`)
- Per-user Host Agent: `1.3.33` (`win-x64`)
- Database: `leoaccess_prod`, `databaseReady=true`

The server is Oracle `aarch64`; the first backend publish was incorrectly built for
`linux-x64` and was rejected by the CLR. The previous application was restored, the
backend was republished for `linux-arm64`, and the switch was then completed. No data
was lost and no database migration was required.

## Source and verification

- Application commit for the deployed binaries: `324fa36`
- Repository HEAD after CI-only test stabilization: `ef761ee`
- Local full suite: 507 passed / 7 skipped / 0 failed
- GitHub Actions CI: run `50688368248`, success, exact HEAD `ef761ee`
- External health: `status=ok`, `ready=true`, `databaseReady=true`, version `1.1.10.0`
- Dashboard: `https://connect.leoaccess.online/` returns HTTP 200
- Controller update download: 84,637,252 bytes,
  SHA-256 `7f98eeda5828ed40ac3824f12fe067875baffdffd2c5aa9e3022c53211a24776`
- Controller setup download: 152,159,437 bytes,
  SHA-256 `070afd119f139c3e48cb87e94f76fd5651d066935602996cffe8ffd92290eb09`
- Host Agent package: 73,309,374 bytes,
  SHA-256 `7cc0a79fb25520e75b732eb5ea0a14e3014f2bae6ec786dad9ba53c0a349d981`
- Host installer: 72,035,447 bytes,
  SHA-256 `164c7444e07eef0a73425f39c3e174fda94fac5b91377598202dde75199aea7c`

The downloaded Controller update ZIP was re-hashed after download and matched the
published feed exactly.

## Backups and rollback

Before the switch:

- Database: `/var/backups/leoaccess/leoaccess_prod-pre-1110-20261220T220502Z.dump`
  with a `.sha256` sidecar.
- Current application binaries: `/var/backups/leoaccess/app-bin-pre-1110-20261220T220502Z.tar.gz`
  with a `.sha256` sidecar. `App_Data` was preserved separately.
- Previous full application tree: `/opt/leoaccess/app-pre-1110-20261220T220711Z`.
- Previous package directories inside the live `App_Data`:
  `ControllerPackage.bak-1110-20261220T220711Z`,
  `HostInstaller.bak-1110-20261220T220711Z`, and
  `Releases.bak-1110-20261220T220711Z`.

If rollback is required:

```bash
sudo systemctl stop leoaccess-backend
sudo mv /opt/leoaccess/app /opt/leoaccess/app-failed-1.1.10.0
sudo mv /opt/leoaccess/app-pre-1110-20261220T220711Z /opt/leoaccess/app
sudo systemctl reset-failed leoaccess-backend
sudo systemctl start leoaccess-backend
```

The old application tree includes its original `App_Data`; the database restore should
only be used if a future schema change requires it. No existing backup or package was
deleted during this deployment.
