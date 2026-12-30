# Read-Only Disk Usage Audit — VPS `132.145.31.227` — 20 December 2026

**Method:** SSH as `ubuntu` with the existing key; all commands were read-only (`df`, `du`, `find`, `stat`, `sha256sum -c`, `tar -t`, `lsof`, `systemctl show`, `ps`, `ss`). No file was deleted, moved, renamed, compressed or modified; no service was restarted and no configuration was changed.

**Size convention:** byte counts are exact apparent sizes from `du -sb`/`stat`; allocated disk usage from `du -sh` is shown where it differs materially. Atime is not a reliable “unused” indicator because this audit itself read the files.

## 1. Filesystem state

| Item | Value |
|---|---|
| Root filesystem | 45 GB total, **43 GB used, 2.1 GB free — 96%** |
| Inodes | 234,647 used of 5,980,160 — 4% |
| RAM | 11 GB total, 1.2 GB used |
| Swap | none |
| Journal | 417 MB allocated (`journalctl --disk-usage`); no retention cap |
| Active workloads | backend, nginx, PostgreSQL 17, two Coturn services, one staging backend |

## 2. Largest directories

| Path | Apparent size | Allocated | Note |
|---|---:|---:|---|
| `/opt/leoaccess` | 25 GB | 25 GB | Main application + backups |
| `/opt/leoaccess/backups` | 8,065,112,294 | 7.6 GB | Manual backup generations |
| `/opt/leoaccess/app.bak-20261211-104303` | 3,612,590,082 | 3.4 GB | Ancient 1.1.1 app copy |
| `/opt/leoaccess/app` | 2,572,702,610 | 2.4 GB | **Current production app** |
| `/var/backups` | 3.4 GB | 3.4 GB | Option-C + old LeoAccess backups |
| `/var/backups/leoconnect-option-c-20261205-161404Z` | 3,101,723,343 | 2.9 GB | 5 Dec Option-C snapshot |
| `/home/ubuntu` | 4,110,950,837 | 3.9 GB | Old release/staging artifacts |
| `/opt/remotedesktop` | 3,075,547,540 | 2.9 GB | Active staging + previous staging copies |
| `/opt/remotedesktop/stage2g15-test` | 797,499,627 | 764 MB | **Active staging service** |
| `/opt/remotedesktop/.stage2g15-test-prev.*` | 2,278,047,913 total | 2.2 GB | Previous staging copies |
| `/tmp` | 1,489,283,382 | 1.4 GB | Old install/test artifacts |
| `/var/cache` | 447,312,822 | 429 MB | APT/fwupd caches |
| `/var/log` | 536,735,220 | 442 MB | Journal 417 MB + rotated logs |
| `/var/crash` | 144,985,377 | 139 MB | Old .NET crash dumps |
| `/opt/unified-monitoring-agent` | 346 MB | 346 MB | Monitoring agent — keep |
| `/var/lib/postgresql` | 106 MB | 106 MB | Production database — keep |
| `/var/www` | 77 MB | 77 MB | Web root — keep |

## 3. Largest files

| Bytes | Path | Note |
|---:|---|---|
| 3,079,257,779 | `/var/backups/leoconnect-option-c-20261205-161404Z/HostIdentityBuilder.tar.gz` | Old branding builder |
| 2,337,132,501 | `/opt/leoaccess/backups/app-pre-1196-20261218T192212Z.tar.gz` | Full 1.1.9.5 app rollback |
| 1,336,527,331 | `/opt/leoaccess/backups/packages-pre-1193-20261217T1215Z.tar.gz` | Package snapshot |
| 1,263,261,524 | `/opt/leoaccess/backups/packages-pre-final2-20261217T1105Z.tar.gz` | Earlier package snapshot |
| 1,073,724,896 | `/opt/leoaccess/backups/app-pre-1192-.tar.gz` | 1.1.9 app rollback |
| 1,043,267,921 | `/opt/leoaccess/backups/packages-pre-final-20261217T0645Z.tar.gz` | Earliest package snapshot |
| 748,333,354 | `/home/ubuntu/release-data-1.1.1.tar.gz` | Old release data |
| 666,985,712 | `/home/ubuntu/release-data-1.1.0-full.tar.gz` | Old release data |
| 606,151,354 | `/tmp/leo-appdata-1198.tar.gz` | App_Data snapshot |
| 383,155,390 | `/home/ubuntu/stage2g15-staging/RemoteDesktop-Stage2G1.5-Windows-Distribution-20261128.zip` | Old staging distribution |
| 363,111,400 | `/opt/leoaccess/backups/pre-1.1.9-20261216T203844Z/host-installer-pre-1.1.9.tar.gz` | Pre-1.1.9 bundle |
| 362,920,693 | `/tmp/leoaccess-1194/host-package-1194.tar.gz` | Old install staging |
| 318,912,158 | `/home/ubuntu/stage2g15-authfix-staging/...20261128.zip` | Old staging distribution |
| 152,655,596 | `/opt/leoaccess/app/App_Data/HostInstaller/LeoAccessHost-Setup.exe` | Current Host installer |

## 4. Backup directory redundancy

Directory: `/opt/leoaccess/backups` — 8,065,112,294 bytes apparent / 7.6 GB allocated.

All large archives have **distinct SHA-256 hashes**; there are no byte-identical copies. Redundancy is generational:

| Path | Bytes | Redundancy finding |
|---|---:|---|
| `app-pre-1196-20261218T192212Z.tar.gz` | 2,337,132,501 | Newest full app backup; contains `app/` and `App_Data/Releases`; version **1.1.9.5** — **keep for rollback** |
| `app-pre-1192-.tar.gz` | 1,073,724,896 | Older **1.1.9** full app backup; superseded by 1.1.9.5 archive — redundant |
| `packages-pre-final-20261217T0645Z.tar.gz` | 1,043,267,921 | First of three same-day package snapshots — redundant |
| `packages-pre-final2-20261217T1105Z.tar.gz` | 1,263,261,524 | Second same-day package snapshot — redundant |
| `packages-pre-1193-20261217T1215Z.tar.gz` | 1,336,527,331 | Newest of the three package snapshots; keep one if package rollback is required |
| `pre-1.1.9-20261216T203844Z` | 781,437,220 | Pre-1.1.9 app/package/release bundle; older than 1.1.9.5 rollback — requires policy decision |
| `app-pre-1196-20261218T192212Z/` | 56,787,966 | Binary-only directory duplicate of the 1.1.9.5 tar — redundant |
| `app-bin-20261216-2245` | 34,574,613 | Binary-only snapshot; duplicated by full app archives — redundant |
| `app-bin-20261217-0130` | 34,575,193 | Binary-only snapshot; duplicated by full app archives — redundant |
| `host-agent-1.1.9-20261217` | 73,405,015 | Old Agent 1.1.9 package — redundant |
| `host-agent-1.1.9.1-20261217` | 73,256,235 | Old Agent 1.1.9.1 package — redundant |
| `db-pre-1196-20261218T192212Z.sql.gz` | 6,939,877 | Keep as previous database rollback |
| `db-pre-1198-20261219T093010Z.sql.gz` | 7,009,968 | Keep as newest database rollback |

The three package tarballs are successive snapshots from 17 Dec; the newest (`packages-pre-1193`) is enough if a package-level rollback is retained. No archive is byte-identical to another, so “duplicate” here means superseded generation, not duplicate hash.

## 5. Option-C directory verification

Path: `/var/backups/leoconnect-option-c-20261205-161404Z` — 3,101,723,343 bytes apparent / 2.9 GB allocated.

Contents:

| Path | Bytes |
|---|---:|
| `HostIdentityBuilder.tar.gz` | 3,079,257,779 |
| `web-build.tar.gz` | 21,696,702 |
| `remotedesktop_stage2g15_test.dump` | 759,256 |
| `nginx-remotedesktop-stage2g15-test.conf` | 9,224 |
| `SHA256SUMS.txt` | 382 |

Verification results:

- `sha256sum -c SHA256SUMS.txt`: **all four payloads OK**.
- `lsof`/`fuser` are not installed on the host; a `/proc/*/fd` symlink scan found **no process holding a file in the Option-C directory**.
- Recursive `grep` over `/etc`, `/opt/leoaccess` and `/home/ubuntu`: **no references** to the Option-C path.
- No symlink points to it.
- Directory mtime: **5 Dec 2026 16:17 UTC**. Atime was updated by this audit, so it cannot prove non-use.

**Verdict:** unused by the current backend, Coturn and staging services. It is a standalone old-branding/web/DB snapshot. It is **not proven completely obsolete for archival recovery** until the owner confirms the old `HostIdentityBuilder` and web build are no longer needed. Classify as **requires further verification**, not automatic safe cleanup.

## 6. Categorisation

### A. Safe cleanup candidates

These are not referenced by an active service and are older than the retained 1.1.9.5 rollback or are caches/build artifacts.

#### Old application trees under `/opt/leoaccess`

| Path | Bytes |
|---|---:|
| `app.bak-20261211-104303` | 3,612,590,082 |
| `app-backup-1194` | 1,632,180,767 |
| `app.bak-stage11-20261206T184423Z` | 1,471,055,128 |
| `app.bak-stage11-20261206T183425Z` | 839,577,874 |
| `app.prev-stage9-final2-20261205T231314Z` | 886,586,424 |
| `app.prev-stage10-20261206T035446Z` | 886,586,424 |
| `app.prev-20261205T195845Z` | 834,993,470 |
| `app.prev-stage9-final-20261205T230301Z` | 813,216,223 |
| `app.prev-stage10d-20261206T042422Z` | 787,863,884 |
| `app.prev-stage10c-20261206T041944Z` | 787,863,272 |
| `app.prev-stage10b-20261206T040609Z` | 787,861,360 |
| `app.prev-stage10e-20261206T042932Z` | 787,255,183 |
| `app.prev-20261205T194600Z` | 472,614,051 |
| `app.prev-stage9-20261205T225310Z` | 399,276,864 |
| `app.new` | 53,037,777 |
| `stage10b-20261206T040609Z` | 38,105,417 |
| `/opt/leoaccess/backups/app-pre-1192-.tar.gz` | 1,073,724,896 |
| `/opt/leoaccess/backups/app-pre-1196-20261218T192212Z/` | 56,787,966 |

**Reason:** current app is `/opt/leoaccess/app`; the retained full rollback is `app-pre-1196...tar.gz`. `app.bak-20261211` is 1.1.1; `app-pre-1192` is 1.1.9; all older than the 1.1.9.5 rollback. No systemd/nginx references.

#### Redundant backup generations

| Path | Bytes |
|---|---:|
| `/opt/leoaccess/backups/packages-pre-final-20261217T0645Z.tar.gz` | 1,043,267,921 |
| `/opt/leoaccess/backups/packages-pre-final2-20261217T1105Z.tar.gz` | 1,263,261,524 |
| `/opt/leoaccess/backups/host-agent-1.1.9-20261217` | 73,405,015 |
| `/opt/leoaccess/backups/host-agent-1.1.9.1-20261217` | 73,256,235 |
| `/opt/leoaccess/backups/app-bin-20261216-2245` | 34,574,613 |
| `/opt/leoaccess/backups/app-bin-20261217-0130` | 34,575,193 |

#### Old release and build artifacts in `/home/ubuntu`

| Path | Bytes |
|---|---:|
| `release-data-1.1.1.tar.gz` | 748,333,354 |
| `release-data-1.1.0-full.tar.gz` | 666,985,712 |
| `release-data-1.1.0.tar.gz` | 229,563,615 |
| `controllerpackage.tar.gz` | 151,237,643 |
| `controller-package-1.1.0.tar.gz` | 148,030,246 |
| `LeoAccess.Host.Agent-1.2.0.exe` | 79,244,897 |
| `LeoAccess.Host.Agent-1.1.9.2.exe` | 79,244,893 |
| `LeoAccess.Host.Agent-1.1.9.1.exe` | 79,241,927 |
| `LeoAccess.Host.Agent.zip` | 73,324,873 |
| `host-agent-137.tar.gz` | 73,284,040 |
| `host-agent-1195.tar.gz` | 73,284,031 |
| `host-agent-final-136.tar.gz` | 73,284,005 |
| `host-agent-final-136b.tar.gz` | 73,284,003 |
| `host-agent-136.tar.gz` | 73,284,003 |
| `LeoAccess.Host.Agent-1.1.9.2.zip` | 73,258,873 |
| `LeoAccess.Host.Agent-1.2.0.zip` | 73,258,706 |
| `LeoAccess.Host.Agent-1.1.9.1.zip` | 73,255,892 |
| `backups-20261210-215435/` | 33,287,592 |
| `backend-bin-1.1.1.tar.gz` | 32,751,114 |
| `backend-bin-1.1.0.tar.gz` | 31,388,048 |
| `backend-1195.tar.gz` | 30,506,036 |
| `backend-app-key-continuity-20261217.tar.gz` | 30,502,165 |
| `backend-app-hotfix-20261216.tar.gz` | 30,501,014 |
| `wwwroot-1.1.0.tar.gz` | 12,085,266 |
| `RemoteDesktop-Stage2G1.5-TestCandidate-20261128.zip` | 856,643 |
| `.npm/` | 102,702,907 |

**Reason:** all are pre-1.1.10 release/staging artifacts; current production uses `/opt/leoaccess/app` and `/opt/remotedesktop/stage2g15-test`. Keep the two small repair/diagnostic scripts.

#### Exact `/tmp` candidates

| Path | Bytes |
|---|---:|
| `/tmp/leoaccess-1194` | 648,174,004 |
| `/tmp/ControllerPackage-1195-followup.tar.gz` | 151,245,092 |
| `/tmp/leo-backend-1198.tar.gz` | 30,506,624 |
| `/tmp/leo-hotfix-anycpu.zip` | 14,370,037 |
| `/tmp/leo-hotfix.zip` | 14,245,627 |
| `/tmp/leo-web-logofix.tgz` | 8,646,550 |
| `/tmp/leo-web-final-logo.tgz` | 8,645,136 |
| `/tmp/LeoAccess.Backend.dll.20261211-212646` | 2,673,152 |
| `/tmp/check` | 2,668,544 |
| `/tmp/countries-check.json` | 838,726 |
| `/tmp/cabtest` | 374,878 |
| `/tmp/leo-upload-upload-log` | 121,601 |
| `/tmp/leo-upload-upload-log2` | 121,207 |
| `/tmp/HostIdentityPreview.tsx` | 119,041 |
| `/tmp/cm.txt`, `/tmp/cm.json` | 155,666 |
| `/tmp/hostBuilderModel.ts`, `/tmp/api.ts`, `/tmp/RichTextRibbonToolbar.tsx`, `/tmp/visualHostBuilder.test.mjs` | 92,715 |
| `/tmp/ngx.txt`, `/tmp/nginx-dump.txt`, `/tmp/v.docm` | 60,437 |
| `/tmp/web-test-out` | 10,253 |
| `/tmp/MSBuildTemp*` (28 Nov build temp) | small |
| `/tmp/NuGetScratchroot` | small |

No process references `/tmp/leoaccess-1194`, `/tmp/leo-appdata-1198.tar.gz`, `/tmp/ControllerPackage-1195-followup.tar.gz` or `/tmp/leo-backend-1198.tar.gz` (`ps` returned none).

#### `/var/backups/leoaccess` old package/web backups

| Path | Bytes |
|---|---:|
| `ControllerPackage-1194-pre.tar.gz` | 151,457,207 |
| `controller-package-20261209T062408Z/` | 151,163,532 |
| `app-bin-1194-pre.tar.gz` | 30,510,905 |
| `hotfix-anycpu-20261209T023523Z/` | 14,436,100 |
| `final-20261209T062042Z/` | 14,413,353 |
| `perms-20261209T060708Z/` | 14,368,024 |
| `hotfix-20261209T023220Z/` | 14,361,571 |
| `wwwroot-before-datafix-20261206-134845.tar.gz` | 8,647,874 |
| `wwwroot-before-refine-20261206-154241.tar.gz` | 8,647,762 |
| `wwwroot-before-final-logo-20261206-162139.tar.gz` | 8,647,101 |
| `wwwroot-before-logofix-20261206-160435.tar.gz` | 8,646,836 |
| `wwwroot-before-3d-20261206-134439.tar.gz` | 4,636,133 |
| `leoaccess_prod-stage10-20261206T035446Z.dump` | 252,400 |
| `leoaccess_prod-stage9-20261205T225310Z.dump` | 196,960 |
| `leoaccess_prod-20261205T194600Z.dump` | 174,278 |

Keep `leoaccess_prod-pre-1.1.9.5.dump` (7,062,227), `leoaccess_prod-pre-1192-20261217T0533Z.dump` (7,034,380) and the small device JSON.

#### Old staging rollback copies

| Path | Bytes |
|---|---:|
| `/opt/remotedesktop/.stage2g15-test-prev.20261128T235010Z` | 741,118,813 |
| `/opt/remotedesktop/.stage2g15-test-prev.20261201` | 741,428,714 |

**Keep** `/opt/remotedesktop/.stage2g15-test-prev.20261204-pre-universal` (795,500,386) as the newest staging rollback. The active service uses `/opt/remotedesktop/stage2g15-test` and the active nginx vhost; the two older copies are not referenced.

#### Caches, crash dumps and journal

| Path/operation | Bytes / reclaim |
|---|---:|
| `/var/cache/apt/archives/*` | 284,625,986 apparent / ~395 MB allocated |
| `/var/cache/fwupd/*` | 24,981,051 |
| `/var/crash/*` | 144,985,377 |
| `journalctl --vacuum-size=200M` | ~217 MB reclaimed (417 MB → 200 MB) |

**Reason:** APT/fwupd caches are reproducible; the two `.NET` crash dumps are from 1 and 11 Dec; journal retention is unbounded.

### B. Keep for rollback

| Path | Bytes | Purpose |
|---|---:|---|
| `/opt/leoaccess/backups/app-pre-1196-20261218T192212Z.tar.gz` | 2,337,132,501 | Full 1.1.9.5 application rollback |
| `/opt/leoaccess/backups/packages-pre-1193-20261217T1215Z.tar.gz` | 1,336,527,331 | Newest package snapshot |
| `/opt/leoaccess/app-pre-1198-20261219T093010Z` | 53,037,741 | Binary snapshot |
| `/opt/leoaccess/backups/db-pre-1198-20261219T093010Z.sql.gz` | 7,009,968 | Newest DB dump |
| `/opt/leoaccess/backups/db-pre-1196-20261218T192212Z.sql.gz` | 6,939,877 | Previous DB dump |
| `/opt/remotedesktop/.stage2g15-test-prev.20261204-pre-universal` | 795,500,386 | Newest staging rollback |
| `/var/backups/leoaccess/leoaccess_prod-pre-1.1.9.5.dump` | 7,062,227 | Independent DB dump |
| `/var/backups/leoaccess/leoaccess_prod-pre-1192-20261217T0533Z.dump` | 7,034,380 | Previous DB dump |
| `/tmp/leo-appdata-1198.tar.gz` | 606,151,354 | Potential App_Data snapshot; verify before deleting |

### C. Keep for production

- `/opt/leoaccess/app` — current backend and `App_Data/Releases`.
- `/opt/leoaccess/app/App_Data/HostInstaller` and `ControllerPackage` — current distribution.
- `/opt/remotedesktop/stage2g15-test` — active staging backend (797,499,627 bytes).
- `/var/lib/postgresql` — production database.
- `/var/www` — web root.
- `/opt/unified-monitoring-agent` — monitoring.
- `/var/lib/snapd`, `/etc`, `/var/lib/apt`, system journal (after cap), `/tmp/systemd-private-*`.
- Current nginx vhosts, systemd units, `/etc/leoaccess`, Coturn configuration.

### D. Requires further verification

| Path | Bytes | Why |
|---|---:|---|
| `/var/backups/leoconnect-option-c-20261205-161404Z` | 3,101,723,343 | No runtime references/open handles; unique old HostIdentityBuilder/web/DB archive; owner confirmation needed |
| `/opt/leoaccess/backups/pre-1.1.9-20261216T203844Z` | 781,437,220 | Pre-1.1.9 major rollback; confirm it is no longer needed |
| `/home/ubuntu/stage2g15-staging` | 457,396,137 | Old staging distribution; no active service reference found |
| `/home/ubuntu/stage2g15-authfix-staging` | 506,480,700 | Old staging distribution; no active service reference found |

## 7. Total recoverable space

| Category | Apparent bytes | Approx. |
|---|---:|---:|
| Old app trees | 16,221,177,062 | 15.1 GiB |
| Redundant backup generations | 2,522,340,501 | 2.35 GiB |
| Old `/home/ubuntu` artifacts | 3,043,278,591 | 2.83 GiB |
| `/tmp` artifacts | 883,089,290 | 0.82 GiB |
| Old staging rollback copies | 1,482,547,527 | 1.38 GiB |
| Old `/var/backups/leoaccess` files | 430,560,036 | 0.40 GiB |
| APT/fwupd/crash/journal cleanup | 671,592,414 | 0.63 GiB |
| `/home/ubuntu/.npm` | 102,702,907 | 0.10 GiB |
| **Safe cleanup total** | **25,357,288,328** | **~23.6 GiB apparent** |
| Requires verification (Option-C, pre-1.1.9, two staging trees) | 4,847,037,400 | 4.51 GiB |
| **Potential total if verification passes** | **30,204,325,728** | **~28.1 GiB apparent** |

Actual free-space gain will be slightly lower than apparent bytes after filesystem block accounting. The safe target is roughly **23–24 GiB**, taking free space from 2.1 GB to roughly 25 GB. Adding the verified Option-C and staging cleanup would move the potential toward **27–28 GiB** free.

## 8. Exact proposed deletion list

**Do not execute yet.** Proposed safe list:

```text
/opt/leoaccess/app.bak-20261211-104303
/opt/leoaccess/app-backup-1194
/opt/leoaccess/app.bak-stage11-20261206T184423Z
/opt/leoaccess/app.bak-stage11-20261206T183425Z
/opt/leoaccess/app.prev-stage9-final2-20261205T231314Z
/opt/leoaccess/app.prev-stage10-20261206T035446Z
/opt/leoaccess/app.prev-20261205T195845Z
/opt/leoaccess/app.prev-stage9-final-20261205T230301Z
/opt/leoaccess/app.prev-stage10d-20261206T042422Z
/opt/leoaccess/app.prev-stage10c-20261206T041944Z
/opt/leoaccess/app.prev-stage10b-20261206T040609Z
/opt/leoaccess/app.prev-stage10e-20261206T042932Z
/opt/leoaccess/app.prev-20261205T194600Z
/opt/leoaccess/app.prev-stage9-20261205T225310Z
/opt/leoaccess/app.new
/opt/leoaccess/stage10b-20261206T040609Z
/opt/leoaccess/backups/app-pre-1192-.tar.gz
/opt/leoaccess/backups/app-pre-1196-20261218T192212Z
/opt/leoaccess/backups/packages-pre-final-20261217T0645Z.tar.gz
/opt/leoaccess/backups/packages-pre-final2-20261217T1105Z.tar.gz
/opt/leoaccess/backups/host-agent-1.1.9-20261217
/opt/leoaccess/backups/host-agent-1.1.9.1-20261217
/opt/leoaccess/backups/app-bin-20261216-2245
/opt/leoaccess/backups/app-bin-20261217-0130
/home/ubuntu/release-data-1.1.1.tar.gz
/home/ubuntu/release-data-1.1.0-full.tar.gz
/home/ubuntu/release-data-1.1.0.tar.gz
/home/ubuntu/controllerpackage.tar.gz
/home/ubuntu/controller-package-1.1.0.tar.gz
/home/ubuntu/LeoAccess.Host.Agent-1.2.0.exe
/home/ubuntu/LeoAccess.Host.Agent-1.1.9.2.exe
/home/ubuntu/LeoAccess.Host.Agent-1.1.9.1.exe
/home/ubuntu/LeoAccess.Host.Agent.zip
/home/ubuntu/host-agent-137.tar.gz
/home/ubuntu/host-agent-1195.tar.gz
/home/ubuntu/host-agent-final-136.tar.gz
/home/ubuntu/host-agent-final-136b.tar.gz
/home/ubuntu/host-agent-136.tar.gz
/home/ubuntu/LeoAccess.Host.Agent-1.1.9.2.zip
/home/ubuntu/LeoAccess.Host.Agent-1.2.0.zip
/home/ubuntu/LeoAccess.Host.Agent-1.1.9.1.zip
/home/ubuntu/backups-20261210-215435
/home/ubuntu/backend-bin-1.1.1.tar.gz
/home/ubuntu/backend-bin-1.1.0.tar.gz
/home/ubuntu/backend-1195.tar.gz
/home/ubuntu/backend-app-key-continuity-20261217.tar.gz
/home/ubuntu/backend-app-hotfix-20261216.tar.gz
/home/ubuntu/wwwroot-1.1.0.tar.gz
/home/ubuntu/RemoteDesktop-Stage2G1.5-TestCandidate-20261128.zip
/home/ubuntu/.npm
/tmp/leoaccess-1194
/tmp/ControllerPackage-1195-followup.tar.gz
/tmp/leo-backend-1198.tar.gz
/tmp/leo-hotfix-anycpu.zip
/tmp/leo-hotfix.zip
/tmp/leo-web-logofix.tgz
/tmp/leo-web-final-logo.tgz
/tmp/LeoAccess.Backend.dll.20261211-212646
/tmp/check
/tmp/countries-check.json
/tmp/cabtest
/tmp/leo-upload-upload-log
/tmp/leo-upload-upload-log2
/tmp/HostIdentityPreview.tsx
/tmp/cm.txt
/tmp/cm.json
/tmp/hostBuilderModel.ts
/tmp/api.ts
/tmp/ngx.txt
/tmp/nginx-dump.txt
/tmp/v.docm
/tmp/RichTextRibbonToolbar.tsx
/tmp/web-test-out
/tmp/visualHostBuilder.test.mjs
/tmp/MSBuildTemp*
/tmp/NuGetScratchroot
/opt/remotedesktop/.stage2g15-test-prev.20261128T235010Z
/opt/remotedesktop/.stage2g15-test-prev.20261201
/var/backups/leoaccess/ControllerPackage-1194-pre.tar.gz
/var/backups/leoaccess/controller-package-20261209T062408Z
/var/backups/leoaccess/app-bin-1194-pre.tar.gz
/var/backups/leoaccess/hotfix-anycpu-20261209T023523Z
/var/backups/leoaccess/final-20261209T062042Z
/var/backups/leoaccess/perms-20261209T060708Z
/var/backups/leoaccess/hotfix-20261209T023220Z
/var/backups/leoaccess/wwwroot-before-datafix-20261206-134845.tar.gz
/var/backups/leoaccess/wwwroot-before-refine-20261206-154241.tar.gz
/var/backups/leoaccess/wwwroot-before-final-logo-20261206-162139.tar.gz
/var/backups/leoaccess/wwwroot-before-logofix-20261206-160435.tar.gz
/var/backups/leoaccess/wwwroot-before-3d-20261206-134439.tar.gz
/var/backups/leoaccess/leoaccess_prod-stage10-20261206T035446Z.dump
/var/backups/leoaccess/leoaccess_prod-stage9-20261205T225310Z.dump
/var/backups/leoaccess/leoaccess_prod-20261205T194600Z.dump
/var/cache/apt/archives/*
/var/cache/fwupd/*
/var/crash/*
```

**Requires further verification before deletion:**

```text
/var/backups/leoconnect-option-c-20261205-161404Z
/opt/leoaccess/backups/pre-1.1.9-20261216T203844Z
/home/ubuntu/stage2g15-staging
/home/ubuntu/stage2g15-authfix-staging
```

**Explicitly keep:**

```text
/opt/leoaccess/app
/opt/leoaccess/backups/app-pre-1196-20261218T192212Z.tar.gz
/opt/leoaccess/backups/packages-pre-1193-20261217T1215Z.tar.gz
/opt/leoaccess/app-pre-1198-20261219T093010Z
/opt/leoaccess/backups/db-pre-1198-20261219T093010Z.sql.gz
/opt/leoaccess/backups/db-pre-1196-20261218T192212Z.sql.gz
/opt/remotedesktop/stage2g15-test
/opt/remotedesktop/.stage2g15-test-prev.20261204-pre-universal
/var/backups/leoaccess/leoaccess_prod-pre-1.1.9.5.dump
/var/backups/leoaccess/leoaccess_prod-pre-1192-20261217T0533Z.dump
/tmp/leo-appdata-1198.tar.gz
/var/lib/postgresql
/var/www
/opt/unified-monitoring-agent
```

## 9. Approval requested

Before any deletion, approve:

1. The safe cleanup list above.
2. Quarantine strategy: move candidates to a quarantine directory first, verify services for 24–48 hours, then delete.
3. Whether to keep the three verification items (`Option-C`, pre-1.1.9, staging source trees).
4. Whether to retain `/tmp/leo-appdata-1198.tar.gz` as rollback or classify it as redundant.
5. A fresh encrypted DB dump before any deletion.

No deletion, permission change, service restart or configuration change has been performed.

## Execution update - 20 December 2026

The audit's "requires further verification" items were resolved:

- `pre-1.1.9` and `app-pre-1198` local files matched the VPS manifests exactly.
- `packages-pre-1193` and `/tmp/leo-appdata-1198.tar.gz` hashes matched local copies.
- The two `/home/ubuntu` staging source trees were archived to
  `Rollback\stage2g15-source-20261220.tar.gz` before removal.
- The VPS duplicates were deleted; the local recovery copies were retained.
- Final VPS usage: 16,059,875,328 bytes used (34%), 31,244,615,680 bytes free.
- Automated backups now live at `/var/backups/leoaccess/postgres` (encrypted,
  restore-verified, daily 02:15 UTC) with a tested PC offsite pull.
