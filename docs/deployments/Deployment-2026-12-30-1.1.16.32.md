# Deployment Record - 30 December 2026 (1.1.16.32 / Host Agent 1.3.99)

## Result

Production `https://connect.leoaccess.online` is serving:

- Backend: `1.1.16.32`
- Controller feed: `1.1.16.32`
- Host Agent feed: `1.3.99`
- Health: `status=ok`, `ready=true`, `databaseReady=true`, `relayOnly=true`,
  `turnConfigured=true`, `stepUpEnforced=false`
- Release gate: passed for backend `1.1.16.32`, Controller `1.1.16.32`, Host `1.3.99`

## P0 follow-ups

- The secure-unlock password pipe now grants only `LocalSystem` and
  `Administrators`; the console-user/Authenticated Users ACE was removed.
- The insufficient-credit 402 branch now clears remote-input state, clears the
  session answer owner, and detaches the Host from the session channel before
  notifying revocation.
- Legacy `StartCameraStream` remains available for older Controllers and is
  marked obsolete. Production Controller versions still include many
  `1.1.9.x` clients, so it is not removed in this release.
- `StartCameraStreamWithStepUp` remains the current Controller path.

## P1 media resilience

- `IsolatedVp8VideoDecoder` now enforces a five-second child response
  timeout, kills the decoder child on hang, and restarts from the next
  keyframe.
- `AgentMediaBridge` rejects offers before a session grant instead of assigning
  `_sessionId` with `DevicePermission.None`; the suspend-based reconnect path
  retains its grant and still accepts fresh offers.
- Camera capture uses two reusable frame buffers and `using` disposal for
  converted `SoftwareBitmap` instances.
- Winlogon secure-desktop capture uses the same ping-pong frame buffers,
  removing per-frame LOH allocations.

## P1 backend performance

- User JWT validation is cached for 10 seconds by user id, token security
  stamp, role, `UserAuthCache.Version` and `JwtRevocationCache.Version`.
- Role changes, disable/restore, delete, administrator transfer, password
  reset, email verification/change, and recovery CLI mutations invalidate the
  cache immediately.
- Regression test `UserAuthCache_InvalidatesOnRoleChangeAndDisable` covers
  role promotion and disable.
- `DummyPasswordHash` is a static `Lazy<string>` PBKDF2 hash, so unknown-email
  logins perform one hash instead of two.
- `HostUpdatePackageService` is truly async: bounded async refresh gate,
  asynchronous manifest read, asynchronous SHA-256, and off-thread ZIP version
  inspection. All host update endpoints and the update monitor await it.
- `EnrolmentTokens.AgentPackageSha256` was added with migration
  `20261230131959_AddAgentPackageSha256`.
- New invitations populate the column when their document is generated.
- A one-shot idempotent backfill filled five existing documents; zero active
  invitations with documents remain NULL.
- `StorageStatusService` now queries the hash column and no longer streams
  invitation document blobs out of PostgreSQL.

## Published files

- Controller update ZIP: `84,615,029` bytes,
  SHA-256 `7032c20daa266ed29f0e1f0dd040c383e2ef78799fc20d542d073d7dca74c65e`
- Controller setup ZIP: `152,011,533` bytes,
  SHA-256 `3c5f3f21f763e0a8ac755648f1ebf19a31110b2a149bd878f5af9dabb727633d`
- Host Agent ZIP: `150,620,899` bytes,
  SHA-256 `22ea012f272b3b43b3cb1b546deb6331b8cc9c11603847f627da23feff685fd1`
- Host setup EXE: `152,603,376` bytes,
  SHA-256 `e123838d24034e45fa6b4c5378ca4d5700a8dc0ceca88f510b324837da33fc37`
- Backend release tarball: `30,577,856` bytes,
  SHA-256 `0f3a140e3256de1cf43fa9e6c27b828d79809d39bd150ac89f4cf11a07d0e289`
- Package release tarball: `1,555,185,381` bytes,
  SHA-256 `a17a65be9cd7a71b8b3fa6a91df62c36d1bbeadcf89c7b0dffc1c1daffb7dfed`

## Verification

- Release build: 0 warnings, 0 errors.
- Contracts: 52 passed.
- Security: 94 passed.
- Backend: 190 passed, 4 skipped.
- Windows integration: 254 passed, 3 skipped.
- Migration history contains `20261230131959_AddAgentPackageSha256`.
- Live `enrolment_tokens.AgentPackageSha256` exists as `varchar(64)`.
- Zero active invitation documents remain without a hash.
- Release gate passed.

## Backups and rollback

- Pre-migration PostgreSQL backup (verified with `pg_restore --list`):
  `/var/backups/leoaccess/leoaccess_prod-pre-1.1.16.32.dump`
- Previous backend binaries:
  `/opt/leoaccess/app-pre-1.1.16.32-20261230T135019Z`
- Previous package directories:
  `/opt/leoaccess/backups/packages-1.1.16.32-20261230T135019Z`
- Coturn config backup from the previous release remains:
  `/etc/turnserver.conf.bak-ipv4mapped-20261230T123924Z`

Binary rollback:

```bash
sudo systemctl stop leoaccess-backend
sudo find /opt/leoaccess/app -mindepth 1 -maxdepth 1 ! -name App_Data -exec rm -rf {} +
sudo tar -C /opt/leoaccess/app-pre-1.1.16.32-20261230T135019Z -cf - . | sudo tar -C /opt/leoaccess/app -xf -
sudo rm -rf /opt/leoaccess/app/App_Data/ControllerPackage
sudo rm -rf /opt/leoaccess/app/App_Data/HostInstaller
sudo rm -rf /opt/leoaccess/app/App_Data/Releases
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.32-20261230T135019Z/ControllerPackage /opt/leoaccess/app/App_Data/ControllerPackage
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.32-20261230T135019Z/HostInstaller /opt/leoaccess/app/App_Data/HostInstaller
sudo cp -a /opt/leoaccess/backups/packages-1.1.16.32-20261230T135019Z/Releases /opt/leoaccess/app/App_Data/Releases
sudo chown -R leoaccess:leoaccess /opt/leoaccess/app
sudo systemctl reset-failed leoaccess-backend
sudo systemctl start leoaccess-backend
```

The `AgentPackageSha256` column is additive and can remain during a binary
rollback. Do not restore the pre-migration database unless the column or new
invitation rows must be discarded.

## Remaining follow-ups

- `1.1.16.33` / `1.2`: Host runtime unification behind a feature flag, removal
  of legacy `StartCameraStream` after Controller adoption, and the remaining
  God-file splits.
