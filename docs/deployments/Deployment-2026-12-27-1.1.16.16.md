# Deployment Record - 27 December 2026 (`1.1.16.16` / Host Agent `1.3.79`)

## Result

Production `https://connect.leoaccess.online` is serving:

- Backend: `1.1.16.16`
- Controller feed: `1.1.16.16`
- Host Agent feed: `1.3.79`
- Host installer package: `1.1.16.12`
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`

## Changes

### Per-Host cycles for reused documents

- Reused DOCM invitations already persist one `invitation_host_cycles` row per Host.
- The Controller now refreshes the authoritative invitation summary whenever a live
  invitation notification omits the cycle list. A new Host therefore appears under the
  same document with its own Installation Started, consent, enrolment, approval and last
  active timestamps instead of showing only the original Host.
- The refresh is per-invitation and deduplicated.

### Bidirectional clipboard sync

- Added session-scoped clipboard forwarding through the signalling hub:
  `ForwardClipboardText` / `ReceiveClipboardText`.
- Both Host and Controller sync real Windows text clipboard changes while an authorised
  session is active and `ClipboardAccess` is granted.
- Text copied anywhere on the Host can be pasted anywhere on the Controller PC, and vice
  versa, including outside the Leo Access window.
- Loop prevention compares the last local/remote text; text is capped at 262,144 characters.
- Clipboard sync stops when the session ends, is revoked or the connection closes.

### Host startup

- Host `1.3.79` carries the `--bundle-warmup` installer/updater fix and the 16/24/32-bit
  WASAPI audio handling from `1.3.78`.

## Published files

- Controller update ZIP: 84,593,933 bytes,
  SHA-256 `16e46c5aa0fb1bab02fd77f46647b50d0291c5e21f97d8217b79ddcfd45f133c`
- Controller setup ZIP: 151,986,237 bytes,
  SHA-256 `d21fda72e8aee1fcbfd391cf48fb22a1cbc8d92b1f56f6abf43651915f0c3f43`
- Controller setup EXE: 73,752,409 bytes,
  SHA-256 `17f8ed12b472782c9394b646f379603fa7cc611bc498a2e00cb65c02876a44a5`
- Host Agent ZIP: 73,165,850 bytes,
  SHA-256 `e418860a10b4f1f9dd93138a06b578f2e6ead602a2c5abb3733eac956c24b9df`
- Default direct Host setup (`/api/downloads/host/setup`): `Microsoft zacess.exe`,
  110,972,507 bytes,
  SHA-256 `ce5831583cc68974b732006a344cf391a34c1847bdad44ce6428e7d683c6046f`
- Standalone machine-wide Host setup: 152,577,600 bytes,
  SHA-256 `5094edfa373cdb46b459c6f68b1a41a2e589b47016816e3acda148b729e0a287`

## Verification

- Controller `1.1.16.16` built and installed locally.
- Windows clipboard round-trip test passed with Unicode text.
- Live clipboard test passed in both directions on `TEE MI`/Controller:
  - Host copied `HOST-CLIP-*`; Controller clipboard received it.
  - Controller copied `CTRL-CLIP-*`; Host clipboard received it.
- Backend `1.1.16.16` is healthy after binary deployment.
- Host Agent `1.3.79` installed on `TEE MI` and reported online.
- Host audio diagnostics reached `Streaming (Opus 48kHz)` in the live session.
- Per-host cycle tests: 3/3.
- Website branding remains the legacy L/lion set; LA strings are absent from website
  source and production `wwwroot`.

## Host note

`TEE MI` was repaired to `1.3.79` through the Host setup path. ApplicationLaunch was
temporarily granted to run the remote installer and then removed; ClipboardAccess remains
granted for the new sync feature.
