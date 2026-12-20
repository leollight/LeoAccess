# Leo Access Housekeeping and Retention

## Authoritative locations

| Item | Location |
|---|---|
| Authoritative local source | `C:\Users\deenl\Documents\Default Project\LeoAccess` |
| GitHub repository | `leollight/LeoConnect` |
| Working branch | `antigravity-remote-fixes` |
| Local recovery set | `C:\Users\deenl\Documents\LeoAccess-Server-Backups` |
| Production application | `/opt/leoaccess/app` on `132.145.31.227` |
| VPS retention area | `/opt/leoaccess/backups` and `/var/backups` |
| Option-C branding archive | `C:\Users\deenl\Documents\LeoAccess-Server-Backups\Option-C` |

Do not create a second source copy for updates. Work only in the authoritative local folder and synchronise through Git.

## Retention policy

### Application releases

- Keep the **current production release**.
- Keep **one previous verified working release** for rollback.
- Keep an independent recovery copy of both outside the VPS.
- A release is “verified” only after a successful deployment/connectivity check or a documented acceptance run.
- Remove older release ZIPs, installers and duplicate package snapshots once the two retained releases are verified.

### Database backups

| Backup class | Retention |
|---|---|
| Daily | 3 days |
| Weekly | 2 weeks |
| Monthly | 2 months |

- Never keep multiple copies of the same backup merely to fill each class; one verified backup may satisfy more than one class.
- Encrypt every production dump.
- Keep independent encrypted copies outside the VPS.
- Before every production deployment, create a fresh encrypted dump and verify it by restoring into a temporary database.
- Never delete the only verified backup.

### Temporary and generated files

Remove temporary build output, abandoned test results, staging archives and caches only after the related deployment has succeeded and the recovery copy has been verified.

## Files that must never be deleted

- Source code, `.git`, solution/build files, migrations, docs and scripts under `src/`, `tests/`, `web/`, `docs/`, `scripts/`, `installer/`, `deployment/`.
- `.env` files, protected keys, certificates, configuration and database data.
- Current and previous verified releases.
- The latest verified database backup and its independent encrypted copy.
- The Option-C branding archive until its owner explicitly retires it.
- Uncommitted work or useful Git history.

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

`src/LeoAccess.Backend/App_Data/` is local staging for release packages; production copies live in the server backup set.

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

The cleanup script only removes the explicit generated paths above, never source, configuration, recovery backups or `.git`.

## Deployment backup procedure

1. Create an encrypted `pg_dump` on the VPS.
2. Verify the archive with `pg_restore -l`.
3. Restore into a temporary database and drop the temporary database.
4. Copy the encrypted dump off the VPS.
5. Compare SHA-256 values on the VPS and the local copy.
6. Record the dump path, size, hash, timestamp and verification result in the backup manifest.

Never deploy without a fresh verified dump.

## Release verification

1. Build in Release.
2. Confirm the feed’s version, byte count and SHA-256 against the actual ZIPs.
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

- Never overwrite uncommitted work.
- Resolve remote conflicts before committing.
- Do not create a second project copy to work around a conflict.
- Confirm the local HEAD and `origin/antigravity-remote-fixes` match after pushing.
- Do not rewrite history or force-push for housekeeping.

## GitHub releases and history

Keep the existing release tag and release metadata. Do not delete a tag, branch or release asset until recovery value is established. Current production is tracked through the local/server recovery set; the legacy GitHub release is retained as history.

## Periodic review

- Weekly: verify the latest DB backup and off-host copy.
- Monthly: verify restore, remove expired daily/weekly backups, confirm current + previous releases.
- Before every deployment: repeat the backup/verification and release checks.
- After every deployment: remove temporary build/staging files only after the new release is accepted.
