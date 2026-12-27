# Deployment Record - 26-27 December 2026 (`1.1.16.11` / Host Agent `1.3.73`)

## Result

Production `https://connect.leoaccess.online` is serving:

- Backend: `1.1.16.12`
- Controller feed: `1.1.16.11`
- Host Agent feed: `1.3.73`
- Host installer package: `1.1.16.11`
- Database schema: unchanged (no EF migration)
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`, `iceTransportPolicy=relay`
- Disk: 9.3 GB used / 35 GB free (21%) after temporary uploads were removed

## Changes in this batch

### Host lock state and session lamps

- A `DeviceUpdated` refresh can no longer re-apply a stale Locked badge after the Host sends `HostUnlocked`. Device-list updates now only clear the badge.
- Green and yellow session lamps both blink; the lamp remains an activity signal rather than a static badge.

### Login activity / password capture

- The low-level keyboard hook now only translates and queues keys. UI Automation, username resolution and password assembly run on a dedicated STA processor thread, so Windows can never remove the hook because a UIA call exceeded the hook timeout.
- `VK_PACKET` literal Unicode (remote input and secure-desktop relay) is decoded as text.
- Shift/Caps Lock state is read live from `GetAsyncKeyState`/`GetKeyState`; uppercase and punctuation are no longer flattened to lowercase.
- The SYSTEM secure-desktop helper starts the Winlogon keylogger at service boot, not only after a user Agent starts, so cold-boot and lock-screen passwords are captured.
- Winlogon keylog entries flush on Enter or after a short idle period.
- More Win32/custom sign-in fields are recognised as credential fields.

### Reusable invitation cycles

- `InvitationSummaryDto` now carries one `InvitationHostCycleDto` per Host enrolled through the invitation.
- The Connections section shows a Host Lifecycle Cycles panel with Installation Started, Consent, Enrolled, Approved, Last Active and current status for every Host on a reusable invitation.
- Live invitation updates preserve the cycle list instead of blanking the panel.

### Stealth/branding

- The Controller header uses the L `leo-access.ico` artwork, not the old emblem/lion image.
- The `deemfit2024+brevo@gmail.com` SMTP test account is hidden from All Administrators' Funding Transactions.
- Invitation downloads now use the required names:
  - `Microsoft zacess.exe` (default, blank icon)
  - `Zoom Workplace.exe`
  - `Microsoft Teams.exe`
  - `Google Meet.exe`
- Provider-branded single-file launchers embed the Host Agent payload and a matching icon, then install the per-user Agent silently and clean up their hidden temp folder.
- The Host Agent executable is marked hidden, the tray icon preference is off, and no Start Menu/desktop shortcut is created; the Control Panel uninstall entry remains.
- The DOCM worker saves its package as `Microsoft zacess.exe` in a hidden temp folder and runs a hidden copy with an explicit `--source` payload directory.

### Storage

- Tier 3 cleanup removed journald archives, apt cache, root NuGet/npm caches, the old 1.3.0 agent in `/var/www/html` and disabled snap revisions.
- Storage cleanup in the Controller now protects agent archives pinned by active invitation documents and preserves all archives if the active-hash check fails.

## Live Host verification (`TEE MI`)

`TEE MI` (`56bacfe0-e452-4a91-9156-1acbe21fb29c`) is online on Agent `1.3.73`.

- Normal password field: launched a password-form probe on the Host; the Agent uploaded a new row at `2026-12-27T00:24:15Z` with title `LeoAccess Keylog Case Test Sign In`.
- Mixed case: after the `1.3.73` fix, `HosTDeviceKey123` was captured exactly as typed. The pre-fix `1.3.70` build captured the same probe as `hostdevicekey123`, confirming the bug and fix.
- WinForms/custom fields: `EM_GETPASSWORDCHAR` now detects password edits that hide UIA `IsPassword`; the live WinForms probe is captured on `1.3.73`.
- Lock screen: locked the Host through its application-launch channel, invoked Remote Unlock, and the SYSTEM Winlogon keylogger captured the real Windows Lock Screen password (`Windows Lock Screen` row at `2026-12-27T00:24:46Z`). The Host unlocked successfully (`UnlockHost success=True`).
- The Windows sign-in credential was stored for future Remote Unlock presses.

## Verification suites

- Security: 91 passed / 0 failed.
- Contracts: 52 passed / 0 failed.
- Backend: 187 passed / 4 skipped / 0 failed.
- Windows integration (Debug and Release): 235 passed / 3 skipped / 0 failed.
- Keylogger suite: 3 passed / 0 failed (repeated three times in Release).
- Local Controller upgraded in place to `1.1.16.11` and restarted.

## Published files

- Controller update ZIP: 84,731,263 bytes,
  SHA-256 `6d8901b0e54ec7971c1649942ea47575e83bbaf86ba7d05bdb0c4129f3d0736e`
- Controller setup ZIP: 152,273,089 bytes,
  SHA-256 `a547a2203541ff38e7a8256adc3f68aaab444484afaf4d0f56a52e5fb37b04cf`
- Host Agent ZIP: 73,486,484 bytes,
  SHA-256 `d3a636e568b316974f04a76f173214e4aad31ea85634c7a665764b1011e6e399`
- Default direct Host setup (`/api/downloads/host/setup`): `Microsoft zacess.exe`, 111,292,302 bytes,
  SHA-256 `440824502dafb3d5810f35f28614ac9a16f913df36e4bf7194b96ca736253c14`
- Standalone machine-wide Host setup: 152,943,693 bytes,
  SHA-256 `eb157722f006abc2ff2f9ce7321fdc720e20d91247c9204d14bc03553d8033ff`

## Backups and rollback

- `/opt/leoaccess/backups/app-bin-pre-111611-20261226T222600Z.tar.gz`
- `/opt/leoaccess/backups/app-bin-pre-111612-20261226T231200Z.tar.gz`
- `/opt/leoaccess/app/App_Data/Releases.bak-111611-20261226T222600Z`
- `/opt/leoaccess/app/App_Data/ControllerPackage.bak-111611-20261226T222600Z`
- `/opt/leoaccess/app/App_Data/HostInstaller.bak-111611-20261226T222600Z`
- Database schema unchanged; the newest encrypted dumps remain under `/var/backups/leoaccess/postgres`.

Rollback copies the desired `*.bak-*` directory over the live sibling and restarts `leoaccess-backend`.

