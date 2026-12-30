# Cleanup verification — 29 December 2026

**Branch:** `antigravity-remote-fixes`
**Scope:** Stages 1–6 cleanup (credit-code removal, reliability, performance,
maintainability and deployment safety).
**Production impact:** none. No VPS deploy, production service change, production
database migration or destructive database operation was performed. The production
release gate was run read-only.

## Commits

| Commit | Stage |
| --- | --- |
| `a66eab6` | Stage 1 — remove obsolete credit-code redemption |
| `0e3e8c1` | Stage 2 — harden process, conversion and reconnect reliability |
| `e2323db` | Stage 3 — bound caches, stream packages and index retention |
| `88d9b63` | Stage 4 — remove unused legacy updater and cover production script |
| `b14be13` | Stage 5 — stage VPS deploys and preserve Certbot HTTPS |
| `0ac25fb` | Stage 6 — verification report |
| this commit | Stage 3 follow-up — stream universal/provider invitation ZIPs |

## Build and static checks

- `dotnet build LeoAccess.sln -c Release --no-incremental`: succeeded, 0 warnings,
  0 errors.
- `dotnet ef migrations has-pending-model-changes`: no changes since the last
  migration (`AddKeystrokeAtIndex`).
- `bash -n deployment/vps/deploy-backend.sh`: syntax OK.
- Sandboxed deploy simulation with mocked `dotnet`, `systemctl`, `curl`, `nginx`
  and `pg_dump`: successful staged swap and `App_Data` carry-over, migration
  failure restart of the old backend, unhealthy-start rollback, and Certbot HTTPS
  preservation/force override all passed.
- No remaining references to the removed legacy `BuildUpdaterScript`.
- `git diff --check`: clean.

## Tests

| Suite | Result |
| --- | --- |
| Contracts | 52 passed, 0 failed |
| Security | 93 passed, 0 failed |
| Backend (default) | 189 passed, 4 skipped, 0 failed |
| Backend real PostgreSQL | 4 passed, 0 skipped, 0 failed |
| Windows integration (final run) | 246 passed, 3 skipped, 0 failed |

The four normally-skipped Backend tests were executed against a disposable local
PostgreSQL 17 cluster on port 55432 (trust auth, temporary data directory, removed
after the run): migrations across restart, upgrade from a pre-Stage-1 database,
invitation lifecycle recovery, and the Stage 2G12 onboarding lifecycle.

Two earlier full Windows runs each hit one environment flake, and the final full run
passed:

- `WebRtcHostMedia_RelayOnlyPolicy...` read `RejectedRemoteCandidates` as 0 once
  under the parallel suite. The test passed in isolation and in the final full run.
- `ClipboardCopy_WritesKeylogValueToWindowsClipboard` failed once with
  `CLIPBRD_E_CANT_OPEN` (another process held the clipboard). It passed in isolation
  and in the final full run.

### Environment skips

- `RealPostgres_*` when `REMOTEDESKTOP_TEST_PG` is unset (run separately for this
  verification).
- Live external Coturn traversal.
- Host service install/restart/uninstall lifecycle.
- Live desktop screen capture.

These require a real Host, separate network or administrator lifecycle and remain
covered by their documented acceptance checklists.

## Release gate

`scripts/Verify-ProductionRelease.ps1` was run read-only against
`https://connect.leoaccess.online` and passed:
backend `1.1.16.24`, Controller `1.1.16.25`, Host `1.3.92`.

## Deferred work and risks

- **Deploy script not executed on a real VPS in this change.** It passed bash syntax
  checks and a mocked end-to-end simulation (success, migration failure, unhealthy
  rollback, HTTPS preservation), but run it on a staging VPS before production. It
  stops the service during migration, moves `App_Data` across the swap, keeps three
  `app-pre-*` trees, and rolls back on a failed health probe.
- **Manual rollback must carry `App_Data`.** Rollback trees deliberately exclude
  `App_Data`; move the live directory into the restored tree. The script does this
  automatically on a failed deploy.
- **Production still runs the previous binaries.** The new `AddKeystrokeAtIndex`
  migration and all Stage 1–5 code reach production only with an approved deploy.
- **WPF async-void re-entrancy guards** for rapid double-clicks are deferred because
  they change UI enablement behaviour and need interactive verification.
- **Duplicate `InfiniteHubRetryPolicy`** remains project-local until a shared
  transport assembly exists.
- **Credit-code database remnants** (`credit_redemption_codes` and
  `HostCreditTransactions.CreditCodeId`) remain untouched by design; the review-only
  removal script is not executed.
