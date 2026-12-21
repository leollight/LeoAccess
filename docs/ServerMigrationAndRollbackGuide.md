# Leo Access — Server & Network Migration and Rollback Guide

**Applies to:** Leo Access `1.1.10.0` and later

**Audience:** Platform Administrators

This guide explains how to migrate your Leo Access backend server, domain name, IP address, or STUN/TURN relay infrastructure to a new server **without reinstalling the universal Host application on remote computers, without reinstalling Controller desktop apps, and without losing accounts, Host registrations, Host-credit balances, or audit history.**

---

## 1. How Safe Server Migration Works

Leo Access implements an Administrator-controlled, ECDSA P-256/SHA-256–signed runtime configuration distribution system (`/api/server-migration/*` + `/api/config/runtime`):

1. **Current Server Stays Live:** Staging a replacement endpoint never interrupts active sessions or disconnects existing Hosts/Controllers.
2. **Pre-Cutover Verification:** The Administrator tests the replacement server endpoint (`/api/health`) directly from the **Server & Network Configuration** panel before committing.
3. **Database & Key Continuity:** Both the existing and replacement servers share (or migrate cleanly from) the same PostgreSQL database, `session-signing.key` (or `Security:SessionSecret`), and dedicated `server-migration-signing.key`, ensuring:
   - Existing Host device certificates, fingerprints, and permanent unattended registrations remain valid.
   - Existing Controller accounts, activation history, Host-credit balances, and immutable credit ledger entries remain intact.
   - ECDSA-signed configuration updates issued by the backend can be cryptographically verified by both Controllers and Hosts using their pinned public key.
4. **Automatic Signed Distribution:**
   - Once the Administrator commits cutover, the backend increments `ConfigVersion`, persists the active endpoint and `PreviousBackendBaseUrl`, and publishes a signed `SignedServerConfigDto` payload at `GET /api/config/runtime`. The payload carries `SignatureAlgorithm`, `KeyId`, `ExpiresAtUtc`, and an ECDSA P-256/SHA-256 signature over the complete canonical migration payload (algorithm, key ID, active/replacement URLs, status, version, issue time, and expiry).
   - **Host Service (`LeoAccess.Host.Service`)** periodically polls `/api/config/runtime`. When it detects a newer `ConfigVersion` with a new `ActiveBackendBaseUrl`, it first verifies the ECDSA signature with the pinned public key, enforces HTTPS and a safe DNS target, then verifies the replacement endpoint's `/api/health` before persisting the new URL (`PreviousBackendBaseUrl` is saved for automatic fallback) and reconnecting seamlessly.
   - **Controller Desktop App (`LeoAccess.Controller`)** performs the same signature and target verification during sign-in/refresh, persists the updated `BackendBaseUrl` in local config, and reconnects without requiring reinstallation. Legacy HMAC-only migration instructions are rejected.
5. **Reversible Rollback:** At any time, the Administrator can trigger **Rollback to Previous Server**, which increments `ConfigVersion` again, restores `PreviousBackendBaseUrl` as the active endpoint, marks the migration status as `RolledBack`, records an immutable audit event, and broadcasts the signed rollback configuration to connected Controllers and Hosts.

### Migration Signing Key Provisioning

- The migration signer is a dedicated ECDSA P-256 key. It is **not** `SESSION_SECRET` and is not used for JWTs or TOTP.
- The private key stays on the backend at `Security:ServerMigrationSigningKeyPath` / `SERVER_MIGRATION_SIGNING_KEY_PATH`, defaulting to `<ContentRoot>/App_Data/server-migration-signing.key` (PKCS#8 PEM, mode `0600`).
- The matching public key is pinned in `ServerMigrationTrust` in `LeoAccess.Security`; `KeyId` is the lowercase SHA-256 hex digest of the SubjectPublicKeyInfo DER. The same public key and `KeyId` are compiled into Controller and Host.
- The backend signs `SignatureAlgorithm=ECDSA-P256-SHA256`, `KeyId`, URLs, status, `ConfigVersion`, issue time, and expiry. Clients reject anything else, including a non-empty legacy HMAC value.
- If the private key is missing in Production, backend startup continues but migration signing is disabled; normal sign-in and existing connections remain available. New clients reject the unsigned migration payload. In Development the backend generates a development-only key, but it is trusted only by clients pinned with the matching public key.
- **Rotation:** add the new public key/`KeyId` to the pinned trust set in Controller/Host, deploy those clients, switch the backend private-key path, and keep the old public key pinned until all clients have updated. Do not overwrite the old key file in place.

---

## 2. Step-by-Step Migration Procedure

### Step 1: Prepare the Replacement Server (Old Server Remains Active)
1. Provision the replacement server with .NET 10, Nginx/reverse proxy with valid TLS/HTTPS certificate (e.g., `https://rdp-new.your-domain.example`), and optional Coturn STUN/TURN relay.
2. Copy the existing `session-signing.key` (or `Security:SessionSecret`) and the dedicated `server-migration-signing.key` securely to the replacement server so device JWTs and ECDSA-signed migration configs remain mutually trusted. The migration private key is backend-only and must never be shipped with Controller or Host packages.
3. Replicate or restore your PostgreSQL database snapshot to the replacement server (see `scripts/Backup-Postgres.ps1` and `scripts/Restore-Postgres.ps1`), keeping the existing server online during verification.
4. Start the replacement backend and confirm `https://rdp-new.your-domain.example/api/health` returns HTTP `200 OK` with `"ready": true`.

### Step 2: Test the Replacement Endpoint from the Administrator Console
1. Sign in to the Leo Access Administrator desktop app (or call the Admin API).
2. Navigate to **Settings -> Server & Network Configuration / Safe Migration (Administrator Only)**.
3. Review the currently active endpoint, `ConfigVersion`, and `MigrationStatus`.
4. Enter the replacement HTTPS server URL (e.g., `https://rdp-new.your-domain.example`) and a clear **Migration Reason**.
5. Click **1. Test Replacement Server** (`POST /api/server-migration/test-endpoint`).
   - The backend validates the URL syntax and HTTPS scheme, probes `{target}/api/health`, measures latency, and reports whether the replacement server is healthy and reachable.
   - Do **not** proceed to cutover if the test reports unhealthy or unreachable.

### Step 3: Stage the Replacement Configuration
1. Click **2. Stage Migration** (`POST /api/server-migration/stage`).
2. Confirm `MigrationStatus` changes to `Staged` while `CurrentBackendBaseUrl` remains your existing server.
3. Verify your final PostgreSQL cutover / read-write switchover so both servers are synchronized before redirecting clients.

### Step 4: Activate Signed Cutover
1. Click **3. Activate Signed Cutover** (`POST /api/server-migration/commit`) and confirm the prompt.
2. The backend:
   - Increments `ConfigVersion`.
   - Saves the previous URL into `PreviousBackendBaseUrl`.
   - Promotes `StagedBackendBaseUrl` to `ActiveBackendBaseUrl` and sets `MigrationStatus = Active`.
   - Emits an ECDSA P-256/SHA-256–signed `SignedServerConfigDto` via `GET /api/config/runtime`, with `SignatureAlgorithm`, `KeyId`, and `ExpiresAtUtc`.
   - Logs a `ServerMigrationCommitted` audit event recording the Administrator email, old URL, new URL, reason, and `ConfigVersion`.
3. Keep the old server online for a transition window (recommended: 24–72 hours, or until all offline Hosts have woken up and pulled the signed update). Even Hosts that were offline for days or weeks will automatically receive the signed update if the old server stays up or if DNS points to the new server.

### Step 5: Verify Client & Host Reconnection
1. Open **Computers** in the Administrator Console and **People & Accounts -> Select Controller -> Registered Hosts**.
2. Confirm online Hosts reconnect automatically with updated `LastSeenAt` / `ReconnectedAt` timestamps and **no duplicate Host entries**.
3. Run a test remote control session through the replacement server to verify video, input, clipboard/file transfer, and STUN/TURN relay behavior.

---

## 3. Rollback Procedure

If any issue occurs on the replacement server:

1. In the Administrator Console, open **Settings -> Server & Network Configuration / Safe Migration**.
2. Enter a clear **Rollback Reason** (e.g., `"High TURN latency on new region — reverting"`).
3. Click **Rollback to Previous Server** (`POST /api/server-migration/rollback`) and confirm.
4. The backend:
   - Restores `PreviousBackendBaseUrl` as the active endpoint.
   - Increments `ConfigVersion` so every Controller and Host recognizes the rollback as a newer signed configuration.
   - Sets `MigrationStatus = RolledBack` and writes a `ServerMigrationRolledBack` audit event.
5. **Automatic Host Fail-Safe:** Even if the replacement server itself becomes unreachable before a manual rollback, each Host Service retains `PreviousBackendBaseUrl` in its encrypted local device config (`device-config.json`) and verifies `/api/health` before adopting any new URL.

---

## 4. API Reference (Administrator-Only Endpoints)

| Method | Endpoint | Purpose |
|--------|----------|---------|
| `GET` | `/api/server-migration/status` | Inspect current active URL, previous URL, staged URL, `ConfigVersion`, `MigrationStatus`, and latest signed config metadata. |
| `POST` | `/api/server-migration/test-endpoint` | Validate and probe a replacement backend URL (`/api/health`) and measure latency without modifying active state. |
| `POST` | `/api/server-migration/stage` | Stage a validated replacement URL and optional STUN/TURN overrides while keeping the current server active. |
| `POST` | `/api/server-migration/commit` | Commit staged cutover, increment `ConfigVersion`, sign the runtime config with ECDSA P-256/SHA-256, and record audit trail. |
| `POST` | `/api/server-migration/rollback` | Revert to `PreviousBackendBaseUrl`, increment `ConfigVersion`, issue signed rollback config, and record audit trail. |
| `GET` | `/api/config/runtime` | Authenticated endpoint consumed by Controllers and Hosts to fetch the latest ECDSA-signed runtime configuration (`SignedServerConfigDto`). |

---

## 5. Security Guarantees

- **Strict Role Enforcement:** All `/api/server-migration/*` endpoints require the `Administrator` role (`403 Forbidden` for Controllers and unauthenticated callers).
- **Tamper Detection:** Every `SignedServerConfigDto` carries an ECDSA P-256/SHA-256 signature over the complete canonical payload. Controllers and Hosts verify it with the public key pinned in `ServerMigrationTrust`; unknown `KeyId`, wrong algorithm, expired/future payloads, tampered fields, replayed versions, HTTP targets, raw IP targets, loopback/private hosts, and legacy HMAC-only instructions are rejected.
- **HTTPS Enforcement:** Migration targets must be HTTPS DNS hostnames. HTTP is accepted only for explicit loopback development testing in the backend validator; Controller and Host require HTTPS.
- **Zero Plaintext Secrets:** TURN secrets and signing keys are never exposed in unsigned public payloads or logs.
- **Full Audit Trail:** Every test, stage, commit, and rollback is permanently recorded in the Audit Log.
