# Read-Only Server Storage Audit - 25 December 2026

## Scope and method

- Target: production VPS `132.145.31.227` (`davincii-vnic`), root filesystem `/dev/sda1`.
- Access: SSH as `ubuntu`, read-only `df`, `du`, `stat`, `find`, `journalctl --disk-usage`.
- No file, directory, database row, service, or configuration was modified or deleted.
- Sizes below come from `du -x -B1` and are shown in decimal GB (1,000,000,000 bytes). `df` reports 28 G used / 17 G available on a 45 G filesystem.
- The backend service runs with a private `/tmp` namespace, so the large `/tmp/leoaccess-*` deployment staging directories are **not** visible to the in-app Storage dashboard or its cleanup action.

## Overall filesystem

| Filesystem | Size | Used | Available | Use% | Mount |
|---|---:|---:|---:|---:|---|
| `/dev/sda1` (ext4) | 45 G | 28 G | 17 G | 64% | `/` |
| `/dev/sda16` | 891 M | 171 M | 659 M | 21% | `/boot` |
| `/dev/sda15` (vfat) | 98 M | 6.4 M | 92 M | 7% | `/boot/efi` |
| inodes (`/dev/sda1`) | 5,980,160 | 208,730 | 5,771,430 | 4% | `/` |

Inode use is healthy. The pressure is entirely file size, mainly deploy staging.

## Top-level directories (`/`, cross-filesystem only)

| Directory | Bytes | Approx. |
|---|---:|---:|
| `/tmp` | 16,977,178,624 | 16.98 GB |
| `/opt` | 4,253,294,592 | 4.25 GB |
| `/usr` | 3,439,538,176 | 3.44 GB |
| `/home` | 2,635,993,088 | 2.64 GB |
| `/var` | 1,666,871,296 | 1.67 GB |
| `/root` | 788,566,016 | 0.79 GB |
| `/etc` | 10,174,464 | 0.01 GB |
| **Total accounted** | **29,771,698,176** | **29.77 GB** |

`du` totals slightly exceed `df` because of sparse/system files and rounding; both show roughly 28–30 GB consumed.

## `/tmp` - 16.98 GB (the main growth)

| Path | Bytes | Approx. | Modified |
|---|---:|---:|---|
| `/tmp/leoaccess-1114` | 960,757,760 | 0.96 GB | 2026-12-23 00:21 |
| `/tmp/leoaccess-1115` | 960,782,336 | 0.96 GB | 2026-12-23 02:58 |
| `/tmp/leoaccess-host-1335` | 1,290,752,000 | 1.29 GB | 2026-12-23 10:22 |
| `/tmp/leoaccess-host-1335-final` | 1,437,405,184 | 1.44 GB | 2026-12-23 10:52 |
| `/tmp/leoaccess-1116` | 2,273,869,824 | 2.27 GB | 2026-12-25 01:54 |
| `/tmp/leoaccess-11161` | 2,567,180,288 | 2.57 GB | 2026-12-25 03:52 |
| `/tmp/leoaccess-11162` | 2,919,473,152 | 2.92 GB | 2026-12-25 05:52 |
| `/tmp/leoaccess-11163` | 3,004,997,632 | 3.00 GB | 2026-12-25 14:46 |
| `/tmp/leoaccess-11164` (latest) | 1,538,924,544 | 1.54 GB | 2026-12-25 15:57 |
| Other `/tmp` files/caches | ~23,035,904 | 0.02 GB | - |
| **`/tmp` total** | **16,977,178,624** | **16.98 GB** | - |

Each staging directory contains the controller package, host installer payload, controller update ZIP, and `host-installer-*.tar.gz` used for a deployment. The largest single files are:

| Bytes | Date | Path |
|---:|---|---|
| 1,095,652,158 | 2026-12-25 | `/tmp/leoaccess-11163/host-installer-1.3.39.tar.gz` |
| 1,022,434,818 | 2026-12-25 | `/tmp/leoaccess-11162/host-installer-1.3.38.tar.gz` |
| 876,513,371 | 2026-12-25 | `/tmp/leoaccess-11161/host-installer-1.3.37.tar.gz` |
| 729,840,474 | 2026-12-25 | `/tmp/leoaccess-1116/host-installer-1.3.36.tar.gz` |
| 656,516,381 | 2026-12-23 | `/tmp/leoaccess-host-1335-final/host-installer-1.3.35-final.tar.gz` |
| 583,180,150 | 2026-12-23 | `/tmp/leoaccess-host-1335/host-installer-1.3.35.tar.gz` |
| 362,559,584 | 2026-12-25 | `/tmp/leoaccess-11164/host-installer-1.3.40.tar.gz` |

Deleting every staging directory except the latest `11164` would reclaim **15.42 GB** (15,415,218,176 bytes) while keeping the current deployment's staging set for rollback/verification.

## `/opt` - 4.25 GB

| Path | Bytes | Approx. |
|---|---:|---:|
| `/opt/leoaccess` | 3,890,757,632 | 3.89 GB |
| `/opt/unified-monitoring-agent` | 362,532,864 | 0.36 GB |

### `/opt/leoaccess`

| Path | Bytes | Approx. |
|---|---:|---:|
| `app` (live backend) | 3,770,077,184 | 3.77 GB |
| `app-pre-11163-20261225T140102Z` | 53,321,728 | 0.05 GB |
| `app-pre-11164-20261225T151059Z` | 53,321,728 | 0.05 GB |
| `backups` | 13,963,264 | 0.01 GB |
| `releases` | 40,960 | <0.01 GB |
| `scripts` | 28,672 | <0.01 GB |

### `/opt/leoaccess/app/App_Data` - 3.72 GB

| Path | Bytes | Approx. |
|---|---:|---:|
| `HostInstaller.bak-1340-20261225T151059Z` | 1,219,997,696 | 1.22 GB |
| - of which `agent-archives` | 732,983,296 | 0.73 GB |
| `HostInstaller` (live) | 487,010,304 | 0.49 GB |
| `HostInstaller.bak-1339-20261225T140102Z` | 487,002,112 | 0.49 GB |
| `ControllerPackage` (live) | 270,872,576 | 0.27 GB |
| `ControllerPackage.bak-11163-...` | 270,872,576 | 0.27 GB |
| `ControllerPackage.bak-11164-...` | 270,876,672 | 0.27 GB |
| `Releases` (live) | 236,695,552 | 0.24 GB |
| `Releases.bak-11163-...` | 236,699,648 | 0.24 GB |
| `Releases.bak-11164-...` | 236,703,744 | 0.24 GB |
| **`App_Data` total** | **3,716,755,456** | **3.72 GB** |

`HostInstaller/Payload` and `ControllerPackage/Payload` are 189 MB and 197 MB respectively; most of the remaining size is the packaged setup EXEs and update ZIPs. The `agent-archives` directory inside the `bak-1340` backup holds historical agent packages used to satisfy version-pinned invitation downloads.

## `/home` - 2.64 GB

| Path | Bytes | Approx. | Modified |
|---|---:|---:|---|
| `/home/ubuntu/leo-deploy-20261220T220711Z` | 780,472,320 | 0.78 GB | 2026-12-20 22:47 |
| `/home/ubuntu/leo-deploy-20261222T113616Z` | 927,326,208 | 0.93 GB | 2026-12-22 11:43 |
| `/home/ubuntu/leo-deploy-20261222T181243Z` | 927,342,592 | 0.93 GB | 2026-12-22 18:19 |

Each is a previous deployment working directory, including a ~750–900 MB `packages.tar.gz`. These are historical uploads; the current deployment used `/tmp/leoaccess-11164`.

## `/var` - 1.67 GB

| Path | Bytes | Approx. |
|---|---:|---:|
| `/var/lib` | 1,018,695,680 | 1.02 GB |
| - `snapd` | 619,802,624 | 0.62 GB |
| - `apt/lists` | 234,491,904 | 0.23 GB |
| - `postgresql` | 87,920,640 | 0.09 GB |
| - `dpkg` | 55,451,648 | 0.06 GB |
| `/var/log` | 334,340,096 | 0.33 GB |
| - `journal` | 300,519,424 | 0.30 GB |
| - `oracle-cloud-agent` | 20,430,848 | 0.02 GB |
| - `nginx` | 4,927,488 | <0.01 GB |
| `/var/cache` | 156,430,336 | 0.16 GB |
| - `apt` | 129,560,576 | 0.13 GB |
| `/var/www` | 79,892,480 | 0.08 GB |
| - `html` dashboard | 79,876,096 | 0.08 GB |
| `/var/backups` | 53,620,736 | 0.05 GB |
| - `leoaccess` | 50,720,768 | 0.05 GB |

`journalctl --disk-usage` reports 286.5 MB of archived and active journals. The largest journal files are a 64 MB system journal from 19 December, a 56 MB rotated journal from 23 December, and the active 40 MB system journal. The `leoaccess` database dump backups are small (50.7 MB total) and should be retained.

## `/root` - 0.79 GB (build caches)

| Path | Bytes | Approx. |
|---|---:|---:|
| `/root/.nuget/packages` | 581,136,384 | 0.58 GB |
| `/root/.local/share` | 131,706,880 | 0.13 GB |
| `/root/.npm` | 74,432,512 | 0.07 GB |
| `/root/.dotnet` | 610,304 | <0.01 GB |

These are local build/package caches, not application data. The VPS normally receives pre-built deployments, so these can be removed if no build is run on the server.

## Other fixed OS usage

- `/usr` 3.44 GB: stock OS, .NET runtime, LibreOffice, snap packages; keep.
- `/etc` 10 MB; keep.
- `/opt/unified-monitoring-agent` 363 MB; monitoring agent; keep unless the service is retired.
- `/var/lib/snapd` 620 MB includes the Oracle Cloud Agent snap and seed copy; managed by snapd.

## Growth assessment

1. **Primary cause: deployment staging in `/tmp`.** Nine staging directories total 16.95 GB, and the five newest alone account for 13.3 GB. The in-app storage cleanup cannot see them because the backend uses a private `/tmp` namespace.
2. **Secondary cause: redundant previous-release bundles.** `/opt/leoaccess/app/App_Data` holds two or three copies of the Host installer, controller package, and release ZIPs, plus a 1.22 GB HostInstaller backup that still contains 733 MB of historical agent archives.
3. **Tertiary cause: old upload directories in `/home/ubuntu`.** Three `leo-deploy-*` trees hold 2.64 GB of already-applied packages.
4. **Logs and package caches are minor.** Journal 0.30 GB, APT lists/cache 0.36 GB combined, root build caches 0.79 GB.

## Recommended cleanup (not executed)

| Action | Reclaims | Risk / notes |
|---|---:|---|
| Delete `/tmp/leoaccess-1114` … `-11163` and `/tmp/leoaccess-host-1335*`, keep `11164` | **15.42 GB** | Old deployment staging only; current staging kept |
| Delete the two oldest `/home/ubuntu/leo-deploy-*` trees, keep the newest | **1.71 GB** | Old uploads; current release already applied |
| Delete `app-pre-11163`, `ControllerPackage.bak-11163`, `Releases.bak-11163`, `HostInstaller.bak-1339` (keep the 11164/1340 previous set) | **1.05 GB** | Keeps one previous rollback set |
| Cap `systemd-journald` to 200 MB (`SystemMaxUse=200M`) and vacuum | **~0.10 GB** | Configuration change; needs service reload |
| Remove `/root/.nuget`, `/root/.npm`, `/root/.local/share` caches if no server builds | **0.79 GB** | Regrows only if builds run on the VPS |
| **Total potential, approximate** | **~19.1 GB** | Leaves roughly 36 GB free (~80%) |

Optional, requiring a separate decision: the `agent-archives` inside `HostInstaller.bak-1340` (733 MB) can be removed only if version-pinned downloads for older invitation documents are no longer required.

## Follow-up recommendation

Add a deployment post-step that removes `/tmp/leoaccess-*` staging directories older than the current deployment (for example, keep the newest two). This is the single highest-value fix and prevents the same growth from recurring; it must run on the host (outside the backend's private `/tmp`).

## Post-audit deployment note (same day)

The `1.1.16.5` deployment temporarily used `/tmp/leoaccess-11165` and a full `app-pre-11165` copy. After the health check passed, only those new deployment artifacts were removed and the duplicate `App_Data` inside `app-pre-11165` was trimmed, leaving a 51 MB binary rollback copy and the four App_Data backups. No audited pre-existing staging directory, release backup, database backup or log file was deleted. The filesystem returned to **27 G used / 18 G available (60%)**.
