# Deployment 2026-12-31 — 1.1.16.47

Follow-up to the Phase 1 batch.

The 32-bit renderer path originally selected `PixelFormats.Bgra32`. Windows
cursors drawn by `DrawIconEx` can carry alpha 0 in legacy icons, which would
make the cursor transparent in an alpha-aware `WriteableBitmap`. The renderer
now uses `PixelFormats.Bgr32`; WPF still takes the fast 32-bit upload path and
ignores cursor alpha.

Host feed remains **1.3.108**; this release changes the Controller, backend
version stamp, and release manifest only.

## Verification

- Build: 0 warnings / 0 errors.
- Renderer WPF test: passed with `PixelFormats.Bgr32`.
- Full Windows suite: 274 passed, 3 skipped (clean rerun).
- Release gate: backend/controller `1.1.16.47`, host `1.3.108`.
- Landing page untouched.

## Live verification

- Deployed at `20261231T173007Z`; release gate passed:
  `backend=1.1.16.47 controller=1.1.16.47 host=1.3.108`.
- `/api/health` returns `Content-Encoding: gzip`.
- Landing page remains the unchanged 4,300-byte document.
- Local Controller updated to `1.1.16.47`.

## Rollback

- `/opt/leoaccess/app-pre-1.1.16.47-20261231T173007Z`
- `/opt/leoaccess/backups/packages-1.1.16.47-20261231T173007Z`
- `/etc/leoaccess/leoaccess.env.pre-1.1.16.47`
