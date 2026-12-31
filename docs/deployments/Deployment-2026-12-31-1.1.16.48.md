# Deployment 2026-12-31 — 1.1.16.48

Selection, highlight, and column correctness batch for `LeoAccess.Controller`.
Landing page and Host feed are unchanged (`1.3.108`).

## Selection correctness

- `DataGridColumnHeader` is no longer treated as a generic button: sortable
  headers perform native sorting, and Invitation headers clear the preview.
- `UsersList` no longer re-enters and collapses its own detail pane on a
  transient refresh; it restores by id and never falls back to a neighbour row.
- Users and email-template selection handlers now use monotonic versions and
  ignore stale async responses.
- Unsaved Host and account permission edits are guarded on row switches **and**
  empty-space deselection.
- Empty-space cleanup now includes `HostLifecycleGrid`, clears invitation
  composer/preview state consistently, and treats `SelectedUserHostsList` and
  `EmailTemplateVariablesList` as scoped surfaces.
- `RestoreSelectorSelection` clears missing selections instead of jumping to an
  unrelated index.
- Funding history clears the opposite grid; Keylog windows support empty-space
  deselection; keylog context menus unselect on empty space.
- Admin funding actions require exactly one selected row; Overview Connect is
  disabled until one row is selected.

## Highlight, focus, and theme

- Added theme-aware brushes for hover, selected, selected-hover, inactive
  selection, selected border, and column headers in both light and dark themes.
- Selected rows get a left accent border; focused cells no longer draw the
  default dotted rectangle.
- Added a global `ListBoxItem`/`ListViewItem` style with dark/light selection
  states; Notifications cards are transparent so selection is visible.
- `FundingHistoryWindow` receives the active theme when opened.
- ComboBox selected+hover now has a distinct visual state.

## Columns

- DataGrids now allow user sorting and column resizing; header hover and
  sort-direction styling are present.
- The funding Amount column keeps wrapping/vertical alignment.
- Funding host-query text no longer swallows row selection.
- Gallery rename preserves the renamed file path instead of an index.

## Verification

- Build: 0 warnings / 0 errors.
- Targeted WPF smoke tests: 17 passed.
- Full Windows integration suite: 274 passed, 3 skipped on rerun.
- Host feed remains `1.3.108`.

## Live verification

- Deployed at `20261231T184300Z`; release gate passed:
  `backend=1.1.16.48 controller=1.1.16.48 host=1.3.108`.
- Local Controller updated to `1.1.16.48`.
- Landing page remains the unchanged 4,300-byte document.
- Full Windows integration suite: 274 passed, 3 skipped.
- 18 Phase 1 indexes remain present.

## Still deferred

- Full multi-select restoration via key sets for all Extended grids.
- Complete `RestoreSelections` coverage for every secondary grid.
- Custom sort chevron/column-header template and per-column ellipsis policy.
- KeylogWindow theme injection (window is not currently opened from the main
  Controller flow).
