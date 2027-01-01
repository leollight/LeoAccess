# Deployment 2026-01-01 - 1.1.16.60 (Online Now section)

Controller-only follow-up for the Overview dashboard. Backend remains
`1.1.16.59`; Host remains `1.3.115`.

## Live versions

- Backend `/api/health`: `1.1.16.59`, healthy, database ready.
- Controller feed: `1.1.16.60`
  - Update ZIP SHA-256 `3f7ed81ef8f14294a1c948b159c49726b24de71e70cd7c5cf0554b11d26e809c`
  - Setup ZIP SHA-256 `9f5eca4f54d564c29302801338388bb7127bc72f5a196dc7c85a3a41a6ee5f1e`
- Host agent feed: `1.3.115` (unchanged).

## What changed

- Renamed the Overview "Approved Computers" section to "Online Now".
- The section remains bound to approved, non-revoked Hosts that are currently
  online.
- Clicking the Online Now KPI tile now scrolls to that section and blinks it
  with the green success border/glow instead of opening Host Devices.
- Other dashboard tile navigation is unchanged.

## Verification

- Build: 0 warnings / 0 errors.
- Windows integration suite: **327 passed, 3 skipped**.
- Production release gate passed for backend `1.1.16.59`, Controller
  `1.1.16.60`, and Host `1.3.115`.

## Local Controller

- Updated in place to `1.1.16.60` and relaunched.

## Rollback

- Controller package backup:
  `/opt/leoaccess/backups/packages-1.1.16.60-controller-20270101T210453Z`
- Previous Controller release `1.1.16.59` remains in the package backup
  directory.

## Notes

- No backend, database, Host, or web-dashboard changes.
