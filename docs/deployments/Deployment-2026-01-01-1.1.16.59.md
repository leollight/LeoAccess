# Deployment 2026-01-01 - 1.1.16.59 / Host 1.3.115

Dashboard navigation, duplicate-Host merging, and offline Windows sign-in
keylog recovery.

## Live versions

- Backend `/api/health`: `1.1.16.59`, healthy, database ready.
- Controller feed: `1.1.16.59`
  - Update ZIP SHA-256 `b3071de617aa3760dcf6013044f994f51606779786fba837f1fb743c08c96a55`
  - Setup ZIP SHA-256 `c065e9a72e70645139f3494cba68e6487b6efad8a58d20e0320be1f9d67d244f`
- Host agent feed: `1.3.115`
  - Agent ZIP SHA-256 `6d408956c2bb6a44297194ef249ade97fe648c377a97b1cf4645d552cfc529a1`
  - Host setup SHA-256 `05a24ee37298e50d1213e45c015fa4dfcae7c6e9503d12478c03f05239e51896`
  - Host package installer SHA-256 `a564870ad7141e951bd62734ed4f6c6cefea97863110b131e2d16ed44c6e4e30`

## What changed

### Dashboard

- Saved Computers excludes the Controller's own machine (matched by hashed
  machine hardware id) and folds re-enrolment rows with the same hardware id.
  Live profile now reports 2 saved Hosts instead of 5.
- Online, Offline, and Active Connections tiles use the same saved-Host set.
  Active Connections is limited to non-revoked, recently seen (48h) Hosts with
  usable view permission.
- Saved Computers / Online / Offline / Active Connections open Host Devices
  with the matching filter.
- Open Invitations opens Invitations, selects the Active filter, and scrolls to
  the Invites section.
- Awaiting Approval tile opens and briefly blinks the Awaiting Approval
  section. The tile label is now "Awaiting Approval".
- KPI cards show a hover highlight and hand cursor.

### Duplicate Hosts and files

- Local Host folders are now id-only (`Host_<id8>`); renaming a Host no longer
  creates a second Gallery/Keylogs folder.
- Startup migration merges legacy `<Name>_<id8>` folders for the same device.
- A persisted Host identity map collapses renamed, re-enrolled, and legacy
  local Host ids into one canonical server device. Plaintext files are moved to
  the canonical folder; protected files stay visible through alias-aware
  listing when their old vault cannot be re-protected.
- Files and Keylogs filters query every historical id/name for the canonical
  Host. The live Files picker now shows All Hosts, DESKTOP-619J3PN,
  BROWNSKNDAMMY, and the local DAVINCI-1 test Host; TEE, TEE MI, and
  DESKTOP-8T17KSF no longer appear separately.

### Keylogs

- The SYSTEM Winlogon helper writes raw sign-in text. The Agent now wraps new
  records in the structured `{u,p}` payload expected by the Controller.
- The Controller also accepts historical raw Winlogon rows (Window =
  "Windows Lock Screen"), so passwords captured before this release are
  visible instead of silently dropped.
- Backend keylog queries include every device row that shares the allowed
  Host's machine hardware id, so re-enrolment no longer hides earlier
  offline/login records. Deletion and direct queries use the same family.
- A `KeylogUpdated` live event plus a 12-second visible-page refresh updates
  the Key-Log page when an offline Host reconnects and uploads its spool.
- Failed transient keylog loads keep the last successful rows visible.

## Verification

- Build: 0 warnings / 0 errors.
- Backend suite: **204 passed, 4 skipped**.
- Contracts suite: **63 passed**.
- Security suite: **97 passed**.
- Windows integration suite: **327 passed, 3 skipped**.
- Live production smoke: Saved Computers showed `2`; the Files picker had
  four entries (All Hosts + two remote Hosts + local test Host) with no TEE,
  TEE MI, or DESKTOP-8T17KSF duplicate; three Windows Lock Screen keylog rows
  displayed with non-empty passwords.
- Production release gate passed for backend/Controller `1.1.16.59` and Host
  `1.3.115`.

## Local Controller

- Updated in place to `1.1.16.59` and relaunched.

## Rollback

- Backend tree: `/opt/leoaccess/app-pre-1.1.16.59-20270101T201249Z`
- Packages: `/opt/leoaccess/backups/packages-1.1.16.59-20270101T201249Z`
- Final Controller package rollback:
  `/opt/leoaccess/backups/packages-1.1.16.59-controller-final-20270101T202555Z`
- Previous Controller release remains in the package backup directory.
- Host `agent-archives` were preserved; the previous Host agent archive is
  also archived under its SHA-256.

## Notes

- No database schema migration was required.
- `web/RemoteDesktop.WebDashboard/` was not modified.
- Old local `.pre109` to `.pre113` Host installer files remain on the server
  as harmless historical copies; active Host feed files are `1.3.115`.
