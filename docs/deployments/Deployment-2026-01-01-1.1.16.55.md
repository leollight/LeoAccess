# Deployment 2026-01-01 - 1.1.16.55 / Host 1.3.112

Reliability release for invitation adoption, Host recovery, Controller update
staging, lifecycle reporting, and identity consistency. The web dashboard under
`web/RemoteDesktop.WebDashboard/` is unchanged.

## Backend

- Immediate adoption for invitations opened on an already-approved Host:
  owner/display/permissions are applied, old invitations/requests are superseded,
  device ID and history are preserved, and old keys stay valid until the new key
  authenticates.
- New-invitation display names preserve an existing custom Host name unless the
  invitation explicitly carries a different name. Renames propagate to invitation
  summaries, history rows, host cycles, and connected Controllers.
- Pending-device rejection now revokes credentials and disconnects the Host's
  SignalR connection immediately.
- Added `POST /api/devices/{id}/repair` and force-repair Host update
  notifications. Connected Hosts report `InstalledPackageSha256`; same-version
  hash mismatches trigger repair.
- Added granular lifecycle stages for DOCM and meeting-link downloads while
  keeping the legacy `LifecycleState` wire values for older Controllers.
  `LifecycleStage` is additive.
- Host deletion broadcasts `DeviceDeleted` to connected Controllers.
- Added the `devices.InstalledPackageSha256` persistence column.

## Host Agent 1.3.112

- Autonomous self-repair loop for binaries, assets, firewall, Helper service,
  scheduled tasks, and `agent-pin.txt`.
- Force-repair handling from update notifications and remote repair requests.
- Update payload handling copies the full payload, writes the package pin,
  disables/enables the interactive task, and force-kills a stuck old process.
- Host microphone capture follows `AudioAccess` alone (no `CameraAccess`
  dependency) and mixes with system loopback audio.
- Lifecycle reports cover downloading, installation paused/failed/completed, and
  available.

## Controller

- Staged updates persist across navigation and restart in `ControllerConfigStore`.
  `Restart Later` keeps the verified payload; the action button becomes
  `Restart to Update` and never re-downloads the same version/hash.
- After a verified restart, a one-time toast reports the installed version.
- Connections Status is colour-coded by stage (info, teal, success, warning,
  danger, muted) with the detailed lifecycle text in the tooltip.
- Invitation display names are retained/renamed consistently across Connections,
  Files, keylogs, and the Files Host selector.
- Deleted Hosts disappear immediately from the Files "All Hosts" selector even
  when stale gallery/keylog rows remain on disk.
- Shortcut settings support all seven shortcuts (including Disconnect), unsaved
  change feedback, duplicate highlighting, and Reset to Defaults. Remote
  shortcuts are scoped to the Remote Screen/detached viewer and are suppressed
  while a shortcut field is being recorded; exclusive-control emergency release
  remains global.

## Host feed

- Host agent feed: `1.3.112`, SHA-256
  `02cff040dd1595e5f6f64e99079959f6496faf4690558e3bde9f9033a385b710`.
- Provider launchers rebuilt at `1.3.112.0` and verified through a served
  invitation download.

## Verification

- `dotnet build LeoAccess.sln -c Release`: 0 warnings / 0 errors.
- Backend suite: **201 passed, 4 skipped**.
- Contracts suite: **63 passed**.
- Security suite: **96 passed, 1 flaky VP8 test** (the same test passes alone).
- Windows suite: **290 passed, 3 skipped**. Targeted lifecycle,
  staged-update persistence, Host naming/adoption, selection preservation, and
  remote-shortcut scoping tests passed.

## Rollback

- `/opt/leoaccess/app-pre-1.1.16.55-<stamp>`
- `/opt/leoaccess/backups/packages-1.1.16.55-<stamp>`
- `/etc/leoaccess/leoaccess.env.pre-1.1.16.55`
- Host feed previous archive remains under
  `/opt/leoaccess/app/App_Data/HostInstaller/agent-archives/`.
