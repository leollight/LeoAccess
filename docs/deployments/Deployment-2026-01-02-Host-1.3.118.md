# Deployment 2026-01-02 - Host 1.3.118 WSH/UIPI hotfix

Host-only hotfix for the elevated Windows Script Host popup and the UIPI
keyboard/mouse lockup. Backend remains `1.1.16.62`; Controller remains
`1.1.16.60`.

## Live versions

- Backend `/api/health`: `1.1.16.62` (unchanged)
- Controller feed: `1.1.16.60` (unchanged)
- Host agent feed: `1.3.118`
  - Agent ZIP SHA-256 `326faf80e3d7ae2290bcbaddb7cd43955c9a2ce6ec211f80ec08710e8ff5de22`
  - Host setup SHA-256 `334eec8c9c79a13afb58df89d46d30243158883eaa1b29f7883c3a2792e38803`
  - Minimum compatible Controller: `1.1.16.40`

## What changed

- Removed every `wscript.exe`/temporary `.vbs` elevated one-shot. Secure-desktop
  refresh, helper install, service install, and firewall provisioning now run as
  console-free Agent CLI subcommands.
- Agent startup/self-repair removes leftover `leoaccess-*.vbs` files and only the
  legacy task registrations whose XML still points at `wscript.exe`/`.vbs`.
- `Win32SendInputExecutor` now raises a typed `Win32InputException` with the
  Win32 error.
- On `ERROR_ACCESS_DENIED (5)` from `SendInput` on the normal Default desktop,
  the Agent starts a SYSTEM input pump on the Default desktop and replays the
  blocked event. The pump remains primary for a short window, then normal
  SendInput is probed again.
- Input pumps now use distinct per-desktop pipe names so Winlogon and Default
  pumps cannot cross-bind.

## Verification

- Local build: 0 warnings / 0 errors.
- Contracts: **63 passed**.
- Security: **97 passed**.
- Backend: **207 passed, 4 skipped**.
- Windows integration: **341 passed, 3 skipped**.
- Post-deploy health, Host agent manifest, Host package manifest, and setup
  hashes verified.

## Rollback

- Host packages: `/opt/leoaccess/backups/packages-host-1.3.118-20270102T044911Z`

## Notes

- Existing Hosts on `1.3.113`/`1.3.116` still use the old updater for their
  first hop to `1.3.118`; a Host whose legacy updater is stuck needs one final
  manual start, re-invite, or installer run. After `1.3.118` is installed, the
  new CLI tasks and cleanup prevent the popup and UIPI lockup from recurring.
- Live `HostUpdateAvailable` and repair notifications for `1.3.118` were sent.
  `DESKTOP-619J3PN` was Online on `1.3.113`; `BROWNSKNDAMMY` was Offline on
  `1.3.116` at deployment time.
