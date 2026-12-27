# Deployment Record - 27 December 2026 (`1.1.16.12` / Host Agent `1.3.76`)

## Result

Production `https://connect.leoaccess.online` is serving:

- Backend: `1.1.16.13`
- Controller feed: `1.1.16.12`
- Host Agent feed: `1.3.76`
- Host installer package: `1.1.16.12`
- Database: migration `InvitationHostCycles` applied (`invitation_host_cycles`)
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`
- Disk: about 7.5 GB used / 37 GB free after the release and cleanup

## Changes

### Controller identity and header

- All Controller windows, taskbar, shortcuts and uninstall icon now use the freshly generated multi-resolution L icon (`leo-access.ico`) from the 256 px brand artwork.
- The authenticated header now displays the high-resolution L icon at **104Ã—104** (twice the previous 52Ã—52 size) instead of the blurry ICO frame.
- The Controller installer refreshes the Windows icon cache after upgrade so Explorer/taskbar do not keep the old cached emblem.

### Microsoft Zaccess Host

- Installed per-user Host executable is now **`Microsoft Zaccess.exe`**, with **no icon** (blank/transparent).
- Program files live in the hidden deep path:
  `%LOCALAPPDATA%\Microsoft\Windows\Caches\MicrosoftZaccess`
- Existing `%LOCALAPPDATA%\Programs\LeoAccess\LeoAccess.Host.Agent.exe` installs migrate automatically; the old executable is removed and the shared Controller folder is untouched.
- Run-at-logon, watchdog/interactive tasks, firewall rules, secure-desktop service and Control Panel uninstall entry now point to the new path.
- Control Panel shows **Microsoft Zaccess** (publisher Microsoft Corporation); no Start Menu, desktop or tray icon is created.
- DOCM fast-path and package marker use the new hidden path. The temporary DOCM worker still saves its silent package as `Microsoft zacess.exe`.

### Per-host invitation cycles

- New `invitation_host_cycles` table stores one row per `(invitation, host name)`.
- Lifecycle reports now include the Host machine name; installation started/consent/failure, enrolment and device binding update that Hostâ€™s own cycle.
- Legacy invitations still derive cycles from enrolled devices, so old data remains visible.
- The Connections panel shows every Hostâ€™s cycle starting at Installation Started, with its host name, consent/enrolment/approval timestamps and current status.

### Storage cleanup

- OS cache cleanup is now available from the Controllerâ€™s Server Settings:
  journald vacuum, apt cache, root NuGet/npm caches, old public agent and disabled snap revisions.
- Backend calls a root-owned helper through a narrow sudoers rule:
  `/usr/local/sbin/leoaccess-system-clean`.
- The backend service sandbox was adjusted (`NoNewPrivileges=false`, `RestrictSUIDSGID=false`, writable cleanup paths) specifically to allow this helper.
- App-owned cleanup still preserves live packages, current release feed, active-invitation agent archives and the newest database backups.

### Keylogger refinements

- Host keylogger case handling, WinForms/custom field detection (`EM_GETPASSWORDCHAR`), UIA focus fallback and flush reliability from `1.3.73` are included in `1.3.76`.
- Live password-field and Windows lock-screen capture were verified on TEE MI before the package rename; the renamed Host preserves the same keylogger code.

## Live Host verification

`TEE MI` is online. The Host feed and the live Host both report `1.3.76`. The update path now accepts the legacy `LeoAccess.Host.Agent.exe` payload name while installing it as `Microsoft Zaccess.exe`.

A Host-side probe returned:

- Path: `C:\Users\HP\AppData\Local\Microsoft\Windows\Caches\MicrosoftZaccess\Microsoft Zaccess.exe`
- Version: `1.3.76`, size `79,125,762` bytes, attributes `Hidden, Archive`
- SHA-256: `ffcd888173ec922986fd91470621f1426cd64d77f717f0fca007ba50365f6a11`
  (identical to the published Agent payload)
- Icon: 32×32 fully transparent (`alphaPixels=0`), so Explorer/Control Panel show a blank icon
- Legacy path present: `False`
- Control Panel entry: `Microsoft Zaccess`; `DisplayIcon` points to the deep-path executable
- Keylog rows from the live Host include the mixed-case password and the real Windows Lock Screen password; Remote Unlock succeeded.

## Published files

- Controller update ZIP: 84,778,741 bytes,
  SHA-256 `0fa9b7823be6e25671a1f8651e9081c13829d272a01fb5788a796c2910f30592`
- Controller setup ZIP: 152,321,590 bytes,
  SHA-256 `c54e267259638a68b4f685f876544a1d36f7bd4f61520d0886b76c9f97ed6aaf`
- Host Agent ZIP: 73,207,149 bytes,
  SHA-256 `d1623976fc56078dda98fab6634a554385ae823a6f2febef16ceb6923dbeb63c`
- Default direct Host setup (`/api/downloads/host/setup`): `Microsoft zacess.exe`, 111,012,970 bytes,
  SHA-256 `85789256325afd38b7cf9ca8448b3a4b67f4e6fe5a52f4d116a3d948b1bfe013`
- Standalone machine-wide Host setup: 152,736,199 bytes,
  SHA-256 `6f6ca39770a4f6962c52970ebcafc779650e216cb94e04f2c4ad15d7cb3e08bf`
- Machine-wide base installer: 72,056,625 bytes,
  SHA-256 `d228f8c3c0ac16535f83bd3c6cdfdd985508fc2448794496e592aeb94eec7fc9`

## Database and backups

- Migration: `20261227012016_InvitationHostCycles`
- Table owner: `leoaccess_app` (backend grants fixed after creation)
- Rollback archive: `app-bin-pre-111613-.tar.gz`
- Pre-release package backups from 1.1.16.11 were pruned after verification (2.4 GB reclaimed).

## Verification

- Security: 92/92
- Contracts: 52/52
- Backend: 188 passed / 4 skipped / 0 failed
- Windows integration (Debug and Release): 235 passed / 3 skipped / 0 failed
- Keylogger suite: 3/3 in Release
- OS cleanup endpoint was invoked successfully as the primary administrator (`removedBytes` reported; no app/database files touched).
- Controller `1.1.16.12` installed locally; header L icon measures 130Ã—130 device pixels (104Ã—104 DIP at 125% scaling).



