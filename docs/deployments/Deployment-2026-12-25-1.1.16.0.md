# Deployment Record - 25 December 2026 (`1.1.16.0` / Host Agent `1.3.36`)

## Result

Production is live on `https://connect.leoaccess.online`:

- Backend/Controller: `1.1.16.0`
- Host package/installer: `1.1.16.0`
- Per-user Host Agent: `1.3.36`
- Database: `leoaccess_prod`, `databaseReady=true`
- Schema: unchanged; no EF migration was applied
- External health: `status=ok`, `ready=true`, `databaseReady=true`

## Changes

- Privacy Mode now replaces every system cursor with a blank cursor while the freeze-frame overlay is active, so the Host cannot see the Controller pointer move. The normal cursor scheme is restored when Privacy Mode ends.
- While Privacy Mode is active, the Host camera frame reader is stopped and snapshot/clip requests are skipped. This turns off the physical camera/LED/indicator on cameras whose light follows the capture stream; the Controller retains the last decoded camera frame until Privacy Mode ends.
- Controller keyboard, mouse-button and wheel events are sent without waiting for a per-event hub acknowledgement; only ReleaseAll remains a confirmed invocation. This removes a network round-trip from each key/click and reduces input latency.
- The watchdog/elevated-task and locked-executable handling from Agent `1.3.35` remains in place.

## Published files

- Controller update ZIP: 84,695,233 bytes,
  SHA-256 `48494ba8a36ad2b2639692992e3479eb6e70489cec297415d972173816e25598`
- Controller setup ZIP: 152,226,725 bytes,
  SHA-256 `1964a2859556f0d48c574fb5d2706f7a976e8bc241b0ab8cd52615501e5a6072`
- Host Agent ZIP: 73,320,882 bytes,
  SHA-256 `7aadb0e7eac05beadcb0dc07585326fc623f07690591a2d94880b73da6819a0e`
- Host installer setup: 152,696,521 bytes,
  SHA-256 `4273415c9d07abac26c556ca442b43fe1fbaf96c235fece63f2a8ff50ccff891`
- Backend deployment tarball: 30,451,531 bytes,
  SHA-256 `dbf43d7610380315d2b0efd175a699b32eb044759e3bb5ca63109046cb1c5623`
- Controller package tarball: 151,429,317 bytes,
  SHA-256 `485f1ff36ca35f93d534deb702a2b9e79b80354492268ca3f097f7810111c009`
- HostInstaller bundle: 729,840,474 bytes,
  SHA-256 `09dc826ea7887f28611c3f2e3a6259a5082389cdf697add57df18e3ea8c1a8a9`

## Backups and rollback

- Database: `/var/backups/leoaccess/leoaccess_prod-pre-1116-20261225T015303Z.dump`
  (6.9 MB plus `.sha256`; SHA-256
  `b8b5f67ec692cd0ac434739367606bc0809251584687ce5242b0caff49224f5f`)
- Previous backend binaries: `/opt/leoaccess/app-pre-1116-20261225T015303Z`
- Previous HostInstaller: `App_Data/HostInstaller.bak-1336-20261225T015303Z`
- Previous Controller package: `App_Data/ControllerPackage.bak-1116-20261225T015303Z`
- Previous release feed: `App_Data/Releases.bak-1116-20261225T015303Z`

Rollback uses the same directory-swap procedure as the previous deployment record; the schema is unchanged.

## Verification

- Full local suite: 545 passed / 7 skipped / 0 failed
- Debug and Release builds: 0 warnings / 0 errors
- Production Controller update/setup packages were downloaded and matched the published SHA-256 values.
- The online Host `BROWNSKNDAMMY` reported Agent `1.3.36` after the host feed update.
- Automated privacy overlay test verifies layered/click-through overlays and that system cursors are replaced while Privacy Mode is active and restored afterwards.
