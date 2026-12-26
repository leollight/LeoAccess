# Deployment Record - 26 December 2026 (`1.1.16.9` / Host Agent `1.3.69`)

## Result

Production `https://connect.leoaccess.online` is serving the `1.1.16.9` Controller feed, the `1.3.69` Host Agent feed and the refreshed Host installer package:

- Backend binary: `1.1.16.6` (no backend code change in this batch)
- Controller feed: `1.1.16.9`
- Host Agent feed: `1.3.69`
- Host installer package: `1.1.16.9`
- Database schema: unchanged; no EF migration
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `turnConfigured=true`
- ICE policy: `relayOnly=true`, `iceTransportPolicy=relay` (persisted through `PUT /api/config/relay`; env fallback also set in `/etc/leoaccess/leoaccess.env`)

## Video and audio

- View Only now uses intra-only VP8 at 800x450, target 24 fps (real-world ~19.5 fps), around 1.7 Mbps.
- The Host keeps a fixed quality profile (`EnableAdaptation: false`). The previous adaptive controller reacted to every RTCP loss report by collapsing to 640x360 at 10-12 fps; intra-only frames are self-healing, so a fixed profile is both sharper and smoother on a lossy link.
- The Controller video queue keeps only the newest four intra frames (`DropOldest`) and no longer drains the queue on every keyframe.
- TURN relay is enforced for media. Direct host-to-srflx paths measured 8-11% packet loss; the relay path measured 0.0% loss with the same 200 ms RTT.
- Session audio now prefers WASAPI playback loopback over the microphone, so movie/system audio is heard immediately and microphone room noise is no longer the default source. The Controller publishes the audio state at connect instead of waiting for the first control heartbeat.
- Live verification on `TEE MI` (`1.3.69`): stream `800x448`, `Dec FPS 19.5`, `Rend FPS 19.5`, decode `5.8 ms`, `Net Loss 0.0%`, local drops `0`, audio received/played `958/958`, audio lost `0`.

## View Only input and cursor

- Controller input send is hard-gated on the confirmed control lease; only `ReleaseAll` may leave the Controller while View Only is active.
- The Host drops any non-ReleaseAll remote input while `_controlActive` is false.
- The red Host pointer uses the original smaller size and has no halo. The black `HostPointerHalo` element was removed.
- The Controller-side click proxy no longer auto-activates control in View Only.

## Invitation UI

- Removed the custom drag-selection from the invitation grids. Native DataGrid selection (plain click, Ctrl toggle, Shift range, explicit row checkbox) replaces it, which removes flicker and unintended neighbouring selections.
- Selection-change handlers no longer rebuild the editor for the row that is already selected, and overlapping `GetInvitationLinkAsync` responses are version-guarded.
- The document preview's black right-hand rail was removed. The Exit Preview action now lives in the preview header and still keeps the selected invitation.
- The `Format: DOCM | Expires: ...` metadata line was removed; the file name, size and `Document valid until ...` line remain.
- The Administration Contact card has envelope and WhatsApp icons again; Help/Auth WhatsApp buttons use the Segoe MDL2 phone glyph.

## Clipboard tables

- Added `PlainTextTableFormatter` (`src/LeoAccess.Controller/Services/PlainTextTableFormatter.cs`).
- Credits, debits, Leon history and administrator funding audit copies now pad every column to the widest value. Long names, references and emails stay under their headings when pasted into Notes.

## Branding

- Host Agent, Host Service and Host Installer product/assembly titles are **Zaccess** again.
- All four desktop binaries use the original multi-resolution `leo-access.ico`.
- The running Agent refresh copies `leo-access.ico` during silent updates.

## Verification

- Security suite: 91 passed / 0 failed.
- Windows integration suite: 230 passed / 0 failed / 3 skipped.
- Release build: 0 warnings / 0 errors.
- Local Controller installed and upgraded to `1.1.16.9`.
- `TEE MI` auto-updated to Host Agent `1.3.69` and connected through TURN relay.

## Published files

- Controller update ZIP: 84,727,570 bytes,
  SHA-256 `3866a35091d11ce820658ba3e5255225f6b47514a5244d44c922c1aa5b2b521d`
- Controller setup ZIP: 152,267,228 bytes,
  SHA-256 `a23dbd22b8986c75eb5cafbe215f7f37cd28449a95fdc13e5125ee16442d9c51`
- Host Agent ZIP: 73,481,926 bytes,
  SHA-256 `23feccc0f568b9b0604929463d7ca274467f06d56a8fc211ed35dab4b0bf17b6`
- Host installer: 152,937,266 bytes,
  SHA-256 `ed7bbea1f42fa0b82afff84191bf815677013e9928a0b8ab002bef97d70f3754`

## Backups

- `/opt/leoaccess/app/App_Data/Releases.bak-11169-20261226T171200Z`
- `/opt/leoaccess/app/App_Data/ControllerPackage.bak-11169-20261226T171200Z`
- `/opt/leoaccess/app/App_Data/HostInstaller.bak-11169-20261226T171200Z`
- `/etc/leoaccess/leoaccess.env.bak-20261226T165900Z`

Rollback copies the desired `*.bak-*` directory back over its live sibling and restores the env backup if the relay fallback must be removed. The schema is unchanged.
