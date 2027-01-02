# Deployment 2026-01-02 - Backend 1.1.16.62 / Host 1.3.117

Reliability release for permanent Host discoverability and self-healing: XML task
registration, interactive-Agent-only supervision, bounded PowerShell updates,
sleep/network recovery, server-ack heartbeat checks, and presence/teardown parity.

## Live versions

- Backend `/api/health`: `1.1.16.62`, healthy, database ready.
- Controller feed: `1.1.16.60` (unchanged).
- Host agent feed: `1.3.117`
  - Agent ZIP SHA-256 `5ee251fac2975f0293b533fcbcbe2c1359149d4bc0c8eec796d7ead718598ccf`
  - Host setup SHA-256 `7af6691142458f88777f42ed10d02cb931c0cf71c06dcc455ee1b7b2524dab24`
  - Minimum compatible Controller: `1.1.16.40`

## What changed

- All per-user Agent tasks register through Task Scheduler XML. Watchdogs are
  battery-safe and indefinite; one-shot updater/recovery tasks are bounded to
  15 minutes.
- The watchdog and installer target only the interactive Agent by session,
  install path, and executable name. SYSTEM secure-desktop helpers are ignored.
- Updater replaced with bounded PowerShell: PID-targeted stop, backup rollback,
  fresh server-ack heartbeat verification, updater lock/task guards, and
  unconditional supervision re-enable.
- Agent adds sleep/resume and network-change rebuilds, hub liveness probes,
  bounded hub start/dispose, 401 re-authentication, and crash logging.
- Backend adds `DeviceHeartbeat`, active-connection presence in broadcasts, and
  teardown notification for `SessionState.Completed`.
- Host Service probes hub liveness and invalidates rejected tokens.
- Invitation launcher pins the verified package hash; the installer writes
  `agent-pin.txt`.

## Verification

- Build: 0 warnings / 0 errors.
- Contracts suite: **63 passed**.
- Security suite: **97 passed**.
- Backend suite: **207 passed, 4 skipped**.
- Windows integration suite: **337 passed, 3 skipped**.
- Production health, Host agent manifest, Host package manifest, and provider
  launcher downloads checked after deployment.

## Rollback

- Backend tree: `/opt/leoaccess/app-pre-1.1.16.62-20270102T003624Z`
- Host packages: `/opt/leoaccess/backups/packages-host-1.3.117-20270102T004439Z`
- Previous Host agent: `LeoAccess.Host.Agent.zip` restored from the Host package
  backup; agent archives remain under `HostInstaller/agent-archives`.

## Notes

- Controller `1.1.16.60` is unchanged and remains compatible.
- No database migration was required.
- Existing Hosts on `1.3.116` update from the feed once connected. A Host that
  is completely stuck needs one final start or re-invite, after which the new
  watchdog and recovery tasks keep it discoverable.
- At deployment time `BROWNSKNDAMMY` was Online on `1.3.116` and
  `DESKTOP-619J3PN` was InSession on `1.3.113`. A forced
  `HostUpdateAvailable` broadcast and a repair request were sent; the feed is
  live with hash `5ee251fa…`. The older Hosts pick up `1.3.117` through their
  self-repair/update path (or one final re-invite where the legacy updater is
  stuck).
