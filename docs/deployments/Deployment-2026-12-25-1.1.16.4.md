# Deployment Record - 25 December 2026 (`1.1.16.4` / Host Agent `1.3.40`)

## Result

Production is live on `https://connect.leoaccess.online`:

- Backend/Controller: `1.1.16.4`
- Host package/installer: `1.1.16.4`
- Per-user Host Agent: `1.3.40`
- Database: `leoaccess_prod`, `databaseReady=true`
- Schema: unchanged; no EF migration was applied
- External health: `status=ok`, `ready=true`, `databaseReady=true`

## Changes

- Privacy Mode now hides only the Host desktop. The live camera WebRTC stream, snapshots and clips continue while Privacy Mode is active.
- The camera no longer pauses or disposes its MediaFrameReader when the privacy overlay is enabled, and no longer reports `PrivacyPaused`.
- The camera activity LED remains firmware-controlled. Windows and UVC expose no standard API to disable the LED while the sensor streams; model-specific vendor extension units are required.
- The cursor-hiding, machine-wide update, server setup and storage fixes from `1.1.16.3` remain in this build.

## Published files

- Controller update ZIP: 84,572,916 bytes,
  SHA-256 `c5341baacee0ab80269e248c8a04cb952b4968c95f587eab9e7d64edd963000c`
- Controller setup ZIP: 152,106,469 bytes,
  SHA-256 `5793da3868abbb8f8b8f7cca5fff3296a3ece3dd622f2fed321dba441aee9f0f`
- Host Agent ZIP: 73,196,405 bytes,
  SHA-256 `fa49d9147e9ebb8061b26ae89e122a0a45d3227932ffe926c4d6a3b86b2f39c9`
- Host installer setup: 152,445,274 bytes,
  SHA-256 `2c0365ae81284ffe173ffbb6b1376dc47c77973ca1dd59855a569c8f47143d18`
- Backend deployment tarball: 30,464,139 bytes,
  SHA-256 `93d61c85b53a2ca4ea50eb35d04e9a826faa51e7240396efb64db798b63adf1e`
- Controller package tarball: 151,303,905 bytes,
  SHA-256 `8ffc703c0c4bedd9d1aa21fa9ff5d163a72f0466d9488c14053e2420085271df`
- HostInstaller bundle: 362,559,584 bytes,
  SHA-256 `234589739d508132932d59975693581b2ae611c23f711d82c8ddb8f1599b1989`
- Release feed manifests: 958 bytes each,
  SHA-256 `f21985fde8a088be6a9d962765ebca55b733e0b64248054d833c42f8dfec58f5`

## Backups and rollback

- Database: `/var/backups/leoaccess/leoaccess_prod-pre-11164-20261225T151059Z.dump`
  (7.0 MB plus `.sha256`; SHA-256
  `66052c82da5aa2f3e240cfa0e7ad4faa758c8e0931f386e4bb4aa3013d1201b7`)
- Previous backend binaries: `/opt/leoaccess/app-pre-11164-20261225T151059Z`
- Previous HostInstaller: `App_Data/HostInstaller.bak-1340-20261225T151059Z`
- Previous Controller package: `App_Data/ControllerPackage.bak-11164-20261225T151059Z`
- Previous release feed: `App_Data/Releases.bak-11164-20261225T151059Z`

Rollback uses the same directory-swap procedure as the previous deployment record; the schema is unchanged.

## Verification

- Full local suite: 551 passed / 7 skipped / 0 failed
- Debug and Release builds: 0 warnings / 0 errors
- Targeted camera lifecycle and privacy-overlay tests passed.
- Production health reports `version=1.1.16.4`, `ready=true`, `databaseReady=true`.
- Public Controller, Host Agent and machine-wide Host setup downloads are checked against the published hashes.
- The `TEE MI` Host moved from Agent `1.3.39` to `1.3.40` after the backend restart ended its active session. The camera remains live during Privacy Mode; its activity LED stays on because Windows/UVC has no standard LED-off control.
