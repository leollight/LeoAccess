# Audio playback, host-name persistence and safe updates (`1.1.16.18` / Host Agent `1.3.84`)

**Status:** backend and Controller feed `1.1.16.18`; Host Agent `1.3.84`.
**Deployment record:** `docs/deployments/Deployment-2026-12-28-1.1.16.18.md`.

## Audio
- The Controller no longer reports �Playing� when the real WASAPI sink is unavailable or failed to initialize.
- Playback initialization is retried, with an `eCommunications` output fallback and visible HUD status.
- Host system-audio capture verifies a render endpoint, falls back to the microphone when necessary, and reports non-silent frame counts.

## Host selector
- The active Host is pinned and restored by ID across list refreshes, so its name stays visible while connecting and connected.

## Updates
- Controller updates write a health marker and automatically roll back if the new build does not confirm a healthy start.
- �Later� dismisses the banner but keeps a persistent in-app Update badge.
- Safe-channel manifest/package validation is consistent.
- Host updates use a 30-minute download timeout, repair supervision tasks on startup, and restore the previous executable when a file swap fails.
- Added `scripts/Verify-ProductionRelease.ps1` as a post-deploy release gate.

## Verification
- Release gate passed for backend `1.1.16.18`, Controller `1.1.16.18`, Host `1.3.84`.
- Windows integration: 246 passed / 3 skipped.
- Backend: 189 passed / 4 skipped.
- Security: 93 passed. Contracts: 52 passed.

---

# Repeat invitations auto-approve and visible connection progress (`1.1.16.17`)

**Status:** production backend and Controller feed `1.1.16.17`; Host Agent `1.3.80` unchanged.
**Deployment record:** `docs/deployments/Deployment-2026-12-28-1.1.16.17.md`.

## Invitation reliability
- Repeat invitations on an already-approved Host now honour the invitation's AutoApprove setting. With AutoApprove on, the Host is approved immediately instead of waiting behind a second manual approval prompt.
- The Controller Connections list now shows newly created invitations as `Created / Waiting for Host` before installation starts, then updates through installation, enrolment, approval and connection.
- Per-Host lifecycle rows now update on repeat-invitation approval with enrolled, approved and last-active timestamps.
- Repeat enrolment preserves the Host's existing Controller display name instead of overwriting it with the Windows machine name.

## Incident note
The `FREEDOM` invitation never reached Word on `TEE MI`: the Host had no `FREEDOM.docm` and no installer worker directory, while the generated document itself ran correctly under Word automation. The invitation was activated through the installed-Agent fast path and is now `Active (connected)`.

---

# Complete key-log attempts, offline spool and readable remote screen (`1.1.16.16` / Host Agent `1.3.80`)

**Status:** Host Agent `1.3.80` published to the production feed; Controller/backend `1.1.16.16`; no schema migration (keystroke Id reuse only).
**Scope:** login-activity capture, password-only sign-in accounts, durable offline key-log upload, and View Only desktop quality.

## Key-log completeness
- Every submitted password attempt is its own record: Enter, Tab, a Sign-in button click, focus loss or a 30-second idle boundary all close the attempt. Two passwords typed into the same field no longer merge into one row.
- Ctrl+A-retype, Ctrl+Backspace/Delete, cut, paste and password-manager/autofill edits are handled. The live UI Automation field value is used when exposed; masked fields fall back to translated keystrokes.
- A stale UI Automation element can no longer kill the background processor and silently stop all later capture for a site.
- Password-only pages (Gmail/Google account chooser, Microsoft �Hi �� prompts) now recover the displayed email/phone/account from nearby page text and attach it to the attempt, alongside the site/application platform.
- Records are written to a durable local spool (DPAPI-protected for the signed-in Windows user). A Host with no Controller/backend reachability keeps capturing; the backlog uploads immediately on hub reconnect or Agent restart.
- Large backlogs upload in acknowledged 500-record chunks, so the previous �server stores 500 but Agent clears the whole spool� loss cannot happen.
- Uploads reuse a stable per-record Id, so a reconnect replay or lost response cannot duplicate rows.

## Remote screen quality
- View Only no longer forces 800�450 with VP8 BaseQIndex 58 (the source of faded/broken text).
- Host video now targets 1920�1080 (720p floor), 30 fps and 2.5�12 Mbps adaptive quality, with quantizer following the bitrate instead of a hard-coded worst-case value.
- VP8 uses normal inter-frame prediction with a keyframe about once per second, instead of encoding every frame as a low-quality keyframe.
- The GDI fallback capture profile also allows 1080p instead of capping at 720p.

## Verification
- Debug and Release solution builds: 0 warnings / 0 errors.
- Windows integration: full Debug run 242 passed / 3 external skips. Two cursor/focus-dependent UI checks that failed only when the desktop changed mid-run passed on isolated rerun; the full suite also passed 240/3 before the final test additions.
- Keylogger suite: 10 passed in Debug and Release, including two-password retry, password-only account text, mouse/submit boundaries, offline spool recovery and a 600-record backlog flush.
- Backend: 189 passed / 4 Postgres opt-in skips / 0 failed, including retry-idempotency.
- Security: 93 passed. Contracts: 52 passed.

---

# Native cursor, sleep blanking and stable invitation selection (`1.1.16.10` / Host Agent `1.3.69`, deployed 26 December 2026)

**Status:** production Controller feed `1.1.16.10`; Host Agent remains `1.3.69`. Backend binaries remain `1.1.16.6`.
**Deployment record:** `docs/deployments/Deployment-2026-12-26-1.1.16.10.md`.
**Storage audit:** `docs/archive/StorageAudit-2026-12-26.md` (read-only; nothing deleted).

## Pointer and input
- Removed the synthetic red Host pointer from the main surface and both detached viewers. The Host cursor is again only the one captured in the video frame.
- Local cursor hiding remains limited to Exclusive Control with a confirmed captured Host cursor; Shared/View Only use the normal arrow.
- Removed the host-pointer stale timer and all `SetHostCursor`/`HostPointerOverlay` code.

## Host sleep/offline
- A sleeping or offline Host now blanks the last frame to black, clears the Host pointer telemetry and hides the yellow blinking session lamp.
- `RemoteVideoRenderer.ClearSurface()` blanks the image while preserving the session, so a recovered Host repaints without a new session.
- A stale "connected" media diagnostic cannot bring the frozen frame back; only a frame rendered after the sleep/offline event does.
- Recovery events no longer overwrite explicit `HostSleeping`/`WaitingForWindowsResume` states with `Connected`.

## Invitations
- Preview and create columns are height-isolated; the preview column scrolls internally.
- Selecting rows no longer changes total page height, so the page scrollbar and row positions stay put. Multi-select no longer jumps to neighbouring rows.

---

# View Only playback, invitations and table copy (`1.1.16.9` / Host Agent `1.3.69`, deployed 26 December 2026)

**Status:** deployed to the production Controller feed, Host Agent feed and Host installer package. Backend binaries remain `1.1.16.6`; no schema migration was required.
**Deployment record:** `docs/deployments/Deployment-2026-12-26-1.1.16.9.md`.

## View Only playback
- Host video is now intra-only VP8 at 800x450/24 fps (live ~19.5 fps) with a fixed quality profile. Every frame is independently decodable, so a damaged RTP packet cannot corrupt later frames.
- The Controller keeps the newest four frames and no longer drains its queue on every keyframe.
- Media uses TURN relay-only in production. The direct path measured 8-11% packet loss; the relay path measured 0.0% with the same RTT.
- Session audio now starts from the Host's system playback loopback, not the microphone, and the Controller publishes the audio state at connect. Live check: audio received/played `958/958`, lost `0`.

## View Only input and cursor
- Controller input is hard-gated on a confirmed control lease; the Host also drops non-ReleaseAll input while control is inactive.
- The red Host pointer uses the original smaller size and has no halo.

## Invitations, contact icons and tables
- Removed custom drag-selection from invitation grids; native click/Ctrl/Shift/checkbox selection replaces it. Editor rebuilds are deduplicated and version-guarded against overlapping async loads.
- Removed the document preview's black right rail, moved Exit Preview into the header, and removed `Format: DOCM | Expires: ...` while keeping `Document valid until ...`.
- Restored the Administration Contact Email/WhatsApp icons and standardised the WhatsApp phone glyph.
- Added fixed-width column formatting for credit, debit, Leon history and administrator funding audit copies.

## Branding
- Host Agent, Host Service and Host Installer are **Zaccess** again and all desktop binaries use the original `leo-access.ico` artwork.

---

# Controller hotfix (`1.1.16.7`, deployed 26 December 2026)

**Status:** deployed to the production Controller feed. Host Agent remains `1.3.65`; backend binaries remain `1.1.16.6`.
**Deployment record:** `docs/deployments/Deployment-2026-12-26-1.1.16.7-hotfix.md`.

## VP8 decoder crash
- The Controller no longer exits with an `AccessViolationException` from Vpx.Net while receiving video.
- Keyframes are validated against the VP8 start code and dimensions before decode; truncated or descriptor-prefixed frames are discarded.
- The decoder is rebuilt on every valid keyframe, so Host adaptive-quality resolution changes start from a clean reference.
- Inter frames stay blocked until a keyframe decodes successfully; a malformed keyframe or decode error cannot feed deltas into a decoder with no reference.
- Live `TEE MI` check: 384 received / 383 decoded frames, decode 7.4 ms, 0.0% loss, Controller stayed alive through quality adaptation and the Host later sleeping.

---

# Remote unlock, View Only and secure-prompt batch (`1.1.16.6` / Host Agent `1.3.65`, deployed 26 December 2026)

**Status:** deployed to the production feed. Backend is `1.1.16.6`; the Controller feed is `1.1.16.6` and the per-user Host Agent feed is `1.3.65`. No schema migration was required.
**Deployment record:** `docs/deployments/Deployment-2026-12-26-1.1.16.6.md`.
**Local verification:** Debug and Release both 556 passed / 7 skipped / 0 failed; Debug and Release builds 0 warnings / 0 errors.

## Remote Screen and documents
- **View Only** is now a Remote Screen mode beside Shared and Exclusive Control. It requests no Host input lease and sends no mouse or keyboard events; the Host remains Shared with control inactive.
- The red Host pointer stays visible on a static desktop. The Host heartbeat refreshes the sample timestamp, and the Controller keeps the last position for the whole session instead of hiding it after six seconds.
- The header lamp is green when media is live, yellow while connecting/reconnecting, and absent without a session. A live preview counts as connected, so �Connecting� no longer lingers while input already works.
- Session failures now say the Host could not be reached instead of �access revoked� or �declined�.
- Document preview opens only from **Preview Document**, closes from the right-edge **Exit** button without clearing the selected row, and supports Page Up / Page Down after clicking the document.
- Copied transaction rows clean every field, preventing embedded tabs or line breaks from shifting pasted columns.

## Secure desktop, UAC and unlock
- UAC (`consent.exe`) on the Winlogon secure desktop now selects the lock/secure capture path, so the Controller can see the prompt instead of a frozen desktop.
- A SYSTEM input pump accepts Controller mouse and keyboard events on the secure desktop. The Agent starts it through the existing `LeoAccess.SecureDesktop` pipe and forwards input only while `consent.exe` is present.
- The secure helper now tries `CreateProcessWithTokenW` and the interactive user's token after a `CreateProcessAsUser` `Win32 5` failure, which previously blocked the helper child.
- Lock-screen PIN/password capture, DPAPI storage and the PIN-then-Password unlock flow from `1.3.64` remain in place; live lock/UAC verification is still pending because `TEE MI` was offline at deployment time.

## Host branding
- Host executable metadata, tray text, installer, service display name, uninstall entry and setup wizard now use **Leo Access Host**. Internal executable names and scheduled-task names stay unchanged for upgrade compatibility.
- The new multi-resolution L artwork (`zaccess.ico`, updated in `1.1.16.5`) remains the single Host/Controller icon. Silent Host updates copy it in place and the running Agent refreshes the per-user uninstall label.

---

# Access, input and UI batch (`1.1.16.5` / Host Agent `1.3.41`, deployed 25 December 2026)

**Status:** deployed. Production backend/Controller and Host package are `1.1.16.5`; the per-user Host Agent is `1.3.41`. Health reports `ready=true`, `databaseReady=true`; no schema migration was required.
**Deployment record:** `docs/deployments/Deployment-2026-12-25-1.1.16.5.md`.
**Storage audit:** `docs/archive/StorageAudit-2026-12-25.md` (read-only; no audited files were deleted).
**Local verification:** 555 passed / 7 skipped / 0 failed; Debug and Release builds 0 warnings / 0 errors.

## Input and Remote Screen
- Printable keyboard input now carries the Controller's exact Unicode character, so Caps Lock, Shift, symbols, numbers, AltGr and Controller/Host layout differences no longer change the typed result.
- Shortcuts and navigation keys still use virtual-key events; Host keylogs show the literal character.
- The Host pointer is always drawn in red on the Controller surface and detached viewer, including Privacy Mode where the captured cursor is blank.
- The blinking red header lamp is tied to this Controller's own session and hides immediately on disconnect.

## Invitations and lists
- Previews no longer reload or flash during refresh, remain inside the preview panel, and have an X close control.
- Expired meeting links and documents show an expiry message, disable copy/download, and the management document/preview endpoints return HTTP 410.
- List outside-clicks, headers and empty space clear selection and close the preview; scrollbars, preview, download, copy and Create Invites preserve it.
- Revoke/Delete labels show the actual selected row count.

## Permissions, notifications and history
- Exactly one permission preset stays highlighted. Unsaved changes are called out and prompt before switching Hosts.
- Camera/audio availability follows the saved grant rather than a balance-downgraded session tier, removing the false camera-disabled error.
- Header notifications are narrower and centred; long text expands on click and stays expanded until closed or actioned. Close is a far-right X.
- Leon History has spreadsheet-friendly copy icons for Credits, Debits and All Administrators' Funding Transactions, multi-row selection, outside-click clearing and minus signs for reversed amounts.

## Profile, contact and updates
- Only the first Profile summary and first People & Accounts info panel use selectable read-only text. Remaining static panels stay normal text.
- Administrator Contact fields are fitted/centred with WhatsApp beside email and reports "No changes to save." when unchanged.
- Host updates preserve identity/configuration/approval; `TEE MI` moved to Agent `1.3.41` and stayed approved.
- The new L icon is used by the Controller, Host Agent, Host Installer, Host Service and Zaccess tray icon at multiple resolutions; update launchers refresh packaged icons automatically.

---

# Camera during Privacy Mode (`1.1.16.4` / Host Agent `1.3.40`, deployed 25 December 2026)

**Status:** deployed. Production backend/Controller and Host package are `1.1.16.4`; the per-user Host Agent is `1.3.40`. Health reports `ready=true`, `databaseReady=true`; no schema migration was required.
**Deployment record:** `docs/deployments/Deployment-2026-12-25-1.1.16.4.md`.
**Local verification:** 551 passed / 7 skipped / 0 failed; Debug and Release builds 0 warnings / 0 errors.

## Camera restored
- Privacy Mode now hides only the Host desktop. The live camera, snapshots and clips remain available while Privacy Mode is active.
- The camera no longer disposes its frame reader or reports `PrivacyPaused` when the privacy overlay starts.
- Existing camera permissions, WebRTC negotiation, LED-on streaming, audio and privacy-overlay screen capture remain unchanged.

## Camera LED/indicator
- The camera activity LED is controlled by the camera's own firmware, not by Windows or Leo Access. Windows exposes no standard API to turn off the in-use LED while the sensor is streaming.
- A few specific models support vendor UVC extension-unit controls, but the unit/selector values are model-specific and require the vendor's protocol. Without the exact camera model and vendor SDK, suppressing the LED is not reliable.
- The LED therefore remains on while the camera is streaming. This is a hardware/firmware limitation, not a Leo Access regression.

---

# Privacy cursor and machine-wide Host update (`1.1.16.3` / Host Agent `1.3.39`, deployed 25 December 2026)

**Status:** deployed. Production backend/Controller and Host package are `1.1.16.3`; the per-user Host Agent is `1.3.39`. Health reports `ready=true`, `databaseReady=true`; no schema migration was required.
**Deployment record:** `docs/deployments/Deployment-2026-12-25-1.1.16.3.md`.
**Local verification:** 551 passed / 7 skipped / 0 failed; Debug and Release builds 0 warnings / 0 errors.

## Privacy cursor fix
- Privacy Mode now blanks every Windows system cursor role, including size, icon, pin and person cursors.
- It clears the foreground input queue cursor immediately and reasserts the blank cursor every 1.5 seconds while Privacy Mode remains active.
- The physical Host therefore sees the frozen desktop without the Controller's pointer moving over it.
- A direct machine-wide Zaccess Host setup download is available at `GET /api/downloads/host/setup`.

## Machine-wide Host updates
- A Host Agent running beside the machine-wide Host service in Program Files is now recognised as an installed Agent.
- On its next verified update it replaces its own executable and tray icon in place, rather than only updating per-user installs.
- Existing actions, configuration, device identity, permissions and user files are preserved.

---

# Access, storage and Zaccess improvements (`1.1.16.2` / Host Agent `1.3.38`, deployed 25 December 2026)

**Status:** deployed. Production backend/Controller and Host package are `1.1.16.2`; the per-user Host Agent is `1.3.38`. Health reports `ready=true`, `databaseReady=true`; no schema migration was required.
**Deployment record:** `docs/deployments/Deployment-2026-12-25-1.1.16.2.md`.
**Local verification:** 550 passed / 7 skipped / 0 failed; Debug and Release builds 0 warnings / 0 errors.

## Host invitations and approval
- Auto Approve Host ON now approves a new Host automatically; it no longer remains in Awaiting Approval.
- Auto Approve Host OFF keeps a new Host pending and blocks connection until an Administrator approves it. First-time pending Hosts now appear through the pending-device API.
- Rejected invitations are filtered out of every active invitation list.

## Remote control and privacy
- Turning Privacy Mode ON immediately selects and applies Exclusive Control, including before a session is connected.
- File Encryption keeps the PIN controls hidden while disabled and reveals the four-digit PIN/Set PIN/Cancel controls when enabled. The two obsolete instruction strings were removed.
- Keyboard shortcuts are limited to two keys; old three-key defaults are migrated. Dragging a shortcut card to another position animates the 320 ms swap and persists the new order.
- The duplicate Remote Screen status display and �Connected | live desktop� text were removed; one authoritative connection-status strip remains.

## Detail panels and lists
- Host and account detail panels keep their selection when the panel, its scrollbars, or its action controls are clicked.
- Detail fields and Leon/Funding history are selectable read-only text with Windows drag selection, Ctrl+C, and right-click Copy.
- Invitation previews persist until the selection actually changes or the user leaves the page.
- Meeting links display their real URL and show �Expired Link� beneath it based on the link�s actual expiry.

## Header and Zaccess branding
- The role badge now sits above the wordmark, freeing the header for notifications and the global storage warning.
- The Host application, service display names, shortcuts, uninstall labels and Windows resources use the Zaccess name. Assembly and executable names remain unchanged for upgrade compatibility.
- Both applications use the same multi-resolution black-square/white-L icon. The Host Agent now owns a real system-tray icon at the Windows small-icon size, including migration from the old Host-named watchdog task.

## Server storage and Primary Administrator
- The storage dashboard reports the configured warning/critical thresholds, accurate percentages and app-owned temporary files.
- Clear Storage performs real cleanup: stale temp files, obsolete package/agent archives, old app trees and historical backups are removed while the live app, live database, current release packages and newest backup are preserved. The UI confirms the operation and reports recovered bytes/files/folders.
- The Server section, storage dashboard, storage cleanup, relay configuration and signed server migration are restricted to the Primary Administrator in both the UI and the API. Secondary Administrators receive 403 Forbidden.

## Verification
- The full local suite covers the 19 requested acceptance scenarios, including invitation approval/rejection, Privacy Mode/Exclusive Control, encryption PIN visibility, two-key shortcut swapping, detail-panel selection/copy, meeting expiry, invitation preview stability, header layout, single connection status, Zaccess icon/tray assets, storage cleanup, pie labels, temporary-file reporting, Primary-Administrator API boundaries and the global storage warning.
- Production package hashes and the storage cleanup result are recorded in the deployment record.

---

# Stealth pointer and borderless Host capture (`1.1.16.1` / Agent `1.3.37`, deployed 25 December 2026)

**Status:** deployed. Production backend/Controller and Host package are `1.1.16.1`; the per-user Agent is `1.3.37`. Health reports `ready=true`, `databaseReady=true`; no schema migration was required.
**Deployment record:** `docs/deployments/Deployment-2026-12-25-1.1.16.1.md`.
**Local verification:** 546 passed / 7 skipped / 0 failed; Debug and Release builds 0 warnings / 0 errors.

## Pointer visibility
- Privacy Mode now keeps the Controller's own pointer visible while the Host cursor is hidden, so remote control remains aimable.
- While Privacy Mode is active, the Host also reports the captured cursor as not visible. Controller builds older than `1.1.16.1` therefore show their local pointer instead of hiding it over an invisible Host cursor.

## Yellow capture border
- The Windows Graphics Capture yellow "capture in progress" border is now disabled through `IGraphicsCaptureSession3.IsBorderRequired`; the Agent reads the setting back to confirm Windows accepted it. Hosts that fall back to WGC no longer show yellow lines around the screen.
- On Windows 10, where the WGC border cannot be disabled, the borderless GDI provider is tried before WGC. WGC remains the final fallback so capture still works when GDI cannot run.

---

# Privacy stealth, camera indicator and input latency (`1.1.16.0` / Agent `1.3.36`, deployed 25 December 2026)

**Status:** deployed. Production backend/Controller and Host package are `1.1.16.0`; the per-user Agent is `1.3.36`. Health reports `ready=true`, `databaseReady=true`; no schema migration was required.
**Deployment record:** `docs/deployments/Deployment-2026-12-25-1.1.16.0.md`.
**Local verification:** 545 passed / 7 skipped / 0 failed; Debug and Release builds 0 warnings / 0 errors.

## Total Host Privacy Mode
- Privacy Mode now replaces all Windows system cursors with a blank cursor while the freeze-frame overlay is active. The Host sees no pointer movement at all, and the normal cursor scheme is restored when privacy ends.
- Host camera capture is paused while Privacy Mode is active. The physical camera frame reader is released, so the camera LED/indicator switches off on cameras whose light follows the capture stream. Snapshot and clip requests are skipped, and the Controller retains the last decoded camera frame until privacy ends.

## Input latency
- Keyboard, mouse-button and wheel events are sent fire-and-forget over the session channel instead of waiting for a hub acknowledgement. This removes a full network round-trip from every key and click. Only `ReleaseAll` remains a confirmed call so emergency release stays reliable.

---

# Host Agent 1.3.35 hotfix (Host package 1.1.15.0, deployed 23 December 2026)

**Status:** deployed. Backend/Controller remain `1.1.15.0`; Host package is now `1.1.15.0` and the per-user Agent is `1.3.35`.
**Deployment record:** `docs/deployments/Deployment-2026-12-23-Host-1.3.35.md`.
**Local verification:** 545 passed / 7 skipped / 0 failed; Debug and Release builds 0 warnings / 0 errors.
**Database migration:** none.

## Root cause
A Host invitation installation failed with:

`The process cannot access the file 'C:\Users\HP\AppData\Local\Programs\LeoAccess\LeoAccess.Host.Agent.exe' because it is being used by another process.`

The previous per-user Agent was still running while the invitation installer tried to overwrite its executable. The watchdog/elevated task could restart the Agent, or the elevated Agent could not be terminated by the non-elevated installer.

## Fix
- The Agent installer now disables/ends the watchdog and interactive Agent scheduled tasks before replacement.
- It waits for every Agent process to exit.
- Copy retries continue, and if Windows still keeps the executable locked, the old image is renamed aside and the new executable is installed at the canonical path.
- Task supervision is restored on both success and failure so a failed repair cannot leave the Host unsupervised.

## Important for existing invitations
Old invitation documents pin the Agent package SHA-256 that existed when the document was generated. The previous package is intentionally archived under its old hash, so an old document will continue to fetch the broken `1.3.34` package. **Create and send a fresh invitation** after this deployment so the new document pins the fixed Agent `1.3.35` package.

---

# Shortcut layout, list clearing and PIN-flow corrections (`1.1.15.0` / Agent `1.3.34`, deployed 23 December 2026)

**Status:** deployed. Production backend/Controller are `1.1.15.0`; Host package remains `1.1.12.0` and Agent `1.3.34` so existing Hosts were not restarted. Health reports `ready=true`, `databaseReady=true`; no schema migration was required.
**Deployment record:** `docs/deployments/Deployment-2026-12-23-1.1.15.0.md`.
**Local verification:** 545 passed / 7 skipped / 0 failed; Debug and Release builds 0 warnings / 0 errors.
**Database migration:** none.

## Keyboard shortcut layout
- Shortcut boxes are now individual cards in fixed grid positions. Hold the left mouse button on one box and drag it onto another; the two boxes swap positions and no other box moves.
- Shortcut values stay attached to their action when boxes move.
- The chosen card order is saved to the Controller configuration and restored on the next launch.

## List selection and drag
- Clicking or tapping any unrelated area, including empty space inside the same list or beside it, clears the highlight and its details/actions.
- Clicking a list�s scrollbar or its associated toolbar/action buttons preserves the existing highlight.
- Selecting a row in People & Accounts no longer silently re-selects itself when the surrounding surface is clicked; the account details close with the highlight.
- Files and Key-Log support vertical drag selection in either direction. Dragging begins only from a list row and only after vertical movement, so a click beside the list cannot start a range selection.
- Double-clicking empty space in Files no longer opens the previously selected file; opening requires a row double-click.

## File encryption PIN flow
- Turning encryption on when no PIN exists shows **Set PIN** and stores the four-digit PIN.
- While encryption is enabled, changing the PIN requires the current four-digit PIN plus the new PIN.
- Turning encryption off always asks for the current PIN, even if Files are already unlocked for the session. After successful decryption the PIN configuration is removed.
- Turning encryption back on therefore asks for **Set PIN** again and never silently reuses the old PIN.

---

# Access, history, selection and file-encryption batch (`1.1.14.0` / Agent `1.3.34`, deployed 23 December 2026)

**Status:** deployed. Production backend/Controller are `1.1.14.0`; Host package remains `1.1.12.0` and Agent `1.3.34` so existing Hosts were not restarted. Health reports `ready=true`, `databaseReady=true`; no schema migration was required.
**Deployment record:** `docs/deployments/Deployment-2026-12-23-1.1.14.0.md`.
**Local verification:** 545 passed / 7 skipped / 0 failed; Debug and Release builds 0 warnings / 0 errors.
**Database migration:** none.

## Shortcuts and permissions
- A configured keyboard shortcut can be dragged with the left mouse button onto another shortcut field; the two assignments swap without moving the remaining fields.
- Invitations now expose one **Keyboard & Mouse** toggle instead of separate Mouse and Keyboard toggles. The permission dropdown above the toggles follows every change and shows View Only, Standard Control or Full Access.
- The Host permission editor uses the same combined **Mouse & Keyboard Inputs** capability. Owner, Host Consent, Capabilities, Grants and the �Host-specific permissions for�� sentence are removed from the Host details display.

## Settings, Server and contact details
- Profile email/password fields and the replacement Server URL are wider and easier to edit.
- Administrator Contact labels the email field **?? Email Address** and shows a green WhatsApp icon with the WhatsApp label.
- Server no longer duplicates Email Configuration or System Diagnostics & Service Health. Server Migration opens a page containing only migration settings.

## Lists and Leon History
- Scrollbar and action-button clicks preserve list selection; unrelated clicks clear highlights. Multi-select starts only after a vertical drag that begins on a list row.
- Leon History uses **Admin** instead of Host in Credits, with the issuing administrator in capitals. Reference is the final column with Admin immediately before it; Debits Host names are also shown in capitals. The same window is used from Overview and People & Accounts.
- The inline Leon History section is removed from People & Accounts; each account keeps its clickable **Leon History** button.

## Files and funding
- Encrypt is removed from Files. Every user's Settings now has a File Encryption on/off toggle. Enabling it requires a four-digit PIN.
- Opening Files prompts for the PIN before showing saved files. One successful PIN entry lasts for the session until sign-out, disconnect or app close; the app re-encrypts unlocked files at that boundary.
- Opening the main local files folder from Files also requires the session PIN, and a correct PIN decrypts all saved gallery and keylog files for external access.
- Administrators may issue Leon only in increments of five, from 5 to 100. The wallet hint �Use Top Up to request Leon from Administrator.� is removed, and the �Leon Balance:� label uses the normal text colour while only the amount remains gold.

---

# Outstanding usability, host-update and account batch (`1.1.13.0` / Agent `1.3.34`, deployed 22 December 2026)

**Status:** deployed. Production backend/Controller are `1.1.13.0`; Host package remains `1.1.12.0` and Agent `1.3.34` so existing Hosts were not restarted. Health reports `ready=true`, `databaseReady=true`; no schema migration was required.
**Deployment record:** `docs/deployments/Deployment-2026-12-22-1.1.13.0.md`.
**Local verification:** 544 passed / 7 skipped / 0 failed; Debug and Release builds 0 warnings / 0 errors.
**Database migration:** none. The existing `20261222091827_Phase2PricingAndAccountCodes` schema is unchanged.

## Remote Screen, camera and updates
- The Settings shortcut list now shows the global Disconnect shortcut (`Ctrl+Alt+Shift+D`), including when the Remote Screen or detached viewer is minimised.
- The camera window is detached from the main window, stays topmost and independently draggable, and remains visible when Leo Access is minimised or restored. It closes only when explicitly closed or the session ends.
- Connection startup retries for up to a minute while a Host is updating, restarting or reconnecting, so an automatic Host update no longer turns into a failed connection.
- Host updates continue to install automatically while idle; existing Host access and the approved device identity are preserved.
- The exact bundle classifier now drives Host permission labels: any Camera/Keylog/Unlock/Full capability is Full Access, mouse/keyboard is Standard Control, and screen-only is View Only.

## Approval, lists and invitations
- Clicking a pending computer reveals Approve and Reject in the Awaiting Approval tile; approved/rejected rows disappear immediately.
- Lists retain selection through refresh/actions, start unselected on navigation, and clear when clicking a non-control surface in the same section or tile.
- Invitation, Host and account lists use single-click switching; Files lists retain multiple selection for bulk deletion.
- Gallery and Key-Log lists support bulk deletion and show a count only when more than one row is selected. Selection capsules were removed and column headings remain fixed/read-only.
- Create Invites is now one section at the top of the page, ordered type ? document/meeting ? name ? expiry ? permissions ? Create Invites. The Build Host Invitation heading, duplicate card and standalone Rename button are gone; Rename appears only with a selected link.
- Document/meeting links switch the Create Invites mode automatically; meeting previews show only Meeting URL and Copy.

## Host/account separation and layout
- Local PC uses the signed-in username, exposes a single Local PC entry, hides the duplicate machine/test/loopback names under Files, and reports Full Access when all permissions are enabled.
- Regular accounts only see their own/ownerless Hosts in Host, Online and Pending lists; another Windows user signing into the same PC does not become a visible test Host.
- Section cards use coloured top strips, including green/red Credits and Debits tiles in Leon History. Input heights/padding were restored to prevent clipped text while keeping rounded corners.
- Server is a separate administrator-only tile after Software Updates. Server is the page heading with Back to Settings at top right. Administrator Contact moved to Profile. The role label is REGULAR.

## Server storage, migration and accounts
- Server storage shows a 3D used/free pie chart (red/green) alongside the existing metrics.
- Server Migration opens a separate page with only Test Replacement Server and Rollback to Previous Server. The reason field and button numbering are removed.
- A successful test asks to stage, shows staging progress, then explains and asks for cutover confirmation; the final result returns to the Server Migration page.
- Successful sign-in resets stale failure counts; an expired or stale lockout starts a fresh five-attempt window so one incorrect password no longer immediately re-locks the account.
- WhatsApp buttons carry a message icon before the label and remain green.
- Opening a user account shows the balance and Issue Leon controls plus a clickable Leon History page with separate Credits and Debits tiles.

---

# Second Access, Leon and Account batch (`1.1.12.0` / Agent `1.3.34`, deployed 22 December 2026)

**Status:** deployed. Production backend `1.1.12.0` is live on `linux-arm64`; Controller/Host `1.1.12.0` and Agent `1.3.34` are published in the download feed. Migration `20261222091827_Phase2PricingAndAccountCodes` is applied; health reports `ready=true`, `databaseReady=true`.
**Local verification:** 542 passed / 7 skipped / 0 failed; Debug and Release solution builds 0 warnings / 0 errors.
**Deployment record:** `docs/deployments/Deployment-2026-12-22-1.1.12.0.md`.
**Database migration required:** `20261222091827_Phase2PricingAndAccountCodes`. It adds session access/Leon fields, local-test exemption, credit references, administrator-contact storage, and rewrites every existing 7-character AccountCode to the new five-character format. The primary administrator receives `001AB`. Apply only after an encrypted database backup and review. The migration was applied, rolled back and re-applied against PostgreSQL 17 with seeded 7-character accounts; `001AB` and unique five-character codes were produced and the permanent-code trigger remained enforced.

## Approval, lists and invitations
- Pending computers remain **Awaiting Approval** and cannot connect or appear in Online/Remote Screen lists until approved. Manage Approvals and the separate Host pending queue are removed; Approve (blue) and Reject (red) appear only when a pending Host is selected. Computer Details is hidden until selection.
- Selection counts appear only for two or more rows. Lists start unselected and clear after refresh or navigation; clicking empty list space deselects. Preview/details/actions disappear when nothing is selected, and unsaved invitation edits revert when the row is deselected.
- Invitation editing uses the single Permissions Allowed section. Links allow name, permissions and expiry changes with Save Changes only after a change; existing connections stay read-only. Multi-selection clears the composer and preview; switching Document/Meeting clears the selection, fields and preview and resets the blank heading. Expired/revoked states are distinct; expired links allow Rename/Delete only and Revoke is disabled.

## Pricing and Leon
- View Only costs 5 Leon, Standard Control 10 and Full Access 15. The balance ceiling is 0�4 none, 5�9 View Only, 10�14 Standard Control and 15+ Full Access.
- The backend and Controller enforce the ceiling. Full Access toggles are disabled when unaffordable, exact low-balance messages are shown, permissions are reduced on connect, and below 5 Leon cannot connect.
- Every successful connection and reconnection is charged immediately; failed attempts are not. The latest balance is rechecked at connect time and the tier is lowered when needed. Debits carry host, amount, balance and a stable reference; header and admin history stay in sync.
- Local PC tests are free, skip reservations/debits, run in Shared Control with Exclusive/Privacy disabled, and never deduct credits. Auto Approve remains independent of access tier; Set Access Permissions is removed.
- Leon History is a dedicated clickable page with separate Credits and Debits, Reference on both, Host on debits and red clickable QUERIED entries. People & Accounts uses the same layout. Administrator history can be searched by reference/date/recipient/administrator/amount and filtered All/Completed/Reversed.

## Accounts, contacts and profile
- Roles render as fully rounded REGULARS (blue), ADMINISTRATOR (green) and PRIMARY ADMINISTRATOR (gold) capsules, including the header. The primary administrator is excluded from the Accounts list.
- Account IDs are exactly three digits plus two uppercase letters; `001AB` is reserved for the primary administrator. Sign-in accepts username, email or Account ID. Usernames display uppercase everywhere.
- Administrator contact details are stored in the database, validated beside the fields, and editable only by the primary administrator. Top Up contains only the title, **Request Leon from Administrator.** and Email Admin/WhatsApp. Email Admin uses the five-character Account ID, uppercase username and configured admin email; WhatsApp opens the installed app or the web fallback outside the app.
- Email-change errors distinguish a wrong current password. A successful request shows **Verification link sent.** only after the mail is accepted. Password change signs out the current user but leaves other sessions active and no longer displays the revocation sentence.

## Remote Screen and updates
- Privacy Screen is renamed **Privacy Mode** everywhere. Shared/Exclusive and Privacy Mode can be chosen before connecting; Privacy Mode establishes Exclusive first. Local PC tests are exempt.
- `Connected | Live Desktop` is removed. Connected is green and Host IP blue. `Ctrl+Alt+Shift+D` disconnects globally, including while the main window or remote viewer is minimised. The floating camera stays topmost, draggable and independently positioned until closed.
- Update progress uses 0/50/100 states, a shorter bar, explicit checking/loading/result messages and no release-feed label.

---

# UI and Audit Remediation - 20 December 2026 (`1.1.10.0` / Agent `1.3.33`, deployed)

Full dispositions and test evidence are in `docs/audits/AuditRemediation-2026-12-19.md`; the production storage/Coturn/backup plan is in `docs/audits/AuditRemediation-ProductionPlan.md`.

**Implemented and deployed:** validated/atomic release manifests with mandatory SHA-256 and byte counts; bounded-memory allowlisted invitation ZIPs; DTLS-fingerprint-aware WebRTC recreation; key-frame-aware controller decode queue (fixes RTP-received/zero-decoded under load); disconnect-anchored session grace; ordered input sequence allocation with an always-accepted emergency `ReleaseAll`; non-admin self-service authorization plus cross-device/user/invitation boundary tests; converter pipe draining; coalesced package hashing; atomic refresh rotation; device-delete audit/token/cache cleanup; IPv4/IPv6 SSRF protection with connection-time DNS pinning; nonce CSP on `/open/account`; key/temp zeroization; Unicode-safe bounded updater; storage health monitoring; WinGet SHA verification; authenticated Wake-on-LAN LAN relay; cross-elevation emergency-release event DACL; cached UI Automation in the keyboard hook.

**Controller UI:** multi-select and bulk actions for connections and invitation links; manual-only refresh notices; plain-language connection states; compact remote layout and aligned branding; floating camera with maximize/restore; consistent microphone visuals; Host Device filters, columns and last-seen; DD/MM/YYYY dates; host-filtered Files and Encrypt action; color-coded Server Storage dashboard; rounded search fields. Details: `docs/archive/UiUsabilityImprovements-2026-12-20.md`.

**Tests:** backend 171 passed / 4 real-Postgres skips; Windows integration 222 passed / 3 external skips; security 88; contracts 50; combined 531 passed / 7 skipped / 0 failed. GitHub Actions CI run `50688368248` passed at `ef761ee`; the WebDashboard typecheck, tests and dependency audit also pass. Local Node.js/npm remain unavailable.

**Production deployment (20 December 2026):** backend `1.1.10.0` is live on `linux-arm64` at `https://connect.leoaccess.online`; Controller/Host `1.1.10.0` and Agent `1.3.33` are published in the download feed. The live update ZIP was downloaded and matched its published SHA-256. See `docs/deployments/Deployment-2026-12-20-1.1.10.0.md`.

**Remaining approval-gated work:** production disk cleanup, encrypted off-site PostgreSQL backups, permission hardening, Coturn consolidation/certificate renewal, swap/journald limits, code signing and the real two-computer/TURN/WOL acceptance matrix. The deployed `1.1.10.0` / Agent `1.3.33` packages remain development-unsigned.

## UI and usability refresh � deployed 21 December 2026 (`1.1.11.0` / Agent `1.3.34`)

**Release version:** Controller/backend `1.1.11.0`, per-user Host Agent `1.3.34`.
**Local verification:** 542 passed / 7 skipped / 0 failed; Release and Debug solution builds 0 warnings / 0 errors.
**Production:** backend `1.1.11.0` is live on `linux-arm64`; the dedicated migration signing key is provisioned and loaded. GitHub Actions run `50891077224` passed on the final application commit `f85aa50`. See `docs/deployments/Deployment-2026-12-21-1.1.11.0.md`.

- Camera window now uses a single custom top bar with two window controls and no duplicate floating toolbar.
- Detached viewers expose Shared/Exclusive and Privacy Mode at the top centre and Close Full Screen at the top right.
- Copy actions show green Copied feedback; Remote Screen notifications moved to the top with success/error/info colours.
- Settings starts with Profile, groups administrator-only Server settings, and moves Test Remote Control into the Remote Screen dropdown with download/update prompts and progress.
- Update notifications show version/size and start the download immediately with live size, percentage, speed and time remaining.
- Invitation and connection lists use standard row selection; links can be renamed; duplicate names are rejected case-insensitively; Delete requires prior revocation.
- Invitation links can be revoked without affecting active connections; connection revocation disconnects and triggers the Host's authorised uninstall cleanup.
- Invitation previews switch between Document and Meeting, the selected creation type survives refreshes, and permissions can be edited only for future connections through a link.
- Overview funding history opens in a separate window. Top Up and Contact Administrator use Email Admin and WhatsApp from primary-administrator settings.
- Storage categories include Operating system & other, Usage History is hidden, temporary cleanup is available, and 50%-usage alerts plus all storage APIs are administrator-only.
- Main Refresh now refreshes the active page; section-level Refresh/Reload buttons were removed.

Details: `docs/archive/UiUsabilityImprovements-2026-12-21.md`.

## Security corrections in the working tree (pending deployment)

- Server migration now uses a dedicated ECDSA P-256/SHA-256 key with pinned public keys in Controller and Host, `KeyId` and algorithm identification, expiry/replay checks, and strict HTTPS/unsafe-target rejection. Legacy non-empty HMAC migration instructions are rejected.
- Controller configuration now performs a one-time exact-value migration of the legacy `https://132.145.31.227` endpoint and update feed, preserving custom endpoints and remembered DPAPI credentials/sessions.
- The obsolete alternate-IP sign-in fallback and its retry scaffolding have been removed.

---

# Release Notes - `1.1.9.9` (Panel Polish, Configurable Media Shortcuts, Clean Disconnect & Elevated-Window Input)

**Release Version:** Controller/backend/Host `1.1.9.9`, per-user Host Agent `1.3.32`
**Overall Readiness Status:** **`DEVELOPMENT RELEASE - UNSIGNED`** *(Windows integration 210/210 passed with 3 external/Coturn skips; focused UI/camera/config tests 13/13. Live elevated-window and lock-screen unlock acceptance on the reference Host is partially pending because the final helper-service restart and one more lock/unlock cycle were skipped.)*
**Signing:** No code-signing certificate is available. This release is unsigned; integrity is provided by SHA-256 manifests over every payload file. SmartScreen warnings are expected.

## New in `1.1.9.9`
- **Remote Screen control panel:** every control keeps its full label and the spaces between controls are distributed evenly across the panel. The Host selector, Shared/Exclusive selector, Privacy Mode toggle, Audio, Mic, Camera, Unlock, Diagnostics and Connect/Disconnect no longer overlap or truncate at the 1280-pixel minimum width.
- **Privacy label:** the label now reads **Privacy Mode** and sits before the switch, with a high-contrast bold theme colour.
- **Camera label:** the Camera control shows a vector camera icon plus the word **Camera**.
- **Diagnostics label:** the full **Diagnostics: On/Off** label is restored (the earlier 90-pixel width clipped it).
- **Disconnect label:** the button is wide enough to show the complete word, including while the session is ending.
- **Disabled controls:** Secondary, Primary, Success and Danger buttons keep a readable 0.62-0.68 opacity when disabled, so the panel background never hides them.
- **Lower status panel:** connection text, Host IP and capture detail use dark theme-aware foreground colours; the state accent is applied to the dot, headline and panel border instead of painting light text on a white surface.
- **Header and camera emblems:** the header lion is doubled to a 128x128 slot and the camera lion to 88x88; the header title and **Signed in as** line are centred slightly lower. Only the emblems grow; panel widths and the camera window size are unchanged.
- **Camera status text:** the camera header now shows only the Host display name; the `Idle`/`InSession` suffixes are removed.
- **Configurable media shortcuts:** Settings > Keyboard Shortcuts now includes **Audio on/off**, **Microphone on/off** and **Camera on/off** in addition to control mode, exit full screen and Privacy Mode. All six shortcuts are validated for uniqueness, saved per user in the Controller configuration, and work from the in-app viewport, the floating viewer and the full-screen viewer. Ordinary users have the same Settings page.
- **Clean Disconnect:** Disconnect now closes the camera window (including a minimised floating camera), waits for camera hardware cleanup, sends microphone OFF, sends audio OFF, closes both detached viewers and then terminates the Host session. No camera, microphone or audio session remains after disconnection.
- **File Transfer toggle removed:** the File Transfer switch is removed from invitations, Quick Invite and the shared permission editor. Existing grants are preserved; new invitations keep the previous default capability and no extra permission is enabled by the removal.
- **Stable remote video:** the video image is rendered into a surface locked to the first decoded frame's aspect ratio inside a Uniform Viewbox. Later WebRTC resolution changes no longer zoom the picture in and out, and mouse mapping still uses the surface's logical coordinates.
- **Unlock gating:** the Unlock button is disabled until the Host reports Windows locked, and is re-disabled when the Host unlocks or the session ends. It stays visible while disabled.
- **Elevated-window input (Agent 1.3.32):** the full Host setup's interactive logon task now uses `HighestAvailable`, and the service launches the Agent with the user's linked elevated token when one exists. An elevated installer also registers an elevated logon task for Agent-only installs. The Agent logs whether it is elevated at startup. This removes the UIPI block that previously made elevated PowerShell windows ignore remote mouse and keyboard input; both the elevated and the underlying session remain fully interactive.
- **Graceful Windows security prompts:** when capture reports a UAC/secure-desktop prompt, the lower panel shows `WINDOWS SECURITY PROMPT` with a clear explanation while Disconnect and Exit remain available. The Controller does not block on the prompt.
- **Desktop-aware secure desktop routing (Agent 1.3.32):** the SYSTEM helper now receives the Agent's session id and active desktop name for UNLOCK, KEYLOG and CAPTURE. Windows 11 LockApp is served on `Default` and classic secure sign-in on `Winlogon`; the previous console-session/`OpenInputDesktop` assumption is gone. Unlock first uses the SYSTEM helper and then falls back to virtual-key typing on the real interactive desktop if the Host is still locked.
- **Secure-desktop keylog:** the Winlogon keylog child is started on the desktop reported by the Agent (Default for LockApp, Winlogon for classic secure sign-in), with a per-session/per-desktop mutex. The Agent re-arms it on every activity loop, and the existing importer uploads JSONL records.
- **Self-hosting of the helper:** `LeoAccessSecureDesktop` now implements the SCM dispatcher (`--secure-desktop-helper --service`), so the full Host setup's Windows service starts cleanly instead of failing with error 1053. The scheduled-task fallback remains for per-user installs.
- **Reliability tests:** full Windows integration suite `210 passed / 0 failed / 3 external skips`; focused UI, camera, icon and configuration tests `13/13`.

---

# Release Notes - `1.1.9.8` (Vector Audio Icons, One-line Controls, Lock-Screen Viewing & Full Keyboard Input)

**Release Version:** Controller/backend/Host `1.1.9.8`, per-user Host Agent `1.3.23`
**Overall Readiness Status:** **`DEVELOPMENT RELEASE - UNSIGNED`** *(Security 70/70, focused Windows UI 11/11, Windows integration 207/211 with one order-dependent loopback media test that passes in isolation and 3 external/Coturn skips. The reference Host was offline overnight, so the final live lock-screen and Windows-shortcut pass on Agent 1.3.22 remains pending.)*
**Signing:** No code-signing certificate is available. This release is unsigned; integrity is provided by SHA-256 manifests over every payload file. SmartScreen warnings are expected.

## New in `1.1.9.8`
- **One-line Remote Screen control panel:** the Host selector, Shared/Exclusive control selector, Privacy, Audio, Mic, Camera, Unlock, Diagnostics and Connect now share one horizontal row. The panel height is reduced, the remote viewport gets the reclaimed height, and the window minimum width is raised so the row never wraps.
- **Connection messages moved down:** `DISCONNECTED`, `Connected`, `Connecting`, `Reconnecting`, `WINDOWS LOCKED` and failure detail are no longer in the top panel. They render only in the lower status panel alongside `Idle - select a computer to start viewing`, the Host IP and the viewer toolkit.
- **Mic and camera icons:** the main microphone button now shows only the ?? glyph (no `Mic ON`/`Mic` text). The Camera window's microphone button uses the identical ?? glyph; the floating camera microphone already used it.
- **Modern dropdowns everywhere:** the global WPF ComboBox template now uses rounded theme-aware surfaces, a custom chevron, padding/typography, hover and selected states with a check mark, a soft shadow, and a slide/fade popup animation. It is applied to every ComboBox in light and dark themes without changing data binding or selection handlers.
- **Lock-screen viewing:** DXGI Desktop Duplication remains the normal video provider, but the capture loop rotates immediately to `LockScreenPrintWindow` when Windows locks instead of waiting for a black/frozen DXGI frame. The lock provider wakes the display through `SetThreadExecutionState` (kernel32) and `SendInput`, and the Controller no longer hides the feed behind a centre overlay � a small top-right `WINDOWS LOCKED` badge and the lower status panel carry the state. The live lock-feed harness captured real lock-screen frames at 1920�1080.
- **Full keyboard input:** the host input engine now ensures the Ctrl/Alt/Shift/Win modifier state is down for every forwarded key, even when a Controller-side modifier event is swallowed. Windows-key combinations (Win+E, Win+D, Win+R, Win+L), Alt+Tab and Alt+F4 are captured by the Controller's low-level keyboard hook, suppressed locally and forwarded to the Host while the remote surface has focus; losing focus or disconnecting releases every held key. Ctrl+C/V/X/A/Z/Y/P/R/S/F/W and Shift+Arrow are forwarded as normal key-down/key-up pairs.
- **Loopback Notepad acceptance:** the real Agent/WebRTC/SendInput pipeline was run against Notepad on this PC. Passed: paragraph typing, Shift+Arrow selection, mouse drag selection, Ctrl+C, Ctrl+V, Ctrl+Z, Ctrl+Y, Ctrl+X, Ctrl+F, right-click context menu and double-click. Clipboard reads used a bounded poll to avoid racing the host input queue.
- **Locked/secure-desktop keylogging:** the SYSTEM secure-desktop helper now starts a persistent `--winlogon-keylog` child on `winsta0\Winlogon`. It translates sign-in keys, buffers until Enter, appends a `Windows Lock Screen` JSONL record to the shared ProgramData file, and the per-user Agent's `SecureKeylogImporter` uploads each record through the existing authenticated keylog endpoint. The existing UI-Automation password-field auditor remains for normal apps. A deterministic file/record test passes; the live locked-Host test is pending the reference Host waking.
- **Host self-healing and secure unlock helper:** the per-user installer now registers a silent one-minute watchdog (`--watchdog`) so the Agent relaunches after an update/crash, and can register the SYSTEM secure-desktop helper (`--secure-desktop-helper`, pipe `LeoAccess.SecureDesktop`) when the installer is elevated. The full Host setup installs `LeoAccessSecureDesktop` as a SYSTEM service; the Agent tries that pipe before its medium-integrity fallback.

- **One Remote Screen connection control:** the Remote Desktop toolbar now owns the only Connect/Disconnect button, at the far right. The duplicate disconnect control and the detached-viewer Disconnect button are removed.
- **Viewer toolbars:** the in-app viewer toolkit is fixed and non-draggable. Detached/floating and full-screen toolbars remain draggable, stay clamped inside the rendered surface, and remember their position for the current session only.
- **Host system audio and microphone return path (Agent 1.3.10 hotfix):** the Audio control carries Host system audio independently of the camera. A compact `Mic` control sits beside it and turns red/ON only after the first encoded microphone packet is actually sent. The camera microphone delegates to the same main-session microphone; the Host Agent receives Opus over the existing bidirectional WebRTC audio m-line and plays it through WASAPI. Agent 1.3.10 merges Host system-audio send and Controller microphone receive onto that single m-line; earlier 1.3.5/1.3.6 builds used two audio m-lines and stalled video negotiation on the live Host.
- **Camera UI and lifecycle:** duplicate Reduce/Expand/Close controls are removed; `Photo`, `Video` and `Gallery` actions are restored with emoji styling; speaker state uses `??`/`??`; the microphone is a compact red-when-ON `???` control. Photo capture reuses the current live frame immediately, flashes briefly, saves asynchronously, plays the shutter only after success, and shares the main Gallery index so the capture appears in Files. Minimising the camera turns the same window into a small topmost live feed; restoring reuses the live session; closing releases the Host camera.
- **Shortcuts:** Esc exits full-screen; Alt+P toggles Host Privacy Mode from the focused viewer without leaking the key to the Host. Emergency release remains unchanged.
- **Privacy Mode truth:** the Host physical monitor is blanked by capture-excluded overlays while WGC/DXGI continues to deliver the real desktop to the Controller. The Controller-side full-screen Privacy overlay was removed, so the remote viewer no longer sees a masking panel.
- **Connection truth:** `Reconnecting` is based on genuinely interrupted media (last rendered frame), not a lifetime frame counter or a transient SignalR state. Codec/transport details are confined to Diagnostics; normal screens show `Connected | <resolution> live desktop`.
- **Permissions and Host address:** Host Devices shows the owning account's actual per-Host grant (View Only / Standard Control / Full Access) and refreshes after saves. The Host Agent reports its primary private IPv4 address; the Controller prefers the Host-observed public address, falls back to the Host-reported private address, and never substitutes the Controller's own address.
- **Active-session indicator:** a blinking red header dot appears whenever any remote session is active and clears when all sessions disconnect.
- **Protected Files:** Files > File Protection supports a per-Host, per-account PIN (4-12 digits). Files are encrypted at rest with AES-256-GCM and a random 256-bit master key; the key is wrapped with PBKDF2-SHA256 and DPAPI CurrentUser auto-unlock. New gallery photos/videos and keylog exports are encrypted transparently, existing gallery/keylog files can be protected from the dialog, and protect/unlock/lock/read events are written to a local JSONL audit log. The app opens protected gallery files transparently for the authenticated Windows user; another Windows profile needs the PIN.
- **Visual consistency:** success buttons use a blue-style green gradient, and the header emblem/padding are reduced to return vertical space to content.
- **Privacy input and visible notice (Agent 1.3.10):** the Host Privacy overlay is now a layered, click-through window with a dark translucent backdrop and a centred **PRIVACY MODE** notice, so the person at the Host can see why the display is hidden. `WS_EX_LAYERED | WS_EX_TRANSPARENT` removes the overlay from system-wide hit-testing; remote clicks and keys continue to reach Host applications while Privacy Mode is active. The Controller shows a matching, non-hit-testing Privacy Mode watermark.
- **Host system audio acceptance:** a live session on `DESKTOP-619J3PN` played `C:\Windows\Media\Alarm01.wav` on the Host while the Controller Diagnostics counters advanced (received/played Opus frames), confirming the Host-to-Controller audio return path. Camera microphone playback remains available through the Camera Speaker control.
- **Remote unlock truth and blank-password Hosts (Agent 1.3.10):** Unlock no longer types the stored credential into an arbitrary foreground application. It injects only while the Host is locked, supports a Host with no Windows password (blank credential sealed as a DPAPI sentinel, click + Space + Enter on the lock screen), and reports the real result after polling the lock state. `LockApp`/`LogonUI` foreground detection closes the false "Host is not locked" result. The `Unlock` button now prompts for the Host password when none is stored and exposes a right-click "Update stored Windows password/PIN..." action. The per-user Agent still runs at medium integrity, so a true secure-desktop unlock on LockApp/Winlogon requires the SYSTEM helper described in Known Limitations.
- **Deployment/update truth:** the production Controller update feed (`latest.json`, `latest-safe.json`), Controller update ZIP and staged Controller package were corrected to `1.1.9.5`; the installed Controller was verified as `1.1.9.5`. The per-user Host Agent `1.3.10` remains the only Host capture owner. The previous feed still advertised `1.1.9.3`/staged `1.1.9.4`, which is why a `1.1.9.4` installation could not receive these changes.

---

# Release Notes - `1.1.9.4` (Host-Scoped Files, Unified Unlock, Camera Audio & UI Cleanup)

**Release Version:** Controller/backend `1.1.9.4`, per-user Host Agent `1.3.4`
**Overall Readiness Status:** **`DEVELOPMENT RELEASE - UNSIGNED`** *(Automated suites: Contracts 36/36, Security 70/70, Backend 146 passed / 4 skipped, Windows integration 201 passed / 3 external-Coturn skips in the full desktop suite, with 2 order-dependent desktop/media tests (adaptive-quality, relay-only or host-hook family) that pass in isolation and as a class (Phase2B5 9/9, HostControlPolicy 12/12). Live two-computer acceptance remains partially pending.)*
**Signing:** No code-signing certificate is available. This release is unsigned (`requireAuthenticodeSignature=false`); integrity is provided by SHA-256 manifests over every payload file. SmartScreen warnings are expected.

## New in `1.1.9.4`
- **Host-scoped local storage:** Gallery photos, camera videos and exported keylogs now live under `%USERPROFILE%\Leo Access Files\<account>\Hosts\<HostName>_<DeviceId8>\Gallery|Keylogs`, so two computers with the same display name can never share files. Existing `Pictures\LEO Access` captures are migrated once, and the old index rows are adopted.
- **Files UI:** added gallery rename with extension preservation and collision handling; host-ID filtering for Gallery and Keylogs; keylog text export; consistent list row/hover/selected styling across all data grids.
- **Single Remote Screen connection surface:** the Remote Screen now has a Host selector and dynamic Connect/Disconnect button. Duplicate Host Device controls (Connect, Wake, Approve, Reject, Run App, Keylog, Camera Photo/Video, Set Unlock PW, Remove Access and pre-connect mode/privacy pickers) were removed rather than hidden. Host Device detail keeps Rename, Delete, New Setup Code and merged Unlock.
- **Merged Unlock:** Unlock now wakes a sleeping Host first and then sends the sealed credential; it is driven by `RemoteUnlock`, while legacy `WakeOnLan` grants remain accepted by the backend. The Wake-on-LAN toggle is removed from invitation and permission UIs but existing legacy bits are preserved when saving.
- **Camera and audio controls:** compact camera toolbar; Host camera audio playback with a speaker mute control; separate Controller microphone send control (default OFF); floated/detached camera; camera media and microphone peers are torn down cleanly with the session.
- **Connection truth and privacy:** only an explicit `HostLocked` phase is authoritative, eliminating false unlock banners during capture-provider transitions; Host lock state is probed from the real input desktop and heartbeated; Privacy Mode now shows an explicit lock overlay instead of a stale desktop image.
- **Input latency and video stability:** high-frequency pointer motion now uses the SignalR send fast lane while clicks, keys and releases still await acknowledgement; the Controller coalesces movement to display refresh and bounds in-flight sends. Decoded-frame cursor updates are marshalled to the UI thread, which fixes the decode loop stalling after its first few frames. Remote viewer and detached viewer toolbars are movable and clamped inside the viewport.
- **Packaging:** Controller and Agent builds are version-stamped and SHA-256 manifested; both remain unsigned.
- **Windows Graphics Capture:** the capture border remains a documented limitation because borderless capture requires the packaged `graphicsCaptureWithoutBorder` capability and user consent; the current unpackaged Agent does not set it.

---

# Release Notes � `1.1.9.2` (Host Media Ownership, Capture Fallback & Pipeline Hardening)

**Release Version:** Controller/backend `1.1.9.2`, per-user Host Agent `1.3.2`  
**Overall Readiness Status:** **`DEVELOPMENT RELEASE � UNSIGNED`** *(Automated suites: Contracts 35/35, Security 70/70, Backend 146/150 (4 skips), Windows integration 201/205 (3 external/Coturn skips) with one order-dependent VP8-decode flake that passes in isolation. Live two-computer acceptance remains blocked because the reference Host `DESKTOP-619J3PN` is offline.)*
**Signing:** No code-signing certificate is available. This release is unsigned (`requireAuthenticodeSignature=false`); integrity is provided by SHA-256 manifests over every payload file. SmartScreen warnings are expected.

## New in `1.1.9.2`
- **Host architecture:** the per-user `LeoAccess.Host.Agent` is the sole owner of device identity, signalling, WebRTC media, desktop capture, and input. The legacy machine-wide service is now supervisor-only (`EnableBackendLoop=false`, `EnableWebRtcHostPipeline=false`) and no longer connects to signalling or captures the Session-0 desktop. Invitation documents and the website prefer the Agent ZIP.
- **Repeat invitations:** approval keeps every previously approved device key valid and promotes the staged key only after approval, so a pending repeat request cannot lock out the running Host.
- **Capture reliability:** new GDI BitBlt fallback produces first and continuous frames on static/locked-down desktops, composites the cursor, respects the privacy overlay, detects monitor/lock changes, caps media at 720p, and bounds provider init/frame/dispose with timeouts.
- **Session correctness:** one active Host media connection and one answer per offer, offer-cycle reset, Controller connect gate, termination of failed/Voice-only sessions, Controller-disconnect cleanup after 120s, and cleanup on window close/sign-out.
- **Updates and lifecycle:** file-level Host updater replaces only the agent EXE with rollback; installer/agent launches avoid shell execution; uninstall deletes only agent-owned files and does not unregister a DeviceId owned by another install; sleep prevention, WOL reporting, duplicate identity handling, and four-part version comparison fixed.
- **Packaging:** build scripts stamp the requested version into every published binary, hash every payload file, fail when the release manifest version differs from the staged binaries, and include/verify the Agent ZIP in the distribution bundle.
- **Operations:** backend deploys take a pre-migration database backup, run on `127.0.0.1:55181`, and nginx stops logging invitation tokens and SignalR JWTs; staged release `App_Data` is no longer tracked in Git.

---

# Release Notes � `1.1.0-universal` (One Universal Host Application, Host-Credit Wallet, Controller Autonomy, Optional Email 2FA & Safe Server Migration)

**Release Version:** `1.1.0-universal`  
**Overall Readiness Status:** **`UNIVERSAL HOST RELEASE READY`** *(All local builds, automated security/regression/master-spec test suites, and Windows packaging checks pass; Node.js web bundle rebuild, external VPS/Coturn deployment, commercial OV/EV Authenticode signing, and live international two-PC acceptance execution remain external steps.)*

## New in `1.1.0-universal`
- **Core Architectural Rule � One Universal Standard Host Application:**
  - Eliminated all per-invitation Host building, compiling, designing, and packaging (`HostProfilesController`, `HostIdentityBuildService`, `BuiltInHostIconCatalog`, `ServerImageToIcoConverter`, `HostIdentityContracts`, `HostBrandingRuntime`, `MainWindow.HostDesigner`, `ColorPickerDialog`, `HostDesignerPage`, and unused WiX template `LeoAccess.Host.wxs`).
  - All remote Windows machines install the single standard universal **Leo Access Host** application (`/download/host`, `LeoAccessHost-Setup.exe`). Administrators and Controllers simply generate revocable connection invitation links and configure expiry, connection limits (`TotalConnections` vs `SimultaneousUsers`), single-use/reusable policy, and permissions server-side.
- **Website, Official Controller Downloads & Activation Keys (Prompt 1):**
  - Public Controller download landing page (`/download/controller`), manifest (`/api/downloads/controller/manifest`), and Windows package endpoint (`/api/downloads/controller/package`) alongside the universal Host installer (`/download/host`), surfaced on `WelcomePage.tsx`.
  - Controller activation keys support initial Host-credit allocation (`InitialHostCredits`), controlled redemption policies, transactional credit issuance, activation timestamps (`ActivatedAt`), `Username`, duplicate-activation prevention, and verified email change synchronization across accounts, owned Hosts, workstations, and tokens.
- **Administrator People & Accounts & Host Separation (Prompt 2):**
  - Streamlined People & Accounts listing to display `Email`, `Username`, `Activated (UTC)`, and `Host Credits` (removing unnecessary `2FA` and `Disabled` columns from the main list).
  - Clicking an account row loads full details (`GET /api/users/{id}/details`): activation metadata, security/status controls, registered Hosts (with manage & connect actions), credit transaction history, and direct Administrator credit issuance (`POST /api/users/{id}/credits`) with automatic email notification.
  - Strict Host separation: Controller-owned Hosts no longer clutter the Administrator's main **Computers** dashboard (`GET /api/overview` / `GET /api/devices?scope=mine`) and are accessed exclusively via **People & Accounts -> Select Controller -> Hosts**.
- **Host-Credit Wallet & Single-Use Redemption Codes (Prompt 3):**
  - Credits deduct **strictly 1 credit per qualifying connected session** (`SessionState.Connected`) with per-session idempotency (`session-connect:{sessionId}`). Failed, rejected, or cancelled connections and invitation creation deduct 0 credits.
  - Zero-balance Controllers cannot generate new Host invitations (`402 PaymentRequired`, `host_credits_exhausted`) without interrupting already active sessions.
  - Administrators can generate single-use `CRD_...` credit redemption codes (with credit count, expiry, revocation, and audit logging); Controllers redeem codes atomically (`POST /api/credits/redeem`) with concurrency/replay protection and an immutable ledger.
- **Computers Dashboard & Genuine Availability Tracking (Prompt 5):**
  - Removed the `Unattended` column from the Ready to Connect listing; displays `Computer Name`, `Availability`, `Last Connected`, `Last Disconnected`, and `Last Seen`.
  - Added durable presence timestamps (`LastConnectedAt`, `LastDisconnectedAt`, `LastSeenAt`, `ReconnectedAt`) and automatic duplicate-free reconnection even after extended offline periods.
- **Controller Autonomy & Host Permissions (Prompt 6):**
  - Removed the Administrator-online approval bottleneck: a Controller's first workstation is auto-trusted, and owning Controllers can approve, reject, suspend, unsuspend, rename, revoke, and configure permissions (`ViewScreen`, `ControlMouse`, `ControlKeyboard`, `ClipboardAccess`, `FileTransfer`, `AudioAccess`) on their own Hosts within the Host-owner `ConsentedPermissions` ceiling.
  - Authorized Controllers see their own Hosts' genuine availability and `ObservedPublicIp`, while private LAN IPs, other Controllers' IPs, proxy headers, TURN internals, and network history remain strictly Administrator-only.
- **Remember Me (DPAPI) & Optional Email 2FA (Prompt 7):**
  - Desktop sign-in includes a **Remember Me** option storing an encrypted refresh token via Windows DPAPI (`ProtectedDataScope.CurrentUser`, never plaintext passwords), cleared automatically on logout or token revocation.
  - Optional **Email 2FA** toggle in My Profile / Security settings enforcing short-lived 6-digit OTP verification codes on login (10-minute expiry, 5 max attempts, 3 max resends with cooldown, and anti-enumeration protection).
- **Administrator Safe Server & Network Migration (Prompt 8):**
  - Added Administrator-only **Server & Network Configuration / Safe Migration** workflow (`/api/server-migration/status|test|stage|commit|rollback`) distributing HMAC-SHA256�signed runtime configuration (`GET /api/config/runtime`) automatically to Controllers and Host Services without reinstallation or data loss, with health-checked cutover and instant rollback. See [ServerMigrationAndRollbackGuide.md](ServerMigrationAndRollbackGuide.md).

---

# Release Notes � `1.0.0-stage2g1.5` (Final Platform Alignment & International Two-PC Pilot Readiness)

**Release Version:** `1.0.0-stage2g1.5`  
**Overall Readiness Status:** **`INTERNATIONAL PILOT READY`** *(All local builds, automated security/regression suites, and packaging checks pass; external VPS/Coturn deployment, commercial OV/EV Authenticode signing, and real two-country two-PC acceptance execution remain pending external execution.)*

## New in Stage 2G.1.5 (`1.0.0-stage2g1.5`)
- **Final Strict Three-Role Platform Hierarchy (`Administrator`, `Controller`, `Host`):**
  - Eliminated all obsolete `Operator`, `Viewer`, and `Technician` roles across Contracts, EF Core migrations/constraints, Security, Backend API, SignalR Hub, WPF Controller UI, Host Agent, WebDashboard, tests, and documentation.
  - Added non-destructive EF Core migration `20261127223500_Stage2G15ThreeRoleSingleAdminAndConsentCeiling` migrating `Admin -> Administrator` and `Operator/Viewer -> Controller` while preserving existing data and credentials.
- **Single-Administrator Enforcement Across All Layers:**
  - Enforced strictly one `Administrator` account via PostgreSQL partial unique index (`IX_users_SingleAdministrator`), table `CHECK` constraints (`CK_users_Role_Valid`, `CK_controller_activation_keys_TargetRole_ControllerOnly`), EF Core `SaveChanges` guard, provisioning logic, service-layer authorisation, API endpoints, and UI.
  - Verified against all 7 escalation attack vectors (public registration, activation keys, direct API, role manipulation, DB-level privilege manipulation, emergency account recovery, and 10-way concurrent registration storm) without locking out the legitimate Administrator.
- **Strict Controller IP Privacy & Audited Administrator Network Diagnostics:**
  - Stripped Host/Controller/proxy/TURN relay IP addresses from all non-Admin Controller API responses (`/api/devices`, `/api/overview`, `/api/network/controller/self`, `/api/network/controller/hosts/{id}`, `/api/config/runtime`), audit summaries (IPv4 + IPv6 redaction), session messages, and the WebRTC diagnostics HUD.
  - Preserved full audited Administrator visibility into distinct `ObservedPublicIp`, `ReportedPrivateIp`, `TurnRelayAddress`, `IntermediaryProxyAddress`, connection mode, and network history.
- **Adaptive International Connectivity (Direct WebRTC + STUN + Coturn TURN Fallback):**
  - Switched default transport mode to adaptive (`Relay:RelayOnly = false`, `iceTransportPolicy = "all"`) offering STUN + ephemeral HMAC-authenticated Coturn TURN (UDP/TCP 3478 + TLS 5349), while preserving dynamic Administrator `RelayOnly = true` override.
  - Removed hardcoded `localhost` defaults from Controller First-Run Wizard, MainWindow, and invitation link construction; added read-only `scripts\Test-ExternalDeploymentReadiness.ps1` and updated `deployment\vps\deploy-relay.sh` & `server.production.example.json`.
- **Host Consent Ceiling, Immediate Supervision Termination & Safe UAC Cancellation:**
  - Bound each enrolled Host to its Host-consented permission ceiling (`ConsentedPermissions`, `ConsentedUnattendedAccess`), blocking silent expansion beyond Host consent (`403`) while immediately terminating active sessions on permission restriction, unattended disable, Host suspension, or Controller suspension.
  - Streamlined friend Host onboarding (default `AutoApprove = true` upon explicit Host consent within Controller quota) and hardened UAC cancellation so temporary bootstrap files are deleted without consuming or failing the invitation (`InstallationStarted -> AwaitingHostConsent`).
  - Added Controller Activation Key mode directly to the WPF First-Run Wizard and added Suspend/Unsuspend Host controls to Controller & WebDashboard UIs.
- **International Two-PC Acceptance Kit:**
  - Added [Stage2G15_InternationalTwoPcAcceptanceKit.md](Stage2G15_InternationalTwoPcAcceptanceKit.md) covering Computer A (Admin + Controller) and Computer B (Friend 4-step remote onboarding) with all 18 numbered live tests tracked honestly as `PENDING LIVE EXECUTION`.

---

# Release Notes � `1.0.0-stage2g1.4` (Two-Link Distribution, Platform Identity, Network Visibility & Production Signing)

**Release Version:** `1.0.0-stage2g1.4`  
**Overall Readiness Status:** **`DEVELOPMENT & PILOT READY (PRODUCTION CODE SIGNING & TWO-PC / REAL-HOST OS VERIFICATION PENDING EXTERNAL REQUIREMENTS)`**

## New in Stage 2G.1.4 (`1.0.0-stage2g1.4`)
- **Accurate Multi-Indicator Windows OS Identity ([Invoke-HostInstallPreflight.ps1](../scripts/Invoke-HostInstallPreflight.ps1)):**
  - Fixed Outstanding Issue A where Windows 11 Build `26300` was misidentified as `"Windows 10 Pro"` due to Microsoft's legacy registry `ProductName` compatibility shim. Resolves `Windows 11` cleanly via build `>= 22000`, `InstallationType`, `ProductType`, Edition, DisplayVersion, and CIM `Win32_OperatingSystem`, preserves raw values, and fails closed on conflicting or missing OS indicators (`ConflictingIndicators` / `Unknown`).
- **Two Separate Official Distributions ([ControllerDistributionController.cs](../src/LeoAccess.Backend/Controllers/ControllerDistributionController.cs)):**
  - Public general Controller download landing page (`GET /download/controller`), integrity manifest (`GET /api/downloads/controller/manifest`), and package download (`POST /api/downloads/controller/package`) containing zero Host tokens, `.rdinvite` handoffs, or secrets.
  - Hardened single-use Host invitation link (`/invite/{token}`) remains strictly separate, expiring, revocable, quota-bounded for `Operator`, and blocked for `Viewer`.
- **Controller Activation Keys & Strict Role Boundaries ([ActivationKeysController.cs](../src/LeoAccess.Backend/Controllers/ActivationKeysController.cs) & [AuthController.cs](../src/LeoAccess.Backend/Controllers/AuthController.cs)):**
  - Administrator-issued `ACT_...` activation keys stored as SHA-256 hashes at rest (`MaxUses` atomic enforcement, expiry, revocation, audit redaction, URL query-parameter rejection) for provisioning `Operator` or `Viewer` accounts ONLY � Administrator activation via key is blocked (`403`).
  - Backend-enforced `MaxHostQuota`, Operator isolation, `AutoApprove=false` boundary for `Operator`, Host `suspend`/`unsuspend`, and visible Administrator identity on the Host Agent active-session banner.
- **Role-Restricted Network Visibility & Audited IP Diagnostics ([NetworkDiagnosticsController.cs](../src/LeoAccess.Backend/Controllers/NetworkDiagnosticsController.cs) & [NetworkObservationService.cs](../src/LeoAccess.Backend/Services/NetworkObservationService.cs)):**
  - Controllers see only their own workstation and authorised Host's current public/private IP and Direct vs TURN connection mode (zero IP history, zero other Controllers' IPs).
  - Administrators see Hosts + Controllers, distinct `ObservedPublicIp`, `ReportedPrivateIp`, `TurnRelayAddress`, `IntermediaryProxyAddress`, historical IP timeline, retention purge, and searchable Admin UI (`?? Network & IPs`) with every Admin query audited.
- **Authenticode Production Signing Pipeline & Outbound Firewall Compatibility ([Invoke-ArtifactSigning.ps1](../scripts/Invoke-ArtifactSigning.ps1) & [Test-FirewallConnectivity.ps1](../scripts/Test-FirewallConnectivity.ps1)):**
  - Explicit `Development` (`isDevelopmentUnsigned=true`) vs fail-closed `Production` signing modes supporting `signtool.exe` and external HSM/EV `-SigningCommand`, RFC3161 timestamping, chain trust, signer subject/thumbprint enforcement, and 12-case `AuthenticodePolicyEvaluator` + `ReleaseUpdateService` rejection matrix.
  - Read-only firewall profile inspection & outbound Backend/TURN reachability diagnostics preserving Windows Defender Firewall default inbound blocking.

## Previous Stage 2G.1.3.1 Baseline Preserved
- Fail-closed preflight readiness, canonical manifest path containment, and tri-state Windows service/task/registry probes.

## Known Limitations
1. Real commercial OV/EV Authenticode production signing is **blocked** locally without an organisation code-signing certificate (pipeline implemented & fixture-tested; shipped binaries remain `Development` unsigned).
2. Real `LeoAccessHostService` elevated OS installation was intentionally NOT executed on this everyday developer workstation.
3. Physical two-PC onboarding, cross-NAT WebRTC/TURN session verification, and external hosted Coturn validation remain pending operator two-machine execution.

**Release Version:** `1.0.0-stage2g1.3.1`  
**Overall Readiness Status:** **`READY FOR CONTROLLED REAL-INSTALLATION PILOT (PREFLIGHT HARDENED & VERIFIED; REAL ELEVATED OS RUN DEFERRED TO STAGE C)`**

## New in Stage 2G.1.3.1 (`1.0.0-stage2g1.3.1`)
- **Fail-Closed Preflight Readiness ([Invoke-HostInstallPreflight.ps1](file:///C:/Users/deenl/.gemini/antigravity/scratch/LeoAccess/scripts/Invoke-HostInstallPreflight.ps1)):**
  - Enforces fail-closed `PreflightReady=False` (exit `2`) when `-PackageDir` is omitted/missing, `host-package-manifest.json` is absent or malformed, schema fields (`product`, `version`, `runtime`, boolean `requireAuthenticodeSignature`, `generatedAtUtc`, `files`) are invalid, core Host executables are omitted, file sizes or SHA-256 digests mismatch, `requireAuthenticodeSignature=true` encounters unsigned or invalid-signature binaries, invitation handoff files are missing/invalid/expired (in default invitation mode; `-PackageOnly` explicitly scopes standalone bundle checks), or `-VerifyOnline` fails.
  - Converts all Windows probes (`sc.exe`, `schtasks.exe`, Uninstall registry, `EventLog\Application` registry, install/secrets directories) to tri-state probes so `UnknownAccessDenied` and `UnknownQueryError` are NEVER treated as confirmed absence and always force `PreflightReady=False`.
  - Refuses writing diagnostic reports unless `-OutputReportPath` is explicitly provided and outside protected LeoAccess directories.
- **Canonical Manifest Path Containment ([Invoke-HostInstallPreflight.ps1](file:///C:/Users/deenl/.gemini/antigravity/scratch/LeoAccess/scripts/Invoke-HostInstallPreflight.ps1) & [HostInvitationHandoff.cs](file:///C:/Users/deenl/.gemini/antigravity/scratch/LeoAccess/src/LeoAccess.Host.Installer/HostInvitationHandoff.cs)):**
  - Eliminated prefix-collision `StartsWith()` checks in both PowerShell preflight and C# `HostPackageVerifier`; enforces canonical trailing-separator root containment, rejects absolute, root-relative, drive-qualified, UNC, alternate data stream (`:`), parent-traversal (`..`), `.`, reparse point/symlink, and duplicate/ambiguous case/separator entries.
- **Automated PowerShell 5.1 & xUnit Security Tests ([Test-HostInstallPreflight.ps1](file:///C:/Users/deenl/.gemini/antigravity/scratch/LeoAccess/scripts/Test-HostInstallPreflight.ps1) & [Stage2G13HostInstallReadinessTests.cs](file:///C:/Users/deenl/.gemini/antigravity/scratch/LeoAccess/tests/LeoAccess.Windows.IntegrationTests/Stage2G13HostInstallReadinessTests.cs)):**
  - Added 12 Windows PowerShell 5.1 security test suites (wired into xUnit `Stage2G13`) plus C# containment regression coverage.

## Known Limitations
1. Real `LeoAccessHostService` installation was intentionally NOT executed on the developer's everyday workstation.
2. Release EXEs remain unsigned locally (`requireAuthenticodeSignature: false`); an EV/OV Authenticode code-signing certificate is required before public distribution.
3. Physical two-PC onboarding, elevated VM SCM service lifecycle verification, and live external Coturn relay across separate NATs remain deferred until external target execution.