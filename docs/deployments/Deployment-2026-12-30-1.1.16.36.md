# Deployment Record - 30 December 2026 (1.1.16.36 / Host Agent 1.3.101)

## Release

- Backend: `1.1.16.36`
- Controller: `1.1.16.36`
- Host Agent feed: `1.3.101`
- Health/release-gate results: `status=ok`, `ready=true`, `databaseReady=true`,
  `relayOnly=true`, `turnConfigured=true`; release gate passed for
  `backend=1.1.16.36 controller=1.1.16.36 host=1.3.101`.
- No database migration was added.

## Changes

- Compact, centered update banner with reduced height and width.
- Faster Host installation: shorter lifecycle-report waits, bounded bundle
  warm-up, Agent start before helper/firewall provisioning, and reduced
  elevated-task waits.
- Connections now show `Installation Completed` until the first successful
  connection, then permanently `Connected`.
- Pre-completion/failed/cancelled/no-response connections can be deleted
  without revocation.
- `Installation Completed` and `Connected` connections require revocation before
  deletion.
- Revoking or deleting a connection revokes the Host device and terminates its
  active sessions/signalling.
- Link deletion keeps its revoke-first rule and does not revoke the Host.

## Backup and rollback

- Previous application tree: `/opt/leoaccess/app-pre-1.1.16.36-20261230T204713Z`
- Previous package directories: `/opt/leoaccess/backups/packages-1.1.16.36-20261230T204713Z`
- Previous environment file: `/etc/leoaccess/leoaccess.env.pre-1.1.16.36`

## Package hashes

- Controller update ZIP: `84,638,143` bytes,
  SHA-256 `fc769d1cba71d2a766a3bdd45a256b4302ed410b8710408f5ef193a7ef4eff44`
- Controller setup ZIP: `152,036,639` bytes,
  SHA-256 `ccc5ac638237ba5b75a1c11e83cb59be70c9b2dba9cf874a3f79b4a883f6c5c8`
- Host Agent ZIP: `150,630,642` bytes,
  SHA-256 `bbbf22eca9615660bcadc25d3a7a11f3afdf1427b3a4322910a73901432e8fac`
- Host setup EXE: `152,610,182` bytes,
  SHA-256 `bca34fc7fb16212b18657ea0f699cf384c6089af1c5bc553268b9314661a0589`

## Verification

- `dotnet build LeoAccess.sln -c Release`: 0 warnings, 0 errors.
- Focused Invitation/Connection and update-banner tests passed.
- Backend suites: 193 passed, 4 opt-in skipped.
- Windows integration suites: 262 passed, 3 opt-in skipped.
- Production release gate: passed
  (`backend=1.1.16.36 controller=1.1.16.36 host=1.3.101`).
