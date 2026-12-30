# Deployment Record - 30 December 2026 (1.1.16.31 / Host Agent 1.3.98)

## Result

Production `https://connect.leoaccess.online` is serving:

- Backend: `1.1.16.31`
- Controller feed: `1.1.16.31`
- Host Agent feed: `1.3.98`
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`,
  `turnConfigured=true`, `stepUpEnforced=false`
- Release gate: passed for backend `1.1.16.31`, Controller `1.1.16.31`, Host `1.3.98`

## P0 fixes

### Host dispatch and reconnect

- Agent hub handlers no longer await unlock, camera recording, snapshots, or
  offers on the SignalR receive loop.
- Desktop offers/ICE and camera offers/ICE use separate bounded serialized
  queues with session/generation checks.
- ICE-config fetches have a 6-second timeout.
- `ControllerDisconnected` stops desktop capture/encoding/audio, disposes the
  webcam session, releases Exclusive Control and Privacy Screen, stops the
  preview publisher, and retains the session grant so a Controller that rejoins
  within the grace window can send a fresh offer without a Host hub reconnect.
- The desktop media bridge can recreate the peer after suspend while keeping
  `_activeSessionId` and permissions until `SessionRevoked`.

### Credits

- `ChargeConnectedSessionAsync` now returns `Charged`,
  `ExemptOrAlreadyCharged`, or `InsufficientCredits`.
- `TransitionSession` revokes an insufficient-credit connection, persists the
  end reason, invalidates SignalR verifications, notifies the Host, releases the
  reservation, and returns HTTP 402.

### Secure desktop

- Console `LocalAppData` is resolved from the console user token with
  `GetUserProfileDirectory` instead of assuming `C:\Users\<WTSUserName>`.
- The Windows password is delivered to the Winlogon helper over a random named
  pipe; it no longer touches disk or the child command line.
- Reparse points are checked on the target file as well as parent directories.
- Pipe clients have a 10-second request timeout and a four-client concurrency
  limit.
- The helper verifies the connecting Agent SHA-256 against a
  SYSTEM/Administrators-owned `secure-desktop-clients.json` in
  `%ProgramData%\LeoAccess`.
- The elevated Host installer and the elevated secure-desktop helper install
  path register the installed Agent hash. Older installs without a manifest keep
  the previous path/name compatibility checks until the next installer run.

### Coturn

- Replaced CIDR rules with Coturn 4.6.1 range syntax.
- Added IPv4-mapped IPv6 blocking, CGNAT, documentation, multicast and
  special-use IPv4 ranges.
- Removed the bare `denied-peer-ip=::` that denied every IPv4 peer.
- Live `/etc/turnserver.conf` was updated with backup
  `/etc/turnserver.conf.bak-ipv4mapped-20261230T123924Z`; `coturn.service` is
  active and healthy.

### Media and hygiene

- Camera disposal now times out capture/audio tasks and unsubscribes ICE/RTP
  handlers before closing the peer.
- Camera photo capture re-reads the preview capture under the camera lock.
- Desktop offers without `ViewScreen` permission no longer reserve the session
  ID before grant.
- `StartCameraStreamWithStepUp` added; the current Controller sends its step-up
  token. The legacy `StartCameraStream` remains for older Controllers.
- Repeat-invitation key rotation invalidates the JWT revocation/device cache.
- Removed duplicate process-termination calls in `HostInstallationEngine`.
- Removed the stale `ci/github-actions-ci.yml`; `.github/workflows/ci.yml` is
  the single workflow source.
- README links now point at `docs/archive/` and `docs/deployments/`.

## Published files

- Controller update ZIP: `84,614,693` bytes,
  SHA-256 `4821b6869cb93798152d2b2eb78f879b097492603d371c57d40e5054c1363c40`
- Controller setup ZIP: `152,011,252` bytes,
  SHA-256 `9fd19af753792ce802a332e3528b0efff57af1f4e56fd73816b86ea6a80b65ae`
- Host Agent ZIP: `150,620,169` bytes,
  SHA-256 `538b9f37c0bd236d76d8946e2fba2f47c47954867a9bb60006489339947637b1`
- Host setup EXE: `152,602,992` bytes,
  SHA-256 `be0bfb85d0f12c6ba16fa89c79079d132ae68288b0b5eb9af56a6062fb67bb76`
- Backend release tarball: `30,571,168` bytes,
  SHA-256 `2d0a6373ceb93625ea47a5e8b0f84332b4c79fdbc8e38ea411c8f8db16274cfa`
- Package release tarball: `1,555,190,919` bytes,
  SHA-256 `76a77f38da5f766586169ff3d8682d7d0b14533a78b6ea4ec5aae0b19f80c3de`

## Verification

- Release build: 0 warnings, 0 errors.
- Contracts: 52 passed.
- Security: 94 passed.
- Backend: 189 passed, 4 skipped.
- Windows integration: 254 passed, 3 skipped.
- Coturn service active after the live config reload.
- No database migration was introduced by this release.
- Release gate passed.

## Backups and rollback

- Previous backend binaries:
  `/opt/leoaccess/app-pre-1.1.16.31-20261230T125247Z` (pre-1.1.16.31)
- Previous package directories:
  `/opt/leoaccess/backups/packages-1.1.16.31-20261230T125247Z` (pre-1.1.16.31)
- Coturn config backup:
  `/etc/turnserver.conf.bak-ipv4mapped-20261230T123924Z`

Rollback:

```bash
sudo systemctl stop leoaccess-backend
sudo find /opt/leoaccess/app -mindepth 1 -maxdepth 1 ! -name App_Data -exec rm -rf {} +
sudo tar -C /opt/leoaccess/app-pre-1.1.16.31-20261230T125247Z -cf - . | sudo tar -C /opt/leoaccess/app -xf -
sudo rm -rf /opt/leoaccess/app/App_Data/ControllerPackage
sudo rm -rf /opt/leoaccess/app/App_Data/HostInstaller
sudo rm -rf /opt/leoaccess/app/App_Data/Releases
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.31-20261230T125247Z/ControllerPackage /opt/leoaccess/app/App_Data/ControllerPackage
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.31-20261230T125247Z/HostInstaller /opt/leoaccess/app/App_Data/HostInstaller
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.31-20261230T125247Z/Releases /opt/leoaccess/app/App_Data/Releases
sudo chown -R leoaccess:leoaccess /opt/leoaccess/app
sudo systemctl reset-failed leoaccess-backend
sudo systemctl start leoaccess-backend
```

Coturn-only rollback:

```bash
sudo cp -a /etc/turnserver.conf.bak-ipv4mapped-20261230T123924Z /etc/turnserver.conf
sudo systemctl restart coturn
```

## Remaining follow-ups

- `1.1.16.32` P1: user-JWT cache, static dummy password hash, true async
  host-package hashing, `AgentPackageSha256` storage column, LOH buffer reuse,
  decoder read timeout.
- `1.1.16.33` / `1.2`: Host runtime unification behind a feature flag and the
  remaining God-file splits.
- Authenticode enforcement for the secure-desktop client manifest remains
  deferred until release builds are code-signed.
