# LEO ACCESS — Review Fixes (2025-12-05)

This release closes the findings from the full code review. All changes are in git history
(stages 5f, 4f, 4g, 4h, 4i, 6b).

## Controller now actually exposes the stealth capabilities

| Finding | Fix |
|---|---|
| Camera Photo only downloaded the last image | Requests a fresh snapshot over the hub, polls the device camera timestamp, then downloads/opens it |
| Camera video had no UI | "Camera Video…" prompts for 3–60 s, records via the hub, downloads the MP4 with a 10-minute media client |
| Unlock had no UI | "Set Unlock PW…" + "Unlock PC" with a password dialog, confirmation when the host is not Locked |
| Launch app had no UI | "Run App…" dialog wired to `LaunchApplicationOnHost` |
| Activity was collected but hidden | Activity column + details line; non-admin Controllers poll presence every 15 s |

All sensitive commands prompt for step-up re-authentication (server-enforced).

## Backend/runtime bugs

- **Camera blobs moved out of `devices`** into `device_camera_media`; device lists and
  30-second heartbeats no longer read multi-megabyte payloads.
- **Refresh-token race fixed** in `SessionClient` (token re-read inside the lock; no reuse-detection sign-out).
- **Keylog batches survive upload failures** (bounded requeue + token refresh before upload).
- **Keyboard layout** is taken from the foreground window; window titles cached.
- **Camera snapshot/clip share one lock** (no "device in use" races).
- **Installer/uninstall lifecycle**: stops the running agent, retries locked copies, notifies
  the server via `/api/devices/{id}/unregister`, retries deletion; re-install on the same PC
  reuses the device row.
- **Revoked devices stop retrying** instead of looping forever.
- **Keystroke retention** (default 30 days) and a cascading device FK.
- **Login timing** equalized for unknown accounts; logout revocation TTL matches token lifetime.

## Security

- **Agent package integrity**: build emits `host-agent-manifest.json`; the invitation document
  embeds the SHA-256; DOCM macro and DOCX launcher verify it before extracting;
  `/install/{token}` refuses mismatched staged zips.
- **Step-up is now server-enforced** (`step_up_grants` table): device revoke/suspend, user
  role/status/quota/credits, credit codes, activation keys, and the hub camera/unlock/launch
  commands all require a valid 5-minute grant (`X-Step-Up-Token` / hub token).
- **At-rest encryption** for keystrokes and camera media via the ASP.NET Data Protection key
  ring (`DataProtection:KeysPath`), with legacy plaintext pass-through.
- **Security headers** (nosniff, frame deny, referrer policy, CSP, HSTS outside Development).
- Macro runs **inline** (no temp `.ps1` artifact); unlock double-clicks are debounced.
- Fixed sticky-key edge case when left/right modifiers share a virtual-key code.
- Multi-monitor enumeration cached per session instead of per mouse event.

## Delivery

- Web dashboard rebuilt from the rebranded React sources (LEO ACCESS, no stale Leo Connect
  bundle) and **served by the backend** (`UseStaticFiles` + SPA fallback).
- Agent now offers a **WASAPI loopback audio track** when AudioAccess is granted (the stealth
  agent previously had no audio; only the legacy service did).

## Verification

- `dotnet build LeoAccess.sln -c Release` → 0 errors.
- Backend tests: 82 passed / 2 skipped (includes new step-up and at-rest tests).
- Security/Contracts/Windows integration suites re-run green.

## Residual risks

- Camera LED, DOCM macro consent, secure-desktop keylog blindness, post-reboot unlock limits,
  WOL routing, single-backend-instance assumptions, and Defender/EDR behaviour are documented
  in `LEO-ACCESS-Deployment.md` §8.
- The data-protection key ring is now part of backup/restore: losing it makes old keylogs and
  camera media unreadable (new writes use the new key).
- Real-world detection is dominated by unsigned binaries; sign before wide distribution.
