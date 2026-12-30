# Deployment Record - 25 December 2026 (`1.1.16.1` / Host Agent `1.3.37`)

## Result

Production is live on `https://connect.leoaccess.online`:

- Backend/Controller: `1.1.16.1`
- Host package/installer: `1.1.16.1`
- Per-user Host Agent: `1.3.37`
- Database: `leoaccess_prod`, `databaseReady=true`
- Schema: unchanged; no EF migration was applied
- External health: `status=ok`, `ready=true`, `databaseReady=true`

## Changes

- Privacy Mode now keeps the Controller's own pointer visible while the Host cursor is hidden. The Host also reports the capture cursor as not visible while Privacy Mode is active, so Controller builds older than `1.1.16.1` show their local pointer instead of hiding it over a blank Host cursor.
- The Windows Graphics Capture yellow "capture in progress" border is now disabled through `IGraphicsCaptureSession3.IsBorderRequired`. The Agent reads the property back to confirm Windows accepted it. This removes the yellow screen-edge indicator from Hosts that fall back to WGC.
- On Windows 10, where the WGC border cannot be disabled, the borderless GDI provider is selected before WGC. WGC remains the last fallback so capture still works when GDI cannot run.
- The Host Agent `1.3.35` installer repair, the `1.1.16.0` camera/LED pause, and the lower-latency remote input changes remain in this build.

## Published files

- Controller update ZIP: 84,695,853 bytes,
  SHA-256 `3499287af469b2bf6168d6925f25f7b6612408c0b42bd4b54b8c632b21106fe9`
- Controller setup ZIP: 152,227,411 bytes,
  SHA-256 `58efcf4a2b61b37500aed308998cd32f51c69eb33024819d8031bd2873e4ef46`
- Host Agent ZIP: 73,321,241 bytes,
  SHA-256 `13bcc866ebbaba3fefd1721eee13abe78f64990225fb296fa9c034a49cc56cf9`
- Host installer setup: 152,696,905 bytes,
  SHA-256 `9affe71cbe54879772a9eb39badb68fe3d321f51bc477972afdd93a11ca1a611`
- Backend deployment tarball: 30,451,534 bytes,
  SHA-256 `7b9538c35fa240e576272aa8782407191779ef7b13ea3c4927f83892b2a75e06`
- Controller package tarball: 151,430,438 bytes,
  SHA-256 `0be5dc49e3a60e0fadbeb121a33899d33caa8e6b0709dfc3d3679ce2618579a3`
- HostInstaller bundle: 876,513,371 bytes,
  SHA-256 `4bb5e6dddb3367ddce127cbaeb0f6f6b93219afad0b4811647a10aafc338caf6`
- Release feed manifests: 1,017 bytes each,
  SHA-256 `bf1d927d3b263028f7e7d9aeaec1e036754b0e2538ea1112540382c87a939133`

## Backups and rollback

- Database: `/var/backups/leoaccess/leoaccess_prod-pre-11161-20261225T035117Z.dump`
  (7.0 MB plus `.sha256`; SHA-256
  `ce18f9d830523ad5caea79b0ae5598e32b7138df12d754d7ab33561058471604`)
- Previous backend binaries: `/opt/leoaccess/app-pre-11161-20261225T035117Z`
- Previous HostInstaller: `App_Data/HostInstaller.bak-1337-20261225T035117Z`
- Previous Controller package: `App_Data/ControllerPackage.bak-11161-20261225T035117Z`
- Previous release feed: `App_Data/Releases.bak-11161-20261225T035117Z`

Rollback uses the same directory-swap procedure as the previous deployment record; the schema is unchanged.

## Verification

- Full local suite: 546 passed / 7 skipped / 0 failed
- Windows integration suite: 224 passed / 3 skipped
- Debug and Release builds: 0 warnings / 0 errors
- Production health reports `version=1.1.16.1`, `ready=true`, `databaseReady=true`.
- The public Controller update manifest reports `1.1.16.1`; the downloaded update and setup packages matched the published SHA-256 values.
- The public Host agent manifest reports version `1.3.37` and SHA-256 `13bcc866ebbaba3fefd1721eee13abe78f64990225fb296fa9c034a49cc56cf9`.
- The borderless WGC test initializes a real Windows Graphics Capture session and confirms Windows reports `IsBorderRequired=false`.
- `BROWNSKNDAMMY` was offline at deployment time (`LastSeenAt` 03:37 UTC), so it will pick up Agent `1.3.37` through the Host update push/check on its next connection. The currently installed Controller on `LEO-DAVINCI` remains `1.1.15.0` until the `1.1.16.1` update is accepted.
