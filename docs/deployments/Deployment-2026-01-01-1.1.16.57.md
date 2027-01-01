# Deployment 2026-01-01 - 1.1.16.57 / Host 1.3.114

Production rollout of the complete Host-uninstall, fresh re-invite reset,
invitation-consent ceiling, expired-link pruning, unlock retry, invitation-page
cleanup, and minimized Controller media/shortcut scope batch.

## Live versions

- Backend `/api/health`: `1.1.16.57`, healthy, database ready.
- Controller feed: `1.1.16.57`
  - Update ZIP SHA-256 `e41e7027645426d719a3a43ce15891c5b187a5e7fd3ca725536a45c1ab9d2fa5`
  - Setup ZIP SHA-256 `a8e84b565803778b33079d07775642462ad02d4115d99f992c65fee070093996`
- Host feed: `1.3.114`
  - Agent ZIP SHA-256 `1c713483c921114a3bc1c21cb2a7e5ae89c04d39b395965d32ad685f665ed90c`
  - Minimum compatible Controller: `1.1.16.40`
- Host setup SHA-256 `7eee87ece5c4553f652bccf2ced4920100fa06bcf1b8afd018c15c526910ba1c`
- Provider launchers rebuilt as `1.3.114.0`.

## Local Controller

- Updated in place to `1.1.16.57` and relaunched.

## What changed

- Complete Control Panel / Settings uninstall for the Host, including tracked
  source `.docm`/`.rdinvite` artifacts, task/service/registry/firewall cleanup,
  with Controller files preserved.
- Fresh re-invites reset backend state and allocate a new `DeviceId` when the
  previous Host row is an offline orphan.
- Expired public invitation routes now return a bare empty HTTP 404 after
  recording expiry and notifying the Controller.
- Host/Controller permission enforcement intersects invitation consent with the
  Host Devices grant and the user's effective ceiling.
- Remote Screen unlock retries inside the PC PIN / Password dialog and clears
  stale failed credentials.
- Invitations page keeps Connections only on Overview; Invites uses the outer
  page scrollbar and preserves its position on row selection.
- Overview Connections status text and colors use the approved 4/8-status
  vocabulary.
- Minimizing the Controller mutes remote audio, local playback, and microphone;
  minimized shortcuts are scoped to the floating viewer/camera under the cursor.
- Tracked invitation `.docm` files are silently deleted after install, with a
  15-second retry for Word locks and a reboot fallback.

## Verification

- Build: 0 warnings / 0 errors.
- Backend suite: **203 passed, 4 skipped**.
- Contracts suite: **63 passed**.
- Security suite: **97 passed**.
- Windows integration suite: **318 passed, 3 skipped**.
- Production release gate: backend `1.1.16.57`, Controller `1.1.16.57`, Host
  `1.3.114`; all package sizes and SHA-256 values matched.
- Expired production invitation returned bare `404` with zero body on
  `/invite/{token}`, `/invite/{token}/zoom`, `/invite/{token}/document`, and
  `/install/{token}`. An active invitation still returned its landing page.

## Rollback

- Backend tree: `/opt/leoaccess/app-pre-1.1.16.57-20270101T141417Z`
- Packages: `/opt/leoaccess/backups/packages-1.1.16.57-20270101T141417Z`
- Host previous package: `App_Data/HostInstaller/*.pre113` and
  `agent-archives/LeoAccess.Host.Agent-*.zip`
- Previous Controller setup remains in the backup package directory.
- Host feed package archive is retained under `HostInstaller/agent-archives/`.

## Notes

- The deployment preserves live `App_Data` and its Host/Controller package
  history; only application binaries and package directories were replaced.
- No database schema migration was required for this release.
