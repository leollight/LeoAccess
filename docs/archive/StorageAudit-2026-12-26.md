# Server Storage Audit - 26 December 2026

**Scope:** production Oracle VM `davincii-vnic` (`132.145.31.227`).
**Disk before cleanup:** 45 GB total, 34 GB used, 11 GB free (77% used).
**Disk after Tier 1 + Tier 2 + Tier 3:** **45 GB total, 9.1 GB used, 35 GB free (21% used).**

## Completed cleanup (26 December 2026)

Tier 1 and Tier 2 from the plan below were completed and verified:

- Removed old `/tmp/leoaccess-*`, Host staging folders, deployment tarballs and the three `leo-deploy-*` folders.
- Removed older package backups, keeping one newest rollback per family:
  - `Releases.bak-111610-20261226T181000Z`
  - `ControllerPackage.bak-111610-20261226T181000Z`
  - `HostInstaller.bak-11169-20261226T171200Z`
- Removed old `/opt/leoaccess/app-pre-*` folders.
- Kept the two newest encrypted database backups (`2026-12-24`, `2026-12-25`) and the newest pre-update dump.
- Kept live `Releases`, `ControllerPackage`, `HostInstaller`, the Host `agent-archives`, PostgreSQL, `/etc/leoaccess` and all `/tmp/systemd-private-*` folders.
- Verified after cleanup: backend and nginx active, `/api/health` `ok`/`ready`, database reachable, Controller feed `1.1.16.10` hash matches, Host Agent `1.3.69` ZIP hash matches, Controller signs in and the hub connects.

Tier 3 was completed later on 26 December 2026:
- `journalctl --vacuum-size=100M` removed 222.5 MB of archived journals (89 MB kept).
- `apt-get clean` left only 68 KB of package cache.
- Removed `/root/.nuget` (555 MB) and `/root/.npm` (71 MB) build caches.
- Removed the old `/var/www/html/LeoAccess.Host.Agent-1.3.0.exe` (76 MB).
- Removed disabled snap revisions for `certbot`, `core18` and `snapd`.
- Net Tier 3 saving was about 1 GB. Live packages, PostgreSQL, `/etc/leoaccess`, `/tmp/systemd-private-*` and the newest rollback/backup sets were preserved.

The app's Storage dashboard now also protects `agent-archives` entries pinned by still-active invitation documents; cleanup skips those hashes and preserves all archives if the database cannot be checked. OS cache cleanup is also available from the Controller through `/usr/local/sbin/leoaccess-system-clean` and the scoped sudoers rule installed by `deployment/vps/install-system-clean.sh`.

## Top-level usage

| Location | Size | What it is |
|---|---:|---|
| `/tmp` | 17 GB | Completed deployment staging from earlier releases (`.tar.gz` packages and extracted folders). Not used by the live backend. |
| `/opt/leoaccess` | ~8.5 GB | Live application plus Controller/Host package backups. |
| `/usr` | 3.3 GB | Operating system and installed packages. Do not delete. |
| `/home/ubuntu` | 2.5 GB | Three old `leo-deploy-*` bundle folders from 20-22 December. |
| `/var` | 1.6 GB | PostgreSQL, journald, apt cache, nginx and Oracle agent logs. |
| `/root` | 753 MB | Build caches (`~/.nuget` 555 MB, `~/.local/share/NuGet` 126 MB, `~/.npm` 71 MB). |
| `/etc` | 9.8 MB | Configuration. Do not delete. |

## `/opt/leoaccess` detail

Live application: about **1.8 GB**
- `/opt/leoaccess/app/App_Data/Releases` — **227 MB** (current Controller update/setup ZIP and feed JSON)
- `/opt/leoaccess/app/App_Data/ControllerPackage` — **259 MB** (one-click Controller package)
- `/opt/leoaccess/app/App_Data/HostInstaller` — **1.3 GB**
  - `LeoAccessHost-Setup.exe` ~153 MB
  - `LeoAccess.Host.Agent.zip` ~73 MB
  - `Payload` ~181 MB
  - `agent-archives` **841 MB** — old Host Agent ZIPs kept so invitation documents generated before an update can still download their embedded hash (after the 1.3.71 deployment there are 13 archives, about 912 MB)
  - manifests and PDBs
- Backend binaries and `wwwroot` — about **55 MB + 18 MB**

Package backups: about **6.9 GB**
- `Releases.bak-*` — six copies, **~1.36 GB**
- `ControllerPackage.bak-*` — six copies, **~1.55 GB**
- `HostInstaller.bak-*` — four copies, **~3.97 GB** (465 MB, 1.1 GB, 1.1 GB, 1.3 GB)

Old app deployments: about **180 MB**
- `/opt/leoaccess/app-pre-11163-*`, `-11164-*`, `-11165-*`, `-11166*` folders. The live service uses `/opt/leoaccess/app` only.

## PostgreSQL

- Database `leoaccess_prod`: **30 MB**
- PostgreSQL data directory: **86 MB**
- Largest tables: `device_camera_media` 8.1 MB, `audit_events` 5.7 MB, `authentication_events` 2.3 MB, `email_template_assets` 1.5 MB.
- Database backups: `/var/backups/leoaccess` **63 MB** (six encrypted dumps from 20-25 December plus a `postgres` folder).

The database is not the storage problem. Do not delete it.

## Logs and caches

- `/var/log/journal` — **311 MB**
- `/var/log` total — **343 MB** (nginx 6 MB, Oracle cloud agent 18 MB, PostgreSQL 840 KB, letsencrypt 1 MB)
- `/var/cache/apt` — **124 MB**
- `/var/lib/apt` package lists — **224 MB**
- `/var/lib/snapd` — **592 MB**, including disabled old `core18`, `snapd` and `certbot` revisions
- `/root/.nuget/packages` — **555 MB**
- `/root/.local/share/NuGet` — **126 MB**
- `/root/.npm` — **71 MB**

## `/tmp` detail

All of this is old deployment staging; the live service does not read it:
- `leoaccess-1114` 917 MB
- `leoaccess-1115` 917 MB
- `leoaccess-1116` 2.2 GB
- `leoaccess-11161` 2.4 GB
- `leoaccess-11162` 2.8 GB
- `leoaccess-11163` 2.8 GB
- `leoaccess-11164` 1.5 GB
- `leoaccess-host-1335` 1.3 GB
- `leoaccess-host-1335-final` 1.4 GB
- current upload tarballs: `host-installer.tgz` 364 MB, `releases.tgz` 236 MB, `controller-package.tgz` 151 MB
- small `leo-*` JSON/SQL/test files and `leo-backend-11166` (6 MB)

`systemd-private-*` folders in `/tmp` belong to running services and must be kept.

## `/home/ubuntu` detail

- `leo-deploy-20261220T220711Z` — 745 MB
- `leo-deploy-20261222T113616Z` — 885 MB
- `leo-deploy-20261222T181243Z` — 885 MB

These are complete old deployment bundles (`packages.tar.gz` plus extracted packages). The live service does not use them.

## `/var/www/html`

- **77 MB**, almost entirely `LeoAccess.Host.Agent-1.3.0.exe` (79 MB).
- This is served only by the nginx **default** server (unmatched hostnames). The `leoaccess.online` / `connect.leoaccess.online` virtual host proxies everything to the backend.
- It is a very old 1.3.0 Host agent. Safe to remove after confirming no external link uses `http://<server-ip>/LeoAccess.Host.Agent-1.3.0.exe`.

## Safe cleanup plan (no deletions performed)

### Tier 1 - definitely old, no live dependency: about 19.5 GB
1. Remove old `/tmp/leoaccess-*`, `/tmp/leoaccess-host-*`, `/tmp/leo-backend-11166*`, `/tmp/leo-pipe-test`, `/tmp/leo-script-check`, `/tmp/leo-*.json`, `/tmp/leo-*.sql`, `/tmp/leo_upload*`, `/tmp/leoaccess-*.json`, `/tmp/leoaccess-*.service/.timer`, plus the three completed upload tarballs (`/tmp/host-installer.tgz`, `/tmp/releases.tgz`, `/tmp/controller-package.tgz`). **~17 GB**.
2. Remove `/home/ubuntu/leo-deploy-20261220T220711Z`, `...1122T113616Z`, `...1122T181243Z`. **~2.5 GB**.

### Tier 2 - keep one rollback set: about 4.5 GB
3. Keep only the newest previous package backup in each family:
   - keep `Releases.bak-111610-20261226T181000Z` (contains 1.1.16.9), remove the five older `Releases.bak-*` — **~1.1 GB**
   - keep `ControllerPackage.bak-111610-20261226T181000Z`, remove the five older `ControllerPackage.bak-*` — **~1.3 GB**
   - keep one `HostInstaller.bak-11169-*`, remove `HostInstaller.bak-1341-*`, `.bak-1365-*`, `.bak-1366-*` — **~2.7 GB**
4. Remove the old `/opt/leoaccess/app-pre-*` folders. **~180 MB**.
5. In `/var/backups/leoaccess`, keep the two newest encrypted database dumps and remove the older four (plus their `.sha256` files). **~28 MB**.

### Tier 3 - caches and logs: about 1 GB
6. `journalctl --vacuum-size=100M` — saves **~211 MB** (or configure `SystemMaxUse=100M`).
7. `sudo apt-get clean` — saves **~124 MB** (package lists remain).
8. Clear `/root/.nuget/packages`, `/root/.local/share/NuGet`, `/root/.npm/_cacache` if no more builds will run on the server — **~750 MB**. Rebuilds will restore packages.
9. Remove disabled snap revisions (`core18`, `snapd`, `certbot`) after `snap set system refresh.retain=2` — roughly **200-300 MB**.
10. Remove `/var/www/html/LeoAccess.Host.Agent-1.3.0.exe` after confirming it is not linked — **79 MB**.

### Do not delete
- `/opt/leoaccess/app` live binaries and the **live** `Releases`, `ControllerPackage`, `HostInstaller` folders.
- `/etc/leoaccess` and `/var/lib/postgresql`.
- The current database and at least one recent encrypted dump.
- `HostInstaller/agent-archives` until the active invitation documents expire. Four invitations are active and expire by **30 December 2026**; after that, the archives can be reduced to the current agent ZIP only (saves another **~650-800 MB**).
- `/var/www/acme-challenge-stage2g15` and the nginx TLS configuration.

## Expected result

- Current used: **34 GB**
- After Tier 1: about **14.5 GB**
- After Tier 1 + Tier 2: about **10 GB**
- After Tier 1 + Tier 2 + Tier 3: **9.1 GB actual** (roughly 21% of the 45 GB disk)
- After the active invitations expire and agent archives are pruned: about **7.5-8 GB**

The barest safe minimum for the running application is approximately:
- live packages **1.1 GB** (or ~0.5 GB after archive pruning)
- database **30 MB** + one backup **7 MB**
- backend binaries/wwwroot **73 MB**
- configuration **<10 MB**
- OS and system packages **~4-5 GB**

That is roughly **6-7 GB total server usage** with the OS, without old deployment artifacts.
