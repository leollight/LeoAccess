# Deployment Record - 30 December 2026 (1.1.16.28 / Host Agent 1.3.95)

## Result

Production `https://connect.leoaccess.online` is serving:

- Backend: `1.1.16.28`
- Controller feed: `1.1.16.28`
- Host Agent feed: `1.3.95`
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`,
  `turnConfigured=true`, `stepUpEnforced=false`
- Release gate: passed for backend `1.1.16.28`, Controller `1.1.16.28`, Host `1.3.95`

## Phase 7A - connection and correctness

- Camera live-track no longer holds `_lifecycleLock` across the 30-second ICE wait;
  answers and trickled ICE can be applied immediately.
- Mobile/relay camera start keeps the existing snapshot fallback only on a real timeout.
- Wallet credit locks are ref-counted. Idle locks can be pruned without removing a
  semaphore while a credit mutation is in flight.
- `EnsureControlHubConnectedAsync` now fails visibly if the hub is still reconnecting
  after 10 seconds. Device commands await the connection path.
- Agent access-token provider returns the cached token during transient refresh failures.
- Host hub monitor rebuilds after 60 seconds of uninterrupted `Reconnecting`.
- Failed session rejoin clears the Host's active session, preview, clipboard and media state.
- WebRTC offer ICE is fetched outside the media lock; stale offers are rejected by epoch.
- Pre-offer/trickled ICE candidates are buffered and flushed after the remote offer is applied.
- Host signalling disconnect no longer blocks the SignalR callback on privacy-screen teardown.
- Account deletion now revokes/notifies every active session and clears remote-input and
  answer-owner state, plus refreshes connected Host records.
- Step-up checks are wired through the Controller prompt and `/api/health` policy flag.
  Production still disables step-up (`Security__RequireStepUpForSensitiveOperations=false`).

## Phase 7B - leaks, threading and security

- Closed `PROCESS_INFORMATION.hProcess` after successful Winlogon-helper creation.
- Disposed process objects in lock-screen, activity, secure-input and application-launch paths.
- Camera session disposal now cancels/awaits remote-audio work and disposes audio resources.
- `SessionClient.DisposeAsync` now stops clipboard polling.
- Camera `Closing` is now a deterministic cancel-close-cleanup-close sequence.
- Camera UI updates are coalesced to roughly 30 Hz, and recording JPEG encoding runs off the UI thread.
- The Controller updater now verifies every payload file and only writes its health marker after the main window is loaded and visible.\n- Secure-desktop pipe clients are validated against known executable names, install roots and
  the console session, including the hidden Agent path and Program Files installs.
- Keylogger account extraction no longer walks past the focused window into another application;
  this fixed the cross-window account-text failure in the keylogger integration test.

## Published files

- Controller update ZIP: `84,608,118` bytes,
  SHA-256 `b15477721d556f5d80d741f8bf5a60b26fb3b868536d69dfa78f609b9babed64`
- Controller setup ZIP: `152,000,115` bytes,
  SHA-256 `b20140cb5978dd5d92f54ebf9f120574bd7e0c64ad5161638e5610888ad087d3`
- Host Agent ZIP: `150,605,201` bytes,
  SHA-256 `51b01fbe054f97dd1b8b8183bb39f77f37067c8df49500c2f27ec1b5ad35818f`
- Host setup EXE: `152,590,436` bytes,
  SHA-256 `c45ba87609406232adff7b63797a5852f09993398e03faa64a71994b53f6ed77`

## Verification

- Release build: 0 warnings, 0 errors.
- Contracts: 52 passed.
- Security: 94 passed.
- Backend: 189 passed, 4 skipped.
- Windows integration: 254 passed, 3 skipped.
- Keylogger capture test passed alone and in the full suite.
- Loopback remote-control/media test passed.
- Full camera lifecycle tests passed.
- Public package endpoints and server-side SHA-256 values match the manifests.
- Release gate passed.

## Backups and rollback

- Previous backend binaries:
  `/opt/leoaccess/app-pre-1.1.16.28-20261230T025240Z` (pre-1.1.16.28)
- Previous package directories:
  `/opt/leoaccess/backups/packages-1.1.16.28-20261230T025240Z` (pre-1.1.16.28)
- Historical Host Agent archives remain under
  `/opt/leoaccess/app/App_Data/HostInstaller/agent-archives`.

Rollback:

```bash
sudo systemctl stop leoaccess-backend
sudo find /opt/leoaccess/app -mindepth 1 -maxdepth 1 ! -name App_Data -exec rm -rf {} +
sudo tar -C /opt/leoaccess/app-pre-1.1.16.28-20261230T025240Z -cf - . | sudo tar -C /opt/leoaccess/app -xf -
sudo rm -rf /opt/leoaccess/app/App_Data/ControllerPackage
sudo rm -rf /opt/leoaccess/app/App_Data/HostInstaller
sudo rm -rf /opt/leoaccess/app/App_Data/Releases
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.28-20261230T025240Z/ControllerPackage /opt/leoaccess/app/App_Data/ControllerPackage
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.28-20261230T025240Z/HostInstaller /opt/leoaccess/app/App_Data/HostInstaller
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.28-20261230T025240Z/Releases /opt/leoaccess/app/App_Data/Releases
sudo chown -R leoaccess:leoaccess /opt/leoaccess/app
sudo systemctl reset-failed leoaccess-backend
sudo systemctl start leoaccess-backend
```

No database migration was introduced by this release.
