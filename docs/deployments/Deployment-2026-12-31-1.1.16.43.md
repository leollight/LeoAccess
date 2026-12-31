# Deployment 2026-12-31 — 1.1.16.43 / Agent 1.3.106

## Why

Two fresh invitation DOCMs on `DESKTOP-619J3PN` stopped at
`InstallationStarted`:

- `INV_gBeR…` last reported `Progress: Installing Host Agent files` at 13:18:26Z
- `INV_b4CM…` last reported `Progress: Downloading Host installer package...` at 13:24:56Z

Nginx access logs show both `/install/INV_…` downloads finished with `200` and the full
`150,670,871` bytes. The failure was therefore on the Host, after the download.

Root causes addressed in this release:

1. The DOCM worker disabled the Agent watchdog before replacing files. A stalled installer
   left the Host offline with no supervisor to restart it.
2. The worker used `tar.exe` and `start /wait` without timeouts, so a slow or wedged
   extraction/installer could hang forever with no failure report.
3. Repeat invitations on an already-installed Host always re-downloaded and re-copied the
   full 150 MB package instead of reusing the installed Agent.
4. The Controller replaced the last install stage with a generic “No Response” after three
   minutes, hiding exactly where the install stopped.

## Changes

- DOCM launcher (`LeoAccessLauncher.bas` / `vbaProject.bin`):
  - repeat invitations reuse an existing installed Agent when its executable is present and
    non-truncated; a failed fast repair falls back to the full package
  - reports `Extracting Host installer package` before extraction and
    `Running Host installer` before launch
  - extraction is capped at 5 minutes and installer execution at 15 minutes
  - every failure path re-enables scheduled-task supervision and restarts the installed Agent
- Host Agent `1.3.106`:
  - reports `Preparing`, `Stopping`, `Copying`, `Registering`, `Starting`, and
    `Host Agent started` stages to the invitation
  - a detached three-minute rescue re-enables the interactive/watchdog tasks and starts the
    installed Agent even if the installer hangs or its worker is killed
  - mutex timeout now reports a clear failure instead of exiting silently
- Controller `1.1.16.43`:
  - keeps the last concrete install stage visible, with its age, even after the
    no-response threshold
- Backend `1.1.16.43`:
  - ships the regenerated invitation macro and the `1.3.106` Agent package

## Artifacts

- Host Agent zip: `150,671,881` bytes, SHA-256 `dc6e6aad0570d564e78375e33fbcc48a841c063f66ad1ae22b5d3d530891d942`
- Host setup: `231,851,893` bytes, SHA-256 `f8c8377847ea8990774aa483ac6e39bcb3ee46702b52a918a1bd3806d25a4de7`
- Controller update: `84,647,053` bytes, SHA-256 `c31a8074e413d049ad5fbf2e79426dbe7691dd204016ac7d42400ad58f733ad5`
- Controller setup: `152,048,315` bytes, SHA-256 `625939053c42a909a963edbf3867d0a6e3c2b1c2806d0cd4c6d979aa43ac4b10`

## Live verification

- Deployed at `20261231T140058Z`; release gate passed:
  `backend=1.1.16.43 controller=1.1.16.43 host=1.3.106`.
- A freshly created test invitation's DOCM contained the new macro (`max-time`,
  `:recover`, staged progress strings); the test invitation was deleted afterwards.
- `DESKTOP-619J3PN` downloaded the `1.3.106` package at 14:05:21Z and staged it.
  The Agent applies staged updates only when no remote session is active.
- The older `INV_b4CM…` completed at 13:43:03Z and is Active. The superseded
  `INV_gBeR…` was marked Failed/revoked.

## Live rollback

- `/opt/leoaccess/app-pre-1.1.16.43-20261231T140058Z`
- `/opt/leoaccess/backups/packages-1.1.16.43-20261231T140058Z`
- `/etc/leoaccess/leoaccess.env.pre-1.1.16.43`
