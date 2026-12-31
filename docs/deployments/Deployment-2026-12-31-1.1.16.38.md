# Deployment Record - 31 December 2026 (1.1.16.38 / Host Agent 1.3.103)

## Release

- Backend: `1.1.16.38`
- Controller: `1.1.16.39` (permission-editor hotfix)
- Host Agent feed: `1.3.103`
- No database migration was added.

## Fixes

- Invitation supersession is owner-scoped and hardware/token-scoped. `Failed` and
  `AwaitingHostConsent` reports no longer disable an earlier invitation; connected
  tokens are only revoked after the newer invitation enrols the same device. Superseded
  incomplete tokens are marked `Failed` and `RevokedAt`/`system: superseded` so they are
  hard-stopped and directly deletable.
- Secure-desktop helper installer creates the service on fresh machines, rolls back the
  previous binPath and folder if the new helper fails to start, prunes all but the active
  and one previous version, and self-cleans its elevated task/VBS.
- Linux cleanup protects the newest legacy `packages-*` backup via mtime fallback.
- Host config and device identity use separate cross-process mutexes; identity writes are
  atomic and `Update(...)` provides read-modify-write transitions.
- WASAPI capture uses pooled packet buffers and a fixed circular PCM accumulator; both
  loopback and microphone paths no longer allocate per packet or shift a List.
- Controller update checks/downloads share one pooled `HttpClient` with per-call 15s /
  15min cancellation.
- Legacy `StartCameraStream` hub method and `AllowLegacyCameraStart` configuration are
  removed.
- Server Storage KPI tiles are equal-width, compact and vertically centred; the pie
  chart has a thin white used/free divider and animated hover slices with GB/% tooltips.
- Link permission editing no longer shrinks the account ceiling when a View Only bundle
  is selected; upgrading a link back to Full Access preserves every permission checkbox.

## Cutovers

- `Security__RequireStepUpForSensitiveOperations=true` is live; `/api/health` reports
  `stepUpEnforced=true`.
- Legacy `StartCameraStream` was removed and `Security__AllowLegacyCameraStart` was
  deleted from the production environment.
- Fail-closed `SecureDesktopClientTrust` remains pending until every elevated Host is
  confirmed on `1.3.103+` with `secure-desktop-clients.json` present.

## Backup and rollback

- Previous application tree: `/opt/leoaccess/app-pre-1.1.16.38-20261231T014507Z`
- Previous package directories: `/opt/leoaccess/backups/packages-1.1.16.38-20261231T014507Z`
- Previous environment file: `/etc/leoaccess/leoaccess.env.pre-1.1.16.38`
- Database dump: `/var/backups/leoaccess/leoaccess_prod-post-1.1.16.38-20261231T014922Z.dump`
- Binary rollback tree: `/opt/leoaccess/app-bak-1.1.16.37-20261231T014507Z`
- Controller package hotfix backup: `/opt/leoaccess/backups/packages-1.1.16.38-controllerhotfix-20261231T020749Z`
- Controller `.39` hotfix backup: `/opt/leoaccess/backups/packages-1.1.16.39-controllerhotfix-20261231T022544Z`

## Package hashes

- Controller update ZIP: `84,645,941` bytes,
  SHA-256 `67518b5f7c0e3f75a8fc82766545e3f8ff1ae04264ab1812a0f122439eeac4f3`
- Controller setup ZIP: `152,047,276` bytes,
  SHA-256 `92506e55e7f975771918e0272ecaa1be3035e11c580b0affb22771aa409600ba`
- Host Agent ZIP: `150,667,935` bytes,
  SHA-256 `e50c93e50f0005dd4130360828548558a385349ca18dfd08f282561a81110e26`
- Host setup EXE: `232,529,332` bytes,
  SHA-256 `06f17b70812ed468d073a99e6136dbd8cb92c99d3441f62123a32b2df6bd605d`

## Verification

- `dotnet build LeoAccess.sln -c Release`: 0 warnings, 0 errors.
- Clean full run: Backend 200 passed / 4 opt-in skipped; Windows integration 272 passed /
  3 opt-in skipped; Security 95 passed; Contracts 52 passed.
- Final post-fix rerun: Backend 200 passed / 4 skipped; Windows 271 passed / 3 skipped;
  Security 94 passed / 1 transient VP8 failure; Contracts 52 passed. Both transient
  failures passed immediately in isolation; focused `.38` tests passed 7/7 and 17/17.
- Storage helper shell harness: passed (legacy package fallback and 30-minute guard).
- Production release gate: passed
  (`backend=1.1.16.38 controller=1.1.16.39 host=1.3.103`); health confirms
  `stepUpEnforced=true`.
- Public downloads verified byte-for-byte: Host Agent ZIP `150,667,935` bytes
  SHA-256 `e50c93e5…110e26`; Controller update ZIP `84,645,941` bytes
  SHA-256 `67518b5f…eac4f3`.
- Live Host rollout: `DESKTOP-619J3PN` was offline at deploy time
  (`AppVersion 1.3.101`, last online `2026-12-30 21:25Z`); real Host
  update/secure-desktop unlock verification is pending its next online connection
  with a `1.1.16.38` Controller.
