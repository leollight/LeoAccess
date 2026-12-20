# Leo Access Housekeeping and Retention

## Authoritative locations

| Item | Location |
|---|---|
| Authoritative local source | `C:\Users\deenl\Documents\Default Project\LeoAccess` |
| Active GitHub repository | `leollight/LeoAccess` |
| Preserved legacy repository | `leollight/LeoConnect` |
| Working branch | `antigravity-remote-fixes` |
| Local recovery set | `C:\Users\deenl\Documents\LeoAccess-Server-Backups` |
| Automated offsite DB copies | `C:\Users\deenl\Documents\LeoAccess-Server-Backups\Automated` |
| Production application | `/opt/leoaccess/app` on `132.145.31.227` |
| VPS automated DB backups | `/var/backups/leoaccess/postgres` |
| VPS manual/pre-deploy backups | `/opt/leoaccess/backups` |
| Option-C branding archive | `/var/backups/leoconnect-option-c-20261205-161404Z` and local `Option-C` |

Do not create a second source copy for updates. Work only in the authoritative local
folder and synchronise through Git.

## Retention policy

### Application releases

- Keep the **current production release**.
- Keep **one previous verified working release** for rollback.
- Keep independent recovery copies of both outside the VPS.
- A release is "verified" only after a successful deployment/connectivity check or a
  documented acceptance run.
- Remove older release ZIPs, installers and duplicate package snapshots once the two
  retained releases are verified.
- Current state: production `1.1.9.8`; previous verified rollback `1.1.9.5` in
  `app-pre-1196-20261218T192212Z.tar.gz`.

### Database backups

| Backup class | Retention |
|---|---|
| Daily | 3 days |
| Weekly | 2 weeks |
| Monthly | 2 months |

- Never keep multiple copies of the same backup merely to fill each class; one verified
  backup may satisfy more than one class.
- Encrypt every production dump.
- Keep independent encrypted copies outside the VPS.
- Before every production deployment, create a fresh encrypted dump and verify it by
  restoring into a temporary database.
- Never delete the only verified backup.
- Automated cycle: `scripts/ops/Invoke-LeoAccessBackupCycle.sh`.
- Retention: `scripts/ops/Rotate-LeoAccessBackups.py` (dry-run by default; the cycle
  calls it with `--apply` only after validation).
- Full design and tested evidence: `docs/StorageAutomationAndDashboard.md`.

### Temporary and generated files

Remove temporary build output, abandoned test results, staging archives and caches only
after the related deployment has succeeded and the recovery copy has been verified.

## Files that must never be deleted

- Source code, `.git`, solution/build files, migrations, docs and scripts under
  `src/`, `tests/`, `web/`, `docs/`, `scripts/`, `installer/`, `deployment/`.
- `.env` files, protected keys, certificates, configuration and database data.
- Current and previous verified releases.
- The latest verified database backup and its independent encrypted copy.
- The Option-C branding archive until its owner explicitly retires it.
- Uncommitted work or useful Git history.
- `/opt/leoaccess/app`, `/opt/remotedesktop/stage2g15-test`, and
  `/opt/remotedesktop/.stage2g15-test-prev.20261204-pre-universal`.
- `/var/backups/leoaccess/leoaccess_prod-pre-1.1.9.5.dump` and
  `leoaccess_prod-pre-1192-20261217T0533Z.dump`.

## Generated paths

These are generated and excluded by `.gitignore`:

```text
artifacts/
**/bin/
**/obj/
**/TestResults/
web/**/node_modules/
web/**/dist/
src/LeoAccess.Backend/App_Data/
*.exe
*.zip
*.msi
```

`src/LeoAccess.Backend/App_Data/` is local staging for release packages; production
copies live in the server backup set.

## Housekeeping commands

Report only, no deletion:

```powershell
powershell -File scripts\ops\Get-LeoAccessStorageReport.ps1
```

Dry-run the generated-output cleanup:

```powershell
powershell -File scripts\ops\Remove-LeoAccessGeneratedOutputs.ps1
```

Apply the generated-output cleanup after confirming the report:

```powershell
powershell -File scripts\ops\Remove-LeoAccessGeneratedOutputs.ps1 -Apply
```

The cleanup script only removes the explicit generated paths above, never source,
configuration, recovery backups or `.git`.

## Automated backup operations

Installed service and timer:

```text
leoaccess-backup.service   oneshot, User=postgres
leoaccess-backup.timer     daily 02:15 UTC, Persistent=true
```

Run one cycle manually:

```bash
sudo systemctl start leoaccess-backup.service
sudo journalctl -u leoaccess-backup.service -n 120 --no-pager
sudo jq . /var/backups/leoaccess/postgres/backup-status.json
```

Pre-deployment cycle with a clear tag:

```bash
sudo -u postgres env LEO_BACKUP_TAG=pre-deploy \
  /usr/local/lib/leoaccess/Invoke-LeoAccessBackupCycle.sh
```

Check the timer:

```bash
systemctl list-timers leoaccess-backup.timer --no-pager
```

The cycle writes an encrypted dump, checks the archive, restores it into a temporary
database, compares core row counts, promotes it, optionally copies it offsite with
rclone, then rotates old backups. The newest backup and the last valid backup are
always protected. On failure, the previous `lastValidBackup` is preserved and the
status file records the error.

Optional webhook reporting: set `LEO_BACKUP_WEBHOOK_URL` in
`/etc/leoaccess/backup.env`. Optional cloud offsite: set `LEO_BACKUP_REMOTE` to an
rclone remote and install rclone. If the variable is set without rclone, the cycle
fails rather than claiming a copy.

## Offsite copy on this PC

The active offsite copy is pulled to this PC:

```powershell
powershell -File scripts\ops\Sync-LeoAccessOffsiteBackups.ps1
powershell -File scripts\ops\Sync-LeoAccessOffsiteBackups.ps1 -Apply
```

The script refuses a backup that is not `success` and `restoreVerified=true`, verifies
the SHA-256 after download, writes `Automated\offsite-status.json`, and applies local
daily/weekly/monthly retention. Scheduled task `LeoAccess Offsite Backup Sync` runs
daily at 10:30 local; a Startup shortcut covers sign-in catch-up. The PC must be on and
signed in. The VPS keeps its verified copies if the PC misses a run.

## Deployment backup procedure

1. Run the pre-deployment backup cycle above.
2. Confirm `status=success` and `restoreVerified=true`.
3. Run the PC offsite pull and confirm its SHA-256 matches.
4. Record the dump path, size, hash, timestamp and verification result.
5. Deploy only after the new backup exists in both locations.
6. Keep the previous application rollback bundle until the new release passes
   acceptance.

Never deploy without a fresh verified dump and an offsite copy.

## Release verification

1. Build in Release.
2. Confirm the feed's version, byte count and SHA-256 against the actual ZIPs.
3. Confirm `latest.json` and `latest-safe.json` advertise the same packages.
4. Run the two-computer acceptance checklist for behaviour changes.
5. Keep the previous verified release until the new release passes.

## PC/GitHub synchronisation

```powershell
cd "C:\Users\deenl\Documents\Default Project\LeoAccess"
git status
git fetch origin
git pull --rebase origin antigravity-remote-fixes
# make and test changes
git add -A
git commit -m "Describe the change"
git push origin antigravity-remote-fixes
git rev-parse HEAD
git rev-parse origin/antigravity-remote-fixes
```

Rules:

- `origin` is `leollight/LeoAccess`; `leoconnect` is the preserved legacy remote.
- Never overwrite uncommitted work.
- Resolve remote conflicts before committing.
- Do not create a second project copy to work around a conflict.
- Confirm the local HEAD and `origin/antigravity-remote-fixes` match after pushing.
- Do not rewrite history or force-push for housekeeping.

## GitHub releases and history

- Retain tag/release `v1.1.0-universal` and its metadata as history.
- The three legacy assets were reviewed on 20 December 2026:
  `LeoConnect-1.1.0-Universal-Windows-Distribution.zip`,
  `LeoConnect-review.zip`, and `LeoConnectHost-Setup.exe`.
- No current deployment, feed or recovery procedure references those assets. They are
  retained as historical downloads; remove them only after a separate explicit
  retirement decision. Do not delete the tag or release metadata.
- Current production packages live in the local `Release-Packages` folder and the
  server `App_Data` package folders.

## Final VPS retention state (20 December 2026)

Deleted after exact duplicate verification and local SHA checks:

```text
/opt/leoaccess/backups/pre-1.1.9-20261216T203844Z
/opt/leoaccess/backups/packages-pre-1193-20261217T1215Z.tar.gz
/opt/leoaccess/app-pre-1198-20261219T093010Z
/tmp/leo-appdata-1198.tar.gz
/home/ubuntu/stage2g15-staging
/home/ubuntu/stage2g15-authfix-staging
```

The pre-1.1.9 bundle and the 1.1.9.8 binary snapshot are retained in
`C:\Users\deenl\Documents\LeoAccess-Server-Backups\Rollback`. The old staging source
trees are retained in `Rollback\stage2g15-source-20261220.tar.gz`. The package snapshot
and App_Data archive are retained in the same local recovery set.

Kept on the VPS:

```text
/opt/leoaccess/app
/opt/leoaccess/backups/app-pre-1196-20261218T192212Z.tar.gz
/opt/leoaccess/backups/db-pre-1196-20261218T192212Z.sql.gz
/opt/leoaccess/backups/db-pre-1198-20261219T093010Z.sql.gz
/var/backups/leoaccess/postgres/              (automated, current)
/var/backups/leoconnect-option-c-20261205-161404Z
/opt/remotedesktop/stage2g15-test
/opt/remotedesktop/.stage2g15-test-prev.20261204-pre-universal
/var/backups/leoaccess/leoaccess_prod-pre-1.1.9.5.dump
/var/backups/leoaccess/leoaccess_prod-pre-1192-20261217T0533Z.dump
```

## Periodic review

- Daily: confirm the VPS backup service succeeded and the PC offsite task result is 0.
- Weekly: verify the latest DB backup and offsite copy; check disk usage trends.
- Monthly: verify a restore, remove expired daily/weekly backups, confirm current +
  previous releases, and confirm the Option-C archive is still required.
- Before every deployment: repeat the backup/verification and release checks.
- After every deployment: remove temporary build/staging files only after the new
  release is accepted.

## Change history

- 20 December 2026: implemented the Settings storage dashboard and portable storage API.
- 20 December 2026: replaced the uninstalled GPG backup units with a tested OpenSSL
  cycle, temporary-database restore verification, retention-after-validation, status
  reporting and PC offsite pull.
- 20 December 2026: removed verified duplicate VPS copies and redundant local compressed
  archives; full recovery manifest verified at 2,790 files, 0 failed, 0 missing.
