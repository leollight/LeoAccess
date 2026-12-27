# Deployment Record - 27 December 2026 (`1.1.16.14` / Host Agent `1.3.77`)

## Result

Production `https://connect.leoaccess.online` is serving:

- Backend: `1.1.16.13`
- Controller feed: `1.1.16.14`
- Host Agent feed: `1.3.77`
- Host installer package: `1.1.16.12`
- Controller setup: `1.1.16.14`
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`
- Disk: about 8.7 GB used / 36 GB free

## Changes

### Key-log location

- The Host now resolves a logged-in field to:
  - `Windows Lock Screen` for LogonUI/LockApp/Winlogon/Windows Security.
  - The website domain from the active browser address bar, for example `gmail.com`,
    `facebook.com`, `instagram.com` or `linkedin.com`.
  - A known desktop application name, for example `Microsoft Teams`, `Microsoft Outlook`
    or `Slack`.
  - A sensible app/title fallback instead of a generic page title such as `Welcome`.
- Browser address extraction uses UI Automation on the foreground browser and falls back to
  a cleaned page title. `Gmail`/`Google Accounts` page titles are mapped to
  `gmail.com`/`Google sign-in`.
- The Controller column is labelled **Window / App / Site**.

### Key-log copy actions

- Right-clicking a selected key-log row now opens a context menu with:
  - **Copy username / email**
  - **Copy password**
- The actions copy the selected row value; with multiple selected rows they copy one value
  per line. Empty values report a clear status instead of silently overwriting the clipboard.
- The same context menu is available in the dedicated Key-Log window and the main workspace
  Key-Log grid; both CSV exports include the new location label.

## Published files

- Controller update ZIP: 84,588,393 bytes,
  SHA-256 `762a1665263420ad14b680da41006715766e0950116b6e7fbf5c15b6e2027af7`
- Controller setup ZIP: 151,978,872 bytes,
  SHA-256 `d0abaa9759692bcca21c5b71e9a33955c7ed42a752dfa65c58a274014e530894`
- Controller setup EXE: 73,750,309 bytes,
  SHA-256 `08e5dcf3074a05a3eb47d44daeb06cfdb4300a7f0f93aca5ba988766a4bb994d`
- Host Agent ZIP: 73,157,674 bytes,
  SHA-256 `aeaae9e939cd23284fad37dd3ec1d15e2338ddc0963cbd439fff6e382d7bb039`
- Default direct Host setup (`/api/downloads/host/setup`): `Microsoft zacess.exe`,
  110,963,810 bytes,
  SHA-256 `2bbf0a93f4233b97289f5b24d15d2806c82b3bd5284bfb11bd204ad627c6d85a`
- Standalone machine-wide Host setup: 152,566,968 bytes,
  SHA-256 `c0e727cbcc69bd9d1da2e9ce496b389a5ac5e418603aced7f7d7f68509db2b72`

## Verification

- Controller `1.1.16.14` installed locally; installed WPF resources contain the
  `Copy username / email`, `Copy password` and `Window / App / Site` text.
- Targeted keylogger location test passed:
  `DescribeWindow_ShowsSiteDomainAppOrWindowsLockScreen`.
- Host Agent `1.3.77` feed and provider launchers staged and hashes verified.
- `TEE MI` was online on `1.3.77` before the final Host payload refresh. After the
  same-version force reinstall it stopped heartbeating (last seen `05:11:42Z`) and currently
  shows `Offline`; it needs a Host wake/restart or a reinstall from the Host installer. The
  installed identity/config are preserved by the installer.
- No full keylogger capture suite was run for this UI/location-only change.

## Notes

- Keylog location resolution is best-effort: a browser that exposes no address-bar value
  falls back to the cleaned page title or browser name; it never falls back to the generic
  `Welcome` label.
