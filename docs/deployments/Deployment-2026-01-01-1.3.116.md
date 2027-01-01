# Deployment 2026-01-01 - Host 1.3.116 automatic recovery

Host-only follow-up for recurring offline Hosts. Backend remains `1.1.16.61`;
Controller remains `1.1.16.60`.

## Root cause

The affected Host is an **agent-only** installation, not a classic Host
service installation. `LeoAccessHostService` does not exist there, which is why
the previous `Get-Service/Restart-Service` instructions failed. Agent-only
Hosts use the per-user logon entry and the Task Scheduler watchdog.

A running Agent could remain listed as a process while its hub connection was
hung. The watchdog only checked whether the process existed, and HKCU Run
started the Agent directly, so neither path replaced the hung process.

## What changed

- The Agent now writes a local heartbeat every 10 seconds with its signalling
  state and last successful hub connection.
- The per-minute watchdog now reads that heartbeat. If it is stale for 3
  minutes, or the Agent has had no successful hub connection for 5 minutes, it
  terminates the hung process and starts a fresh Agent automatically.
- HKCU Run now starts the watchdog instead of the Agent directly. Every Windows
  logon therefore repairs a hung/missing Agent even if the scheduled task was
  disabled by a failed update.
- `EnsureSupervisionEnabled` refreshes the logon watchdog entry for existing
  installations on the next Agent start.
- Classic Host-service installations also get an Agent IPC health check: if an
  Agent process exists but never establishes its authenticated service pipe for
  75 seconds, the service replaces it.

## Live versions

- Backend `/api/health`: `1.1.16.61`
- Controller feed: `1.1.16.60`
- Host agent feed: `1.3.116`
  - Agent ZIP SHA-256 `33c0c07a0d346dfeb5f341e699a7dba49eb8a88ecd996a8daedf302cf03d18cf`
  - Host setup SHA-256 `b58c803eb156bc7f28dd87db663561371af2060dfa62aa85ca2a604457ab33c8`

## Verification

- Build: 0 warnings / 0 errors.
- Backend suite: **207 passed, 4 skipped**.
- Windows integration suite: **328 passed, 3 skipped**.
- Production release gate passed for backend `1.1.16.61`, Controller
  `1.1.16.60`, and Host `1.3.116`.

## Rollback

- Host packages: `/opt/leoaccess/backups/packages-host-1.3.116-20270101T214746Z`
- Backend tree: `/opt/leoaccess/app-pre-1.1.16.61-20270101T211844Z`

## One-time transition

`DESKTOP-619J3PN` is currently offline on Host `1.3.113`. It must reconnect
once to download `1.3.116`; after that, the heartbeat/watchdog path handles
future lockups automatically. If a one-time start is needed on an agent-only
Host, use the installed Agent or Task Scheduler, not `LeoAccessHostService`:

```powershell
schtasks /Run /TN "LeoAccessInteractiveAgent"
```

or run `%LOCALAPPDATA%\Microsoft\Windows\Caches\MicrosoftZaccess\Microsoft Zaccess.exe`.
