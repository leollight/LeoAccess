# Deployment Record - Host Agent `1.3.35` / Host package `1.1.15.0` - 23 December 2026

## Result

The Host Agent installation failure was traced to a locked Agent executable:

`The process cannot access the file 'C:\Users\HP\AppData\Local\Programs\LeoAccess\LeoAccess.Host.Agent.exe' because it is being used by another process.`

Production now serves the repaired Host package:

- Backend/Controller: `1.1.15.0` (unchanged)
- Host package/installer: `1.1.15.0`
- Per-user Host Agent: `1.3.35`
- Database: `leoaccess_prod`, `databaseReady=true`
- Schema: unchanged; no EF migration was applied
- External health: `status=ok`, `ready=true`, `databaseReady=true`

## Root cause and fix

The previous per-user Agent was still running during invitation installation. The watchdog or elevated interactive Agent task could restart it, or the non-elevated invitation installer could not terminate the elevated process, so `File.Copy` failed on the locked executable.

Agent `1.3.35` now:

- disables the watchdog and ends interactive Agent tasks before replacement,
- waits for every Agent process to exit,
- retries the copy,
- renames a still-locked old executable aside and writes the new executable at the canonical path,
- restores task supervision on success or failure.

## Published files

- Host Agent ZIP: 73,320,141 bytes,
  SHA-256 `55598114c76b304e5d621960b6bd8ff10114d64df280f3c7e3d148f71de9fb64`
- Host installer setup: 152,695,621 bytes,
  SHA-256 `fcb450d05014c9e72ab300f3341aeac235fb3e2a6a44e3a8ec706e1faf80d296`
- Staged HostInstaller bundle: 656,516,381 bytes,
  SHA-256 `007df682c9bc342a943a18378c704f8ea7231a5d11b4275f3e8d60dfbcd6035c`

## Backups

- Previous HostInstaller directory:
  `/opt/leoaccess/app/App_Data/HostInstaller.bak-1335final-20261223T105236Z`
- Earlier HostInstaller backup:
  `/opt/leoaccess/app/App_Data/HostInstaller.bak-1335-20261223T102157Z`

To roll back, stop the backend, restore the previous HostInstaller directory, restart the backend, then serve the old Agent package again. The application/database schema is unchanged.

## Important for old invitation documents

Old invitation documents embed the SHA-256 of the Agent package that existed when the document was generated. The old `1.3.34` package remains archived, so an old document still resolves to the broken package. **Create and send a fresh invitation** so the new document pins Agent `1.3.35`.
