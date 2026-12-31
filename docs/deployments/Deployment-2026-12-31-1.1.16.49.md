# Deployment 2026-12-31 — 1.1.16.49

Controller selection/theme refactor. Landing page and Host feed (`1.3.108`)
are unchanged.

## Headers and columns

- `AppDataGridStyle` keeps sorting, resizing, and reordering disabled.
- `DataGridColumnHeader` uses a minimal inert template: no hover/pressed
  state, no sort glyph, no pointer cursor; header clicks never change
  selection or preview.
- Added fixed-width leading checkbox columns to all Extended grids.

## Selection

- Row checkboxes toggle without clearing other rows; Shift+Click selects a
  range; Ctrl+Shift+Click appends.
- Single-mode grids support Ctrl+Click on the selected row to clear it.
- `CenteredDataGrid.SelectionKeyPath` preserves selected IDs across live
  item refreshes and never falls back to a neighbour index.
- Scoped master/detail groups keep parents selected (inactive focus):
  `UsersList`/`SelectedUserHostsList`, `EmailTemplatesList`/
  `EmailTemplateVariablesList`, `InvitationsList`/`HostLifecycleGrid`.
- Unsaved Host/account permission edits are guarded on row switches,
  Ctrl+Click, Esc, empty-space clicks, and section navigation.
- Keylog right-click selects rows; empty/header right-click clears and
  suppresses stale context menus.
- Keyboard: Esc clears selection after closing popups palettes, Ctrl+A selects
  all in Extended grids, Enter activates Devices/Gallery/Online rows, Delete
  invokes the relevant delete action. Native DataGrid arrows/Home/End/Page and
  Shift+F10 remain active.

## Theme

- Added inactive-selection border and keyboard focus-ring brushes.
- Row/list focus rings are row-level; per-cell dotted focus is suppressed.
- Global ListBoxItem/ListViewItem states fixed for dark theme.
- Notifications cards are transparent and clear selection when the popup closes.
- Funding history receives the active theme.

## Verification

- Build: 0 warnings / 0 errors.
- Targeted WPF selection/navigation smoke: 17 passed.
- Full Windows integration suite: 274 passed, 3 skipped.
- Host feed remains `1.3.108`.

## Rollback

- `/opt/leoaccess/app-pre-1.1.16.49-<stamp>`
- `/opt/leoaccess/backups/packages-1.1.16.49-<stamp>`
- `/etc/leoaccess/leoaccess.env.pre-1.1.16.49`
