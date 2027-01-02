# Deployment 2026-01-02 - Controller 1.1.16.63

Controller-only release for the verified UX fixes. Backend remains
`1.1.16.62`; Host agent remains `1.3.118`.

## Live versions

- Backend `/api/health`: `1.1.16.62`, healthy, database ready.
- Controller feed: `1.1.16.63`
  - Update ZIP SHA-256 `895bf3bcb03501e5972ccc018ac38d7454e975da83d1a917a0dbe217a189a431`
    (84,708,886 bytes, public download verified)
  - Setup ZIP SHA-256 `f10a690547eca6e7ad3012d703a3a5e6552d693c4308e5872e54f237b19a2c8f`
    (152,116,073 bytes, public download verified)
- Host agent feed: `1.3.118` (unchanged)
  - Agent ZIP SHA-256 `326faf80e3d7ae2290bcbaddb7cd43955c9a2ce6ec211f80ec08710e8ff5de22`

## What changed

- Invitations: a background refresh that re-selects the same row no longer
  rebuilds the editor or closes the PDF preview. Unsaved edits survive, and the
  preview only resets on a different selection, deselection, or explicit
  regeneration. Preview navigation now ignores stale/`about:blank` events and
  uses a unique temp filename per load.
- People & Accounts: the Host action buttons stay collapsed until a Host row is
  selected, and collapse immediately when the account changes, is cleared, or is
  deleted.
- Shortcuts: cards can be dragged with the pointer; the drag shows an animated
  ghost/placeholder swap and persists the new order. Each tile has a coloured
  accent and a bold title.
- Text fields: double-click selects the whole value in single-line text boxes
  and password boxes instead of a word.
- Funding audit: removed the redundant checkbox column; reversed transactions
  show their status in danger red.
- Camera: removed panel-wide chrome caption hit-testing. The floating camera can
  be dragged from its surface, with the resize border and controls still
  interactive. Its last floating position and size are saved and restored.
- Gallery: Open Folder follows the selected Host, follows the Host filter when
  nothing is selected, and disables itself when files from multiple Hosts are
  selected.
- WhatsApp: replaced the MDL2 glyph with a reusable vector `WhatsAppIcon`
  control in every WhatsApp surface.

## Verification

- Final build: 0 warnings / 0 errors.
- Windows integration: **342 passed, 3 skipped**.
- Contracts: **63 passed**.
- Security: **97 passed**.
- Backend: **207 passed, 4 skipped**.
- Public Controller feed, update ZIP hash and setup ZIP hash verified after
  deployment.
- Production release gate passed for backend `1.1.16.62`, Controller
  `1.1.16.63`, and Host `1.3.118`.
- `/api/health` remained healthy with database ready.

## Local Controller

- Updated in place to `1.1.16.63` and relaunched.

## Disk cleanup

- Before: 28 GB used, 17 GB available, 63%.
- After safe cleanup: 8.4 GB used, 36 GB available, 20%.
- After the deployment rollback backup: 9.4 GB used, 35 GB available, 22%.
- After removing the deploy staging directory: 8.9 GB used, 36 GB
  available, 21%.
- Full removed-path list:
  `docs/deployments/Cleanup-2026-01-02-1.1.16.63.md`.

## Rollback

- Controller backup:
  `/opt/leoaccess/backups/packages-1.1.16.63-controller-20270102T113101Z`
  (486 MB)

## Notes

- No backend, database schema, Host agent, or web-dashboard changes.
- Existing Host-side UIPI/WSH fixes remain on `1.3.118`.
