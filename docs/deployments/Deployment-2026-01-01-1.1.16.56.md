# Deployment 2026-01-01 - 1.1.16.56 / Host 1.3.113

Production rollout of the invitation adoption, Host self-repair, persistent
Controller staging, lifecycle status, naming, and shortcut-scoping batch.

## Live versions

- Backend `/api/health`: `1.1.16.56`, healthy, database ready.
- Controller feed: `1.1.16.56`
  - Update ZIP SHA-256 `abf774aa48248635d36f3df6501df0b0bfe11621d4cd8037d67152627c1e8f12`
  - Setup ZIP SHA-256 `203a13a2a61085f27e21bb740964257e97eeceba0b469b7240547ab09f93026d`
- Host feed: `1.3.113`
  - Agent ZIP SHA-256 `0dc925fac7f3bad9f7197e0974581d19aee005fd3207f8ab8edf01f161847683`
  - Minimum compatible Controller: `1.1.16.40`
- Host setup SHA-256 `2e4f1244336c7647b8213eb5645c3aedf35ea5ea47f361e0db97e1038fc8a87d`
- Provider launchers rebuilt as `1.3.113.0` and verified through a served
  Zoom invitation download.

## Local Controller

- Updated in place to `1.1.16.56` and relaunched.

## Host behavior

- New invitations created now embed the `1.3.113` agent pin.
- Hosts on `1.2.x`/`1.3.x` receive the feed update and self-repair if required.
- DOCM fast adoption is bounded to 15 seconds before falling back to a full
  installer, so older installed Agents that do not understand `--adopt-invite`
  cannot hang the worker.

## Verification

- Build: 0 warnings / 0 errors.
- Backend suite: **201 passed, 4 skipped**.
- Contracts suite: **63 passed**.
- Windows integration suite: **290 passed, 3 skipped**.
- Production health, Controller feed, Host feed, invite landing page, and
  provider launcher version were checked after deployment.
- Security suite: 96 passed; one VP8 timing test was flaky under parallel load
  and passed when rerun alone.

## Rollback

- Backend tree: `/opt/leoaccess/app-pre-1.1.16.56-20270101T081804Z`
- Packages: `/opt/leoaccess/backups/packages-1.1.16.56-20270101T081804Z`
- Host previous package: `/opt/leoaccess/app/App_Data/HostInstaller/*.pre113`
- Host agent archive: `agent-archives/LeoAccess.Host.Agent-<sha>.zip`
- Local Controller rollback: reinstall the previous Controller setup package.
