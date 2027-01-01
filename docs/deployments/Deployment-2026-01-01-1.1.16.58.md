# Deployment 2026-01-01 - 1.1.16.58 (Controller selection fix)

Focused Controller follow-up for invitation-list selection, checkbox
deselection, multi-select refresh persistence, and scroll anchoring. The Host
feed remains `1.3.114`.

## Live versions

- Backend `/api/health`: `1.1.16.58`, healthy, database ready.
- Controller feed: `1.1.16.58`
  - Update ZIP SHA-256 `63eacf29d33f1df26b75faf2bb1d38f122e555fdff09cbd7c602890915e34d64`
  - Setup ZIP SHA-256 `194ff14caacd9fb543ab7d9ddd3dbfd68b2b28cdf619247db8ec3829e2e08398`
- Host feed: `1.3.114` (unchanged)
  - Agent ZIP SHA-256 `1c713483c921114a3bc1c21cb2a7e5ae89c04d39b395965d32ad685f665ed90c`

## What changed

- Collapsed the 520px document-preview container until Preview Document is
  explicitly clicked, preventing the Invites table from jumping when a DOCM row
  is selected.
- Replaced raw scroll-offset restoration with visual-anchor preservation around
  `InvitationLinksSection`.
- Suppressed `RequestBringIntoView` for invitation rows and checkboxes.
- Deferred preview-panel mutations until after the mouse-down event settles.
- Prevented plain row clicks from becoming WPF drag-range selection.
- Fixed sticky `CenteredDataGrid` selection preservation and added
  `ClearSelectionAndMemory`.
- Removed the competing auto-reselect path for both invitation grids.
- Made checkbox selection one-way bound, updated active-grid tracking, and
  synchronized/cleared the Shift anchor.
- Removed duplicate/dead invitation click handlers.

## Local Controller

- Updated in place to `1.1.16.58` and relaunched.

## Verification

- Build: 0 warnings / 0 errors.
- Backend suite: **203 passed, 4 skipped**.
- Contracts suite: **63 passed**.
- Security suite: **97 passed**.
- Windows integration suite: **320 passed, 3 skipped**.
- Production release gate passed for backend/Controller `1.1.16.58` and Host
  `1.3.114`, including package sizes and SHA-256 values.

## Rollback

- Backend tree: `/opt/leoaccess/app-pre-1.1.16.58-20270101T182415Z`
- Packages: `/opt/leoaccess/backups/packages-1.1.16.58-20270101T182415Z`
- Previous Controller setup remains in the backup package directory.
- Host feed and Host package were not changed by this release.

## Notes

- This is backend-binary/version plus Controller-package/release-feed only.
  Host `App_Data/HostInstaller` was intentionally left untouched.
- No database schema migration was required.
