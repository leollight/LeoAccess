# Post-Stage 6 audit remediation — 29 December 2026

**Repository:** `leollight/LeoAccess`
**Branch:** `antigravity-remote-fixes`
**Baseline:** `7b5b854` (clean, matching `origin/antigravity-remote-fixes`; no additional remote commits)
**Production impact:** none. No VPS deployment, production service/config change, production database migration, destructive SQL, `main` merge or LeoConnect change was performed.

## Findings and status

| Finding | Status | Resolution |
| --- | --- | --- |
| VPS deploy could delete the only live `App_Data` copy | Fixed | Persistent data moved to `/var/lib/leoaccess/App_Data`; the live tree links to it, rollback trees are binary-only, EXIT cleanup only removes staging binaries; one-time legacy migration is verified before swap |
| Environment file was executed with `source` | Fixed | `KEY=VALUE` parser with no shell evaluation; quoted values and shell metacharacters preserved; `ASPNETCORE_URLS` quotes/semicolon suffixes handled |
| Interrupted/partial deploy rollback | Fixed | EXIT/INT/TERM trap restores the previous tree, restarts the old service, and never moves persistent data; migration failure restarts old backend |
| WinGet invitation SHA-256 mismatch | Fixed | WinGet script now verifies the server's `X-Artifact-Sha256` for the exact overlayed download; missing/malformed/mismatched hashes fail closed; base package is still manifest/hash verified server-side |
| HostWorker finite reconnect | Fixed | Host service uses capped infinite retry policy (0/2/5/10/30s); tests cover attempts beyond four |
| Batch URL `%VAR%` injection | Fixed | HTTPS only; authority/path validated; `%`, quotes, `&`, `|`, `^`, `<`, `>`, CR/LF rejected; HTTPS sub-paths preserved |
| Secure-desktop relay blocking/deadlock | Fixed | Async pipe/relay path, bounded timeouts, cancellation, concurrent stdout/stderr draining, kill-on-timeout; relay tests cover large stderr, timeout, cancellation and startup failure |
| Installer downloads buffered whole files | Fixed | `format=exe`, provider ZIP, CAB and ISO now use disk-backed temp artifacts and streamed responses; overlays/integrity/content length preserved; temp cleanup registered |
| BGRA-to-I420 scalar conversion/copy | Improved | Row-parallel converter for large frames and direct conversion into the exact encoder buffer; output byte-identical in tests |
| Backend systemd privileges | Reduced | `NoNewPrivileges=true`, `RestrictSUIDSGID=true`, write access limited to `/var/lib/leoaccess` and `/opt/leoaccess`; `sudo` cleanup replaced by root socket service |
| Hardcoded deployment IPs | Fixed in source scripts | Stage 2G.15 scripts require `LEOACCESS_STAGE2G15_PUBLIC_IP`/`PRIVATE_IP`/`CERT_NAME`; offsite backup host is a documented placeholder; Host ICE probe takes a `stun:`/`stuns:` URL or `LEOACCESS_STUN_URL`; the Controller keeps the old IP only as a documented saved-config migration constant |
| WPF rapid re-entry | Fixed for critical commands | Reusable `AsyncOperationGuard` applied to connect, host delete/user delete, invitation create/revoke/delete, and storage cleanup handlers |
| Duplicate Controller installer existence check | Fixed | Removed duplicate identical `File.Exists` |
| Temporary-file cleanup | Hardened | Controller and invitation downloads use delete-on-close plus completion cleanup; invitation temp files checked for leaks after tests |

## Key implementation notes

- `deployment/vps/deploy-backend.sh` publishes and validates a staging tree, stops the service, applies migrations, performs a one-time verified `App_Data` migration if needed, swaps only the binary tree, and verifies `/api/health`. Failure paths restore the previous tree.
- The persistent data directory is owned `leoaccess:leoaccess` mode `0750`; `/etc/leoaccess/leoaccess.env` remains `root:root 0600`.
- The backend does not source the environment file and does not require `sudo`. The root-owned `leoaccess-system-clean.socket`/`leoaccess-system-clean@.service` runs the narrowly scoped cache helper on request.
- Migrations are applied before the binary swap. Rollback restores binaries only; migrations must remain additive/backward-compatible, as all current migrations are.
- Invitation overlays are written directly to temp files through the new `AppendInvitationOverlayToFile` codec path.

## Tests and verification

- `dotnet build LeoAccess.sln -c Release --no-incremental`: succeeded, 0 warnings, 0 errors.
- Contracts: **52 passed, 0 failed**.
- Security: **94 passed, 0 failed** (includes parallel conversion equality and relay/guard tests where applicable).
- Backend: **189 passed, 4 skipped, 0 failed** in the default run.
- Backend real PostgreSQL: **4 passed, 0 skipped, 0 failed** against a disposable local PostgreSQL 17 cluster on port 55433 (removed afterwards).
- Windows integration: **254 passed, 3 skipped, 0 failed** on the final full run.
- One earlier Windows run hit the known `HostInputMonitor` environmental flake; it passed in isolation and in the final full run.
- Deploy simulation: **6/6 scenarios passed** — success/migration, unhealthy rollback, live-rename failure, SIGTERM interruption, migration failure, and HTTPS preservation/force override.
- PowerShell header check: real `Invoke-WebRequest -PassThru` returned the expected `X-Artifact-Sha256`; downloaded bytes hashed identically.
- Affected shell scripts: `bash -n` passed for deploy, install, permissions, cleanup, stage2g15 deploy/rollback and certbot hook.

### Video benchmark (1920x1080 BGRA, 30 frames, Release, same machine)

| Path | Average | Throughput | Speed-up |
| --- | ---: | ---: | ---: |
| Scalar span conversion | 3.96 ms/frame | 252.7 fps | baseline |
| Parallel array conversion | 2.91 ms/frame | 344.1 fps | 1.36x |

The parallel output was byte-identical to the scalar output. This is row-parallel, not SIMD; conversion remains well inside a 30 FPS budget.

### Skips / unavailable infrastructure

- Default `RealPostgres_*` tests when `REMOTEDESKTOP_TEST_PG` is unset (executed separately above).
- Live external Coturn traversal.
- Host service install/start/recovery/uninstall lifecycle.
- Live desktop screen capture.
- Real VPS systemd/nginx/socket execution; source syntax and mocked deploy simulation were run instead.

## Remaining risks and deferred items

- **Deploy script has not run on a real VPS in this change.** Run it on staging first and verify the one-time `App_Data` migration, socket cleanup helper and systemd units.
- `App_Data` migration copies legacy data while the service is stopped; very large trees increase one-time deploy downtime. The old tree is retained as a recovery copy and pruned later.
- The backend still has write access to `/opt/leoaccess` for rollback-tree cleanup; further narrowing would require moving deployment backups under `/var/lib/leoaccess`.
- Environment parsing is line-based; multiline values and inline comments are not supported.
- WPF guards cover identified critical handlers; other `async void` handlers retain their existing behavior.
- The parallel converter uses `Parallel.For` row pairs; SIMD/vectorisation was evaluated but not introduced to avoid unsafe or architecture-specific risk.
- Duplicate project-local SignalR retry policies remain until a shared transport assembly exists.
- Production binaries and the `AddKeystrokeAtIndex` migration still require an approved deployment. Credit-redemption tables/columns and historical rows remain untouched.
