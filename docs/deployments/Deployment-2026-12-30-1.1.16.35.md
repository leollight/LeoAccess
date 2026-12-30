# Deployment Record - 30 December 2026 (1.1.16.35 / Host Agent 1.3.100)

## Release

- Backend: `1.1.16.35`
- Controller: `1.1.16.35`
- Host Agent feed: `1.3.100`
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`,
  `turnConfigured=true`, `emailDeliveryConfigured=true`
- Release gate: passed for backend `1.1.16.35`, Controller `1.1.16.35`, Host `1.3.100`
- No database migration was added.

## Backup and rollback

- Previous application tree:
  `/opt/leoaccess/app-pre-1.1.16.35-20261230T184651Z`
- Previous package directories:
  `/opt/leoaccess/backups/packages-1.1.16.35-20261230T184651Z`
- Previous backend binaries after the swap:
  `/opt/leoaccess/app-bak-1.1.16.34-20261230T191500Z`
- Previous environment file:
  `/etc/leoaccess/leoaccess.env.pre-1.1.16.35`

Rollback to the previous application tree:

```bash
sudo systemctl stop leoaccess-backend
sudo mv /opt/leoaccess/app /opt/leoaccess/app-failed-1.1.16.35
sudo mv /opt/leoaccess/app-pre-1.1.16.35-20261230T184651Z /opt/leoaccess/app
sudo systemctl start leoaccess-backend
```

The `app-pre-*` tree is a complete pre-deploy copy, including the previous
`App_Data` and package feeds. The `app-bak-*` tree contains only the previous
backend binaries after the live `App_Data` was moved into the new tree.

## Package hashes

- Controller update ZIP: `84,637,519` bytes,
  SHA-256 `120a7f0d88304e2a26de7119f225e017085a4e291d48dcde1933a5ff868f7217`
- Controller setup ZIP: `152,035,885` bytes,
  SHA-256 `18fbcc80a8af8d72c49aedfe2ecb16f0b5bf4b8d21b23537e1eea5a840fcfd3c`
- Host Agent ZIP: `150,630,304` bytes,
  SHA-256 `c8079403eb22f69dad9dc603d2c79dd30046d8f97c799f220d4d5d4da3718be1`
- Host setup EXE: `152,609,869` bytes,
  SHA-256 `024c728aa6dceb011508d11d1ceaa1be67bbfd70028db3338219d92cb460cbc3`

## Security and compatibility configuration

- `Security__AllowLegacyCameraStart=true` was added explicitly because
  production telemetry still shows Controller `1.1.9.x` clients. Remove it
  after Controller adoption reaches `1.1.16.31+`.
- `Storage__BackfillInvitationHashes=false` disables the one-time invitation
  hash backfill startup service. Re-enable it only if a fresh environment needs
  the backfill.
- `Security__RequireStepUpForSensitiveOperations=false` remains unchanged and
  is why `/api/health` reports `stepUpEnforced=false`. It was confirmed in
  `/etc/leoaccess/leoaccess.env`; this release does not turn enforcement on.

## Storage cleanup

- Installed the updated root-owned helper at
  `/usr/local/sbin/leoaccess-system-clean` with socket activation.
- The helper now accepts only `/opt/leoaccess/app-pre-*`,
  `/opt/leoaccess/app-bak-*`, and `/opt/leoaccess/backups/packages-*`, refuses
  symlinks, preserves the newest package backup, and enforces the 30-minute
  deployment guard.
- Verified `clean-os-caches` and `delete-app-backup` over
  `/run/leoaccess-system-clean.sock`. Removing the obsolete
  `packages-1.1.16.27-*` and `packages-1.1.16.29-*` trees reclaimed
  `4,244,268,329` bytes; the newest package backup was verified as preserved.

## Host secure-desktop trust

- The SYSTEM helper now accepts `REGISTER-CLIENT` / `PRUNE-CLIENT` only over
  the authenticated Agent pipe, only for the exact running Agent path, and
  only with a valid SHA-256 and no reparse points.
- The Host updater stages `Helper.next`; the elevated one-shot refresh stops
  `LeoAccessSecureDesktop`, swaps the helper directory, re-registers the new
  Agent hash, and restarts the service.
- The `1.3.99 -> 1.3.100` bootstrap uses the same elevated refresh task
  because the old helper predates `REGISTER-CLIENT`. Future Host updates use
  the authenticated pipe directly.

## Verification

- `dotnet build LeoAccess.sln -c Release`: 0 warnings, 0 errors.
- Contracts, Security, Backend, and Windows integration suites passed.
- `scripts/Verify-ProductionRelease.ps1` passed against
  `https://connect.leoaccess.online`.
