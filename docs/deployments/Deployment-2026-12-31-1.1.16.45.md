# Deployment 2026-12-31 — 1.1.16.45 (Host 1.3.107 unchanged)

## Why

A fresh full-package invitation on `DESKTOP-619J3PN` reached
`Progress: Extracting Host installer package` and then stopped. The Host's archive
extraction is slow (the previous full install took ~17 minutes), but the `.44`
macro capped extraction at 5 minutes and the backend marked the invitation
`Connection lost` after 10 minutes.

## Changes

- Invitation macro:
  - `Expand-Archive` replaces `tar.exe`; no 5-minute extraction kill
  - installer budget raised from 15 to 30 minutes, with a distinct timeout report
  - previous `tar.exe`/Agent/installer processes are cleared before each invite
  - exit code `2` (another install running) no longer reports a false failure
  - fast path also checks the legacy `Programs\LeoAccess` Agent paths
- Backend:
  - default `Invitations:InstallationStallTimeoutSeconds` raised from 600 to 1800
- Controller:
  - no-response threshold raised from 3 to 10 minutes; the last concrete stage
    remains visible with its age

Host package stays **1.3.107**; this release only changes the backend, macro, and
Controller behavior.

## Live verification

- Deployed at `20261231T155413Z`; release gate passed:
  `backend=1.1.16.45 controller=1.1.16.45 host=1.3.107`.
- Build: 0 warnings / 0 errors.
- Contracts: 52 passed.
- Security: 95 passed.
- Backend: 200 passed, 4 skipped.
- Windows integration: 274 passed, 3 skipped on rerun; one unrelated
  UI/timing test failed on the first run and passed in the full rerun.
- A freshly created test DOCM contained `Expand-Archive`, the 30-minute
  installer budget, stale-worker `taskkill` cleanup, the legacy Agent search,
  and the busy/timeout branches. The test invitation was deleted.
- Repair invitation `INV_W-7MI…` was created with a two-hour expiry after this
  deploy and contains the same new macro.
- `DESKTOP-619J3PN` remains offline; the next invitation opened on the Host
  clears the stale worker and uses the longer, non-capped repair path.

## Rollback

- `/opt/leoaccess/app-pre-1.1.16.45-20261231T155413Z`
- `/opt/leoaccess/backups/packages-1.1.16.45-20261231T155413Z`
- `/etc/leoaccess/leoaccess.env.pre-1.1.16.45`
