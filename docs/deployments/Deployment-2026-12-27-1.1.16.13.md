# Deployment Record - 27 December 2026 (`1.1.16.13`)

## Result

Production `https://connect.leoaccess.online` is serving:

- Backend: `1.1.16.13`
- Controller feed: `1.1.16.13`
- Host Agent feed: `1.3.76`
- Host installer package: `1.1.16.12`
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`
- Disk: about 8.7 GB used / 36 GB free after the Controller package replacement

## Changes

### LA monogram application icon

- The Controller app, Start Menu tile, taskbar/title-bar icon and installer now use the
  supplied LA monogram: a thick white geometric LA on a solid black square.
- The LA monogram is deliberately limited to shell/app icon surfaces; the header and
  sign-in emblems remain the lion artwork.
- The canonical icon is generated from `brand-new/la-monogram-master.png` by
  `scripts/Build-LaMonogramIcon.py --install`.
- The generated ICO contains native 16, 20, 24, 32, 40, 48, 64, 96, 128 and 256 px
  frames; the 16-32 px frames are lightly sharpened so the mark remains legible in the
  Windows shell.
- The same ICO is installed in every app/brand asset folder, and a release test locks the
  ICO and app-icon PNG hashes so a future update cannot silently restore the old icon.

### Header keeps the lion emblem

- The authenticated header emblem beside the wordmark is the lion head again
  (`leo-access-emblem.png`, 198x108), not the LA monogram.
- The large lion emblem on the sign-in panel is unchanged.
- The LA monogram is used only for the shell/app icon surfaces: executable, Windows app
  list, Start Menu shortcut, taskbar/title bar and installer.
- Keylogger code is unchanged in this release.

### Update pipeline

- The Controller updater explicitly refreshes `leo-access.ico`, `zaccess.ico` and
  `leo-access-icon-256.png` from every payload.
- The website brand icons and favicon were regenerated from the same master.

## Live verification

- Installed Controller: `1.1.16.13`
- Installed exe icon: 32x32, opaque black corner, opaque white monogram pixels
- Installed WPF resources:
  - `assets/leo-access.ico` SHA-256 `bf85682709b96d088b37137e1e6218f6fedc7fbf561ccbbbbddce64d6928fd9b`
  - `assets/leo-access-icon-256.png` SHA-256 `ad7ca3bf376137b5857139f2c83b658891b78156ea13c556676b772623dfae71`
- Start Menu shortcut refreshed to `LeoAccess.Controller.exe,0`.

## Published files

- Controller update ZIP: 84,586,747 bytes,
  SHA-256 `cb5607669c0e0019809dbaff5974c9fa15977b7ded88555e8dfa47d3011f844e`
- Controller setup ZIP: 151,977,275 bytes,
  SHA-256 `8589199148922eca85b3a6e44252424534c0b98a71561e0252be81edce972355`
- Controller setup EXE: 73,750,320 bytes,
  SHA-256 `f2f2da05732224037a3eab132055ffa5ba64157303493d6e1e4e3d7299bd4fb3`

## Verification

- Windows integration baseline (Debug and Release): 235 passed / 3 skipped.
- Final icon delta tests: `ZaccessBranding_UsesTheSameMultiResolutionIconForHostAndController`
  and `UpdateLauncher_RefreshesEveryPackagedBrandIcon` passed.
- Installed Controller 1.1.16.13; installed exe and Start Menu shortcut both expose the
  32x32 LA-monogram frame.
- Installed WPF resources contain the new `leo-access.ico` and the original lion emblem;
  the header XAML references `leo-access-emblem.png` at 198x108.
- No keylogger changes and no keylogger test run in this release.
