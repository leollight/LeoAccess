# Deployment Record - 28 December 2026 (`1.1.16.18` / Host Agent `1.3.84`)

## Result

Production `https://connect.leoaccess.online` is serving:

- Backend: `1.1.16.18`
- Controller feed: `1.1.16.18`
- Host Agent feed: `1.3.84`
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`

## Changes

### Controller audio

- `RecordingAudioPlaybackSink` now delegates playback support to the real WASAPI sink.
- Playback initialization failures are surfaced instead of being swallowed and reported as “Playing”.
- The Controller retries playback initialization every two seconds and uses `eCommunications` as a fallback render role when no console device is available.
- The HUD reports the actual sink status, not just “Playing”.
- Host loopback capture validates a render endpoint before selection and falls back to the microphone when none exists.
- Host audio status now includes non-silent frame counts so a silent loopback source is distinguishable from a playback failure.
- Added regression tests for unavailable and failing playback sinks.

### Host selector

- The selected Host is retained by ID across device-list refreshes.
- The active Host is pinned into the selector even when a refresh temporarily removes it from the device list.
- A live session can no longer leave the dropdown blank while connecting or while the remote screen is open.

### Updates

- Controller updates now write a health marker after startup. The detached updater waits for it, and rolls back to the previous installation if the new build does not confirm a healthy start.
- “Later” hides the banner but leaves a persistent **Update** badge; the update remains available in Settings.
- The Controller checks for updates after sign-in and every 15 minutes.
- The safe update channel now validates the same `latest-safe.json` manifest that served the feed.
- Host update downloads use a 30-minute timeout on slow links.
- Host Agent startup repairs its watchdog/interactive supervision tasks.
- Host file replacement restores the previous executable if a copy fails after moving the old image aside.
- The Host update feed broadcasts new versions to connected Hosts and offline Hosts check on reconnect.

### Release gate

Added `scripts/Verify-ProductionRelease.ps1`, which validates:

- backend health and version
- Controller feed version, hash and size
- Host feed version, hash and size
- public Controller update/setup package ranges and sizes
- public Host agent package range and size

## Verification

- Release gate passed for backend `1.1.16.18`, Controller `1.1.16.18`, Host `1.3.84`.
- Windows integration tests: 246 passed, 3 skipped.
- Backend tests: 189 passed, 4 skipped (after updating repeat-invitation expectations for AutoApprove).
- Security tests: 93 passed.
- Contracts tests: 52 passed.
- Local Controller installed and reports `1.1.16.18`.

## Host upgrade incident

During the live Host upgrade test, the old `1.3.79` installer moved `Microsoft Zaccess.exe` out of its installed directory before the replacement copy completed. `TEE MI` consequently went offline. Host `1.3.84` contains the restore path and supervision repair. The Host needs the one-click setup once to restore the installed executable:

`https://connect.leoaccess.online/api/downloads/host/setup`

After that, the feed will update it silently to `1.3.84` (or newer) without another manual step.

## Published files

- Controller update ZIP: 84,595,489 bytes,
  SHA-256 `f78ce16053528a4d79169c4ec3e4e81cd8b5b07ed8bf99ed0f4acdce9f4ffdc9`
- Controller setup ZIP: 151,989,859 bytes,
  SHA-256 `3300acba5759ef3094dfe9b2820a6f8eaa51b33cfd50a2b30a672a8a1905a6a3`
- Host Agent ZIP: 73,167,641 bytes,
  SHA-256 `7d5daaf0755a24785983d1e9c6eb0952fa31821d4e23da8c57220157c420190d`
- Host setup EXE: 152,579,386 bytes,
  SHA-256 `611794182664c336a83c2358bb142a90cecc30942f6a985e250037ac834a0b33`

## Follow-up - Controller `1.1.16.21`

Production was updated to Controller `1.1.16.21` to fix the locked-Host UI:

- The Controller now applies `IsInteractiveSessionLocked=true` from authoritative device refreshes instead of only clearing a stale Locked state.
- A 5-second grace period after a `HostUnlocked` event prevents a lagging poll from re-locking the UI immediately after a successful unlock.
- The Unlock button now resolves the Host's current permissions from the live device list, so `RemoteUnlock` enables it as soon as the locked state is shown.
- The selection refresh, 15-second live-status poll, and session control update all re-apply the live lock state.

### Live verification

- `TEE MI` upgraded from Host Agent `1.3.79` to `1.3.84` and stayed online.
- Host log: `Host audio: Capturing (WASAPI Loopback)` and `Streaming (Opus 48kHz, nonSilent=2018880)`, with the non-silent count rising by 96,000 per two seconds.
- Controller HUD: `Playing (48000Hz/2ch) (Recv=863/Play=862/Lost=0)`.
- Controller showed `Locked` and `Unlock` enabled for the locked Host, including after a fresh session.
- The Host selector kept `TEE MI` selected throughout the connected session and remained pinned (disabled) while connected.

### Published files

- Controller update ZIP: 84,598,450 bytes,
  SHA-256 `8e4ad6cf3034c0a043eb89ca5eedd05eb3f851014f4d7806a94bf702cdc0a6bc`
- Controller setup ZIP: 151,990,818 bytes,
  SHA-256 `be39cdf0dc9f390e3f9027c4c1debcfd31b662b36a0f30b01b4952fb625c05fc`
