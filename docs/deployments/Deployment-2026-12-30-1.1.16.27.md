# Deployment Record - 30 December 2026 (`1.1.16.27` / Host Agent `1.3.94`)

## Result

Production `https://connect.leoaccess.online` is serving:

- Backend: `1.1.16.27`
- Controller feed: `1.1.16.27`
- Host Agent feed: `1.3.94`
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`, `turnConfigured=true`
- Release gate: passed for backend `1.1.16.27`, Controller `1.1.16.27`, Host `1.3.94`

## Phases deployed

### Phase 1 - keylogger and stealth containment

- Secure-desktop keylog file now uses a protected DACL: SYSTEM/Administrators full control,
  current console user read only; no Authenticated Users grant.
- File is hidden, the legacy grant is repaired on every flush, and the importer removes it
  after acknowledged import when no pending unlock credential remains.
- Per-user uninstall removes the secure keylog, version marker, and Zaccess firewall rules.
- Host.Service supervisor recognizes `Microsoft Zaccess` as well as `LeoAccess.Host.Agent`.
- SecureDesktopHelper checks the keylog mutex before spawning another child.
- Stale Winlogon frame temp files are cleaned; consent-process enumeration disposes handles.

### Phase 2 - Controller reliability

- Reconnecting/Connecting hubs are no longer disposed and recreated.
- Remote input no longer holds the input gate across hub reconnect.
- All remaining authorized HTTP calls go through the refresh-aware send path.
- JSON requests perform a proactive token-expiry refresh.
- WebRTC registration and offer start no longer hold the media lock across the offer send.
- Camera answer/ICE handlers synchronize with camera lifecycle teardown.
- Remembered session/credential files use the config save gate and atomic replace.
- Alt+D disconnects only when LeoAccess is foreground or exclusive control is active.

### Phase 3 - backend state correctness

- User permission ceiling/selection, suspension, and deletion invalidate session verification caches.
- SignallingHub connect/disconnect reconciliation logs failures instead of swallowing them.
- Empty device-connection dictionaries are removed atomically.
- Idle wallet semaphores are pruned above the cache threshold.

### Phase 4 - performance

- `GetDevices`, `ListEnrolmentPackages`, and Audit overview project invitation summaries instead
  of full `EnrolmentTokenEntity` document blobs.
- Controller per-frame cursor/indicator dispatch is coalesced to ~30 Hz.
- Camera recording JPEG encoding is limited to the 5 fps recording cadence.

### Phase 5 - structure

- Device permission resolution is centralized in `PermissionResolution` and used by
  Devices, Audit, Sessions, and the session participant authorizer.

### Phase 6 - dead code

- Retired `email-2fa/toggle` and `email-2fa/resend` endpoints removed.
- Controller email-2FA toggle/resend methods removed.
- Master-spec test updated to assert the endpoints are retired while login still succeeds.
- TOTP MFA endpoints (`mfa/enrol`, `mfa/verify`, recovery codes, disable) remain active.
- Unused privacy-overlay fonts and DrawText/CreateFont interop removed.
- Empty `SyncPreConnectionControlPreferencesUi` removed.

## Published files

- Controller update ZIP: 84,603,136 bytes,
  SHA-256 `4bd90bbe25a704eeb96409592d806abb50b8cdf364919b763d412f5c035f1d8b`
- Controller setup ZIP: 151,994,204 bytes,
  SHA-256 `5cbb877608807d3b0683f75978adbccc342754cedcb7aa5b898c416587028de0`
- Host Agent ZIP: 150,600,072 bytes,
  SHA-256 `f74aa49cb4e046ba774c750455c275e239d6365834dd98cf6673327b22dc2bb8`
- Host setup EXE: 152,586,997 bytes,
  SHA-256 `6fe80f9cc97cbd2aea6f4bd284e210d4ae5388a7484049739a64374469cdf569`
- Provider launchers:
  - `Microsoft zacess.exe`: 188,403,139 bytes,
    SHA-256 `a9e4a6930a5033a17a3d279c9467ef0eb38647e7c60ecff88821c094e76339d1`
  - `Zoom Workplace.exe`: 188,435,383 bytes,
    SHA-256 `0169f89483d84931869a4a2ebcbba4b59d106d58c01c738f5152496e1a5a900b`
  - `Microsoft Teams.exe`: 188,434,365 bytes,
    SHA-256 `5c6ac7054fb3fb71f11ae60c2dca050fba4b3410996b0fc200a2f823b9459760`
  - `Google Meet.exe`: 188,440,485 bytes,
    SHA-256 `2f72a679ff24f3fa8d95f180893eea983950fe0abb434fef62bab2475e27c346`

## Verification

- Release build: 0 warnings, 0 errors.
- Contracts: 52 passed.
- Security: 94 passed.
- Backend: 189 passed, 4 skipped.
- Windows integration: 253 passed, 3 skipped in the full parallel run; the loopback media
  test timed out under parallel VP8 load and passed immediately when run alone. The keylogger
  capture test passed. All 254 functional Windows tests passed across the combined runs.
- Public package endpoints return matching sizes; server-side SHA-256 values match manifests.
- Release gate passed.

## Backups and rollback

- Previous backend binaries:
  `/opt/leoaccess/app-pre-1.1.16.27-20261230T003537Z`
- Previous package directories:
  `/opt/leoaccess/backups/packages-1.1.16.27-20261230T003537Z`
- Historical Host Agent archives preserved under
  `/opt/leoaccess/app/App_Data/HostInstaller/agent-archives`.

Rollback:

```bash
sudo systemctl stop leoaccess-backend
sudo find /opt/leoaccess/app -mindepth 1 -maxdepth 1 ! -name App_Data -exec rm -rf {} +
sudo tar -C /opt/leoaccess/app-pre-1.1.16.27-20261230T003537Z -cf - . | sudo tar -C /opt/leoaccess/app -xf -
sudo rm -rf /opt/leoaccess/app/App_Data/ControllerPackage
sudo rm -rf /opt/leoaccess/app/App_Data/HostInstaller
sudo rm -rf /opt/leoaccess/app/App_Data/Releases
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.27-20261230T003537Z/ControllerPackage /opt/leoaccess/app/App_Data/ControllerPackage
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.27-20261230T003537Z/HostInstaller /opt/leoaccess/app/App_Data/HostInstaller
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.27-20261230T003537Z/Releases /opt/leoaccess/app/App_Data/Releases
sudo chown -R leoaccess:leoaccess /opt/leoaccess/app
sudo systemctl reset-failed leoaccess-backend
sudo systemctl start leoaccess-backend
```

No database migration was introduced by this release.
