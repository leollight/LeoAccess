# Leo Access Storage Dashboard and Backup Automation

**Status: implemented and tested on 20 December 2026.** The VPS backup timer is
enabled, real backup cycles have passed restore verification, and the PC offsite pull has
downloaded and hash-verified that backup. No production deployment was performed.

## 1. Storage dashboard

### Location

Sign in to the Controller and open **Settings > Server Storage**. The card shows:

- total, used and free capacity for the volume that hosts the backend;
- used percentage and a capacity bar;
- application, database, backup and temporary storage with size and share of used space;
- recent history, newest first;
- alerts at **70%**, **80%** and **90%** used:
  - 70%: elevated, review backups and temporary files;
  - 80%: high, plan cleanup before deploying;
  - 90%: critical, free space required now.

The **Refresh** button asks the server to recompute the category scan. Normal
navigation uses a 30-second cache so opening Settings does not repeatedly walk large
directories.

### API

```text
GET /api/health/storage/dashboard
GET /api/health/storage/dashboard?refresh=true
Authorization: UserAuthenticated
Cache-Control: no-store
```

Response type: `ServerStorageDashboardDto` in
`src/LeoAccess.Contracts/Diagnostics/DiagnosticsContracts.cs`.

Older servers that do not expose the dashboard endpoint fall back to the existing
`/api/health/storage` response and show the capacity without category detail.

### Portable category detection

`StorageStatusService` uses the backend content root and the platform:

- application: content root, `AppContext.BaseDirectory`, configured
  `HostPackage:Directory`, `ControllerPackage:Directory`, and on Linux the usual
  `/opt/leoaccess` and `/var/www` paths;
- persistent runtime data: `/var/lib/leoaccess/App_Data` on Linux (linked into the
  application tree as `App_Data`), including installers, release feed, history and
  signing material;
- backup: `Backups`, `App_Data/Backups`, `App_Data/HostInstaller/agent-archives`,
  configured `Storage:BackupDirectories`, and on Linux `/var/backups/leoaccess`,
  `/opt/leoaccess-backups`, `/opt/backups/leoaccess`, and `/opt/leoaccess/backups`;
- previous versions: `app-pre-*`, `app-bak-*`, and `packages-*` trees beside the
  live app or under `/opt/leoaccess/backups`;
- temporary: `App_Data/Temp`, the OS temp directory and configured
  `Storage:TempDirectories`;
- database: PostgreSQL `pg_database_size(current_database())` where available, plus
  configured `Storage:DatabaseDirectories` as a fallback.

Directories are de-duplicated by containment, inaccessible/reparse-point directories
are skipped, and scans are capped at 25,000 entries per category so a large volume
cannot block a health request indefinitely. No Linux-only shell command is required.

### Privileged OS cache cleanup

On Linux, the Storage dashboard's optional system-cache cleanup connects to
`/run/leoaccess-system-clean.sock` (configurable with `Storage:SystemCleanSocket`).
The socket is owned by `root:leoaccess` mode `0660` and is implemented by
`leoaccess-system-clean.socket` plus the per-connection
`leoaccess-system-clean@.service`. The backend no longer needs `sudo` or setuid
privileges; the helper service is the only component that touches journald, apt,
root build caches, `/var/www/html` and disabled snap revisions.

The same helper also deletes root-owned rollback trees requested by the Storage
dashboard. The request is `delete-app-backup <base64-path>`; the helper re-validates
a hardcoded allow-list (`/opt/leoaccess/app-pre-*`, `/opt/leoaccess/app-bak-*`, and
`/opt/leoaccess/backups/packages-*`), refuses symlinks, enforces the 30-minute
deployment guard, always keeps the newest package backup, and reports the actual
`removedBytes`, `removedFiles`, and `removedDirs`. The backend counts only bytes
whose files were actually deleted and surfaces permission failures instead of
claiming success.

### History

History is stored in `App_Data/storage-history.json` by default, or at
`Storage:HistoryFilePath`. A sample is recorded every 15 minutes, or when used space
changes by at least 1%. Up to 60 points are retained. Writes use a temp file plus
atomic replace; failures fall back to the in-memory sample for the current request.
The existing `StorageMonitorService` samples every 15 minutes and logs warning/critical
capacity messages.

### Configuration

```json
{
  "Storage": {
    "WarningFreePercent": 15,
    "CriticalFreePercent": 5,
    "MonitorIntervalMinutes": 15,
    "HistoryFilePath": "App_Data/storage-history.json",
    "BackupDirectories": [],
    "TempDirectories": [],
    "ApplicationDirectories": [],
    "DatabaseDirectories": []
  }
}
```

The dashboard's 70/80/90% alerts are usage thresholds. The older
`WarningFreePercent`/`CriticalFreePercent` settings remain the server-side
free-space log/health thresholds and can be adjusted independently.

### Regression coverage

`tests/LeoAccess.Backend.Tests/StorageDashboardTests.cs` verifies capacity fields,
the four categories, backup/temp byte accounting, history persistence, and a second
cached request.

## 2. Backup automation

### Components

| Item | Path |
|---|---|
| Cycle script | `scripts/ops/Invoke-LeoAccessBackupCycle.sh` |
| Retention script | `scripts/ops/Rotate-LeoAccessBackups.py` |
| Installer | `scripts/ops/Install-LeoAccessBackupAutomation.sh` |
| systemd service | `scripts/ops/leoaccess-backup.service` |
| systemd timer | `scripts/ops/leoaccess-backup.timer` |
| Environment template | `scripts/ops/backup.env.example` |
| PC offsite pull | `scripts/ops/Sync-LeoAccessOffsiteBackups.ps1` |

Installed on the VPS:

```text
/usr/local/lib/leoaccess/Invoke-LeoAccessBackupCycle.sh
/usr/local/lib/leoaccess/Rotate-LeoAccessBackups.py
/etc/leoaccess/backup.env
/etc/leoaccess/backup-passphrase          (root:postgres, 0640)
/var/backups/leoaccess/postgres/          (postgres:postgres, 0755)
/var/backups/leoaccess/postgres/backup-status.json
```

The scripts live under `/usr/local/lib/leoaccess` because `/opt/leoaccess` is not
traversable by the `postgres` service user. The backup directory is outside the
application tree for the same reason.

### Schedule

```text
leoaccess-backup.timer
OnCalendar=*-*-* 02:15:00 UTC
Persistent=true
RandomizedDelaySec=300
```

`Persistent=true` means a missed run starts after the host comes back. The timer was
enabled on 20 December 2026 and the first scheduled run is
**21 December 2026, in the 02:15-02:20 UTC window** (the randomized five-minute delay is visible in
`systemctl list-timers`).

### Cycle order

The cycle never rotates or promotes a backup until validation succeeds:

1. `pg_dump -Fc` of `leoaccess_prod`;
2. `pg_restore --list` of the dump;
3. AES-256-CBC + PBKDF2 salted OpenSSL encryption using the passphrase file;
4. decrypt to a temporary file and compare it byte-for-byte with the dump;
5. `pg_restore --list` of the decrypted archive;
6. create a temporary database and restore the archive;
7. compare core counts: `users` and `devices` must equal live; `sessions`,
   `audit_events` and `enrolment_tokens` must be present;
8. promote the encrypted dump and write its SHA-256;
9. optional offsite rclone copy and `rclone check`;
10. run retention, always protecting the newest backup and the last valid backup;
11. write success/failure status and optionally send a webhook.

On failure, the status file records the failure while preserving the previous
`lastValidBackup`; the encrypted temp file is removed and no existing backup is
deleted.

### Retention

`Rotate-LeoAccessBackups.py` keeps the union of:

- every backup from the last 3 days;
- the newest backup in each ISO week for the last 14 days;
- the newest backup in each calendar month for the current and previous month;
- the newest backup overall;
- the explicit last valid backup.

One backup may satisfy several classes. Files are matched by
`<db>-YYYYMMDDTHHMMSSZ.dump.enc` and only matching `.sha256` files are removed.
Dry-run is the default; the cycle calls it with `--apply`.

### Reporting and status

```bash
sudo systemctl status leoaccess-backup.service
sudo journalctl -u leoaccess-backup.service -n 100 --no-pager
sudo jq . /var/backups/leoaccess/postgres/backup-status.json
```

`backup-status.json` includes status, timestamps, tag, database, backup path, size,
SHA-256, archive entry count, restore verification, offsite status, rotation summary,
last valid backup and message. Set `LEO_BACKUP_WEBHOOK_URL` to post the same result
to an alerting endpoint. Without a webhook, systemd/journal plus the status file are
the reporting path.

### Offsite copy on this PC

The current offsite destination is the authorised PC, not a cloud bucket:

- script: `scripts/ops/Sync-LeoAccessOffsiteBackups.ps1`;
- destination: `C:\Users\deenl\Documents\LeoAccess-Server-Backups\Automated`;
- it reads the VPS status file, refuses a backup that is not `success` and
  `restoreVerified=true`, downloads the encrypted dump, checks the SHA-256 and writes
  `offsite-status.json`;
- `offsite-status.json` records `status`, the last successful backup under
  `lastSuccess`, and the latest failed attempt under `lastFailure`. A failure changes
  the top-level status/message but preserves the last successful file, timestamp and
  SHA-256;
- local retention uses the same daily/weekly/monthly union;
- scheduled task `LeoAccess Offsite Backup Sync` runs daily at **10:30 local**;
- a Startup shortcut runs the same pull at sign-in, covering missed daily runs;
- manual run: `powershell -File scripts\ops\Sync-LeoAccessOffsiteBackups.ps1 -Apply`.

Tested on 20 December 2026: the PC copy matched the VPS SHA-256
`88871d9b3d84ce8107b69695ca3b4acb71cdc9dcdc5b964ece2509c19d13adc7`.
The daily scheduled task was started through Task Scheduler and returned result `0`.

The PC must be powered on and the user signed in for the daily/startup pull. The VPS
retains its local verified copies, so a missed PC pull does not delete the only copy.

### Optional cloud destination

Set `LEO_BACKUP_REMOTE` in `/etc/leoaccess/backup.env` to an rclone remote, for
example:

```text
LEO_BACKUP_REMOTE=leoaccess-s3:leoaccess-backups/postgres
```

Install and configure rclone, then run one manual cycle. If the variable is set but
rclone is missing, the cycle fails rather than silently claiming an offsite copy.
The remote is verified with `rclone check --checksum` before retention. Cloud
credentials are **not** configured yet; the PC pull is the active offsite copy.

### Passphrase

The existing backup passphrase is in the local recovery set at
`Configuration/backup-passphrase.txt` and on the VPS at
`/etc/leoaccess/backup-passphrase` (root:postgres, 0640). The VPS copy is required
for unattended encryption and restore verification. Keep the local copy separate;
without it the encrypted backups cannot be restored.

### Pre-deployment backup

Before every production deployment:

```bash
sudo -u postgres env LEO_BACKUP_TAG=pre-deploy \
  /usr/local/lib/leoaccess/Invoke-LeoAccessBackupCycle.sh
jq . /var/backups/leoaccess/postgres/backup-status.json
```

Then run the PC pull so a second copy exists before deployment:

```powershell
powershell -File scripts\ops\Sync-LeoAccessOffsiteBackups.ps1 -Apply
```

Do not deploy if `status` is not `success`, `restoreVerified` is not `true`, or the
PC SHA-256 check fails. Deployments also keep the current and one previous verified
application release; the application rollback bundles are separate from this database
cycle.

### Restore

```bash
openssl enc -d -aes-256-cbc -pbkdf2 \
  -pass file:/etc/leoaccess/backup-passphrase \
  -in leoaccess_prod-YYYYMMDDTHHMMSSZ.dump.enc \
  | pg_restore -d leoaccess_prod --no-owner --no-privileges
```

The larger recovery set README contains the full application, configuration and
Option-C restore procedure.

## 3. Test evidence

| Check | Result |
|---|---|
| VPS manual cycle | success, 7,202,080-byte encrypted dump, SHA-256 `88871...adc7` |
| Restore verification | temporary DB created, core counts matched, dropped |
| Retention dry-run | 13 synthetic backups: kept 5, deleted 8 expired pairs |
| Rotation after real cycle | applied; one backup retained |
| PC offsite pull | downloaded, SHA-256 matched, `offsite-status.json` success |
| PC offsite failure path | forced missing-status failure: top-level `failure`, `lastSuccess` preserved, dummy backup retained |
| PC scheduled task | ran via Task Scheduler, result `0` |
| VPS timer | enabled, next run 21 Dec 2026 in the 02:15-02:20 UTC window |
| VPS health after cleanup | `status=ok`, `ready=true`, `databaseReady=true`, version `1.1.9.8` |

## 4. Known limits / follow-ups

- No cloud object-storage credentials are configured. Add rclone or another
  offsite destination to remove the dependency on the PC being online.
- The PC pull runs in an interactive user session. A machine-level service would be
  needed for pull-without-login.
- The passphrase is stored on the VPS by necessity for unattended encryption. If a
  public-key workflow is preferred later, migrate to GPG with the private key kept
  only off-VPS.
- The dashboard warns at 70/80/90% used; adjust the server free-space log thresholds
  under `Storage` if the operational policy changes.
- 2FA/MFA remains out of scope.
`nThe dashboard source is built and tested locally, but production still runs 1.1.9.8; until the next deployment the Controller uses the `/api/health/storage` fallback and shows capacity without category detail.`n
- Final verification after implementation: Release build 0 warnings / 0 errors; tests 507 passed / 7 skipped / 0 failed.

### Application rollback bundles

The encrypted daily cycle covers the PostgreSQL database. Application rollback is
separate: keep the current `/opt/leoaccess/app` tree, the previous 1.1.9.5 bundle
(`app-pre-1196-20261218T192212Z.tar.gz`), the 1.1.9.8 binary snapshot and the local
`Production/app` copy. These archives are verified by extraction/use and retained on
both the VPS and the PC recovery set. Before an application deployment, snapshot the
changed application tree if it differs from the retained rollback bundle, and copy the
new bundle off the VPS. Do not overwrite the current rollback until the new release has
passed acceptance.
