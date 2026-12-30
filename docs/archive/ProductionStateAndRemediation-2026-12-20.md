# Production State and Remediation Plan — 20 December 2026

**Scope:** read-only inspection of the Oracle VPS (`132.145.31.227`) after the 19 December audit. No service was restarted, no file was deleted, no database was written and no certificate was renewed. Commands were read-only (`df`, `du`, `stat`, `systemctl show`, `ps`, `ss`, `certbot certificates`, `openssl`, `nginx -t`, PostgreSQL catalog queries).

## 1. Current state

| Item | Observed |
|---|---|
| Host | `davincii-vnic`, Ubuntu 24.04, aarch64, up 21 days |
| Root filesystem | **45 GB total, 43 GB used, 2.1 GB free — 96%** |
| Inodes | 4% used (not an inode problem) |
| Memory | 11 GB total, 1.2 GB used, 7.2 GB buff/cache |
| Swap | **none** |
| Journal | **417 MB**, `SystemMaxUse` and `MaxRetentionSec` unset |
| Backend | `leoaccess-backend.service` active since 19 Dec 09:30 UTC, PID 511315, 0 restarts |
| Backend health | `status=ok`, `databaseReady=true`, `turnConfigured=true`, **version `1.1.9.8`** |
| PostgreSQL | 17-main online, loopback only (`127.0.0.1:5432`) |
| Nginx | active, configuration test passes; default site is still enabled |
| Coturn | **two active services**: `coturn.service` (PID 278258, started 9 Dec) and `coturn-stage2g15-test.service` (PID 384733, started 13 Dec) |
| IP certificate | `/etc/letsencrypt/live/132.145.31.227/fullchain.pem`, **expires 24 Dec 2026 01:02 UTC — 3 days** |
| Domain certificate | `leoaccess.online`, expires 5 Mar 2027 |
| Coturn certificate | `/etc/coturn/stage2g15-test-certs/current` → `rev-20261217T100059Z-466549`, same IP certificate |

### Published release state

- An unheadered `/api/updates/latest` serves **`1.1.9.9`** (`sha256 6f56bf…`, update 84,586,181 bytes).
- A client advertising `X-LeoAccess-Client-Version: 1.1.8+` is routed to `latest-safe.json`, which still serves **`1.1.9.5`** (`sha256 29a70c…`).
- `/api/health` reports **`1.1.9.8`**, so the running backend, the public feed, the safe feed and the app directory are not one coherent release.
- `latest.json` was written at 16:49 on 19 Dec; the running `LeoAccess.Backend.dll` is from 09:27 and the service started at 09:30. The 1.1.9.9 controller package was staged but the backend was not restarted or the feed does not match the running code.

## 2. Disk consumers

Full path-level audit, redundancy evidence, categorisation and the exact proposed deletion list: `docs/archive/DiskUsageAudit-2026-12-20.md`.

| Path | Size |
|---|---:|
| `/opt/leoaccess` | **25 GB** |
| `/opt/leoaccess/app` (current) | 2.4 GB |
| `/opt/leoaccess/backups` | **7.6 GB** |
| `/opt/leoaccess/app.bak-20261211-104303` | 3.4 GB |
| `/opt/leoaccess/app-backup-1194` | 1.6 GB |
| Old `app.prev-*` / `app.bak-*` trees | approximately 9 GB combined |
| `/var/backups/leoconnect-option-c-20261205-161404Z` | **2.9 GB** (contains a 3.0 GB `HostIdentityBuilder.tar.gz`) |
| `/opt/remotedesktop` | 2.9 GB (staging/previous test trees) |
| `/home/ubuntu` | 3.9 GB (staging and release tarballs) |
| `/var/log` | 442 MB |
| `/tmp` | 1.4 GB |
| `/var/crash` | 139 MB |

The 7.6 GB backup directory contains manual PostgreSQL dumps of only 6.7–7.0 MB each (18 and 19 December) plus large application/package tarballs from 17–19 December. The 2.9 GB `/var/backups/leoconnect-option-c-*` tree is from 5 December.

## 3. Permissions

- **6,243 world-writable entries** exist under `/opt/leoaccess`.
- `/opt/leoaccess/app`, `App_Data` and `App_Data/Releases` are `0777`.
- `LeoAccess.Backend.dll`, `appsettings.json`, release ZIPs and `latest.json` are `0666`.
- `/etc/leoaccess/leoaccess.env` is correctly `0600 root:root`.
- The systemd unit has `ProtectSystem=strict`, `ProtectHome=true`, `NoNewPrivileges=true`, `PrivateTmp=true`, `RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX`, but the world-writable application tree defeats the service-account boundary.

## 4. Coturn overlap and certificate risk

Both services use the same public IP/relay address and the same ports:

```text
10.0.0.234:3478 UDP/TCP  (four sockets, two services sharing via SO_REUSEPORT)
10.0.0.234:5349 UDP/TCP  (four sockets, two services sharing via SO_REUSEPORT)
```

Both configurations point at the same certificate directory and the same realm:

```text
cert=/etc/coturn/stage2g15-test-certs/current/fullchain.pem
pkey=/etc/coturn/stage2g15-test-certs/current/privkey.pem
external-ip=132.145.31.227/10.0.0.234
realm=132.145.31.227
pidfile=/run/coturn-stage2g15-test/turnserver.pid
```

The renewal hook `/etc/letsencrypt/renewal-hooks/deploy/stage2g15-test-tls-sync.sh` installs the new certificate and restarts **only** `coturn-stage2g15-test.service`. The stock `coturn.service` has been running since **9 December**, before the current certificate revision, so it can continue serving stale TLS while sharing the same ports. Renewal in three days would not fix the stock process.

## 5. Backup state

- No LeoAccess backup timer or cron entry was found. `systemctl list-timers` contains only system timers; `pg_basebackup@.timer` is **disabled**.
- `/opt/leoaccess/backups` has manual `pg_dump` files from 18 and 19 December, but no off-host copy and no retention automation.
- The only meaningful application backups are large local tarballs on the same VPS, so a VPS loss also loses the backups.
- No restore-verification job was found.

## 6. Proposed remediation plan (approval-gated)

### Phase 0 — approval and safety snapshot

1. Approve a maintenance window and the exact deletion list.
2. Take a fresh encrypted `pg_dump` **and** a filesystem snapshot/archive of `/opt/leoaccess/app`, `/etc/leoaccess`, `/etc/coturn`, `/etc/nginx` and the two Coturn units.
3. Copy the safety snapshot and database dump off-host and verify the dump restores into a temporary database.
4. Record current permissions with `getfacl -R` and `find -printf` before changing them.

**Rollback:** keep the snapshot; no destructive step starts until the off-host copy and restore test pass.

### Phase 1 — reclaim disk space

Delete only after quarantine:

- Old `app.prev-*`, `app.bak-*`, `app-backup-*`, `stage10b-*` and `app.new` trees, keeping the current `app` and one known-good rollback tree.
- Old package/app tarballs in `/opt/leoaccess/backups`, keeping the newest verified database dumps (proposed: 14 daily) and the newest rollback bundle.
- The 2.9 GB `/var/backups/leoconnect-option-c-20261205-*` tree after confirming no current release depends on it.
- Old `/opt/remotedesktop` staging/previous trees and `/home/ubuntu` staging tarballs.
- `/tmp` test directories and `/var/crash` dumps.

Use `mv` to a quarantine directory first, verify the service still runs, then delete after the acceptance window.

**Expected reclaim:** approximately 18–22 GB, returning free space to roughly 20 GB. **Rollback:** move the quarantined directories back from the same filesystem; keep the manifest of every moved path.

### Phase 2 — permissions

- Directories: `root:leoaccess 0750` or `leoaccess:leoaccess 0750`.
- Backend/application files: `leoaccess:leoaccess 0640` (executables `0750`).
- Release ZIPs/feeds: `leoaccess:leoaccess 0640`.
- Configuration: `root:leoaccess 0640`; environment file remains `0600 root:root`.
- Remove all `0777`/`0666` modes under `/opt/leoaccess`.

Use `scripts/ops/Apply-LeoAccessPermissions.sh` in dry-run first.

**Rollback:** restore the saved ACL/mode manifest and the pre-change archive.

### Phase 3 — one canonical Coturn service

Recommended: keep `coturn.service` as canonical, because it is the stock enabled unit.

1. Back up `/etc/turnserver.conf`, both units and the renewal hook.
2. Set the canonical pidfile and certificate path explicitly in `/etc/turnserver.conf`.
3. Update the deploy hook to restart `coturn.service` instead of the staging unit; keep the atomic `current` symlink switch.
4. Stop and disable `coturn-stage2g15-test.service`; verify only one process owns 3478/5349.
5. Restart `coturn.service`, confirm TLS with `openssl s_client -connect 132.145.31.227:5349` and a TURN allocation test.

**Rollback:** restore the unit/config backups, re-enable/start the staging unit, and restore the old hook.

### Phase 4 — certificate renewal

1. Renew the IP certificate before 24 December (`certbot renew --cert-name 132.145.31.227`).
2. Run the validated deploy hook; it verifies SAN, key correspondence and staged permissions before the atomic symlink flip.
3. Restart the single canonical Coturn service, not both.
4. Verify the served certificate chain and expiry; verify Nginx TLS.

**Rollback:** flip `current` back to the previous `rev-*` directory, restart the previous unit, and restore the hook/config backups.

### Phase 5 — swap and journald

- Add a 4 GB swap file with `vm.swappiness=10` and a persistent `/etc/fstab` entry.
- Set journald `SystemMaxUse=200M` and `MaxRetentionSec=14day`; vacuum existing journals.

**Rollback:** `swapoff`, remove the fstab line and file; restore `journald.conf` and restart journald.

### Phase 6 — verified backups

- Install the prepared encrypted `pg_dump` service/timer, integrity check and retention.
- Copy backups off-host (S3/B2/SSH) and alert on failure.
- Run the restore-verification script into a temporary database on a schedule.
- Keep at least 14 daily database backups and one verified application rollback bundle.

**Rollback:** disable the timers and remove the units; no database changes are made by the backup job.

### Phase 7 — nginx and public surface

- Remove the default site, keep the explicit `leoaccess.online` and IP vhosts.
- Confirm TLS 1.2/1.3, HSTS after verification, `X-Content-Type-Options`, `Referrer-Policy`, framing protection and body-size/rate limits.
- Keep PostgreSQL loopback-only and Coturn bound to the relay address.

**Rollback:** restore the previous `sites-enabled` symlink and `nginx -t` before reload.

### Phase 8 — verification

- `/api/health` and `/api/health/storage` healthy.
- `/api/updates/latest` and `latest-safe.json` report the same version and byte counts.
- One Coturn process; certificate valid on 5349.
- A real TURN relayed session and a LAN-relayed Wake-on-LAN test.
- Disk above the warning threshold, swap active, journal capped, backup timer successful.

## 7. Approval checklist

- [ ] Approve the maintenance window.
- [ ] Approve the exact cleanup/quarantine list and 18–22 GB target.
- [ ] Provide the off-host backup destination (S3/B2/SSH) and credentials through the environment.
- [ ] Approve Coturn consolidation and the canonical service choice.
- [ ] Approve certificate renewal and the single Coturn restart.
- [ ] Approve permission changes, swap and journald limits.
- [ ] Confirm the rollback bundle and database dump are retained.
- [ ] Confirm the two-computer acceptance test can follow the deployment.

No production change has been executed yet.

## Execution update - 20 December 2026

Phase 6 (verified backups) is now implemented and tested:

- `leoaccess-backup.timer` runs daily at 02:15 UTC with `Persistent=true`.
- Each cycle dumps, encrypts with OpenSSL AES-256-CBC/PBKDF2, decrypts and compares
  byte-for-byte, restores into a temporary database, checks core counts, promotes,
  optionally copies offsite, then applies retention.
- The PC pull task `LeoAccess Offsite Backup Sync` verifies the SHA-256 and stores the
  encrypted copy under `LeoAccess-Server-Backups\Automated`.
- One real cycle and one scheduled PC pull passed on 20 December 2026.
- Final VPS usage after duplicate cleanup: 16.1 GB / 34% used; services healthy.

The cloud offsite destination and webhook remain optional follow-ups; the PC is the
active offsite copy. See `docs/StorageAutomationAndDashboard.md`.
