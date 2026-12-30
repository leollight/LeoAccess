# Deployment Record - 30 December 2026 (1.1.16.34 / Host Agent 1.3.99)

## Result

Production `https://connect.leoaccess.online` is serving:

- Backend: `1.1.16.34`
- Controller feed: `1.1.16.34`
- Host Agent feed: `1.3.99`
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`,
  `turnConfigured=true`, `stepUpEnforced=false`
- Release gate: passed for backend `1.1.16.34`, Controller `1.1.16.34`, Host `1.3.99`

No database migration was introduced by this release.

## Top bar and updates

- Reduced only the horizontal gap between the header emblem and the role/wordmark
  group.
- Update banner now says `New update available…` with version and download size
  only. Release notes are no longer shown there.
- The banner has one `Update` action plus a compact `×` dismiss button.
- Removed the permanent header Update button beside notifications.
- Update progress bar is taller, half-width, pill-shaped, and maps the actual
  percentage exactly.
- Downloads no longer close the app automatically. A modal `RestartUpdateDialog`
  shows when staging completes and requires an explicit `Restart Now` action.
  Choosing `Later` keeps the staged update ready for the next click.

## Server storage

- Used/Free/Total tiles were narrowed; the pie chart area is larger.
- Removed the non-functional Clean Temporary Files button and the temporary
  files category row. Temporary cleanup remains an internal part of Clear
  Storage but is no longer presented as a separate feature.
- Removed the redundant `Primary Administrator only` strings.
- Added a `Previous versions` category covering superseded app trees, `.bak`
  package directories, and archived release assets.
- Clear Storage confirmation now shows the previous-versions and backup byte
  breakdown before deletion. The allowlist continues to preserve the live app,
  database, configuration, current release packages, newest database backup, and
  agent archives referenced by active invitations.
- Linux OS cache cleanup moved into a dedicated `Cleanup options` panel. It is
  shown only when the server reports the privileged helper available and names
  the journald/apt/snap scope.

## Invitations, connections and Host deletion

- Connections now expands each invitation's per-Host cycles into separate rows.
  Unused invitations remain in Links and do not appear as Connections.
- Each row carries the invitation Name/Type plus that Host's actual name and
  status (`Installation started`, enrolled, active, etc.).
- Expired invitations disable Rename in the UI and the backend rejects rename or
  edit requests with 409.
- Host deletion confirmation now explicitly states that server records, camera
  media, keystrokes, invitations, and local Gallery/Keylog folders are removed.
  The Controller purges the Host folder after the server confirms deletion.

## Files

- Video entries now request a Windows video thumbnail through the storage
  thumbnail provider, using the same preview column as photos.
- Protected videos are decrypted to a temporary file only for thumbnail
  generation and cleaned up immediately.

## Verification

- Release build: 0 warnings, 0 errors.
- Contracts: 52 passed.
- Security: 94 passed.
- Backend: 190 passed, 4 skipped.
- Windows integration: 254 passed, 3 skipped.
- Storage dashboard/cleanup tests: 9 passed.
- Release gate passed.
- No database migration was required.

## Published files

- Controller update ZIP: `84,620,589` bytes,
  SHA-256 `97c3af181616191283f2db9a506b7d6ac91eeb1656b8fa10f34699c02410c953`
- Controller setup ZIP: `152,017,435` bytes,
  SHA-256 `698aa9e98d6aa49b1c7866dcb00017110339e13fd59e463b373dae1c4def257b`
- Host Agent ZIP: `150,622,043` bytes,
  SHA-256 `b766fbf0851a25324bbfab873aa3cdfe7cd08dfc4567befc756d8bbfdd65e735`
- Host setup EXE: `152,604,174` bytes,
  SHA-256 `b838fe64ec262d881a02d672759bec38043a5078a3339cac930a5650f312cae5`
- Backend release tarball: `30,579,773` bytes,
  SHA-256 `ad60779c66dc375187e891f8a82b2261e37171ab62a5ca6f97bd2ae20a208d38`
- Package release tarball: `1,555,221,621` bytes,
  SHA-256 `854e655982e2bc2a36d8993b30089267c4a39a3a3b1428cee2bc257ce2fa6d8a`

## Backups and rollback

- Previous backend binaries:
  `/opt/leoaccess/app-pre-1.1.16.34-20261230T155028Z`
- Previous package directories:
  `/opt/leoaccess/backups/packages-1.1.16.34-20261230T155028Z`
- Pre-migration database backup from `1.1.16.32` remains:
  `/var/backups/leoaccess/leoaccess_prod-pre-1.1.16.32.dump`

Binary rollback:

```bash
sudo systemctl stop leoaccess-backend
sudo find /opt/leoaccess/app -mindepth 1 -maxdepth 1 ! -name App_Data -exec rm -rf {} +
sudo tar -C /opt/leoaccess/app-pre-1.1.16.34-20261230T155028Z -cf - . | sudo tar -C /opt/leoaccess/app -xf -
sudo rm -rf /opt/leoaccess/app/App_Data/ControllerPackage
sudo rm -rf /opt/leoaccess/app/App_Data/HostInstaller
sudo rm -rf /opt/leoaccess/app/App_Data/Releases
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.34-20261230T155028Z/ControllerPackage /opt/leoaccess/app/App_Data/ControllerPackage
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.34-20261230T155028Z/HostInstaller /opt/leoaccess/app/App_Data/HostInstaller
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.34-20261230T155028Z/Releases /opt/leoaccess/app/App_Data/Releases
sudo chown -R leoaccess:leoaccess /opt/leoaccess/app
sudo systemctl reset-failed leoaccess-backend
sudo systemctl start leoaccess-backend
```
