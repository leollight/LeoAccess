# Deployment 2026-12-31 — 1.1.16.46 / Agent 1.3.108

## Scope

Phase 0 + Phase 1 performance batch. The web landing page and landing-page
static serving/caching are intentionally unchanged.

## Phase 0

- Added `LeoAccess.Media` and `LeoAccess.Backend` `System.Diagnostics.Metrics`
  instruments for cursor compositing, VP8 decode/reset, render cost, invitation
  listing, and remote-input forwarding.
- Added runtime switches:
  - `LEOACCESS_MEDIA_CURSOR_REGION`
  - `LEOACCESS_MEDIA_RENDER_BGRA32`
  - `LEOACCESS_MEDIA_VP8_RESET_KEYFRAMES`
- Baseline matrix and collection commands are in
  `docs/performance/Phase0-Baseline.md`.

## Phase 1

- `GdiCursorCompositor`: hidden/off-screen cursor early return, cached cursor
  hotspot/size, and a 256×256 scratch DIB that copies only the cursor rect
  instead of two full frames.
- `Vp8DecoderCore`: resets the codec only on the first keyframe, dimension
  change, malformed keyframe, or previous decode failure; periodic keyframes
  reuse the reference buffers.
- `RemoteVideoRenderer`: BGR24→BGRA32 conversion on the media thread with
  pooled buffers, then direct `WriteableBitmap` upload (feature-switchable).
- `InvitationsController.ListInvitations`: removed two duplicate Devices
  queries and derived used-by/simultaneous devices from the single token-device
  read.
- `Program`: `AddDbContextPool` with 128 pooled contexts; tests replace it with
  a pooled in-memory context.
- `EffectiveRelayService`: read-only deployment settings query uses
  `AsNoTracking`.
- Nginx: API-only upstream keepalive and JSON gzip; invitation/install routes
  use the same keepalive upstream. Landing-page root and static caching are
  untouched.
- PostgreSQL: idempotent `CREATE INDEX CONCURRENTLY IF NOT EXISTS` script at
  `deployment/vps/postgres-indexes-1.1.16.46.sql`, including trigram indexes
  for audit search.

## Verification

- Build: 0 warnings / 0 errors.
- Contracts: 52 passed.
- Security: 96 passed.
- Backend: 200 passed, 4 skipped.
- Windows integration: 274 passed, 3 skipped on the clean rerun. The first run
  hit the known CLR/WPF teardown assertion after 237 tests; the rerun completed
  all 277.
- Production indexes applied successfully with `psql` and
  `CREATE INDEX CONCURRENTLY`.
- Live API gzip verified: `/api/health` returns `Content-Encoding: gzip`.

## Live verification

- Deployed at `20261231T171631Z`; release gate passed:
  `backend=1.1.16.46 controller=1.1.16.46 host=1.3.108`.
- Production now has 18 Phase 1 indexes; creation used
  `CREATE INDEX CONCURRENTLY IF NOT EXISTS` and completed without downtime.
- `/api/health` returns `Content-Encoding: gzip`; the landing page still
  returns the unchanged 4,300-byte document.
- First Windows integration run hit the known CLR/WPF teardown assertion after
  237 tests; the clean full rerun passed 274/277 (3 skipped).
- Disk-space failure during the first `.46` deploy was corrected by pruning the
  obsolete `.37`/`.38` rollback sets and the failed partial copies. `.40` and
  later rollback sets remain.
- A fresh two-hour repair invitation (`INV_i4js…`) was created after this
  deploy for the offline Host.

## Rollback

- `/opt/leoaccess/app-pre-1.1.16.46-20261231T171631Z`
- `/opt/leoaccess/backups/packages-1.1.16.46-20261231T171631Z`
- `/etc/leoaccess/leoaccess.env.pre-1.1.16.46`
- Nginx config backup: `/etc/nginx/sites-enabled/zz-leoaccess.bak-phase1-<stamp>`
