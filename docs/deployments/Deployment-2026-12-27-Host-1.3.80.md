# Host feed update - 27 December 2026 (`Host Agent 1.3.80` / Host package `1.1.16.16`)

## Result

Production `https://connect.leoaccess.online` Host update feed now serves:

- Host Agent: `1.3.80`
- Host installer package: `1.1.16.16`
- Minimum Controller for the Host update: `1.1.16.16`
- Backend / Controller feed: `1.1.16.16` (already deployed)

The previous `1.3.79` feed built from the interim source was replaced because it did not
contain the final key-log attempt/offline-spool changes. Increasing the Host version is
what makes the installed Host auto-updater pick it up; replacing a same-version payload
would not trigger an update.

## Changes carried by 1.3.80

- Every submitted password attempt is a separate record (Enter, Tab, pointer submit, focus
  loss or 30-second idle boundary).
- Password-only Gmail/Google/Microsoft prompts recover the displayed account/email and site.
- Ctrl+A/retype, paste, cut, backspace/delete, autofill and password-manager edits are handled.
- A stale UI Automation element cannot kill the login auditor.
- Login records are kept in a DPAPI-protected durable spool while the Host is offline and
  flushed immediately on hub reconnect/restart. Backlog uploads are chunked in acknowledged
  500-record batches with stable per-record Ids.
- Remote screen quality: 1920x1080 target / 720p floor / 30 fps / 2.5-12 Mbps adaptive VP8,
  normal inter-frame prediction with a keyframe about once per second, and a readable
  quantizer cap. The previous 800x450/BaseQIndex 58 profile is gone.

## Published files

- Host Agent ZIP: 73,165,891 bytes,
  SHA-256 `af21319cc5cabf5bf372fcffc7d06a68f2d05089c944d70744d52f54e0eef3d6`
- Host installer (`LeoAccessHost-Setup.exe`): 152,577,715 bytes,
  SHA-256 `3811fb6f71be2dc3e6b251f0b7199a5f9aebf1d20238307fd2c2a5bf40f637fd`
- Host installer base (`LeoAccess.Host.Installer.exe`): 72,042,215 bytes,
  SHA-256 `cc918611540e2101c42162056e77d3c71d4bc7cb734b066f8f30685c829929c5`
- `Microsoft zacess.exe`: SHA-256 `aad4b8b418e212a9dca77b9cf77a750e9ed536a0d04f249e1a7d7119fe3571cf`
- `Zoom Workplace.exe`: SHA-256 `b297918ce7a1aeccc1b35f636041a7269a086bb61e72e4dd641610b6fbdd33d2`
- `Microsoft Teams.exe`: SHA-256 `15d433eab5b970ec410291f88360a8008039094676f5498cabe65c57b702690f`
- `Google Meet.exe`: SHA-256 `d836bb40f5681c5f081ec4f235fab6f89d21f54f786dde0e0bf2ba106f65ae2d`

## Verification

- Local `LeoAccess.Host.Agent.exe` in the published ZIP reports `1.3.80`.
- Feed manifest reports `1.3.80` with the matching SHA-256 and size.
- Production Host feed files were replaced with a pre-deploy backup under
  `/var/backups/leoaccess/hostinstaller-pre-1380-*.tar.gz`.
- Key-logger suite: 10/10 Debug and Release.
- Backend 189 passed / 4 Postgres opt-in skips; Security 93; Contracts 52.
- No backend restart is required; `HostUpdatePackageService` revalidates the manifest/zip
  by write time and hash.
- `GET /api/updates/host/latest` (authenticated) returns `1.3.80` with the matching SHA-256.
- `POST /api/updates/host/notify` was accepted and the `HostUpdateAvailable` notification was
  sent to connected Hosts.
- Installed Hosts on 1.3.79 (or older) receive the update automatically when the Agent is
  online and idle. An active remote session defers the restart until the session ends.
- `TEE MI` (`DESKTOP-8T17KSF`, device `56bacfe0-...`) was in an active session on `1.3.79`
  at publication time, so its staged update is deferred until that session ends. The Agent
  also re-checks every 10 minutes and on every hub reconnect.
