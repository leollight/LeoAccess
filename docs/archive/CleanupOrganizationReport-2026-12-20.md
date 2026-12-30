# Storage Cleanup and Organisation Report â€” 20 December 2026

> Historical note: at the time of this report, `leollight/LeoConnect` was the active
> repository. The active repository is now `leollight/LeoAccess`; `LeoConnect` is retained
> as the preserved legacy repository.

## 1. Authoritative locations

- **Local source of truth:** `C:\Users\deenl\Documents\Default Project\LeoAccess`
- **GitHub:** `leollight/LeoConnect`, branch `antigravity-remote-fixes`
- **Local recovery set:** `C:\Users\deenl\Documents\LeoAccess-Server-Backups`
- **Production VPS:** `132.145.31.227` (`/opt/leoaccess`, `/var/backups`, `/opt/remotedesktop`)

## 2. Local PC storage

| Measure | Before | After |
|---|---:|---:|
| Authoritative repo | 20,808,817,907 bytes (19.38 GB) | 59,880,958 bytes (57.1 MB) |
| Old competing source copies | 7,964,841,739 bytes (7.42 GB) | 0 |
| Local recovery set | 8,892,986,887 bytes (8.28 GB) | 11,724,749,947 bytes (10.92 GB) |
| Leo Access-related total | approximately 37.7 GB | approximately 11.0 GB |
| C: free space at final check | â€” | 32.44 GB |

The repo reduction is from removing only generated/ignored output, not source:
`artifacts/` (14.1 GB), all `src/**/bin`, `src/**/obj`, test `bin`/`obj`,
`web/RemoteDesktop.WebDashboard/node_modules`, `web/.../dist`,
`src/LeoAccess.Backend/App_Data`, `TestResults`, the old
`LeoAccess-Stage2G1.5-Windows-Distribution.zip` (777.7 MB) and the old root
`LeoAccessHost-Setup.exe` (152.6 MB).

Removed old competing copies, with exact paths and sizes:

| Path | Files | Bytes |
|---|---:|---:|
| `C:\Users\deenl\Documents\LeoAccess-Backups` | 2,555 | 2,117,451,550 |
| `C:\Users\deenl\Documents\Default Project\LeoConnect-review` | 359 | 6,132,487 |
| `C:\Users\deenl\Downloads\LeoConnect-1.0.0-stage2g1.5-Source` | 368 | 7,165,299 |
| `C:\Users\deenl\Downloads\360 PLUS` | 2,684 | 1,704,280,633 |
| `C:\Users\deenl\.gemini\antigravity\scratch\LeoConnect` | 7,596 | 4,129,811,770 |

These were superseded source/distribution copies, not uncommitted current work. The `.gemini`
copyâ€™s Git HEAD was the old `v1.1.0-universal` tag; the current repo and recovery set are newer.

## 3. GitHub

| Item | Before | After |
|---|---|---|
| Branch | `antigravity-remote-fixes` at `83421af` | same branch at `ce59d09` |
| Remote branch head | `83421af` | `ce59d09` |
| Working tree | clean | clean |
| Code commit tested by CI | prior green run | [50640301107](https://github.com/leollight/LeoConnect/actions/runs/50640301107) green |
| Legacy release | `v1.1.0-universal` + 3 assets | retained unchanged |
| Tags/branches | v1.1.0-universal, main, current branch | retained |

No Git history was rewritten, no branches/tags were deleted, and no obsolete GitHub release
asset was removed. The legacy release is retained as history pending an explicit release-asset
retirement decision.

## 4. VPS

| Measure | Before | After |
|---|---:|---:|
| Root used | 45,037,613,056 bytes (96%) | 19,786,702,848 bytes (42%) |
| Free | 2,266,877,952 bytes | 27,517,788,160 bytes |
| Reclaimed | â€” | **25,250,910,208 bytes (~23.5 GiB)** |

All production services remained active and healthy after cleanup:
`leoaccess-backend`, `nginx`, `postgresql@17-main`, `coturn`, and
`coturn-stage2g15-test`. `/api/health` returned `status=ok`, `ready=true`,
`databaseReady=true`.

### VPS deletions

The exact path list and reasons are in `docs/archive/DiskCleanupFinalManifest-2026-12-20.md`. Removed:

- Obsolete application trees under `/opt/leoaccess`: 16,221,177,062 bytes.
- Redundant backup generations: 2,522,340,501 bytes.
- Old `/home/ubuntu` release/build artifacts: 3,145,981,498 bytes.
- Unused `/tmp` artifacts: 883,089,290 bytes.
- Two old `/opt/remotedesktop` rollback copies: 1,482,547,527 bytes.
- Old `/var/backups/leoaccess` package/web artifacts: 430,560,036 bytes.
- APT/fwupd caches, old crash dumps and journal vacuum: 671,592,414 bytes apparent.

No current application file, live database, active configuration, certificate, service or
systemd unit was deleted. The temporary `/tmp/leo-retained` transfer staging was also removed
after local SHA-256 verification.

### VPS retained

- `/opt/leoaccess/app` â€” current production application.
- `/opt/leoaccess/backups/app-pre-1196-20261218T192212Z.tar.gz` â€” full 1.1.9.5 rollback.
- `/opt/leoaccess/backups/packages-pre-1193-20261217T1215Z.tar.gz` â€” package snapshot.
- `/opt/leoaccess/backups/db-pre-1198...sql.gz` and `db-pre-1196...sql.gz`.
- `/opt/leoaccess/app-pre-1198-20261219T093010Z` â€” binary snapshot.
- `/opt/leoaccess/backups/pre-1.1.9-20261216T203844Z` â€” pre-1.1.9 rollback bundle.
- `/var/backups/leoconnect-option-c-20261205-161404Z` â€” Option-C branding archive.
- `/opt/remotedesktop/stage2g15-test` â€” active staging backend.
- `/opt/remotedesktop/.stage2g15-test-prev.20261204-pre-universal` â€” staging rollback.
- `/home/ubuntu/stage2g15-staging` and `stage2g15-authfix-staging` â€” 936 MB old staging source;
  retained for now because their recovery value was not fully established.
- `/tmp/leo-appdata-1198.tar.gz` â€” 606 MB; retained until its purpose is confirmed.

## 5. Independent recovery set

`C:\Users\deenl\Documents\LeoAccess-Server-Backups` contains 2,794 files / 11.72 GB and has a
full SHA-256 manifest. Verification result:

```text
Checked=2793 Failed=0 Missing=0
```

Retained contents:

- `Database/`: encrypted `pg_dump` (7,302,224 bytes; restore-verified) and encrypted globals.
- `Production/`: current application parts and extracted current app; current `/var/www`.
- `Rollback/`: full 1.1.9.5 app, package snapshot, 1.1.9.8 binary, staging rollback,
  pre-1.1.9 bundle, App_Data snapshot and both database dumps.
- `Option-C/`: full HostIdentityBuilder archive (SHA verified), web build, DB dump, nginx config.
- `Configuration/`: `/etc` configuration archive/extract, secrets, certificates/private keys,
  PostgreSQL/nginx/systemd/Coturn config and the backup passphrase.
- `Release-Packages/`: current production Controller update/setup ZIPs and current Host
  installer/agent package; all key hashes matched the VPS.

The recovery README is `C:\Users\deenl\Documents\LeoAccess-Server-Backups\README.md`.

## 6. Retention policy and procedures

Implemented in `docs/HousekeepingAndRetention.md` and scripts:

- `scripts/ops/Get-LeoAccessStorageReport.ps1` â€” read-only storage report.
- `scripts/ops/Remove-LeoAccessGeneratedOutputs.ps1` â€” dry-run by default; `-Apply` required.
- `scripts/ops/Verify-LeoAccessRecoveryBackups.ps1` â€” verifies the local SHA manifest.

Policy:

- Current release + one previous verified release.
- Daily DB backups 3 days; weekly 2 weeks; monthly 2 months; encrypted/off-host; restore-verified.
- Generated build output is disposable; source/configuration/recovery data is not.
- No second source copy; all work goes through the authoritative folder and Git.

This section was superseded later on 20 December 2026. The pre-1.1.9 bundle and package
snapshot are now retained in the local recovery set only; the VPS duplicates were removed.
The backup timer and PC offsite pull are installed and tested. See section 9 for the final
state.

## 7. Final verification

- Last code commit: `ce59d09f04349a551bad82a2de61a091026bd3b2`.
- Local branch and `origin/antigravity-remote-fixes` matched at that SHA before this report.
- CI run 50640301107 passed on that code commit.
- Release build: 0 warnings, 0 errors.
- Tests: 506 passed / 7 skipped / 0 failed (Backend 168/4, Windows 216/3, Security 72,
  Contracts 50).
- Local recovery SHA verification: 2,793 checked, 0 failed, 0 missing.
- VPS services: all active; health `status=ok`.
- Local working tree clean after generated-output cleanup.

## 8. Remaining items requiring approval

1. Retire the VPS `pre-1.1.9` bundle and `packages-pre-1193` if only current+previous release
   retention is desired.
2. Delete or retain `/home/ubuntu/stage2g15-staging` and `stage2g15-authfix-staging` (936 MB).
3. Confirm the purpose of `/tmp/leo-appdata-1198.tar.gz` (606 MB).
4. Decide whether to retire the legacy GitHub `v1.1.0-universal` release assets.
5. Approve installation of automated off-host backup/verification timers and provide the
   off-host destination/credentials.
6. Retain or retire the local recovery set after a second independent off-site copy exists.

## 9. Final update - executed 20 December 2026

### Storage automation

- Added the Settings > Server Storage dashboard with total/used/free capacity, used
  percentage, application/database/backup/temporary categories, rolling history and
  70/80/90% warnings.
- Added `GET /api/health/storage/dashboard` (`UserAuthenticated`, no-store) and the
  portable category/history service with a 30-second cache.
- Added `StorageDashboardTests` for capacity, categories and persisted history.

### Backup automation

- Installed `leoaccess-backup.timer` on the VPS: daily 02:15 UTC, persistent,
  randomized by up to 5 minutes. Next run after installation:
  21 December 2026, in the 02:15-02:20 UTC window.
- Two real cycles succeeded (the latest shown): 7,202,080-byte encrypted dump, SHA-256
  `88871d9b3d84ce8107b69695ca3b4acb71cdc9dcdc5b964ece2509c19d13adc7`, archive check,
  byte-for-byte decrypt comparison, temporary-database restore, core counts matched,
  promotion and retention.
- The PC offsite pull downloaded the same file, verified the SHA-256, wrote
  `Automated\offsite-status.json`, and ran successfully through the
  `LeoAccess Offsite Backup Sync` scheduled task (result 0). A Startup shortcut covers
  sign-in catch-up.
- Optional cloud rclone destination and webhook are supported but not configured.
  The active offsite copy is the PC; the VPS retains verified copies locally.

### Additional VPS cleanup

Removed only after exact local verification:

```text
781,437,220  /opt/leoaccess/backups/pre-1.1.9-20261216T203844Z
1,336,527,331  /opt/leoaccess/backups/packages-pre-1193-20261217T1215Z.tar.gz
 53,037,741  /opt/leoaccess/app-pre-1198-20261219T093010Z
606,151,354  /tmp/leo-appdata-1198.tar.gz
457,396,137  /home/ubuntu/stage2g15-staging
506,480,700  /home/ubuntu/stage2g15-authfix-staging
```

Total removed in this pass: **3,741,030,483 bytes (~3.48 GiB)**. Additional temporary
archive space on the VPS was also removed after the local copy was verified.

Final VPS state: **16,059,875,328 bytes used (34%), 31,244,615,680 bytes free**.
Production services remained active and `/api/health` returned `status=ok`,
`ready=true`, `databaseReady=true`, version `1.1.9.8`.

### Final recovery set

- `C:\Users\deenl\Documents\LeoAccess-Server-Backups`: 2,796 files /
  11,663,868,497 bytes, including the two dynamic files under `Automated\`.
  The static recovery manifest contains 2,790 entries.
- Added `Rollback\stage2g15-source-20261220.tar.gz` (789,286,226 bytes, SHA-256
  `B890BA3739993FCFA581C6C7069B5AC9C550493FEFEFC88F77AF06F7505A9963`).
- Removed four compressed copies that were byte-identical to extracted content:
  `app-controllerpackage`, `app-hostinstaller`, `app-releases` and `app-root`
  archives under `Production`.
- Full manifest verification after the changes: **2,790 checked, 0 failed, 0 missing**.

### GitHub

The legacy `v1.1.0-universal` release, tag and all three assets are retained as
history. No current deployment, feed or recovery procedure references them. Removing
assets is a separate retirement decision; the tag/history must not be rewritten.

### Remaining optional work

1. Configure a cloud rclone destination (or equivalent) to remove the dependency on the
   PC being online for an offsite copy.
2. Set `LEO_BACKUP_WEBHOOK_URL` if webhook alerting is required; systemd journal and
   `backup-status.json` already report success/failure.
3. Decide whether to retire the legacy GitHub release assets.
4. 2FA/MFA remains out of scope.
- Full verification: Release build 0 warnings / 0 errors; tests 507 passed / 7 skipped / 0 failed.
- CI run 50657013466 passed both jobs (build/test/dependency audit and web dashboard) on commit `7cb40a4`; the final documentation-only commits used `[skip ci]`.
