# Leo Access UI and Usability Improvements

Date: 20 December 2026
Branch: `antigravity-remote-fixes`

## Completed

### Connections, links, and refresh behavior

- Connections and invitation-link lists use standard extended row selection: click,
  Ctrl/Shift and drag across rows. Visible checkboxes and `Select All` were removed in
  the 21 December follow-up.
- Each list keeps a live selected-item count.
- Bulk revoke and delete actions show a confirmation preview before running.
- Automatic refreshes no longer emit a "Refreshed" status banner. The banner is
  emitted only from the manual Refresh action.

### Connection status

The remote status panel now uses plain states:

- `Offline`
- `Connecting`
- `Connected`
- `Locked`
- `Asleep`

`Host is offline at the moment.` is shown for unavailable hosts. Session
rejection details, HTTP codes, and exception names are passed through the friendly
error mapper. The Host IP is displayed in a larger, bold accent style.

The Windows-lock overlay uses `Locked` rather than the old uppercase banner.

### Remote screen layout and branding

- The remote control and status bars use compact heights, leaving more space for
  the live screen.
- The header emblem and wordmark retain their existing sizes; the wordmark is
  bottom-aligned with the emblem.
- The sign-in emblem/wordmark spacing is retained from the approved branding
  layout.

### Camera

- The camera opens as a small floating window over the remote screen, positioned
  near the lower-right of the main window.
- The 21 December follow-up replaced the old overlaid duplicate toolbar with one
  custom top bar shared by mini and full-screen modes.
- The floating and full toolbar both provide a maximize/restore control; Escape
  restores the floating window.
- The Camera toolbar button changes visual state and tooltip while the camera
  window is open.
- Camera errors use plain-language messages.

### Microphone

- The remote-screen and camera interfaces use the same microphone glyph.
- ON uses the red danger button surface with no strike-through.
- OFF uses the neutral secondary surface with a diagonal strike-through.
- Remote-screen microphone state is now updated from the actual live microphone
  state, not only from the button style.

### Host devices

- Status filter: `All`, `Online`, `Offline`, `Revoked`.
- Concise state labels: `Online`, `Offline`, `Locked`, `Connected`.
- `Connected` is driven by the active remote-screen session.
- Columns are `Name`, `State`, `IP Address`, `Permission`, `Last seen`.
- Online hosts show the current date/time; offline hosts show the latest
  recorded online timestamp.
- Host details use `Unlock settings` and no longer show a separate Unlock action.

### Dates, files, search, storage

- User-facing dates use `dd/MM/yyyy` through `DisplayTime` and related display
  properties.
- Gallery `File Protection` is labelled `Encrypt`.
- A host-selection dropdown sits beside the Gallery and Key Log controls and
  filters both views.
- Search fields use the shared rounded outlined search style.
- Settings includes the Server Storage dashboard: total/used/available capacity,
  used percentage, application/database/backup/temporary categories, and history.

## Verification

- Release build: 0 warnings / 0 errors.
- Full .NET suite: 531 passed / 7 skipped / 0 failed (after the security corrections).
- UI-targeted tests cover multi-select columns, microphone pixel state, camera
  floating/restore and toolbar state, friendly status translation, meeting-link
  creation/selection, and storage dashboard service behavior.
- Deployed to production on 20 December 2026 as Controller/backend `1.1.10.0`
  with Agent `1.3.33`; the public update ZIP matched its published SHA-256.
  Deployment details are in `docs/deployments/Deployment-2026-12-20-1.1.10.0.md`.

## Notes

- The camera and microphone visual work builds on the existing controller UI and
  does not change the WebRTC media protocol.
- The storage dashboard remains server-portable; category paths are resolved by
  the backend rather than hard-coded in the Controller.
