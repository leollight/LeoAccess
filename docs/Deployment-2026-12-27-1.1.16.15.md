# Deployment Record - 27 December 2026 (`1.1.16.15` / Host Agent `1.3.78`)

## Result

Production `https://connect.leoaccess.online` is serving:

- Backend: `1.1.16.13`
- Controller feed: `1.1.16.15`
- Host Agent feed: `1.3.78`
- Host installer package: `1.1.16.12`
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`

## Findings and fixes

### Host 0xc0000142

- The failure is the single-file apphost race already documented in the watchdog:
  two starts can extract the same bundle at once and the losing process exits before
  managed code with `0xc0000142`.
- Added a `--bundle-warmup` mode that exits immediately after apphost extraction.
- The installer and Host updater now run `--bundle-warmup` once after copying a new
  bundle and before starting the agent or enabling the watchdog.
- Host Agent bumped to `1.3.78`.

### One-way audio

- The Host/Controller WASAPI path only accepted 16-bit PCM or 32-bit float. Windows
  shared-mode endpoints also commonly expose 24-bit PCM and 32-bit PCM, which made
  Host system playback capture or Controller playback fail silently.
- Added 16/24/32-bit PCM conversion to the Opus pipeline and to the WASAPI playback sink.
- Added Host audio status transitions to `agent.log` (`Capturing (WASAPI Loopback)`,
  `Streaming`, `AudioInterrupted`, etc.) so a future failure is visible.
- Controller bumped to `1.1.16.15`.

### Website branding

- Removed all LA-monogram assets from the website source and production `wwwroot`.
- Restored the legacy L/lion website logo and favicon assets from before the LA change.
- Added cache-busted logo URLs and `Cache-Control: no-cache, must-revalidate` so the
  restored website logo is actually fetched by previously cached browsers.
- Controller app/title-bar/taskbar icons remain LA; website branding is separate.

## Published files

- Controller update ZIP: 84,589,827 bytes,
  SHA-256 `1c5a22adfdda7707572cf97e88383d0c4fbb81f0d4ab824edc8d2efab873aa73`
- Controller setup ZIP: 151,980,368 bytes,
  SHA-256 `d7749246e7f211fc5ed58ece2181eb3d9dca080e8ee19930615b53ddc9196be2`
- Controller setup EXE: 73,750,315 bytes,
  SHA-256 `efc602010b941420ff5fc51f1e5d117e352b3ee0b18e1045d119ade2bbad1dfe`
- Host Agent ZIP: 73,158,589 bytes,
  SHA-256 `20f57d7b6fe6184c3f8bc2fe26fecce9b27c98bf06468ebf609baf4371367114`
- Default direct Host setup (`/api/downloads/host/setup`): `Microsoft zacess.exe`,
  110,964,839 bytes,
  SHA-256 `bf86673a5d6f992bfd8d96e793d5879237e22a6d698de8c9b591bc9d198ae801`
- Standalone machine-wide Host setup: 152,568,188 bytes,
  SHA-256 `7990e7dabadff24a85f7a620d6d88fd1f7f532cde4a09579d05c2b84e8334f43`

## Verification

- Audio 24-bit resampling test passed.
- Host and Controller Release builds succeeded.
- Controller `1.1.16.15` installed locally.
- Website production logo hashes are the legacy assets; all LA strings removed from
  website source and served `wwwroot`.
- `TEE MI` is still offline at the backend after the failed 1.3.77 auto-update (last
  seen `21:44:14Z`). Run the Host setup once to install `1.3.78`; the new installer
  warms the bundle before starting.
