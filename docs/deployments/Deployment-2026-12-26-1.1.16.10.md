# Deployment Record - 26 December 2026 (`1.1.16.10` / Host Agent `1.3.69`)

## Result

Production `https://connect.leoaccess.online` is serving Controller `1.1.16.10`. The Host Agent remains `1.3.69` because this batch only changed Controller behaviour.

- Backend binary: `1.1.16.6` (no backend code change)
- Controller feed: `1.1.16.10`
- Host Agent feed: `1.3.69`
- Host installer package: `1.1.16.9`
- Database schema: unchanged
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`, `iceTransportPolicy=relay`
- Local Controller upgraded in place to `1.1.16.10`

## Changes

### Pointer and input

- Removed the synthetic red Host pointer from the main Remote Screen and the detached/full-screen viewers.
- The Host cursor is now only the one composited into the captured frame, as it was before the 1.1.16.6 overlay.
- The local-cursor hiding policy remains: it only hides the local pointer in Exclusive Control when a live captured Host cursor is available. Shared and View Only keep the normal arrow.
- `ApplyHostCursor` now only records telemetry for the hide policy/diagnostics; it no longer draws an overlay.
- Removed the stale-pointer timer and all `HostPointerOverlay` / `SetHostCursor` code paths.

### Host sleep/offline blanking

- Added `RemoteVideoRenderer.ClearSurface()`: clears the displayed bitmap while keeping the active session id, so a recovered Host can repaint without creating a new session.
- `UpdateFriendlyConnectionBanner` now detects `Idle`, `ConnectionFailed`, `HostSleeping`, `WaitingForWindowsResume`, `AccessRevoked`, `SessionEnded` and `RecoveryCancelled` while a session is active:
  - clears the last rendered frame to the black viewport,
  - clears the Host-pointer telemetry,
  - hides the yellow blinking session lamp.
- A stale "connected" media diagnostic cannot restore the frozen frame. The surface stays blank until a frame is actually rendered after the sleep/offline event.
- Recovery progress no longer overrides an explicit `HostSleeping`/`WaitingForWindowsResume` event with `Connected`.
- The Remote Screen viewport background is now black (`#000000`), so a blank surface is black rather than dark blue.

### Invitation selection scroll

- The invitation create column and preview column are now height-isolated. The preview column is a `ScrollViewer` whose height is bound to the create column (`InvitationCreateColumn`) with a `MinHeight` of 620.
- Selecting a row can no longer change the total page height, so the outer `InvitationsView` scrollbar no longer jumps and the row under the pointer does not move. Multi-select by Ctrl/Shift/checkbox now lands on the intended rows.
- The preview keeps its own internal scrollbar when its content is taller than the left column.

## Verification

- Security suite: 91 passed / 0 failed.
- Windows integration suite: 232 passed / 0 failed / 3 skipped.
- Added `HostSleep_BlanksTheLastFrameAndHidesTheSessionLamp`.
- Updated `SingleCapturedCursor_HidesLocalPointerInsideVideo_AndHasNoArtificialOverlays` to assert there is no synthetic pointer.
- Installed `1.1.16.10` locally; invitation list scroll remained at `98.85%` across three consecutive row selections (previously jumped from `100%` to `80%`).
- `TEE MI` was online on `1.3.69` during deployment, then went offline before the final input test. The offline state now shows `Offline` with no live frame/lamp.

## Published files

- Controller update ZIP: 84,726,496 bytes,
  SHA-256 `3f19342cc03859067779f75022cef81ca1f5be1b65d110b167cccee85bb3b584`
- Controller setup ZIP: 152,266,141 bytes,
  SHA-256 `dee9ec122949cc0513889e345a32fae759d144f68d7f1e1ef99b7ea1812f3194`
- Host Agent ZIP: 73,481,926 bytes,
  SHA-256 `23feccc0f568b9b0604929463d7ca274467f06d56a8fc211ed35dab4b0bf17b6`
- Host installer: 152,937,266 bytes,
  SHA-256 `ed7bbea1f42fa0b82afff84191bf815677013e9928a0b8ab002bef97d70f3754`

## Backups

- `/opt/leoaccess/app/App_Data/Releases.bak-111610-20261226T181000Z`
- `/opt/leoaccess/app/App_Data/ControllerPackage.bak-111610-20261226T181000Z`
- `/opt/leoaccess/app/App_Data/HostInstaller.bak-11169-20261226T171200Z`
- `/etc/leoaccess/leoaccess.env.bak-20261226T165900Z`

Rollback copies the desired `*.bak-*` directory back over its live sibling. No schema migration is involved.
