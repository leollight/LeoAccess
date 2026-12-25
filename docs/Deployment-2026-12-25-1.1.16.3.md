# Deployment Record - 25 December 2026 (`1.1.16.3` / Host Agent `1.3.39`)

## Result

Production is live on `https://connect.leoaccess.online`:

- Backend/Controller: `1.1.16.3`
- Host package/installer: `1.1.16.3`
- Per-user Host Agent: `1.3.39`
- Database: `leoaccess_prod`, `databaseReady=true`
- Schema: unchanged; no EF migration was applied
- External health: `status=ok`, `ready=true`, `databaseReady=true`

## Changes

- Privacy Mode now blanks every Windows system cursor role, clears the foreground cursor immediately, and reasserts the blank cursor every 1.5 seconds while Privacy Mode remains active. This closes the remaining pointer-movement leak on the Host.
- Machine-wide Agents running beside the Host service in Program Files are recognised as installed Agents and can replace their own executable and tray icon during verified updates.
- A direct machine-wide installer endpoint was added at `GET /api/downloads/host/setup`.
- The Host that previously reported Agent `1.3.35` auto-updated to `1.3.38` when its active session ended; this release moves it to `1.3.39`.

## Published files

- Controller update ZIP: 84,572,954 bytes,
  SHA-256 `6fcfe3afc4c0e68342af16f80dc95cb9dacf544c78657a9aa9b77fcb8adaf593`
- Controller setup ZIP: 152,106,483 bytes,
  SHA-256 `365ace8684ab42750bf6e509dcad1094e71a6be9364cb938d936fa07fb6f81b1`
- Host Agent ZIP: 73,196,654 bytes,
  SHA-256 `b20e36614f75a0a0c59cab029a9cffc35e0ecf6809b42ecff416b11d0f45e28e`
- Host installer setup: 152,445,411 bytes,
  SHA-256 `c90b132237151568f23a160dd3fd9d65a25a198599c6ab044987d5f18e0742b2`
- Backend deployment tarball: 30,464,136 bytes,
  SHA-256 `63705b85f1dbdef5bc3cc2f7d6decc0cc822d0cb353eb449d4c498caa13d72d0`
- Controller package tarball: 151,303,842 bytes,
  SHA-256 `6945f12a8f54fc65c861c788a9d47799904f5adfb61cf759ebe88f50c6a6012e`
- HostInstaller bundle: 1,095,652,158 bytes,
  SHA-256 `4d6f5ecc26a3a0c104369869942d06264f9407b05e6fc5c13493d70511276304`
- Release feed manifests: 994 bytes each,
  SHA-256 `b007fe8403686907139f3146d76cd210b198cd9888b7b4de4900ba95c84be385`

## Backups and rollback

- Database: `/var/backups/leoaccess/leoaccess_prod-pre-11163-20261225T140102Z.dump`
  (7.0 MB plus `.sha256`; SHA-256
  `2ff8abe6c4bcb2be272c23bb59e84f96e7ae8187dfc2ebf8aa6cedea4ae5c336`)
- Previous backend binaries: `/opt/leoaccess/app-pre-11163-20261225T140102Z`
- Previous HostInstaller: `App_Data/HostInstaller.bak-1339-20261225T140102Z`
- Previous Controller package: `App_Data/ControllerPackage.bak-11163-20261225T140102Z`
- Previous release feed: `App_Data/Releases.bak-11163-20261225T140102Z`

Rollback uses the same directory-swap procedure as the previous deployment record; the schema is unchanged.

## Verification

- Full local suite: 551 passed / 7 skipped / 0 failed
- Debug and Release builds: 0 warnings / 0 errors
- Production health reports `version=1.1.16.3`, `ready=true`, `databaseReady=true`.
- Public Controller update/setup, Host Agent and machine-wide Host setup downloads are checked against the published hashes.
- `BROWNSKNDAMMY` updated from Agent `1.3.35` to `1.3.38` after the active session ended and will move to `1.3.39` through the same verified update path.
