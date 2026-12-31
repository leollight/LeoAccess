# Deployment Record - 31 December 2026 (1.1.16.40 / Host Agent 1.3.103)

## Release

- Backend: `1.1.16.40`
- Controller: `1.1.16.40`
- Host Agent feed: `1.3.103` (unchanged)
- No database migration was added.

## Immediate audit fixes

- `SignallingHub.OnDisconnectedAsync` now removes `SessionAnswerOwners` entries owned
  by the dropped connection, so a reconnected Host can answer a recovered session.
- Invitation documents now require a valid staged Host agent SHA-256; missing manifest
  data fails document generation instead of emitting an unverified launcher.
- `AtRestProtector` logs structured warnings when protected strings/bytes cannot be
  decrypted instead of failing silently.
- SignalR now uses 10 s keep-alive, 35 s client timeout and four parallel invocations
  per client.
- Versions bumped above the live Controller `.39` so a clean build cannot downgrade it.

## Backup and rollback

- Previous application tree: `/opt/leoaccess/app-pre-1.1.16.40-20261231T034943Z`
- Previous package directories: `/opt/leoaccess/backups/packages-1.1.16.40-20261231T034943Z`
- Previous environment file: `/etc/leoaccess/leoaccess.env.pre-1.1.16.40`
- Database dump: `/var/backups/leoaccess/leoaccess_prod-post-1.1.16.40-20261231T040046Z.dump`
- Binary rollback tree: `/opt/leoaccess/app-bak-1.1.16.38-20261231T034943Z`

## Package hashes

- Controller update ZIP: `84,645,908` bytes,
  SHA-256 `eb82b8f1f74f44f50d879d3bca58f2a01facbdf3ad0653647f0b6ca0cc58c6dc`
- Controller setup ZIP: `152,047,140` bytes,
  SHA-256 `60bafcb266260f9fe47794e520976e81a543a41b9b305373f5104443287643fa`

## Verification

- `dotnet build LeoAccess.sln -c Release`: 0 warnings, 0 errors.
- Suites: Contracts 52 passed; Security 95 passed; Backend 200 passed / 4 opt-in
  skipped; Windows integration 273 passed / 3 opt-in skipped.
- Production release gate: passed
  (`backend=1.1.16.40 controller=1.1.16.40 host=1.3.103`); health confirms
  `stepUpEnforced=true`.
