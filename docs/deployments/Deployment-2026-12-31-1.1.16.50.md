# Deployment 2026-12-31 — 1.1.16.50

Small follow-up to `1.1.16.49`.

- Gallery refresh clears selection when the preferred renamed path is gone
  instead of falling back to an unrelated row index.
- `KeylogWindow` applies the active Controller theme to its own resources.
- Host feed remains `1.3.108`; landing page untouched.

## Verification

- Build: 0 warnings / 0 errors.
- Targeted WPF selection/navigation tests: 17 passed.
- Full Windows suite on the preceding selection batch: 274 passed, 3 skipped.
- Release gate after deployment: backend/controller `1.1.16.50`, host `1.3.108`.

## Rollback

- `/opt/leoaccess/app-pre-1.1.16.50-<stamp>`
- `/opt/leoaccess/backups/packages-1.1.16.50-<stamp>`
- `/etc/leoaccess/leoaccess.env.pre-1.1.16.50`
