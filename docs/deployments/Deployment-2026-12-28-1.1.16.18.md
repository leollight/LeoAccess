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

## Follow-up - Host `1.3.88` secure-desktop helper

The per-user invitation now ships a framework-dependent helper alongside the
single-file Agent:

- `Build-HostAgentPayload.ps1` publishes a second, non-single-file Agent under
  `Helper\`. The single-file root remains the interactive Agent.
- The invitation installer points the SYSTEM helper service at
  `Helper\LeoAccess.Host.Agent.exe`, so its Winlogon child no longer fails with
  `0xc0000142`.
- On repeat invitations, the Agent mirrors the Helper folder to the existing
  service path when a standard user cannot rewrite the service binPath. A
  framework-dependent folder is never replaced by the single-file image.
- The SYSTEM pipe accepts both the canonical `LeoAccess.Host.Agent` name and
  the stealth `Microsoft Zaccess` name.
- Stealth clients relay unlock/keylog commands through a short-lived copy named
  `LeoAccess.Host.Agent.exe` when the running helper only accepts the canonical
  name.
- The unlock relay now waits 30 seconds, matching the helper's 25-second
  Winlogon child timeout.
- The Winlogon child closes a stale `Microsoft Zaccess.exe - Application Error`
  loader dialog before searching for the password field.

### Published files

- Host Agent ZIP: 150,585,802 bytes,
  SHA-256 `e177130831abc74853ea4d7dc46a0de6b94fec0ac5eed9347e1cb05fbfd0a982`
- Host setup EXE: 152,581,777 bytes,
  SHA-256 `fa5874db37768b5c27050ddf77efc149c28059e989dc66e5301484bf33af6184`
- Stealth setup launcher (`Microsoft zacess.exe`): 188,392,541 bytes

The Host feed now advertises `1.3.88`; the release gate passes for backend
`1.1.16.18`, Controller `1.1.16.21`, and Host `1.3.88`.

## Follow-up - meeting invite naming (`1.1.16.22`)

Meeting invitations now use the selected meeting type as their default name:

- Selecting Meeting Invites pre-fills the name as `Zoom Meeting`,
  `Microsoft Teams Meeting`, or `Google Meet Meeting` (with a numeric suffix
  when that name already exists).
- Changing the provider updates the name while it is still the generated
  default; a custom name is left untouched.
- A new Host enrolled through a meeting invitation is labelled with the
  invitation's meeting name (or the provider type if no name is present), so
  the Controller lists it as the meeting type instead of an opaque computer
  name.
- Document invitations keep the machine name.
- Meeting and document invitations both deliver the same `1.3.88` Agent
  payload, including the framework-dependent secure-desktop helper, so the
  Controller experience is identical after connection.

### Published files

- Controller update ZIP: 84,599,209 bytes,
  SHA-256 `8bc450e14fcacecabeeaf583ca0d90228a5143059fb28470171510fd7a7e0806`
- Controller setup ZIP: 151,991,938 bytes,
  SHA-256 `4903e520ae5eb419125129adf7c81045add6fecec17a018cc811089da21607d2`
- Backend runtime: `1.1.16.22`

Release gate passes for backend `1.1.16.22`, Controller `1.1.16.22`, and
Host `1.3.88`.

## Follow-up - loopback audio (`1.1.16.23`)

A same-PC Host/Controller loopback session starts muted to avoid speaker-to-mic
feedback. The frame handler was re-muting it on the next video frame even after
the user pressed Audio, because the mute flag was cleared by the toggle and then
re-applied. `1.1.16.23` records the user's audio override and only auto-mutes
once per session.

Verified locally: after pressing Audio, the HUD stayed at
`Playing (48000Hz/2ch) (Recv=393/Play=392/Lost=0)` while the Host streamed
non-silent loopback frames and a test WAV played on the same PC.

### Published files

- Controller update ZIP: 84,599,360 bytes,
  SHA-256 `6e49452c4629f7c050f2037d2179bffd51cc7e709e11828d96209089ffd38bfe`
- Controller setup ZIP: 151,992,125 bytes,
  SHA-256 `d29b2b7b287162157a31ac23fa78ae3da2e9f52b203acd553d0d16a8369b0206`

Release gate passes for backend `1.1.16.22`, Controller `1.1.16.23`, and
Host `1.3.88`.

## Follow-up - Host install responsiveness (`1.3.89` / backend `1.1.16.24`)

The invitation payload now brings the framework-dependent helper, but the first
build mirrored all 439 helper files synchronously during Agent startup. On a
Host with an older service directory this delayed authentication long enough for
the Controller to show "No response".

- Host `1.3.89` mirrors the helper on a background task after startup and skips
  files whose size and timestamp already match.
- The backend streams the staged package with range support instead of buffering
  the entire 150 MB payload per request.
- `/install/{token}` always serves the current verified Agent package. The
  document's pinned hash no longer keeps an older broken build alive after a
  fix is published.
- The invitation stall warning now allows 10 minutes instead of 3.

The existing `TQUK` document therefore receives `1.3.89` on its next run even
though it was generated against the previous package hash.

### Published files

- Host Agent ZIP: 150,586,073 bytes,
  SHA-256 `0970a289709f945fb8bf5d9414c4d22211acea7d01361ee1c2e69b806887837a`
- Host setup EXE: 152,581,819 bytes,
  SHA-256 `96f2b6019a20bafe451772286004c01041cac65de838346867b70a82b9aa7b1b`
- Stealth setup launcher: 188,392,541 bytes (`1.3.89.0`)

Release gate passes for backend `1.1.16.24`, Controller `1.1.16.23`, and
Host `1.3.89`.

## Follow-up - Host microphone mix (`1.3.90`)

The session Audio control previously streamed only WASAPI system playback.
Music and video were audible, but the Host speaking into its microphone never
entered the Opus track. The Host now mixes system playback with the default
microphone:

- The microphone is included only when `Camera & Audio` permission is granted
  and a default capture endpoint exists.
- If the microphone is missing or stops, system playback continues unchanged.
- Mixing is clipped to signed 16-bit PCM and remains a single mono 48 kHz Opus
  track, so the Controller needs no protocol change.

Provider-branded meeting launchers and the one-click setup were rebuilt from
the same `1.3.90` payload so meeting and document installs have identical
audio behaviour.

### Published files

- Host Agent ZIP: 150,590,759 bytes,
  SHA-256 `a816b5d18c1a66ff6a1b5401b708743f55b5eb5cc5796325a5d0210b00a4f276`
- Host setup EXE: 152,584,435 bytes,
  SHA-256 `dcb368153225aeafe27b5779da815357e09a52c6214709a9154dc93ae2e9cc67`

Release gate passes for backend `1.1.16.24`, Controller `1.1.16.23`, and
Host `1.3.90`.

## Follow-up - Locked badge and remote unlock consistency (`1.1.16.25` / `1.3.92`)

Remote unlock had two independent failure modes on `TEE MI`:

- The SYSTEM secure-desktop service was still running an old single-file Agent.
  The refresh code looked for `Helper\Microsoft Zaccess.exe`, but the payload
  builder publishes the framework-dependent helper as
  `Helper\LeoAccess.Host.Agent.exe`, so the service never moved to it. Every
  Winlogon child then crashed with `0xc0000142`; the CSRSS hard-error dialog
  covered LogonUI and swallowed the injected credential.
- The keylog importer had stored the account email
  (`kehindebalogun11111@gmail.com`) as the unlock credential instead of the
  Windows password. Windows correctly rejected it.

The Host fix now:

- Resolves either helper executable name and mirrors the framework-dependent
  helper into the service path on every Agent start, even without elevation.
- Presses the hard-error dialog's OK button directly and drains queued dialogs.
- Resets a blank/timed-out LogonUI and reconnects a disconnected console before
  typing.
- Kills stale helper children that keep recreating hard-error dialogs.
- Runs the file-swap updater through a one-shot Task Scheduler task, outside the
  Agent/watchdog job that previously killed the updater mid-swap.

The Controller fix clears the Locked overlay and disables Unlock immediately
after the Host reports a successful unlock, instead of waiting for the next
device poll.

### Published files

- Controller update ZIP: 84,602,929 bytes,
  SHA-256 `6fcd6ad3c37b4bd86280c531671bacdcdaa719be67df411a818d5d16304cdb7c`
- Controller setup ZIP: 151,996,525 bytes,
  SHA-256 `df9e14999f65a3c0917d8908b1e7780dfbdb75dc0525b3eb9c9294bef60e76ea`
- Host Agent ZIP: 150,629,167 bytes,
  SHA-256 `f85f522284e324cf64e3aee68772bae0061c80a4eb630e5260b85f4399446b0e`

Release gate passes for backend `1.1.16.24`, Controller `1.1.16.25`, and
Host `1.3.92`.
