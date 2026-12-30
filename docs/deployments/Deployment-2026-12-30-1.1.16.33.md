# Deployment Record - 30 December 2026 (1.1.16.33 / Host Agent 1.3.99)

## Result

Production `https://connect.leoaccess.online` is serving:

- Backend: `1.1.16.33`
- Controller feed: `1.1.16.33`
- Host Agent feed: `1.3.99`
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`,
  `turnConfigured=true`, `stepUpEnforced=false`
- Release gate: passed for backend `1.1.16.33`, Controller `1.1.16.33`, Host `1.3.99`

No database migration was introduced by this release.

## Controller maintainability

- `MainWindow` now has a central `RunUiActionAsync` safe entry point and
  `ReportUiException` reporter.
- WPF `DispatcherUnhandledException` now logs every unhandled UI exception,
  reports it non-fatally, and marks it handled so an async-void event handler
  cannot terminate the Controller.
- The help/diagnostics panel moved to `MainWindow.HelpDiagnostics.cs`.
- The software-update panel moved to `MainWindow.SoftwareUpdates.cs`.
- `SessionClient` was split without behavior changes into:
  - `SessionClient.Api.cs`
  - `SessionClient.Signalling.cs`
  - `SessionClient.Recovery.cs`
  - `SessionClient.Media.cs`
- `SessionClient.cs` dropped from roughly 4,400 lines to roughly 2,500.

## Media and cleanup

- `IsolatedVp8VideoDecoder.Decode` now captures the reader locally before
  dispatching the read, observes a timed-out task's fault, and kills the child
  on timeout.
- Legacy `StartCameraStream` remains obsolete but callable. Production
  Controller telemetry still shows mostly `1.1.9.x`, `1.0.0`, and one
  `1.1.16.30`; it is not safe to remove yet.
- `InvitationPackageHashBackfillService` remains. New invitations can still
  receive a null hash if the staged host package hash is unavailable, so the
  idempotent backfill is still the safety net.
- All `docs/Stage2*.md` historical reports moved to `docs/archive/`; docs link
  validation found no broken local Markdown targets.

## Published files

- Controller update ZIP: `84,615,823` bytes,
  SHA-256 `fb9e9e77cfc23ad8cef2d38b638881aedadf5035f9a1c911a9d66832f3e9c8bc`
- Controller setup ZIP: `152,012,289` bytes,
  SHA-256 `4dbc16ff3df49b3535c5c5e044dc7c7271b1f8a51c7580a835ebabab0d875a4e`
- Host Agent ZIP: `150,621,447` bytes,
  SHA-256 `e863e1876e81ad8fe966f7860cdd9b26f7d289872408dd2d1477c040eddb58b3`
- Host setup EXE: `152,603,669` bytes,
  SHA-256 `876cf7bd0cb3379254c96fe2583b9085ac3ed1d033c368546d3f524bdd196e25`
- Backend release tarball: `30,578,231` bytes,
  SHA-256 `37dfe493bb729c95f7a202e2decd79bb24b60b4ce1d285878499efc086d6f1cc`
- Package release tarball: `1,555,194,145` bytes,
  SHA-256 `5d4fb3b8aeac705fbd58240c33e32a6cca43acf14691fa198093239a8e4a6338`

## Verification

- Release build: 0 warnings, 0 errors.
- Contracts: 52 passed.
- Security: 94 passed.
- Backend: 190 passed, 4 skipped.
- Windows integration: 254 passed, 3 skipped.
- Release gate passed.
- No database migration was required.

## Backups and rollback

- Previous backend binaries:
  `/opt/leoaccess/app-pre-1.1.16.33-20261230T143729Z`
- Previous package directories:
  `/opt/leoaccess/backups/packages-1.1.16.33-20261230T143729Z`
- Pre-migration database backup from `1.1.16.32` remains:
  `/var/backups/leoaccess/leoaccess_prod-pre-1.1.16.32.dump`

Binary rollback:

```bash
sudo systemctl stop leoaccess-backend
sudo find /opt/leoaccess/app -mindepth 1 -maxdepth 1 ! -name App_Data -exec rm -rf {} +
sudo tar -C /opt/leoaccess/app-pre-1.1.16.33-20261230T143729Z -cf - . | sudo tar -C /opt/leoaccess/app -xf -
sudo rm -rf /opt/leoaccess/app/App_Data/ControllerPackage
sudo rm -rf /opt/leoaccess/app/App_Data/HostInstaller
sudo rm -rf /opt/leoaccess/app/App_Data/Releases
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.33-20261230T143729Z/ControllerPackage /opt/leoaccess/app/App_Data/ControllerPackage
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.33-20261230T143729Z/HostInstaller /opt/leoaccess/app/App_Data/HostInstaller
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.33-20261230T143729Z/Releases /opt/leoaccess/app/App_Data/Releases
sudo chown -R leoaccess:leoaccess /opt/leoaccess/app
sudo systemctl reset-failed leoaccess-backend
sudo systemctl start leoaccess-backend
```

## Next

- `1.2.0`: Host runtime unification behind a feature flag with the parity
  matrix, including pre-login/no-interactive-user lock-screen coverage.
- Remove legacy `StartCameraStream` only after `1.1.9.x` Controllers disappear.
- Hardware-accelerated or lock-free VP8/H.264 and Authenticode signing remain
  future work.
