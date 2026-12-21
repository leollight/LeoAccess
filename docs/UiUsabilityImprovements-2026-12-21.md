# Leo Access UI and Usability Refresh — 21 December 2026

Branch: `antigravity-remote-fixes`

This document records the second UI/behaviour pass. The production server still runs the
previously deployed `1.1.10.0` build until this worktree is committed, packaged and deployed.

## Camera

- The camera uses a custom `WindowStyle=None` window with one top bar.
- Top left keeps Photo, Video and Gallery. Top centre shows only audio and microphone.
  Top right keeps the live indicator and the two window controls.
- Mini window: Maximise and Close. Full screen: Minimise and Close.
- Close exits the camera. Minimise returns to the mini window. Maximise enters full screen.
- The old floating duplicate toolbar is no longer part of the visible layout.
- The camera stays open until explicitly closed, including while switching pages.

## Remote screen controls

- Detached mini and full-screen viewers show Shared/Exclusive and Privacy Screen at the
  top centre. The controls remain where the user moves them.
- Full screen has a Close Full Screen button at the top right; the mini window uses its
  normal window controls instead of a second Close button.
- Maximising the mini window enters the same full-screen mode as the main application.

## Diagnostics and copy feedback

- The second information panel has Copy Diagnostics, which copies a redacted report with
  live session context, control state, capture/input telemetry and versions.
- Copy, Copy Link, Copy Invites, Copy Report and Copy Diagnostics show a temporary green
  "Copied" state and then restore the original button.
- On the Remote Screen, notifications appear at the top of the screen. Success is green,
  errors are red and information is blue.

## Settings

- Profile is the first Settings section.
- A new administrator-only Server section contains Server & Network Configuration,
  Server Storage and Server Migration.
- Email Configuration and System Diagnostics & Service Health remain administrator-only.
- Keyboard shortcuts are arranged horizontally and wrap onto additional lines. The old
  explanatory paragraph is removed.
- The standalone Test Remote Control card is removed. Test Remote Control is available
  from the Remote Screen Host dropdown. If the Host agent is not present, a top
  notification asks before downloading it and shows download progress. If an update is
  required, the status explains that the test host is being refreshed to match the backend.

## Updates

- The update notification shows version and total size, with Update and Close.
- Update navigates to Software Updates, scrolls to the card, starts the download, shows
  live downloaded/total size, percentage, speed and estimated time remaining, and removes
  the original notification.
- Update Now is hidden when the installed version is current.
- Section-level Refresh/Reload buttons are removed in favour of the main Refresh action,
  which refreshes the current page and preserves the selected page, filters and selections.

## Links, connections and invitations

- Visible row checkboxes and Select All controls are replaced with standard row selection:
  click, Ctrl/Shift and drag across rows.
- Connections columns are Host, Type, Name and Status.
- Delete is allowed only after revocation. Selecting Delete on an active item explains
  that Revoke must be used first.
- Revoke uses the neutral secondary style rather than the old gold/warning style.
- Invitation links have Rename. A host renamed in Host Devices shows the new name in
  Connections. Duplicate names within the same invitation type are rejected with a clear
  message (case-insensitive).
- Revoking an invitation link blocks only future connections; active connections stay
  active. Revoking a connection disconnects it, revokes the device and requires a new
  invitation. The Host agent runs its authorised uninstall cleanup after a device revoke.
- Create Invites is beneath Build Host Invitation on the left. The preview panel is on the
  right with a taller document viewport, and its heading switches between Document Preview
  and Meeting Preview.
- The selected invitation type no longer switches back to Documents after a background
  refresh. Changing between Documents and Meeting Invites keeps the user's choice until
  they change it.
- Selecting one invite shows its preview and editable permissions for future connections,
  with Save Changes appearing only after a change. Selecting one connection shows its
  preview but keeps permissions read-only. Multiple selections clear the preview/details.
- Clipboard is no longer a permission toggle. Existing grants are preserved, and new
  invitations keep clipboard as an implicit capability.
- The false "Access to this computer was revoked" notice is limited to actual
  device/session revocations.

## Overview, Help, Top Up and administrator contact

- Recent Funding History is a clickable heading that opens a separate transaction window.
  The Overview wallet card stays compact.
- Help content uses the current Top Up, Host state and Privacy Screen wording.
- Top Up uses Email Admin and WhatsApp. The Back button is removed.
- Contact Administrator uses Email Administrator and a green WhatsApp button.
- The primary administrator can set the administrator email address and WhatsApp number
  in Settings > Server. The backend enforces primary-administrator authorisation.
- The activation-code screen offers Email Admin and WhatsApp using the configured contact
  details.

## Server storage

- Categories now reconcile to the actual used volume: Database, Application, Backup,
  Temporary files, and Operating system & other.
- Usage History is hidden.
- Clean Temporary Files removes only app-owned temporary files older than one hour.
- The storage dashboard, cleanup endpoint and legacy storage endpoint are administrator
  only in the API. A warning is shown from 50% used, with percentage and free space.
- The main Refresh action reloads the storage card instead of a card-level Refresh button.

## Domains

- The Controller default and legacy endpoint migration use
  `https://connect.leoaccess.online`.
- Production deployment must set `Relay:PublicBaseUrl` to the public domain so invitation
  links, update downloads and account emails never expose the raw server IP.

## Verification

- Full local suite: 542 passed / 7 skipped / 0 failed.
- Debug and Release solution builds: 0 warnings / 0 errors.
- New backend coverage: case-insensitive duplicate link names, rename, link-only revoke
  preserving an approved Host, delete-after-revoke, future-only permission changes,
  administrator contact persistence and 50/90% storage thresholds.

## Known verification limits

- The hardware cursor and every third-party capture path cannot be proven from unit tests
  alone. Privacy Screen should receive the documented two-computer physical test before
  claiming complete cursor isolation.
- No code-signing certificate is available; packages remain development-unsigned.
