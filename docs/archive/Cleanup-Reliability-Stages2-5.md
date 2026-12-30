# Reliability, performance and deployment cleanup (Stages 2–5)

**Status:** source cleanup on `antigravity-remote-fixes`; not deployed and no
production database migration applied. See
[Cleanup-Verification-2026-12-29.md](Cleanup-Verification-2026-12-29.md) for the
build, test and release-gate evidence.

## Stage 2 — reliability

- `StorageStatusService` now drains the OS-cleanup helper's stdout and stderr
  concurrently and waits with both a 180-second timeout and request cancellation,
  so a chatty helper can no longer deadlock or pin a request indefinitely.
- `DocumentConversionService` bounds concurrent LibreOffice conversions
  (`Documents:MaxConcurrentConversions`, default 2, range 1–8) with a bounded queue
  (`Documents:ConversionQueueTimeoutSeconds`, default 30). Capacity exhaustion returns
  HTTP 429 instead of unbounded process fan-out; genuine conversion failures keep the
  existing 400/503 responses.
- `HostUpdateLauncher` drains redirected `schtasks` pipes concurrently, rejects
  non-HTTPS/malformed `--server` values before relaunch, and copies the tray icon
  once instead of twice.
- `SignallingHub` device-command callers now expire after five minutes and are
  removed when the caller disconnects, preventing a Host that never reports a result
  from leaking connection IDs.
- Controller and Host SignalR connections use a capped infinite retry policy, so a
  laptop sleep or long outage no longer exhausts the short default reconnect list.
- `UnlockManager` serialises unlocks with an async gate and uses cancellable waits
  instead of blocking a thread while holding a monitor.

## Stage 3 — performance

- Device-presence and audit-throttle caches are pruned; keystroke cleanup uses
  `ExecuteDeleteAsync` on relational providers and an `At` index backs the cutoff
  query.
- Controller package downloads and universal/provider invitation ZIPs are built on
  temporary files and streamed, rather than buffering the whole package in memory;
  the invitation artifact hash is computed from the finished file.
- The VP8 encoder reuses an exact-sized I420 scratch buffer when adaptive resolution
  leaves the main scratch larger than the frame.

## Stage 4 — maintainability

- Removed the unused legacy directory-level `BuildUpdaterScript` (`robocopy /MIR`).
  Production has used the file-level updater for the shared ProgramDir since the
  single-file agent change; only a test referenced the legacy helper. The test now
  covers the production `BuildFileUpdaterScript`, HTTPS `--server` propagation and
  rejection of plain-HTTP server URLs.
- WPF `async void` audit: 122 handlers are UI event handlers. There is no async work
  in constructors or background threads. `MainWindow_Closing` explicitly cancels the
  first close, awaits cleanup and re-closes; `App.OnStartup` installs
  `DispatcherUnhandledException`, `AppDomain.UnhandledException` and
  `TaskScheduler.UnobservedTaskException` handlers before window creation. No
  unobserved-exception hole was found. Rapid double-clicks can still overlap
  individual command handlers; adding per-handler re-entrancy guards is deferred
  because it changes UI enablement behaviour and needs interactive verification.
- The two `InfiniteHubRetryPolicy` copies are intentionally project-local: Controller
  and Host.Agent do not share a transport assembly, and adding a SignalR client
  dependency to Contracts would push it into the backend. Consolidation is deferred
  until a shared transport project exists.

## Stage 5 — deployment safety

- `deployment/vps/deploy-backend.sh` now publishes to a staging tree, stops the
  service, takes the pre-migration backup, applies migrations, and only then swaps
  the live binary tree. Persistent `App_Data` lives at
  `/var/lib/leoaccess/App_Data`; the live tree links to it, while rollback
  trees are binary-only. The EXIT cleanup trap can never delete the only copy of
  installers, feeds or history.
- A one-time deploy migration copies legacy in-tree `App_Data` to the persistent
  directory, verifies file/byte counts, and keeps the old tree as a recovery copy.
- A failed migration restarts the previous backend. A failed start or `/api/health`
  probe restores the previous binary tree without touching persistent data. The
  three newest `app-pre-*` trees are retained; older ones are pruned.
- The script no longer overwrites a Certbot-managed Nginx site. An existing site
  that listens on 443 is preserved; `LEOACCESS_FORCE_NGINX=1` is required to replace
  it with the HTTP-only bootstrap template.
- The backend unit has `NoNewPrivileges=true`, `RestrictSUIDSGID=true`, and writes
  only to `/var/lib/leoaccess` and `/opt/leoaccess`. OS-cache cleanup moved from
  passwordless `sudo` to the root-owned `leoaccess-system-clean.socket` service.
- `docs/VpsDeployment.md` and `docs/DeploymentChecklist.md` document the staged
  deploy, HTTPS preservation and post-deploy health verification.
- The script no longer overwrites a Certbot-managed Nginx site. An existing site
  that listens on 443 is preserved; `LEOACCESS_FORCE_NGINX=1` is required to replace
  it with the HTTP-only bootstrap template.
- `docs/VpsDeployment.md` and `docs/DeploymentChecklist.md` document the staged
  deploy, HTTPS preservation and post-deploy health verification.
