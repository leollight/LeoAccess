# Two-Computer Acceptance Checklist — 20 December 2026

**Target build:** Controller/backend `1.1.10.0`, Host Agent `1.3.33` (unsigned development build).
**Scope:** two real Windows computers, real network paths, TURN relay and LAN-relayed Wake-on-LAN. 2FA/MFA is explicitly out of scope.

## 1. Prerequisites

- [ ] Two Windows 10/11 x64 machines, fully patched, with local administrator access.
- [ ] Machine A: Controller installed from `ControllerSetup.zip` and launched.
- [ ] Machine B: Host installed from the invitation/setup package and approved.
- [ ] A third Host (or a second NIC/PC) on the **same NAT as the sleeping target** for the Wake-on-LAN relay test.
- [ ] Test administrator account and two ordinary accounts (owner and outsider).
- [ ] A reachable Coturn relay; note whether the session selected host, srflx or relay candidates.
- [ ] Layer-2 network access to switch Machine B between Wi-Fi and Ethernet, or to disconnect/reconnect it.
- [ ] A way to put the WOL target into S5/soft-off while the LAN relay Host stays online.
- [ ] Screen recorder or timestamped screenshots for failures; record build versions, session IDs and selected candidate pair.
- [ ] Release rollback package available locally.

**Evidence format:** for every case record `build`, `machine`, `timestamp UTC`, `session ID`, `candidate pair`, result and a screenshot/log path.

## 2. Installation and identity

| ID | Test | Steps | Pass criteria |
|---|---|---|---|
| A1 | Controller install | Install `1.1.10.0` on Machine A | Installer completes; app launches; version shows `1.1.10.0` |
| A2 | Host install | Install Agent `1.3.33` on Machine B via invitation | Host registers, appears pending/approved; Agent version `1.3.33` |
| A3 | Owner approval | Approve the Host as its owner | Host becomes available; outsider cannot approve it |
| A4 | Reconnect | Restart the Host Agent/service | Host reconnects without re-enrolment; Controller sees it online |
| A5 | Controller restart | Close and reopen the Controller | Remembered session/device list is intact; no duplicate Host |

## 3. Session reliability

| ID | Test | Steps | Pass criteria |
|---|---|---|---|
| B1 | Basic connect | Controller connects to Host | Session reaches Connected; screen visible |
| B2 | Screen quality | Move windows, scroll, play video for 2 minutes | Continuous frames; no black screen; no decoded=0 stall |
| B3 | Input | Type in Notepad, drag-select, right-click, scroll, shortcuts | Exact text/selection; no stuck modifiers or buttons |
| B4 | Emergency release | Enable Exclusive; press Alt+X and Ctrl+Alt+Shift+Esc | Local input returns immediately; Host unhooks; no stuck keys/buttons |
| B5 | Shared/Exclusive switch | Switch Shared → Exclusive → Shared | Host acknowledges each transition; input policy follows |
| B6 | Privacy screen | Enable/disable Privacy Screen | Overlay appears/disappears; remote input remains usable |
| B7 | Clipboard | Copy/paste text both directions | Content matches; no duplicate/missing paste |
| B8 | Long session | 20 minutes connected and active | No stale-session cleanup disconnect; quality stable |
| B9 | Controller crash | Kill Controller process while connected | Host restores local input and cleans the session within the grace period |
| B10 | Host reboot | Reboot Host during/after a session | Host reconnects; fresh session succeeds |

## 4. Media

| ID | Test | Steps | Pass criteria |
|---|---|---|---|
| C1 | Host audio | Play audio on Host; enable audio | Audio heard on Controller |
| C2 | Microphone | Enable microphone; speak on Controller | Audio reaches Host; disable stops it |
| C3 | Camera | Open camera, start/stop stream | Live image; clean stop; no camera left open |
| C4 | Audio/camera teardown | Disconnect during audio/camera | No residual capture, mic or camera indicator |
| C5 | Relay path | Force TURN-only/relay path | Screen/audio/input work; candidate pair reports relay |
| C6 | ICE restart | Change Machine B network while connected | Session recovers; video/audio/input resume without manual reconnect |

## 5. Wake-on-LAN relay

| ID | Test | Steps | Pass criteria |
|---|---|---|---|
| D1 | Relay discovery | Target and relay Host online behind the same public IP | Backend reports at least one LAN relay for the target |
| D2 | S5 wake | Put target into S5; call Wake from Controller | Relay Host emits the magic packet; target powers on; relay result reports packets sent |
| D3 | No relay fallback | Use a target with no same-NAT relay | Backend returns a clear no-relay/blocked result, not a false success |
| D4 | Wrong LAN | Relay Host on a different public IP | It is not selected for the target |
| D5 | Post-wake | After wake, connect to the target | Host Agent starts and session connects |

## 6. Updates and rollback

| ID | Test | Steps | Pass criteria |
|---|---|---|---|
| E1 | Controller update | Serve/install `1.1.10.0` over an older Controller | Update installs, restarts, version correct |
| E2 | Host update | Serve Agent `1.3.33` to an older Host | Agent updates, reconnects, version correct |
| E3 | Failed update | Interrupt/deny an update or make the new package invalid | Old version remains runnable; no half-installed app |
| E4 | Rollback | Reinstall the recorded previous package | Previous version starts and connects |
| E5 | Feed integrity | Compare `/api/updates/latest` and `latest-safe.json` | Same version, SHA-256 and byte counts as the staged ZIPs |

## 7. Security boundary spot checks

- [ ] Ordinary user cannot see another owner's Host in the Computers list.
- [ ] Ordinary user cannot approve, rename, revoke, wake or download camera/keylog data for another owner's Host.
- [ ] Ordinary user cannot download another user's invitation document.
- [ ] Ordinary user cannot open `/api/users`, `/api/audit` or administrative settings.
- [ ] `/open/account` response includes the nonce CSP and security headers (browser dev tools).
- [ ] Expired/revoked Device JWT is rejected after reconnect.
- [ ] Emergency release works with the Controller elevated and unelevated.

## 8. Cleanup and sign-off

- [ ] Disconnect all sessions; confirm no Host Agent media/camera/mic process remains.
- [ ] Remove test devices/invitations or document why they remain.
- [ ] Confirm no production feed/package was changed by the test.
- [ ] Attach evidence bundle to the acceptance record.

| Role | Name | Result | Date |
|---|---|---|---|
| Test operator | | Pass / Fail | |
| Reviewer | | Pass / Fail | |
| Release owner | | Approved / Rejected | |

**Blocking failures:** any crash, stuck input, failure to recover after a network change, false WOL success, update that leaves the app unlaunchable, or a cross-owner authorization bypass.
