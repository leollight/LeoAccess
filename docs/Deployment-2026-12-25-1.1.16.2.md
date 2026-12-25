# Deployment Record - 25 December 2026 (`1.1.16.2` / Host Agent `1.3.38`)

## Result

Production is live on `https://connect.leoaccess.online`:

- Backend/Controller: `1.1.16.2`
- Host package/installer: `1.1.16.2`
- Per-user Host Agent: `1.3.38`
- Database: `leoaccess_prod`, `databaseReady=true`
- Schema: unchanged; no EF migration was applied
- External health: `status=ok`, `ready=true`, `databaseReady=true`

## Changes

- Auto Approve Host ON approves new Hosts automatically; OFF keeps them in Awaiting Approval and blocks connection until approval. Rejected invitations disappear from active lists.
- Privacy Mode immediately selects and applies Exclusive Control. File Encryption reveals PIN controls only when enabled. Shortcuts are capped at two keys and drag-swap moves animate before persisting. Meeting links show their URL and Expired Link state. Detail panels keep their selection and expose Windows-selectable read-only text, including Leon History.
- Invitation previews and selections no longer clear on unrelated clicks or scrollbars. The header role badge moved above the wordmark to free notification space.
- The duplicate Remote Screen status display and “Connected | live desktop” text were removed. Existing adaptive WebRTC quality, input coalescing and reconnect logic remain in place.
- The Host application is Zaccess. The new black-square/white-L icon is used by both applications, and the Host Agent now runs a DPI-aware system-tray icon. Assembly/exe/service names are unchanged for upgrade compatibility; user-facing names, service display names, uninstall entries and the watchdog task use Zaccess.
- Storage dashboard labels/percentages/temp reporting were corrected. Clear Storage removes stale temp files, obsolete packages/agent archives, sibling deployment backups, old app trees and historical backups while preserving the live app, database, current release packages and newest backup.
- Server storage, cleanup, relay configuration and server migration are restricted to the Primary Administrator in the UI and API. Secondary Administrators receive `403 Forbidden`. Storage warnings appear in the global header.

## Published files

- Controller update ZIP: 84,572,912 bytes,
  SHA-256 `4317215497ba51e96e815efe82e6b4c9aec520c6092be38dbda023c21d568891`
- Controller setup ZIP: 152,106,466 bytes,
  SHA-256 `e292c00f6846bd04fcc41748dd54e0868f702f40d2f41e994805d8d2dd389289`
- Host Agent ZIP: 73,195,992 bytes,
  SHA-256 `e849e8a1a96e1b9eef613a8c4b68043a4c24caadc5108e395e1a2c186ca08778`
- Host installer setup: 152,444,579 bytes,
  SHA-256 `e3273fe4f86801b231a87cae7fe8f22f431cac846559931c996ca3d98891a497`
- Backend deployment tarball: 30,463,880 bytes,
  SHA-256 `01a9fcfb7a50586735cae07c6b53a199c568eeb76f96189727d96ccd589deff2`
- Controller package tarball: 151,303,843 bytes,
  SHA-256 `c077a15d6658007117a9da3b2f84d529342edc9d9085ce901bf24191f49ec576`
- HostInstaller bundle: 1,022,434,818 bytes,
  SHA-256 `4dd5102955db4f8e42993a91b100b0e987736b3b1a5eb6379b5558d22675280d`
- Release feed manifests: 1,318 bytes each,
  SHA-256 `360932a09c89666ab4201566de5be310df96259f592918a36a76ddcd5564d64c`

## Backups and rollback

- Database: `/var/backups/leoaccess/leoaccess_prod-pre-11162-20261225T053200Z.dump`
  (7.0 MB plus `.sha256`; SHA-256
  `447fea0053b087d61f2b19b982de96f221e9c6c0b48fb52969919fb27fa1c235`)
- Previous backend binaries: `/opt/leoaccess/app-pre-11162c-20261225T055600Z`
  (the immediately previous build), with earlier `app-pre-11162-20261225T053200Z` and
  `app-pre-11162b-20261225T054900Z` trees retained as additional rollback points.
- Previous HostInstaller: `App_Data/HostInstaller.bak-1338-20261225T053200Z`
- Previous Controller package: `App_Data/ControllerPackage.bak-11162-20261225T053200Z`
- Previous release feed: `App_Data/Releases.bak-11162-20261225T053200Z`
- `/var/backups/leoaccess` ownership was changed to `leoaccess:leoaccess` mode `0750`, and `/opt/leoaccess` was made writable by `leoaccess` mode `0750`, so the in-app cleanup can remove historical deployment trees while the live app runs as `leoaccess`.
- The systemd unit now has a `storage-cleanup.conf` drop-in with
  `ReadWritePaths=/opt/leoaccess /var/backups/leoaccess`, because `ProtectSystem=strict` otherwise made the cleanup paths read-only inside the service namespace.

Rollback uses the same directory-swap procedure as the previous deployment record; the schema is unchanged.

## Verification

- Full local suite: 550 passed / 7 skipped / 0 failed
- Debug and Release builds: 0 warnings / 0 errors
- Primary-Administrator API check: storage dashboard/migration/config return 200 for the Primary Administrator; the local automated boundary test confirms secondary Administrators receive 403.
- Production health reports `version=1.1.16.2`, `ready=true`, `databaseReady=true`.
- Public Controller update (84,572,912 bytes) and setup (152,106,466 bytes) downloads match their published SHA-256 values.
- Public Host agent download (73,195,992 bytes) matches `e849e8a1a96e1b9eef613a8c4b68043a4c24caadc5108e395e1a2c186ca08778` and contains `Assets/zaccess.ico`.
- Clear Storage removed 4,636,803,011 bytes in the first pass, 8,713,742,782 bytes in the rollback-tree/sibling-backup pass, and 1,222,453,103 bytes in the final historical-backup pass. The final dashboard reports `status=ok`, `usedPercent=47.83`, 22.6 GB used and 24.7 GB available (`df`: 48% used); the live app, database, current packages and newest backup were retained.
- The three newest rollback trees remain on disk and are protected by the 30-minute deployment grace period; subsequent Clear Storage runs remove them when older than 30 minutes.
- `BROWNSKNDAMMY` was offline at deployment time (`LastSeenAt` 03:37 UTC), so live two-computer tray/input verification remains pending; it will pick up Agent `1.3.38` on its next connection.
