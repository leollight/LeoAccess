# Deployment 2026-01-01 - 1.1.16.61 (Host presence precedence)

Backend-only presence fix. Controller remains `1.1.16.60`; Host remains
`1.3.115`.

## Live versions

- Backend `/api/health`: `1.1.16.61`, healthy, database ready.
- Controller feed: `1.1.16.60` (unchanged).
- Host agent feed: `1.3.115` (unchanged).

## What changed

- `ResolveEffectiveDeviceStatus` now treats a live signalling connection as
  authoritative. Before this, a stale `Offline` database row could keep a Host
  marked Offline even after it reconnected and was heartbeating.
- `UpdateActivity` notifications now include live presence and the active
  connection flag, so an activity heartbeat cannot briefly re-publish Offline.
- Added backend tests for active-connection precedence, InSession/Sleeping
  preservation, and stale-host offline cleanup.

## Live Host status at deployment time

`DESKTOP-619J3PN` remained legitimately Offline:

- Last heartbeat/seen: `2027-01-01T13:17:42Z`
- Host version: `1.3.113` (not yet on `1.3.114`/`1.3.115`)
- No active LeoAccess session

The presence fix applies when the Host agent reconnects. The Host itself must
start/restart `LeoAccessHostService` and run the interactive Agent before it can
report Online.

## Verification

- Build: 0 warnings / 0 errors.
- Backend suite: **207 passed, 4 skipped**.
- Production release gate passed for backend `1.1.16.61`, Controller
  `1.1.16.60`, and Host `1.3.115`.

## Rollback

- Backend tree: `/opt/leoaccess/app-pre-1.1.16.61-20270101T211844Z`

## Notes

- No database, Controller, Host, or web-dashboard changes.
