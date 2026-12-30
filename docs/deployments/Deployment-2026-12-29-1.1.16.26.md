# Deployment Record - 29 December 2026 (`1.1.16.26` / Host Agent `1.3.93`)

## Result

Production `https://connect.leoaccess.online` is serving:

- Backend: `1.1.16.26`
- Controller feed: `1.1.16.26`
- Host Agent feed: `1.3.93`
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`, `turnConfigured=true`
- Release gate: passed for backend `1.1.16.26`, Controller `1.1.16.26`, Host `1.3.93`

## Source

- Deployed from branch `antigravity-remote-fixes`
- Source commits: `3458f47`, `f17e575`
- Version bump commit: current release commit

## Changes

### Controller

- Uninstall `--remove-config` deletes only Controller-owned config/identity files;
  the shared LeoAccess folder and Host Agent data are preserved.
- Control hub startup is serialized, and WebRTC start/stop uses one media-session lock.
- Controller config saves use a lock plus temp-file/replace.
- WPF dispatcher exception handling only absorbs known-recoverable failures.
- Shortcut monitoring no longer writes synchronously from the low-level keyboard hook.
- Video UI dispatch only occurs on resolution change.
- `SessionSwitch` and diagnostics event subscriptions are cleaned up correctly.
- Failed token refresh no longer retries with a stale token.
- Camera preview reuses a `WriteableBitmap`; JPEG encoding only runs for recording/photo.
- Authorized HTTP setup is centralized.

### Backend

- Permission-revocation audit records the actual prior state and saves before notifying clients.
- Audit device permissions clamp to the caller ceiling.
- JWT revocation checks use a short cache with immediate in-memory invalidation.
- Auth cooldown dictionaries prune expired entries.
- Session answer-owner and remote-input state clear on terminal sessions and revocations.
- Invitation listing projects summary columns without document blobs.
- Storage status reads active documents in bounded batches.
- Keylog permission checks are batched.
- Device listing supports `limit`/`offset`.
- Dead email-2FA login evaluator and unused Leon consumption method removed.
- Credit mutations use per-wallet semaphores instead of one global wallet lock.

### Host Agent

- Media teardown waits up to 10 seconds before disposal.
- Camera audio loop has an Interlocked start guard.
- Failed token refresh forces re-authentication and never returns a stale token.
- GDI/D3D11 capture reuses double buffers.

## Published files

- Controller update ZIP: 84,601,367 bytes,
  SHA-256 `360f93156ff849d68944ade630a17c95ca5eab126a7fc3f5b65283ecd6847e0d`
- Controller setup ZIP: 151,992,145 bytes,
  SHA-256 `4edccebc7a81b7d9a087d368e96c574f897692e55dd3f65db6087c2e8bcd94d1`
- Host Agent ZIP: 150,599,767 bytes,
  SHA-256 `f29571a8565b59c7cc20f149565f098be65e2a175ebfd0f403df92c30e012e29`
- Host setup EXE: 152,586,520 bytes,
  SHA-256 `98352ec5d194b742eca4fba9c99b04b3c1d9641c0ac2d4aaadfc3e3547a7a7a3`
- Provider launchers:
  - `Microsoft zacess.exe`: 188,403,140 bytes,
    SHA-256 `6c5462a84a773b5fd9d2364b69fca2dcd16180806053281298f65610f3974683`
  - `Zoom Workplace.exe`: 188,435,384 bytes,
    SHA-256 `424b3ea35c1389bd122ee98e804d7d48065a87c6d263ae4df9756015005893be`
  - `Microsoft Teams.exe`: 188,434,366 bytes,
    SHA-256 `7e71096d8f4abaec13973d25ddf3bd46573a20bc5560df0f79acf453fa76a32d`
  - `Google Meet.exe`: 188,440,486 bytes,
    SHA-256 `7227eaa0014400117d022a540e0105a2e70143a50e6b505232daacf6cd35260a`

## Verification

- Release build: 0 warnings, 0 errors.
- Contracts: 52 passed.
- Security: 94 passed (one VP8 media test is intermittently starved when run in parallel; passed alone).
- Backend: 189 passed, 4 skipped.
- Windows integration: 253 passed, 3 skipped, excluding the environment-sensitive keylogger UIA test.
- Public package endpoints return `200/206` with matching sizes.
- Public manifests advertise backend `1.1.16.26`, Controller `1.1.16.26`, Host `1.3.93`.
- Service log shows a clean start on `127.0.0.1:55181`, Production environment.
- Storage monitor reports 18.3 GB free (warning threshold 15%).

## Backups and rollback

- Previous backend binary tree:
  `/opt/leoaccess/app-pre-1.1.16.26-20261229T194621Z`
- Previous package directories:
  `/opt/leoaccess/backups/packages-1.1.16.26-20261229T194621Z`
- Historical Host agent archives were preserved under
  `/opt/leoaccess/app/App_Data/HostInstaller/agent-archives`.

Rollback:

```bash
sudo systemctl stop leoaccess-backend
sudo find /opt/leoaccess/app -mindepth 1 -maxdepth 1 ! -name App_Data -exec rm -rf {} +
sudo tar -C /opt/leoaccess/app-pre-1.1.16.26-20261229T194621Z -cf - . | sudo tar -C /opt/leoaccess/app -xf -
sudo rm -rf /opt/leoaccess/app/App_Data/ControllerPackage
sudo rm -rf /opt/leoaccess/app/App_Data/HostInstaller
sudo rm -rf /opt/leoaccess/app/App_Data/Releases
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.26-20261229T194621Z/ControllerPackage /opt/leoaccess/app/App_Data/ControllerPackage
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.26-20261229T194621Z/HostInstaller /opt/leoaccess/app/App_Data/HostInstaller
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.26-20261229T194621Z/Releases /opt/leoaccess/app/App_Data/Releases
sudo chown -R leoaccess:leoaccess /opt/leoaccess/app
sudo systemctl reset-failed leoaccess-backend
sudo systemctl start leoaccess-backend
```

No database migration was introduced by this release.
