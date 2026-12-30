# Deployment Record - 30 December 2026 (1.1.16.30 / Host Agent 1.3.97)

## Result

Production `https://connect.leoaccess.online` is serving:

- Backend: `1.1.16.30`
- Controller feed: `1.1.16.30`
- Host Agent feed: `1.3.97`
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`,
  `turnConfigured=true`, `stepUpEnforced=false`
- Release gate: passed for backend `1.1.16.30`, Controller `1.1.16.30`, Host `1.3.97`

This release fixes the remaining critical/high findings from the fresh audit at
`edbdb2b` and the follow-up `1.1.16.29` review.

## Secure desktop and Host trust boundary

- `SecureDesktopHelper` no longer resolves the Agent install root through the
  SYSTEM profile's `LocalApplicationData`. It derives the active console user's
  `%LocalAppData%` from the WTS session and accepts both per-user Agent roots.
- Capture paths are restricted to the LeoAccess ProgramData root or the console
  user's Temp directory, must be a simple `.bin` file name, and are rejected
  when any path component is a reparse point.
- Secure-input pipe names are validated against the
  `LeoAccess.SecureInput.<suffix>` shape.
- The Winlogon unlock credential is passed in a restricted transient file
  instead of the child process command line; the file and result marker are
  cleaned up on success, failure and timeout.
- Pipe commands now run concurrently, so a 25-second unlock no longer blocks
  CAPTURE or INPUT requests.
- `LeoAccess.Host.Service` now handles `--secure-input-pump`, `--lock-capture`,
  `--winlogon-type` and `--winlogon-type-file`, matching the per-user Agent.

## Connection, auth and credit correctness

- Remember-Me rotated refresh tokens are persisted after a successful refresh;
  a restart no longer reuses the previous refresh token. A concurrent sign-out
  now produces a clear refresh failure instead of a null dereference.
- Host reconnect rehydrates an active session even when the reconnect happens
  after approval while the Host was offline.
- Device connection buckets are guarded by a registration/unregistration gate,
  removing the empty-bucket removal race.
- Suspend/unapprove paths now invalidate the device auth cache immediately.
- Zero-credit connections no longer fall back to a free ViewOnly tier or a
  zero-value reconnect charge.
- Owner-grant grouping in the administrator device list is keyed by both
  `(DeviceId, UserId)` so one owner's grant cannot be shown for another Host.
- Invitation link updates include the document row, so broadcast summaries
  report the real document size.

## Media, queries and indexes

- Audio teardown cancels and awaits the microphone task before disposing the
  Opus send codec and capture source.
- Camera snapshot and video endpoints project only the requested blob instead
  of loading the whole media row.
- Storage cleanup hashes invitation documents in batches of four instead of 32.
- Host package refresh is single-flight, preventing concurrent 150 MB hash and
  scan work.
- Added indexes:
  - `sessions(State)`
  - `sessions(ControllerUserId, State)`
  - `host_credit_transactions(SessionId)`

Migration `20261230053119_AddSessionAndCreditIndexes` applied successfully.
The `enrolment_documents` split from `1.1.16.29` remains applied.

## Operations and packaging

- Backup/restore scripts parse `KEY=VALUE` environment files instead of
  executing them with `source`.
- The nginx template disables access logs for `/install/` as well as
  `/invite/` and `/hubs/signalling`; the live `zz-leoaccess` site was patched
  and reloaded (backup retained beside the site file).
- `LeoAccess.ProviderLauncher` is now part of `LeoAccess.sln`.

## Published files

- Controller update ZIP: `84,611,369` bytes,
  SHA-256 `8e8ac0cd36f28977e2f2357945738cd46acdc0d4ed6457b34b0457a8183cc1ea`
- Controller setup ZIP: `152,005,256` bytes,
  SHA-256 `93e756fdd15b21f016ebe1c9f37d397a12fe237b921292ba25dc081dfae96e9d`
- Host Agent ZIP: `150,609,172` bytes,
  SHA-256 `33129f5dcb20f79f5584d9d790f772331182d2370b9249fe2ee0eadba58d0bc1`
- Host setup EXE: `152,594,492` bytes,
  SHA-256 `354cd72c3491a1895a9642d9cf5548289adf87ce8219622baa4cc5e1539aa023`
- Backend release tarball: `30,569,479` bytes,
  SHA-256 `01f1fec9a6668697307923a5afd78b5d5764b67a0e6b8638d2ef45e0b33573a9`
- Package release tarball: `1,555,103,861` bytes,
  SHA-256 `6ebf4acdfba3b92e08d33d00850c043f2a617005889d4fb2123f2d926741153e`

## Verification

- Release build: 0 warnings, 0 errors.
- Contracts: 52 passed.
- Security: 94 passed (VP8 suite is order-sensitive; a rerun passed all 94).
- Backend: 189 passed, 4 skipped.
- Windows integration: 254 passed, 3 skipped.
- Live migration history contains `20261230053119_AddSessionAndCreditIndexes`.
- Live `pg_indexes` contains the new session and credit indexes.
- Public package manifests match the staged ZIP/EXE bytes.
- Release gate passed.

## Backups and rollback

- Previous backend binaries:
  `/opt/leoaccess/app-pre-1.1.16.30-20261230T060221Z` (pre-1.1.16.30)
- Previous package directories:
  `/opt/leoaccess/backups/packages-1.1.16.30-20261230T060221Z` (pre-1.1.16.30)

Rollback:

```bash
sudo systemctl stop leoaccess-backend
sudo find /opt/leoaccess/app -mindepth 1 -maxdepth 1 ! -name App_Data -exec rm -rf {} +
sudo tar -C /opt/leoaccess/app-pre-1.1.16.30-20261230T060221Z -cf - . | sudo tar -C /opt/leoaccess/app -xf -
sudo rm -rf /opt/leoaccess/app/App_Data/ControllerPackage
sudo rm -rf /opt/leoaccess/app/App_Data/HostInstaller
sudo rm -rf /opt/leoaccess/app/App_Data/Releases
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.30-20261230T060221Z/ControllerPackage /opt/leoaccess/app/App_Data/ControllerPackage
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.30-20261230T060221Z/HostInstaller /opt/leoaccess/app/App_Data/HostInstaller
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.30-20261230T060221Z/Releases /opt/leoaccess/app/App_Data/Releases
sudo chown -R leoaccess:leoaccess /opt/leoaccess/app
sudo systemctl reset-failed leoaccess-backend
sudo systemctl start leoaccess-backend
```

The rollback binaries predate `AddSessionAndCreditIndexes`. The indexes are
additive and safe to leave in place; do not roll the database back for this
release.

## Remaining structural audit items

These are not release blockers and remain tracked:

- `HostWorker` is **active**, not dormant: it owns Session 0 device auth,
  SignalR session routing, WebRTC media for the service, and Agent IPC. The
  audit's "dormant duplicate stack" label is incorrect. It has now been split
  into `HostServiceRuntime`, `HostWorker.Signalling`, `HostWorker.AgentIpc`
  and `HostWorker.WebRtc`; the remaining decision is whether Session 0 WebRTC
  can be moved into the Agent.
- `MainWindow.xaml.cs`, `SessionClient.cs`, `ControllerAdminViewModel.cs`,
  `InvitationsController.cs` and `DevicesController.cs` still need God-file
  splits.
- The Zaccess strings are intentional stealth branding (Agent executable,
  hidden cache path, scheduled tasks, firewall rules, Setup UI). They are not
  dead references and must not be renamed without an installer/upgrade
  migration.

Completed in this follow-up:

- Deleted the unreachable WebDashboard admin/auth pages, dead API/auth
  context, dead styles and their three unused npm dependencies.
- Deleted the legacy `deployment/vps/stage2g15-test/` scripts.
- Moved `brand-new/` to `assets/brand/` and updated the build, verification
  and test paths.
- Moved historical deployment records to `docs/deployments/` and audit
  records to `docs/audits/`, and updated the cross-links.

