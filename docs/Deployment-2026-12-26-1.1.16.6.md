# Deployment Record - 26 December 2026 (`1.1.16.6` / Host Agent `1.3.65`)

## Result

Production `https://connect.leoaccess.online` is serving the `1.1.16.6` Controller feed and the `1.3.65` Host Agent feed:

- Backend: `1.1.16.6` (already deployed earlier today; no binary change in this batch)
- Controller feed: `1.1.16.6`
- Host Agent feed: `1.3.65`
- Database schema: unchanged; no EF migration
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `turnConfigured=true`

## Changes

- Added **View Only** to the Remote Screen mode selector. It is Controller-side only: no Host input lease is requested, the Host stays in Shared/control-active=false, and all mouse/keyboard paths remain blocked until Shared or Exclusive is selected again.
- Kept the red Host pointer visible for the whole session. The Host heartbeat now refreshes the cursor sample timestamp, and the Controller no longer hides the pointer when the Host desktop is static.
- The session lamp is green only when media is live, yellow while connecting/reconnecting, and hidden when no session exists. A preview-only live picture counts as connected instead of showing "Connecting" while input already works.
- Replaced session-level "access revoked" / "host declined" wording with "host could not be reached".
- Document preview now opens only after **Preview Document** is clicked. The right-edge **Exit** button closes the preview without clearing the invitation selection. A transparent first-click focus proxy hands Page Up / Page Down to Chromium's PDF viewer.
- Copied transaction rows now clean every text field, so embedded tabs/newlines cannot shift columns when pasted.
- UAC/secondary secure-desktop visibility: `consent.exe` and the Winlogon secure desktop now select the lock/secure capture provider instead of a frozen normal desktop. A SYSTEM input pump (`--secure-input-pump`) accepts Controller mouse/keyboard events on the secure desktop.
- The secure-desktop helper now falls back from `CreateProcessAsUser` to `CreateProcessWithTokenW` and then to the interactive user's token, addressing the `Win32 5` child-creation failure that blocked unlock. The Agent also restarts the SYSTEM helper once per Agent version after a silent update, so the new parser and input pump load without a reboot. This still needs a live lock/UAC cycle on the reference Host.
- The Host product name is now **Leo Access Host** in the executable metadata, tray, installer, service display name, uninstall entry and wizard. The new L icon remains `zaccess.ico` (the 1.1.16.5 artwork); the Host updater copies it during silent updates and the running Agent refreshes the per-user uninstall label.

## Published files

- Controller update ZIP: 84,795,582 bytes,
  SHA-256 `6c3c02b4ab8b6f842e94b9a0a4c02734eee792d0bf14103b137a2cdbd2fc7de6`
- Controller setup ZIP: 152,335,212 bytes,
  SHA-256 `b592f658cdb0076a9d020e1139d1bd1b036ead7189791bf0ea16d7b0e9ac5984`
- Host Agent ZIP: 73,488,708 bytes,
  SHA-256 `424c4e953c7feff690390acfd60f495f1a4f587f9895630980c848135820ac80`
- Host installer setup: 153,023,578 bytes,
  SHA-256 `e1ac8eb2986d4058dfc0cf6b62a43779f662177dfc3e0d5c27c87270b5c6f5c5`

## Backups and rollback

- `/opt/leoaccess/app/App_Data/Releases.bak-11166c-20261226T113900Z`
- `/opt/leoaccess/app/App_Data/ControllerPackage.bak-11166c-20261226T113900Z`
- `/opt/leoaccess/app/App_Data/HostInstaller.bak-1365-20261226T113900Z`

Rollback copies the desired `*.bak-*` directory back over its live sibling. The schema is unchanged.

## Verification

- Debug suite: 556 passed / 7 skipped / 0 failed.
- Release suite: 556 passed / 7 skipped / 0 failed (one earlier VP8 loopback run was order-dependent and passed on rerun).
- Debug and Release builds: 0 warnings / 0 errors.
- `/api/updates/latest` returns `1.1.16.6` with the published update hash.
- `/api/downloads/host-agent/manifest` returns `1.3.65` with Agent SHA-256 `424c4e953c7feff690390acfd60f495f1a4f587f9895630980c848135820ac80`.
- `/api/downloads/controller/manifest` and `/api/downloads/host/manifest` return `1.1.16.6`.
- Served ZIP hashes match the published files.

## Host status / follow-up

- `TEE MI` (`56bacfe0-e452-4a91-9156-1acbe21fb29c`) was still **Offline** at deployment time, last seen `2026-12-26 10:44:40Z` on Agent `1.3.64`, activity `Locked`. It must sign in (or the watchdog must start the Agent) before it can download `1.3.65` and before remote unlock/UAC input can be verified live.
- The installed Controller on the reference workstation remains `1.1.16.5` until its updater consumes the new feed.
- Live validation still required: a lock-screen PIN/password unlock, a local lock-screen keylog capture, a UAC prompt capture/click, and the new secure input relay on `TEE MI`.
