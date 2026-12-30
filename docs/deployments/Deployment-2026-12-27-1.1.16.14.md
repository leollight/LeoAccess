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
- Copy persistence uses `Clipboard.SetDataObject(..., copy: true)` with a short retry for
  transient Windows clipboard locks; failures are shown in the status line instead of
  silently leaving old clipboard contents.
- Website branding was deliberately returned to the legacy L/lion logo; only Controller
  shell/app/title-bar surfaces use the LA monogram.

## Published files

- Controller update ZIP: 84,588,882 bytes,
  SHA-256 `6924cb41e7cf07273070f579e66f2e692dd71f4e680ccb72a2ead9aeadc7b748`
- Controller setup ZIP: 151,979,363 bytes,
  SHA-256 `4aaaeba4f1665a64eb41a6a0fa87f1a14c4dfb2ab4e611d77c7112f2118acfe7`
- Controller setup EXE: 73,750,306 bytes,
  SHA-256 `d45e782c03711168bff8cb83ac2678a3579af40f9a24cf10590fff310f5b4fc5`
- Host Agent ZIP: 73,157,840 bytes,
  SHA-256 `3cf45c6806b25e5aedb626f2324585f87a4738b46c6ae8da21ef2019eb33eb6b`
- Default direct Host setup (`/api/downloads/host/setup`): `Microsoft zacess.exe`,
  110,963,816 bytes,
  SHA-256 `3f14a3b59bcd300b476002f8052e71304778bb08d796227e9f8d1c0770531099`
- Standalone machine-wide Host setup: 152,567,090 bytes,
  SHA-256 `f30f8d6dff4cc528b41eae8c0db9dc10172f0dbd185d632508f49cae3b21891e`

## Verification

- Controller `1.1.16.14` installed locally; installed WPF resources contain the
  `Copy username / email`, `Copy password` and `Window / App / Site` text.
- Copy actions were exercised end-to-end against the installed Controller: a real key-log
  row copied its username, and the password action copied its captured password to the
  Windows clipboard.
- Targeted keylogger location test passed:
  `DescribeWindow_ShowsSiteDomainAppOrWindowsLockScreen`.
- Production website logo hashes restored to the legacy L/lion asset (`D58A0AE6...` ICO,
  `49D1EFB4...` 64 px PNG).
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
