# CRIT-05 — Production Storage, Backup, Coturn and Permission Plan

Status: **PLAN ONLY. Nothing in this document has been executed against production.**
Approval is required before any destructive command, service restart, certificate renewal, or live backup configuration.

## Verified production facts (read-only, 19 Dec 2026)

- Backend: `leoaccess-backend.service`, user `leoaccess`, `ProtectSystem=strict`, `NoNewPrivileges=true`.
- Database name: **`leoaccess_prod`** (read from the active environment configuration; the full connection string was not recorded here).
- PostgreSQL: cluster `17-main`, listening on `127.0.0.1:5432`.
- Disk: 45 GB total, 43 GB used, **2.0 GB free (96%)**.
- Swap: **none**; RAM 11 GiB (about 3.6 GiB free + 7.3 GiB buff/cache at inspection).
- `/opt/leoaccess` = 25 GB:
  - `/opt/leoaccess/backups` = 7.6 GB
  - several `app.prev-*` / `app.bak-*` trees ≈ 10 GB
  - `/opt/leoaccess/app` = 2.4 GB (of which `App_Data` = 2.4 GB, `HostInstaller` = 1.6 GB)
  - `/opt/leoaccess/app/App_Data/ControllerPackage.bak-1195-old` = 259 MB
  - `/opt/leoaccess/app/App_Data/Releases/ControllerUpdate.zip.bak-1195-old` = 81 MB
- `/tmp` = 1.4 GB of obsolete tarballs (`leo-appdata-1198.tar.gz` 579 MB, `leoaccess-1194` 619 MB, etc.).
- Journal: 508 MB (`journalctl --disk-usage`).
- Four `App_Data` directories/files are world-writable (`777`/`666`), including `App_Data`, `Releases`, `HostInstaller`, `ControllerPackage`.
- Two active Coturn services bind the same sockets:
  - `coturn.service` (main, IP cert valid 4 days)
  - `coturn-stage2g15-test.service` (staging, same 3478/5349)
- Certificates: `132.145.31.227` expires in 4 days; `leoaccess.online` has 75 days.
- Nginx is the only public 80/443 listener; PostgreSQL is loopback-only.

## 1. Immediate safety actions (after approval)

### 1.1 Stop the duplicate staging Coturn service

The staging service is obsolete and collides with the production relay on UDP/TCP 3478 and 5349. After approval:

```bash
sudo systemctl disable --now coturn-stage2g15-test.service
sudo systemctl status coturn.service --no-pager
sudo ss -lntup | grep -E ':(3478|5349)\b'
```

Verify exactly one `turnserver` process owns 3478/5349. Rollback: `sudo systemctl enable --now coturn-stage2g15-test.service` (only while its config/certs remain intact).

After two stable days, remove the staging unit/config/cert sync hook and its archive. Keep a copy of `/etc/systemd/system/coturn-stage2g15-test.service` and `/etc/coturn/turnserver-stage2g15-test.conf` in `/opt/leoaccess/backups/coturn-stage2g15-<date>/` before deletion.

### 1.2 Renew and wire the Coturn IP certificate

The main `turnserver.conf` currently points at the staging certificate directory (`/etc/coturn/stage2g15-test-certs/current/`), so renewal of the staging cert is on the production path. After approval:

1. Renew `132.145.31.227` with the existing certbot method (HTTP-01 or DNS as configured).
2. Point `cert`/`pkey` at a stable production path (for example `/etc/coturn/certs/current/fullchain.pem` and `privkey.pem`).
3. Install a deploy hook that copies the renewed files to that path, sets `turnserver:turnserver` ownership and `640` mode, then reloads Coturn.
4. Restart only `coturn.service`; verify a TURN allocation and the backend health.
5. Remove the staging cert sync hook only after the production path is verified.

Rollback: restore the previous `turnserver.conf` from a timestamped backup and restart `coturn.service`.

### 1.3 Free space (dry-run first)

Run `scripts/ops/Cleanup-LeoAccessStorage.sh` **without `--apply`** first. It prints exact candidates and sizes. The intended removal set, in priority order:

| Candidate | Approx. size | Keep? |
|---|---:|---|
| `/tmp/leo-appdata-1198.tar.gz` | 579 MB | No (failed/truncated upload) |
| `/tmp/leoaccess-1194` | 619 MB | No (old staging tree) |
| `/tmp/ControllerPackage-1195-followup.tar.gz` | 145 MB | No |
| `/tmp/leo-hotfix*.zip`, `leo-web-*.tgz`, `check`, old DLLs | ~35 MB | No |
| `/opt/leoaccess/app/App_Data/ControllerPackage.bak-1195-old` | 259 MB | No (superseded by 1.1.9.9) |
| `/opt/leoaccess/app/App_Data/Releases/ControllerUpdate.zip.bak-1195-old` | 81 MB | No |
| `/opt/leoaccess/app.prev-*`, `app.bak-stage11-*`, `app.bak-20261211-*`, `app-backup-1194`, `app-pre-1196-*` | ≈ 10 GB | Keep the newest one until the 1.1.9.9 package and rollback are verified; remove the rest |
| `/opt/leoaccess/backups` old archives | 7.6 GB | Keep the newest 2 verified DB/backup sets; prune older by retention |

Target after cleanup: at least **8-10 GB free** (≈ 75-80% used), leaving room for a 4 GB swap file, two encrypted database dumps, and a future release.

Do not delete the current `/opt/leoaccess/app`, `ControllerPackage`, `HostInstaller`, `Releases`, or the latest verified backup.

### 1.4 Journal retention

`/etc/systemd/journald.conf.d/leoaccess-retention.conf`:

```ini
[Journal]
SystemMaxUse=1G
SystemMaxFileSize=100M
MaxRetentionSec=14day
```

Apply with `sudo systemctl restart systemd-journald` and `sudo journalctl --vacuum-size=1G` (after approval). This caps journal growth while retaining two weeks of operational evidence.

### 1.5 Permissions

`scripts/ops/Apply-LeoAccessPermissions.sh` (dry-run default) applies:

- `/opt/leoaccess` → `root:leoaccess 750`
- `/opt/leoaccess/app` and `App_Data` → `leoaccess:leoaccess 750` (directories), `640` (files)
- `Releases`, `ControllerPackage`, `HostInstaller` → `leoaccess:leoaccess 750`, files `640`
- executables → `750` (`755` only if another service account must execute them)
- remove group/other write on every release artifact; remove `777`/`666`.

The backend runs as `leoaccess`; nginx serves only `/var/www`, not `App_Data`, so no `www-data` access is required. Verify downloads after the change. Rollback: restore the recorded ACL/mode manifest produced by the script's dry run.

### 1.6 Swap and memory pressure

No swap currently exists. After approval, `scripts/ops/Enable-LeoAccessSwap.sh` creates a 4 GB `/swapfile`, enables it, and sets `vm.swappiness=10`, `vm.vfs_cache_pressure=50`. Verify with `swapon --show` and `free -h`. Rollback: `swapoff /swapfile`, remove the fstab line and file.

## 2. Encrypted off-host PostgreSQL backups

Implemented with `leoaccess-backup.timer` and documented in
`docs/StorageAutomationAndDashboard.md`:

- `scripts/ops/Invoke-LeoAccessBackupCycle.sh`:
  - `pg_dump -Fc` the verified database (`LEO_DB_NAME`, default `leoaccess_prod`).
  - Encrypt with OpenSSL AES-256-CBC/PBKDF2 using the operator-managed passphrase.
  - Decrypt to a temp file, compare byte-for-byte, `pg_restore --list` verify.
  - Restore into a temporary database, compare core counts, then promote atomically.
  - Retention: 3 daily days, 2 weekly weeks, 2 monthly months; one backup may cover
    multiple classes; the newest and last-valid backups are always protected.
  - Optional off-host copy with `rclone` (configured by `LEO_BACKUP_REMOTE`).
- `scripts/ops/Rotate-LeoAccessBackups.py`: dry-run by default; called with
  `--apply` only after validation.
- `scripts/ops/Sync-LeoAccessOffsiteBackups.ps1`: PC pull with SHA-256 verification
  and the same retention union; daily task plus startup shortcut.
- Schedule daily at 02:15 UTC with `Persistent=true`; status in
  `/var/backups/leoaccess/postgres/backup-status.json`; optional webhook.
- The passphrase is stored on the VPS root:postgres and separately in the local
  recovery set. Keep both; without the passphrase the backups cannot be restored.

## 3. Monitoring and alerts

- `GET /api/health/storage` reports total/free bytes, free percent, and `ok|warning|critical`.
- `StorageMonitorService` logs every 15 minutes (configurable):
  - `Storage:WarningFreePercent` (default 15)
  - `Storage:CriticalFreePercent` (default 5)
  - `Storage:MonitorIntervalMinutes` (default 15)
- Wire the log warning/error to the existing alert channel (email or external monitor). Alert at warning, page at critical.
- Existing `/api/health` remains the readiness probe; `/api/health/storage` is a capacity probe.

## 4. Nginx and public-service review (plan only)

- Keep only the required 80/443 listeners; `postgresql` remains loopback-only and Coturn binds the public relay IP only.
- Remove/disable the default nginx site if present; keep the Leo Access vhost with explicit `server_name`, TLS 1.2/1.3, `server_tokens off`, HSTS after verification, `X-Content-Type-Options`, `Referrer-Policy`, and a request-size limit suitable for invitation uploads.
- Add rate limits for `/api/auth/*`, `/invite/*` and public download endpoints; keep the existing ASP.NET rate limiter as the primary control.
- Confirm `/api/health` and `/api/health/storage` are the only public health endpoints; admin/controller endpoints remain authenticated.
- After the Coturn staging service is removed, remove its obsolete `/etc/nginx` location or stream block if one exists.
- Rollback: restore `/etc/nginx/sites-enabled` and `nginx -t` before reload; keep the prior `turnserver.conf` and unit files.

## 5. Approval checklist

- [ ] Approve stopping/disabling `coturn-stage2g15-test.service`.
- [ ] Approve certificate renewal and production cert path change.
- [ ] Approve the exact cleanup list after reviewing the dry-run output.
- [ ] Approve the permission change and download verification.
- [ ] Approve journald retention changes.
- [ ] Approve swap creation.
- [ ] Provide the GPG recipient and off-host backup destination.
- [ ] Approve the backup timer and restore-verification schedule.

No item above has been executed.
