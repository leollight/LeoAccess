# Leo Access Audit Remediation — 19 December 2026

Baseline: `a61cec39c5f86e2969e3ff59f1a2fb38fba3edbb` (branch `antigravity-remote-fixes`).
This file tracks the disposition of the 35 findings in the Deep Security, Reliability & Production Audit. No production deployment or live-data change is performed by this remediation.

## Checkpoint 1 — finding disposition

| ID | Finding | Disposition | Evidence / next action |
|---|---|---|---|
| CRIT-04 | Update feed/package inconsistency | **Confirmed** | `latest-safe.json` is stale at 1.1.9.5 while `latest.json` is 1.1.9.9; the served `ControllerUpdate.zip` is 1.1.9.9. `UpdatesController` does not validate a manifest against the package before serving. Fix: validated manifest service, atomic manifest publication, safe-feed repair, tests. |
| CRIT-05 | VPS disk and backups | **Confirmed** | `/opt/leoaccess` = 25 GB; `/opt/leoaccess/backups` = 7.6 GB; older `app.*` trees = ~10 GB; `/tmp` = 1.4 GB; 2.0 GB free. No swap. `App_Data` and release files are world-writable. Fix: cleanup plan, journal retention, disk monitoring, encrypted off-host backup/restore scripts, swap/memory plan. |
| CRIT-06 | Invitation ZIP memory exhaustion | **Confirmed** | `DownloadUniversalHostPackage` recursively enumerates every file under `HostInstaller` and returns `zipMs.ToArray()`. `DownloadControllerPackage` also uses `ToArray()` in its fallback path. Fix: explicit allowlist + streaming temp-file ZIP + cancellation/concurrency tests. |
| HIGH-01 | ICE restart / DTLS fingerprint | **Confirmed** | `HandleIceRestartAsync` calls `restartIce()` but a later offer with a new DTLS fingerprint is applied to the existing `RTCPeerConnection`. Fix: detect fingerprint change and recreate the media session before applying the offer. |
| HIGH-02 | 120 s stale-session grace | **Confirmed** | `EvaluateSession` measures from `ConnectedAt ?? CreatedAt`; a session connected hours ago closes immediately after a fresh Controller disconnect. Fix: record a controller-disconnect session event and measure from it. |
| HIGH-03 | Input sequence/transmission ordering | **Confirmed** | Callers allocate the sequence before awaiting `_inputSendGate`; `ReleaseAll` deliberately bypasses the gate. Fix: allocate under the send gate, with a bounded gate wait for `ReleaseAll`. |
| HIGH-04 | Coturn conflicts/renewal/staging | **Confirmed** | `coturn.service` and `coturn-stage2g15-test.service` are both active and bind the same UDP/TCP 3478/5349 addresses. The IP certificate expires in 4 days. Fix: production migration plan (stop/disable staging only after approval), renew custom cert, remove port collision. |
| HIGH-05 | World-writable production permissions | **Confirmed** | `App_Data`, `Releases`, `HostInstaller`, `ControllerPackage` and files are `777`/`666`. Fix: ownership/mode enforcement script + production change plan. |
| HIGH-06 | UsersController authorization | **Confirmed** | Class-level `AdminOnly` blocks the self-service `permission-selection` endpoint despite its `UserAuthenticated` attribute. Fix: class `UserAuthenticated`, `AdminOnly` on administrative actions, regression test. |
| HIGH-10 | Invitation document/token hardening | **Confirmed (partially fixed)** | Uploads are size-bounded and URLs validated, but LibreOffice preview redirects stdout/stderr without draining them (process-output deadlock risk). Fix: drain streams, bound output, keep temp dirs isolated, add tests. SSRF/LFI review continues. |
| HIGH-11 | Repeat invitations/approval/key rotation | **Already fixed / regression-tested** | `StageCRepeatInvitationsAndHistoryTests` covers pending separation, rejection preserving the active Host, approval rotating keys, and stored files. No source change required; rerun tests. |
| MED-01 | Preview while WebRTC healthy | Confirmed / to fix | Preview publisher runs alongside healthy WebRTC. |
| MED-02 | Refresh rotation | To verify | Inspect AuthController refresh rotation and account lifecycle checks. |
| MED-03 | Device deletion audit/token revocation | To verify / fix | Inspect delete path for audit/cache/token invalidation. |
| MED-04 | ServerMigration SSRF | Confirmed | Health probe accepts any HTTPS host; no private/link-local/metadata/redirect checks. |
| MED-05 | `/open/account` CSP | To verify | Inspect OpenLinksController headers. |
| MED-06 | Decrypted temp cleanup/zeroing | To verify / fix | Inspect LocalFileProtection and temp-view lifecycle. |
| MED-07 | Controller updater batch script | To verify / fix | Inspect updater for ASCII batch, infinite waits, path escaping. |
| MED-08 | SignalR teardown races | Partially fixed | Host/Controller catch expected ObjectDisposed/OperationCanceled paths; verify and add regressions. |
| MED-09 | Audio/privacy cleanup on WebRTC failure | To verify / fix | Inspect audio sink/source disposal and privacy reset in failure paths. |
| MED-10 | Non-admin SignalR, hash cache, WinGet verify | Confirmed (hash caching) | Package hashes are recomputed per request; WinGet execution verification to inspect. |
| LOW-01 | Signing-ready release | Confirmed | No certificate; build must not require signing. Add signing-ready hooks/docs only. |
| LOW-02 | Documentation drift | Confirmed | README/release/architecture/build docs need refresh. |
| LOW-03 | Nginx/public services/staging | Confirmed | Two Coturn services and default nginx posture; produce a change plan. |
| LOW-04 | Minor audit/logging anomalies | To review | Sanitize IDs/secrets consistently. |
| LOW-05 | WebDashboard checks | Environment-dependent | Node toolchain availability to verify; run npm tests/tsc/audit if available. |
| LOW-06 | Oversized classes | Defer | Only split where required by fixes. |
| LOW-07 | Desktop test coverage | Improve | Add tests around the fixed controller/session paths. |

The full 35-row audit text is not present in the repository; dispositions above use the findings supplied with the remediation request plus read-only production inspection. The supplied request names 3 Critical, 11 High, 10 Medium and 7 Low items. If the full report contains two additional Medium items (MED-11/MED-12) or further Low items, their text is required to name and verify them; no unlisted item is claimed fixed.

## Production baseline (read-only)

- Backend service: `leoaccess-backend.service`, running as `leoaccess`, `ProtectSystem=strict`, `NoNewPrivileges=true`.
- Database: **`leoaccess_prod`** verified from the active environment configuration (connection string value redacted).
- Disk: 45 GB total, 43 GB used, 2.0 GB free.
- Swap: none.
- Active relay services: `coturn.service` and `coturn-stage2g15-test.service` on the same 3478/5349 sockets.
- Certificates: `132.145.31.227` valid 4 days; `leoaccess.online` valid 75 days.
- Obsolete storage: `backups` 7.6 GB, multiple `app.bak-*`/`app.prev-*` trees, `/tmp` 1.4 GB.

No production file was deleted, no service restarted, and no live configuration changed during this remediation.


## Checkpoints 3-7 ? implementation status

| ID | Status | Implementation / verification |
|---|---|---|
| CRIT-04 | **Source fixed; production not deployed** | Added `ReleaseManifestIntegrityService` (SHA-256/byte validation with cached hashes), validated both update and installer ZIPs on the feed, made `UpdatesController` fall back from an invalid safe manifest to `latest.json`, and made `Build-ReleaseManifest.ps1` publish the ZIPs and both manifests via atomic temp-file renames and a post-publish consistency check. Tests: `AuditRemediationTests` manifest/package validation and cache tests. Local `latest.json`/`latest-safe.json` now match the same packages. Production `latest-safe.json` is still 1.1.9.5 until an approved deployment. |
| CRIT-05 | **Plan + source scripts; no production change** | Read-only production inspection completed; database name verified as `leoaccess_prod`; disk/backup/Coturn/cert/permission/swap plan in `docs/audits/AuditRemediation-ProductionPlan.md`; dry-run cleanup, permission, swap, encrypted backup and restore-verification scripts under `scripts/ops/`; `/api/health/storage` and `StorageMonitorService` added with configurable warning/critical thresholds. |
| CRIT-06 | **Fixed + tested** | Replaced recursive HostInstaller walking with an explicit allowlist (`HostPackageArchive`), streaming ZIP creation to a unique temp file (`StreamingZipBuilder`), `FileOptions.DeleteOnClose` responses, cancellation and exception cleanup. Tests cover exclusions, concurrent packages and cancellation. |
| HIGH-01 | **Fixed + tested** | Added SDP fingerprint extraction and `RequiresRecreation`; both the Host service and interactive Agent dispose/recreate the media session when the offer fingerprint changes. Tests cover parsing and comparison. |
| HIGH-02 | **Fixed + tested** | Controller disconnect now writes a `controller:disconnect` session event; cleanup measures the 120-second grace from the latest event, falling back to `ConnectedAt` only for legacy sessions. Test proves a recent disconnect is not closed while an old disconnect is timed out. |
| HIGH-03 | **Fixed** | Input sequence allocation now happens inside `_inputSendGate`, so transmission order equals sequence order. `ReleaseAll` waits up to 250 ms for the gate, then bypasses only a genuinely stalled movement call. |
| HIGH-04 | **Plan prepared** | Duplicate `coturn-stage2g15-test.service`, shared 3478/5349 sockets, 4-day IP certificate and obsolete staging hook documented with exact stop/renew/rollback commands. No service restarted. |
| HIGH-05 | **Plan + dry-run script** | `Apply-LeoAccessPermissions.sh` defines `root:leoaccess 750`, `leoaccess:leoaccess 750/640`, executable `750`, and removes `777/666`; dry-run by default. |
| HIGH-06 | **Fixed + tested** | `UsersController` is now `UserAuthenticated` at class level; every administrative action carries `AdminOnly`; self-service permission selection still checks caller identity and ceiling. Test verifies own selection succeeds while list/other-user updates return 403. |
| HIGH-10 | **Fixed (process deadlock) / reviewed** | LibreOffice and pdftotext pipes are drained concurrently, output size is bounded, temp roots remain isolated and cancellation kills the process tree. Invitation URL validation already rejects lookalike loopback hosts; document content is opened in memory, so no server-side LFI/SSRF path was found. |
| HIGH-11 | **Already fixed** | Existing `StageCRepeatInvitationsAndHistoryTests` covers pending repeat separation, rejection preserving the active Host, approval rotating keys and stored-file preservation. |
| MED-01 | **Fixed** | `SessionPreviewPublisher.SetPaused`; the Host pauses JPEG capture/forwarding when WebRTC reports `Connected`/`HostTransmitting`, and resumes on failure/close. |
| MED-02 | **Fixed + tested** | Refresh rotation uses a relational transaction plus conditional `ExecuteUpdateAsync` on `RevokedAt`; concurrent/replayed rotation revokes the chain. Disabled/deleted users are rejected. Existing refresh/reuse tests pass. |
| MED-03 | **Fixed + tested** | Hard delete writes `DeviceDeleted`, revokes tracked credentials, removes dependent rows and invalidates `SignallingHub` session verification caches. Updated deletion regression test passes. |
| MED-04 | **Fixed + tested** | Server migration rejects loopback/private/link-local/reserved/metadata hosts, resolves and validates DNS before probing, and disables automatic redirects. Tests cover private/metadata URLs and public/loopback development cases. |
| MED-05 | **Fixed + tested** | `/open/account` now sends a nonce-based CSP (`default-src 'none'`, `object-src 'none'`, nonce style/script, `base-uri 'none'`, `frame-ancestors 'none'`), `X-Content-Type-Options`, `X-Frame-Options: DENY` and `Referrer-Policy`. Test verifies headers and nonce injection. |
| MED-06 | **Fixed + tested** | `LocalFileProtection` zeroizes unlocked master keys, deletes decrypted `OpenTemp` views on lock/sign-out/exit and on Windows session lock, and zeroizes plaintext after writing a viewer temp file. Test verifies lock clears state and temp files. |
| MED-07 | **Fixed + tested** | Replaced the ASCII `.cmd` updater with a UTF-8 PowerShell script launched through `ArgumentList`; bounded 2-minute process wait, 20 swap attempts, atomic restore of the backup on failure, Unicode/special-character path test. |
| MED-08 | **Hardened** | Host/Agent offer handlers catch expected `ObjectDisposedException`/`OperationCanceledException` teardown races; disconnect persistence is best-effort. Full suite passes. |
| MED-09 | **Fixed** | WebRTC failure now clears privacy state and disables the Host privacy overlay; audio source is disposed on offer failure and sinks/codecs are disposed by the media session. |
| MED-10 | **Fixed (hash/WinGet)** | Package SHA-256 is cached by path/length/mtime; WinGet configuration now verifies the downloaded setup EXE SHA-256 before elevation/execution. Non-admin SignalR delivery remains covered by existing invitation lifecycle tests. |
| LOW-01 | **Addressed** | Signing remains optional; `Build-ReleaseManifest.ps1` supports signer flags but never requires a certificate. Documentation states unsigned development builds are valid. |
| LOW-02 | **Addressed** | README and Architecture updated to 1.1.9.9, current Agent/media/SignalR behavior, audit documents and build commands. |
| LOW-03 | **Plan** | Coturn/staging/nginx/public-service changes are in the production plan with rollback; no live changes. |
| LOW-04 | **Addressed** | Device deletion audit added; sensitive values remain sanitized through `AuditSecretRedactor`; no secrets added to logs. |
| LOW-05 | **Fixed via CI** | WebDashboard `npm test`, `tsc --noEmit` and `npm audit` pass in the GitHub Actions Ubuntu job (run 50572062695). Local Node.js/npm remain unavailable. |
| LOW-06 | **Deferred** | No broad refactor; changes were kept local to the fixed components. |
| LOW-07 | **Improved** | Added focused tests for manifest/package integrity, bounded ZIPs, fingerprints, stale-session grace, user authorization, SSRF, CSP, storage health, file-protection cleanup, updater paths and WinGet verification. |

## Follow-up hardening (second pass, same source branch, version `1.1.10.0` / Agent `1.3.33`)

| Area | Result |
|---|---|
| SSRF/IPv6 | `ServerMigrationService` now rejects IPv6 unique-local `fc00::/7`, deprecated site-local, IPv4-mapped private addresses and multicast. The HTTP probe resolves DNS again inside `ConnectCallback` and connects only to a validated public address, closing the resolve/connect rebind window. Regression rows cover `[fc00::1]`, `[fd12:...]` and `::ffff:10.0.0.5`. |
| Release manifest | Byte count and a 64-hex-character SHA-256 are now mandatory for both controller and installer packages; missing/blank values fail validation instead of silently skipping the integrity check. |
| Authorization boundary | Added `AuthorizationBoundaryTests`: an ordinary user cannot see another owner's Host, approve it, read its camera/keylogs, wake it, download the owner's invitation document, change another user's permission selection, or open `/api/users` / `/api/audit`; the owner's equivalent operations succeed. |
| Input release | `RemoteInputEngine` always accepts `ReleaseAll`, even with a stale sequence, so an emergency release cannot be rejected after a concurrent/out-of-order event. `RemoteInputSessionGuard` regression test confirms held keys are cleared. |
| WebRTC RTP-zero-decode | Reproduced under full-suite load: `rtp=765`, `decoded=0`. The two-slot `DropOldest` queue could discard every VP8 key frame while the decoder was busy, leaving only undecodable inter frames. The controller now detects the key-frame tag, drains the delta backlog and pins the key frame until the decoder consumes it. Added a VP8 frame-tag regression test; the 1080p loopback test passes repeatedly and in the full Windows suite. |
| Wake-on-LAN relay | Backend dispatches an authenticated SignalR `WakeOnLanRelay` request to online approved Hosts sharing the target's observed public IP; the relay Host broadcasts the magic packet on its LAN and reports the result. Direct VPS broadcast remains a fallback. Packet/format and same/different-public-IP tests added. |
| Emergency release ACL | The named event now has an explicit DACL granting the current user, SYSTEM, Administrators and Authenticated Users modify/synchronize, so an elevated Agent and unelevated Controller can signal each other across elevation boundaries. Existing release integration tests pass. |
| Keyboard-hook performance | The low-level hook caches UI Automation focus for 250 ms and username reads for 400 ms (force-refreshed on Tab/Enter/focus change); the username is re-read once when a password field is entered so the final character is not lost. No disk I/O runs in the hook callback. |
| CI | **Active and green:** `.github/workflows/ci.yml` (source copy `.github/workflows/ci.yml`) runs the Windows build/test suite, NuGet vulnerability scan and artifact upload, plus Ubuntu Node 24 WebDashboard typecheck/tests/audit. Run [50572062695](https://github.com/leollight/LeoConnect/actions/runs/50572062695) passed both jobs. It does not deploy to production. |

## Test results (this remediation)

- Full solution build: **succeeded, 0 warnings, 0 errors**.
- Backend tests: **168 passed / 4 skipped / 0 failed**.
- Windows integration tests: **216 passed / 3 skipped / 0 failed**.
- Security tests: **72 passed / 0 failed**.
- Contracts tests: **50 passed / 0 failed**.
- Combined: **506 passed / 7 skipped / 0 failed**.
- NuGet vulnerability scan (`dotnet list package --vulnerable --include-transitive`): **no vulnerable packages** across all solution projects.
- New focused tests: manifest/package validation and cache, Host ZIP allowlist/concurrency/cancellation, DTLS fingerprint recreation, stale-session grace, UsersController self-service authorization, ServerMigration private/metadata/IPv6 rejection, `/open/account` CSP, storage health, file-protection cleanup, updater Unicode/rollback, WinGet hash verification, Wake-on-LAN packet/relay selection, the cross-device/user/invitation authorization boundary, cross-elevation emergency-release DACL and VP8 key-frame detection.
- Skipped: 4 real-PostgreSQL tests (no `REMOTEDESKTOP_TEST_PG`), 3 Windows integration tests requiring an external Coturn/two-machine environment or live desktop capture. The previously reported RTP-received/zero-frame WebRTC scenario was reproduced and fixed by key-frame-aware queueing; the external Coturn relayed-media test remains the only related skipped coverage.
- WebDashboard tests/typecheck/audit: **passed in GitHub Actions** on the Node 24 Ubuntu job of run [50572062695](https://github.com/leollight/LeoConnect/actions/runs/50572062695); local Node.js/npm remain unavailable on this workstation.

## Release build and production inspection

- Unsigned `1.1.10.0` / Agent `1.3.33` packages were built and locally validated; exact sizes, hashes and ZIP contents are in `docs/audits/AuditRemediation-ReleaseBuild-2026-12-20.md`.
- The fresh read-only production inspection, current state and approval-gated remediation/rollback plan are in `docs/archive/ProductionStateAndRemediation-2026-12-20.md`.
- The two-computer acceptance checklist is in `docs/archive/TwoComputerAcceptanceChecklist-2026-12-20.md`.

## Remaining risks / production-only steps

1. Production still serves the stale `latest-safe.json` (1.1.9.5), reports backend `1.1.9.8`, and runs the old Controller/Agent artifacts until an approved deployment. The unsigned `1.1.10.0` / Agent `1.3.33` packages are built and validated locally; deploy them with approval, then verify `/api/updates/latest`, `latest-safe.json` and the downloaded ZIP SHA.
2. CRIT-05 cleanup/backup/permission/swap/Coturn changes require approval and must be executed in the order in `AuditRemediation-ProductionPlan.md`.
3. Two-machine/real-Coturn, Wake-on-LAN from S5 with two Hosts behind the same NAT, and live lock-screen/elevated-window tests remain environment-dependent.
4. No production service was restarted, no database was modified, and no VPS file was deleted during this remediation.
