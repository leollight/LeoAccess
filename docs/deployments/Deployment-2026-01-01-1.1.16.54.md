# Deployment 2026-01-01 â€” 1.1.16.54 / Host 1.3.111

Permanent input, policy, and navigation reliability release. Landing page and
web dashboard are unchanged.

## Controller

- Remote Screen navigation happens immediately on every Connect entry point,
  before session creation and WebRTC startup.
- Reconnecting the already-active Host returns to the live Remote Screen.
- Header **Open Server** preserves the Server subpage and works from any section.
- Stale control-stop completions cannot publish `controlActive:false` over a
  newer control start.
- Control heartbeat moved off the WPF dispatcher to a background periodic loop;
  three failures with a connected hub are required before stopping control.
- SignalR reconnect now retries session-channel join, emits
  `SessionChannelRejoined`, and resynchronises the Host control policy.
- Discrete input uses acknowledged `InvokeAsync` calls and rejoins/retries once
  on a `not joined` rejection.
- Window activation and deliberate keypresses clear transient auto-input blocks.
- Privacy/Exclusive transitions carry monotonic `PolicySequence`; stale
  acknowledgements cannot overwrite an in-flight transition.
- Privacy OFF from Exclusive preserves Exclusive control and input.
- Closed `ControlModeComboBox` no longer steals keyboard focus.
- Pointer leave no longer cancels explicit Privacy/Mode transitions.

## Host

- Accepts and echoes `PolicySequence`; stale policy packets are ignored.
- Always disables Privacy when Exclusive is released or unavailable.
- Publishes authoritative Shared/no-control state after signalling reconnect.
- Subscribes to `HostInputController.LeaseExpired`.
- `SPI_SETCURSORS` no longer blocks on synchronous broadcast; redundant cursor
  teardown removed.

## Updater and permanent recovery

- Includes the 1.3.109 recovery hotfix: bounded warm-up, verified Agent start,
  five-minute recovery task, retained backup, and watchdog re-enable.
- Host setup manifest excludes PDBs consistently with the setup payload.
- A permanent per-user LeoAccess Host Recovery Watchdog task now runs every minute, independent of the Agent/updater, and restores the last good binary if an update stalls.

## Verification

- Build: 0 warnings / 0 errors.
- Full Windows integration suite: **278 passed, 3 skipped** (parallel suite); serialized suite verification pending.
- Backend suite: **200 passed, 4 skipped**.
- Targeted Stage3 policy/navigation tests: **20 passed**.
- Host updater tests: **12 passed**.

## Rollback

- `/opt/leoaccess/app-pre-1.1.16.54-<stamp>`
- `/opt/leoaccess/backups/packages-1.1.16.54-<stamp>`
- `/etc/leoaccess/leoaccess.env.pre-1.1.16.54`

