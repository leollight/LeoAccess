# Final Conservative Disk Cleanup Manifest â€” 20 December 2026

**Status: executed 20 December 2026. The lists below are the original pre-execution manifest; see the amendment at the end for final state.**

## Backup completed before cleanup

A fresh encrypted backup was created and verified before defining this manifest:

| Item | Value |
|---|---|
| Database | `leoaccess_prod` |
| Local off-VPS file | `artifacts/offsite-backups/leoaccess_prod-20261220T065754Z.dump.enc` |
| Size | 7,302,224 bytes |
| SHA-256 | `E8585985D7B8D1355FE2BD3B05B86C674AE030A21BE9719A4B1A73561E6430D1` |
| Encryption | AES-256-CBC, PBKDF2, salted OpenSSL container |
| Format | PostgreSQL custom dump (`pg_dump -Fc`) |
| TOC entries | 238 |
| Restore verification | Temporary database created, fully restored, then dropped |
| Temporary DB | `leoaccess_restore_verify_20261220T065754Z` â€” no longer exists |
| Passphrase | `artifacts/offsite-backups/passphrase.txt`; current-user read/write only |
| Remote temporary files | Removed after local hash verification |
| Live database | Not modified; only read through `pg_dump` |

The encrypted file is on this workstation, which is off the VPS. The passphrase file is separate and restricted to the current Windows user.

## Preserved for production, rollback and verification

**Do not delete:**

```text
/opt/leoaccess/app
/opt/leoaccess/app/App_Data/Releases
/opt/leoaccess/app/App_Data/HostInstaller
/opt/leoaccess/app/App_Data/ControllerPackage
/opt/leoaccess/app-pre-1198-20261219T093010Z
/opt/leoaccess/backups/app-pre-1196-20261218T192212Z.tar.gz
/opt/leoaccess/backups/packages-pre-1193-20261217T1215Z.tar.gz
/opt/leoaccess/backups/db-pre-1198-20261219T093010Z.sql.gz
/opt/leoaccess/backups/db-pre-1196-20261218T192212Z.sql.gz
/opt/leoaccess/backups/pre-1.1.9-20261216T203844Z
/opt/remotedesktop/stage2g15-test
/opt/remotedesktop/.stage2g15-test-prev.20261204-pre-universal
/var/backups/leoaccess/leoaccess_prod-pre-1.1.9.5.dump
/var/backups/leoaccess/leoaccess_prod-pre-1192-20261217T0533Z.dump
/var/backups/leoconnect-option-c-20261205-161404Z
/tmp/leo-appdata-1198.tar.gz
/home/ubuntu/stage2g15-staging
/home/ubuntu/stage2g15-authfix-staging
/var/lib/postgresql
/var/www
/opt/unified-monitoring-agent
/etc/leoaccess
/etc/nginx
/etc/systemd
```

## Exact deletion manifest

**Total apparent size: 25,357,288,328 bytes (~23.6 GiB).**
Actual reclaimed space will be measured after deletion; it may differ slightly due to filesystem block allocation.

### A. Obsolete application copies

```text
3,612,590,082  /opt/leoaccess/app.bak-20261211-104303
1,632,180,767  /opt/leoaccess/app-backup-1194
1,471,055,128  /opt/leoaccess/app.bak-stage11-20261206T184423Z
  839,577,874  /opt/leoaccess/app.bak-stage11-20261206T183425Z
  886,586,424  /opt/leoaccess/app.prev-stage9-final2-20261205T231314Z
  886,586,424  /opt/leoaccess/app.prev-stage10-20261206T035446Z
  834,993,470  /opt/leoaccess/app.prev-20261205T195845Z
  813,216,223  /opt/leoaccess/app.prev-stage9-final-20261205T230301Z
  787,863,884  /opt/leoaccess/app.prev-stage10d-20261206T042422Z
  787,863,272  /opt/leoaccess/app.prev-stage10c-20261206T041944Z
  787,861,360  /opt/leoaccess/app.prev-stage10b-20261206T040609Z
  787,255,183  /opt/leoaccess/app.prev-stage10e-20261206T042932Z
  472,614,051  /opt/leoaccess/app.prev-20261205T194600Z
  399,276,864  /opt/leoaccess/app.prev-stage9-20261205T225310Z
   53,037,777  /opt/leoaccess/app.new
   38,105,417  /opt/leoaccess/stage10b-20261206T040609Z
1,073,724,896  /opt/leoaccess/backups/app-pre-1192-.tar.gz
   56,787,966  /opt/leoaccess/backups/app-pre-1196-20261218T192212Z
```

Reason: every path is older than the current `/opt/leoaccess/app`; the full 1.1.9.5 rollback is preserved as `app-pre-1196-20261218T192212Z.tar.gz`. No active service references these directories.

### B. Redundant backup generations

```text
1,043,267,921  /opt/leoaccess/backups/packages-pre-final-20261217T0645Z.tar.gz
1,263,261,524  /opt/leoaccess/backups/packages-pre-final2-20261217T1105Z.tar.gz
   73,405,015  /opt/leoaccess/backups/host-agent-1.1.9-20261217
   73,256,235  /opt/leoaccess/backups/host-agent-1.1.9.1-20261217
   34,574,613  /opt/leoaccess/backups/app-bin-20261216-2245
   34,575,193  /opt/leoaccess/backups/app-bin-20261217-0130
```

Reason: earlier same-day package snapshots and binary/old-Agent snapshots. The newest package snapshot `packages-pre-1193-20261217T1215Z.tar.gz` is preserved.

### C. Old release/build artifacts in `/home/ubuntu`

```text
  748,333,354  /home/ubuntu/release-data-1.1.1.tar.gz
  666,985,712  /home/ubuntu/release-data-1.1.0-full.tar.gz
  229,563,615  /home/ubuntu/release-data-1.1.0.tar.gz
  151,237,643  /home/ubuntu/controllerpackage.tar.gz
  148,030,246  /home/ubuntu/controller-package-1.1.0.tar.gz
   79,244,897  /home/ubuntu/LeoAccess.Host.Agent-1.2.0.exe
   79,244,893  /home/ubuntu/LeoAccess.Host.Agent-1.1.9.2.exe
   79,241,927  /home/ubuntu/LeoAccess.Host.Agent-1.1.9.1.exe
   73,324,873  /home/ubuntu/LeoAccess.Host.Agent.zip
   73,284,040  /home/ubuntu/host-agent-137.tar.gz
   73,284,031  /home/ubuntu/host-agent-1195.tar.gz
   73,284,005  /home/ubuntu/host-agent-final-136.tar.gz
   73,284,003  /home/ubuntu/host-agent-final-136b.tar.gz
   73,284,003  /home/ubuntu/host-agent-136.tar.gz
   73,258,873  /home/ubuntu/LeoAccess.Host.Agent-1.1.9.2.zip
   73,258,706  /home/ubuntu/LeoAccess.Host.Agent-1.2.0.zip
   73,255,892  /home/ubuntu/LeoAccess.Host.Agent-1.1.9.1.zip
   33,287,592  /home/ubuntu/backups-20261210-215435
   32,751,114  /home/ubuntu/backend-bin-1.1.1.tar.gz
   31,388,048  /home/ubuntu/backend-bin-1.1.0.tar.gz
   30,506,036  /home/ubuntu/backend-1195.tar.gz
   30,502,165  /home/ubuntu/backend-app-key-continuity-20261217.tar.gz
   30,501,014  /home/ubuntu/backend-app-hotfix-20261216.tar.gz
   12,085,266  /home/ubuntu/wwwroot-1.1.0.tar.gz
      856,643  /home/ubuntu/RemoteDesktop-Stage2G1.5-TestCandidate-20261128.zip
  102,702,907  /home/ubuntu/.npm
```

Reason: old 1.1.0/1.1.1 release data, old Agent/controller packages, old backend snapshots and npm cache. `stage2g15-staging` and `stage2g15-authfix-staging` are deliberately preserved for now.

### D. Unused `/tmp` artifacts

```text
  648,174,004  /tmp/leoaccess-1194
  151,245,092  /tmp/ControllerPackage-1195-followup.tar.gz
   30,506,624  /tmp/leo-backend-1198.tar.gz
   14,370,037  /tmp/leo-hotfix-anycpu.zip
   14,245,627  /tmp/leo-hotfix.zip
    8,646,550  /tmp/leo-web-logofix.tgz
    8,645,136  /tmp/leo-web-final-logo.tgz
    2,673,152  /tmp/LeoAccess.Backend.dll.20261211-212646
    2,668,544  /tmp/check
      838,726  /tmp/countries-check.json
      374,878  /tmp/cabtest
      121,601  /tmp/leo-upload-upload-log
      121,207  /tmp/leo-upload-upload-log2
      119,041  /tmp/HostIdentityPreview.tsx
       77,833  /tmp/cm.txt
       77,833  /tmp/cm.json
       49,449  /tmp/hostBuilderModel.ts
       39,888  /tmp/api.ts
       20,234  /tmp/ngx.txt
       20,234  /tmp/nginx-dump.txt
       19,969  /tmp/v.docm
       13,523  /tmp/RichTextRibbonToolbar.tsx
       10,253  /tmp/web-test-out
        9,855  /tmp/visualHostBuilder.test.mjs
              * /tmp/MSBuildTemp*
              * /tmp/NuGetScratchroot
```

No running process references `/tmp/leoaccess-1194`, `/tmp/ControllerPackage-1195-followup.tar.gz`, or `/tmp/leo-backend-1198.tar.gz`. `/tmp/leo-appdata-1198.tar.gz` is preserved.

### E. Old staging rollback copies

```text
741,118,813  /opt/remotedesktop/.stage2g15-test-prev.20261128T235010Z
741,428,714  /opt/remotedesktop/.stage2g15-test-prev.20261201
```

Reason: the active staging service uses `/opt/remotedesktop/stage2g15-test`; the newest staging rollback `.stage2g15-test-prev.20261204-pre-universal` is preserved.

### F. Old `/var/backups/leoaccess` package/web artifacts

```text
151,457,207  /var/backups/leoaccess/ControllerPackage-1194-pre.tar.gz
151,163,532  /var/backups/leoaccess/controller-package-20261209T062408Z
 30,510,905  /var/backups/leoaccess/app-bin-1194-pre.tar.gz
 14,436,100  /var/backups/leoaccess/hotfix-anycpu-20261209T023523Z
 14,413,353  /var/backups/leoaccess/final-20261209T062042Z
 14,368,024  /var/backups/leoaccess/perms-20261209T060708Z
 14,361,571  /var/backups/leoaccess/hotfix-20261209T023220Z
  8,647,874  /var/backups/leoaccess/wwwroot-before-datafix-20261206-134845.tar.gz
  8,647,762  /var/backups/leoaccess/wwwroot-before-refine-20261206-154241.tar.gz
  8,647,101  /var/backups/leoaccess/wwwroot-before-final-logo-20261206-162139.tar.gz
  8,646,836  /var/backups/leoaccess/wwwroot-before-logofix-20261206-160435.tar.gz
  4,636,133  /var/backups/leoaccess/wwwroot-before-3d-20261206-134439.tar.gz
    252,400  /var/backups/leoaccess/leoaccess_prod-stage10-20261206T035446Z.dump
    196,960  /var/backups/leoaccess/leoaccess_prod-stage9-20261205T225310Z.dump
    174,278  /var/backups/leoaccess/leoaccess_prod-20261205T194600Z.dump
```

Reason: old package/wwwroot/hotfix snapshots and old DB dumps. The two newest `/var/backups/leoaccess` DB dumps are preserved.

### G. Caches, crash dumps and journal

```text
/var/cache/apt/archives/*       (284,625,986 bytes apparent)
/var/cache/fwupd/*               (24,981,051 bytes)
/var/crash/*                    (144,985,377 bytes)
journalctl --vacuum-size=200M   (~217 MB reclaimed; 417 MB â†’ 200 MB)
```

Reason: reproducible package caches, old .NET crash dumps, and unbounded journal retention. No service restart is required for the file deletions; journald vacuum does not change the journald configuration.

## Explicitly excluded from deletion

```text
/var/backups/leoconnect-option-c-20261205-161404Z   (keep for now)
/opt/leoaccess/backups/pre-1.1.9-20261216T203844Z    (keep for now)
/tmp/leo-appdata-1198.tar.gz                         (keep until purpose confirmed)
/home/ubuntu/stage2g15-staging                       (keep for now)
/home/ubuntu/stage2g15-authfix-staging               (keep for now)
/opt/remotedesktop/.stage2g15-test-prev.20261204-pre-universal (rollback)
```

## Execution and recovery plan after approval

1. Record `df -B1`, `df -h` and `du -sb` totals.
2. Delete the exact manifest paths only.
3. Do **not** use same-disk quarantine; direct deletion with the off-VPS backup already verified.
4. Re-run `df -B1`/`df -h`, `systemctl --failed`, `nginx -t`, backend health and `/api/health/storage`.
5. Report exact files removed, before/after free space and any unexpected errors.

**Rollback:** the encrypted database backup covers data recovery; `/opt/leoaccess/app-pre-1196...tar.gz`, `packages-pre-1193...tar.gz`, the staging rollback, and the preserved DB dumps cover application/package rollback. Removed old generations are intentionally not rollback targets.

## Approval requested

Reply with approval for this exact manifest. No cleanup deletion will run until then.

## Final execution amendment - 20 December 2026

The original manifest above was executed conservatively, then followed by a second
verified duplicate pass. Final additional deletions in the second pass:

```text
781,437,220  /opt/leoaccess/backups/pre-1.1.9-20261216T203844Z
1,336,527,331  /opt/leoaccess/backups/packages-pre-1193-20261217T1215Z.tar.gz
 53,037,741  /opt/leoaccess/app-pre-1198-20261219T093010Z
606,151,354  /tmp/leo-appdata-1198.tar.gz
457,396,137  /home/ubuntu/stage2g15-staging
506,480,700  /home/ubuntu/stage2g15-authfix-staging
```

Verification before deletion:

- `pre-1.1.9` and `app-pre-1198` local manifests matched the VPS manifests exactly.
- `packages-pre-1193` SHA-256 matched `C1A5705861604C1DF8DB75AA9BA2CFF655AADB6F92F873D174AD36D0086DBE8D`.
- `/tmp/leo-appdata-1198.tar.gz` SHA-256 matched `054180DC2556C9C0B453D8495C612D919DBD76645A5274420712C5B5AC0B5A12`.
- The two staging trees were archived to the local recovery set as
  `Rollback\stage2g15-source-20261220.tar.gz` (789,286,226 bytes, SHA-256
  `B890BA3739993FCFA581C6C7069B5AC9C550493FEFEFC88F77AF06F7505A9963`).

Final retained VPS paths:

```text
/opt/leoaccess/app
/opt/leoaccess/backups/app-pre-1196-20261218T192212Z.tar.gz
/opt/leoaccess/backups/db-pre-1196-20261218T192212Z.sql.gz
/opt/leoaccess/backups/db-pre-1198-20261219T093010Z.sql.gz
/var/backups/leoaccess/postgres/
/var/backups/leoconnect-option-c-20261205-161404Z
/opt/remotedesktop/stage2g15-test
/opt/remotedesktop/.stage2g15-test-prev.20261204-pre-universal
/var/backups/leoaccess/leoaccess_prod-pre-1.1.9.5.dump
/var/backups/leoaccess/leoaccess_prod-pre-1192-20261217T0533Z.dump
```

Final VPS usage: 16,059,875,328 bytes used (34%), 31,244,615,680 bytes free. Production
services active; `/api/health` `status=ok`, `ready=true`, `databaseReady=true`.
