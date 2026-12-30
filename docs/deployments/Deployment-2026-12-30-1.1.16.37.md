# Deployment Record - 30 December 2026 (1.1.16.37 / Host Agent 1.3.102)

## Release

- Backend: `1.1.16.37`
- Controller: `1.1.16.37`
- Host Agent feed: `1.3.102`
- No database migration was added.

## Security and correctness

- `LeoAccessSecureDesktop` runs from `%ProgramData%\LeoAccess\Helper\<version>` with
  SYSTEM/Administrators FullControl and Users ReadAndExecute ACLs.
- The complete helper payload is signed with a dedicated ECDSA P-256 manifest key;
  every file length and SHA-256 is verified inside protected ProgramData staging
  before the live service is touched.
- Linux storage cleanup routes allow-listed `/opt/leoaccess/...` paths directly to
  the privileged helper, accepts `app-*-bak-*`, and uses folder-name timestamps for
  the newest-package and 30-minute guards.
- Host uninstall removes only `%ProgramFiles%\LeoAccess\Host` and
  `%ProgramFiles%\LeoAccess\Helper`; the parent is removed only when empty.
- Video thumbnail generation is deduplicated per sidecar and writes atomically.
- Storage traversal continues past inaccessible sibling directories.
- Document preview has one page scroller plus the document scroller; the duplicate
  Exit Preview button is removed.
- Active link editing uses one dirty-state tracker. Expired and revoked links remain
  locked and API-rejected.
- A newer invitation supersedes older incomplete or superseded tokens. A connected
  Host updates to the newest invitation without revoking the device.
- Host install/config writes are serialized across processes.
- Session, pending-approval, user-ended and re-enrolment states have distinct
  messages; a user-ended session no longer reports “Access revoked”.

## Backup and rollback

- Previous application tree: `/opt/leoaccess/app-pre-1.1.16.37-20261230T233911Z`
- Previous package directories: `/opt/leoaccess/backups/packages-1.1.16.37-20261230T233911Z`
- Previous environment file: `/etc/leoaccess/leoaccess.env.pre-1.1.16.37`
- Database dump: `/var/backups/leoaccess/leoaccess_prod-pre-1.1.16.37-20261230T233907Z.dump`
- Binary rollback tree: `/opt/leoaccess/app-bak-1.1.16.36-20261230T233911Z`

## Package hashes

- Controller update ZIP: `84,643,264` bytes,
  SHA-256 `19df5621796181f209ece44af48915751ba99a70d080cdb0dd90615a2f8e9ef6`
- Controller setup ZIP: `152,044,348` bytes,
  SHA-256 `5e3dafd9184fb9a7d8330f29433495c7fd0aa004a8c5f85d0d775a5278e02683`
- Host Agent ZIP: `150,662,025` bytes,
  SHA-256 `ced3b8514b168f58b1fa6575602f68abf9ce223501a80ecc5f2a825b80e24f3d`
- Host setup EXE: `232,521,808` bytes,
  SHA-256 `7ebb88b5f667429b4cd0afd9f00309774a8a5e4beeca5982955945fb33a3aeeb`

## Verification

- `dotnet build LeoAccess.sln -c Release`: 0 warnings, 0 errors.
- Focused helper trust, connection lifecycle, invitation supersession, storage order,
  and session-message tests passed.
- Full suites: Backend 195 passed / 4 opt-in skipped; Windows integration 265 passed /
  3 opt-in skipped; Security 94 passed; Contracts 52 passed.
- Production release gate: passed
  (`backend=1.1.16.37 controller=1.1.16.37 host=1.3.102`).
- Public downloads verified byte-for-byte: Host Agent ZIP `150,662,025` bytes
  SHA-256 `ced3b851…24f3d`; Controller update ZIP `84,643,264` bytes
  SHA-256 `19df5621…e9ef6`.
- Updated `/usr/local/sbin/leoaccess-system-clean` deployed (hash
  `fee259d1…060fcb`); socket answered and the allow-listed delete path removed the
  stale `app-pre-1.1.16.35` tree (6.36 GB), taking disk usage from 86% to 72%.
- Live Host rollout: `DESKTOP-619J3PN` was offline at deploy time
  (`AppVersion 1.3.101`, last online `2026-12-30 21:25Z`); real Host
  update/secure-desktop unlock verification is pending its next online connection
  with a `1.1.16.37` Controller.
