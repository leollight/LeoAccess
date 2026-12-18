# Release Notes - `1.1.9.5` (Remote Control UX, Microphone Return Path & Protected Files)

**Release Version:** Controller/backend `1.1.9.5`, per-user Host Agent `1.3.10`
**Overall Readiness Status:** **`DEVELOPMENT RELEASE - UNSIGNED`** *(Contracts 36/36, Security 70/70, Backend 146 passed / 4 skipped, Windows integration 208 passed / 3 external skips in the full desktop suite (211 total). Live two-computer acceptance remains partially pending; see the acceptance checklist in the final report.)*
**Signing:** No code-signing certificate is available. This release is unsigned; integrity is provided by SHA-256 manifests over every payload file. SmartScreen warnings are expected.

## New in `1.1.9.5`
- **One Remote Screen connection control:** the Remote Desktop toolbar now owns the only Connect/Disconnect button, at the far right. The duplicate disconnect control and the detached-viewer Disconnect button are removed.
- **Viewer toolbars:** the in-app viewer toolkit is fixed and non-draggable. Detached/floating and full-screen toolbars remain draggable, stay clamped inside the rendered surface, and remember their position for the current session only.
- **Host system audio and microphone return path (Agent 1.3.10 hotfix):** the Audio control carries Host system audio independently of the camera. A compact `Mic` control sits beside it and turns red/ON only after the first encoded microphone packet is actually sent. The camera microphone delegates to the same main-session microphone; the Host Agent receives Opus over the existing bidirectional WebRTC audio m-line and plays it through WASAPI. Agent 1.3.10 merges Host system-audio send and Controller microphone receive onto that single m-line; earlier 1.3.5/1.3.6 builds used two audio m-lines and stalled video negotiation on the live Host.
- **Camera UI and lifecycle:** duplicate Reduce/Expand/Close controls are removed; `Photo`, `Video` and `Gallery` actions are restored with emoji styling; speaker state uses `🔊`/`🔇`; the microphone is a compact red-when-ON `🎙️` control. Photo capture reuses the current live frame immediately, flashes briefly, saves asynchronously, plays the shutter only after success, and shares the main Gallery index so the capture appears in Files. Minimising the camera turns the same window into a small topmost live feed; restoring reuses the live session; closing releases the Host camera.
- **Shortcuts:** Esc exits full-screen; Alt+P toggles Host Privacy Mode from the focused viewer without leaking the key to the Host. Emergency release remains unchanged.
- **Privacy Screen truth:** the Host physical monitor is blanked by capture-excluded overlays while WGC/DXGI continues to deliver the real desktop to the Controller. The Controller-side full-screen Privacy overlay was removed, so the remote viewer no longer sees a masking panel.
- **Connection truth:** `Reconnecting` is based on genuinely interrupted media (last rendered frame), not a lifetime frame counter or a transient SignalR state. Codec/transport details are confined to Diagnostics; normal screens show `Connected | <resolution> live desktop`.
- **Permissions and Host address:** Host Devices shows the owning account's actual per-Host grant (View Only / Standard Control / Full Access) and refreshes after saves. The Host Agent reports its primary private IPv4 address; the Controller prefers the Host-observed public address, falls back to the Host-reported private address, and never substitutes the Controller's own address.
- **Active-session indicator:** a blinking red header dot appears whenever any remote session is active and clears when all sessions disconnect.
- **Protected Files:** Files > File Protection supports a per-Host, per-account PIN (4-12 digits). Files are encrypted at rest with AES-256-GCM and a random 256-bit master key; the key is wrapped with PBKDF2-SHA256 and DPAPI CurrentUser auto-unlock. New gallery photos/videos and keylog exports are encrypted transparently, existing gallery/keylog files can be protected from the dialog, and protect/unlock/lock/read events are written to a local JSONL audit log. The app opens protected gallery files transparently for the authenticated Windows user; another Windows profile needs the PIN.
- **Visual consistency:** success buttons use a blue-style green gradient, and the header emblem/padding are reduced to return vertical space to content.
- **Privacy input and visible notice (Agent 1.3.10):** the Host Privacy overlay is now a layered, click-through window with a dark translucent backdrop and a centred **PRIVACY MODE** notice, so the person at the Host can see why the display is hidden. `WS_EX_LAYERED | WS_EX_TRANSPARENT` removes the overlay from system-wide hit-testing; remote clicks and keys continue to reach Host applications while Privacy Mode is active. The Controller shows a matching, non-hit-testing Privacy Mode watermark.
- **Host system audio acceptance:** a live session on `DESKTOP-619J3PN` played `C:\Windows\Media\Alarm01.wav` on the Host while the Controller Diagnostics counters advanced (received/played Opus frames), confirming the Host-to-Controller audio return path. Camera microphone playback remains available through the Camera Speaker control.
- **Remote unlock truth and blank-password Hosts (Agent 1.3.10):** Unlock no longer types the stored credential into an arbitrary foreground application. It injects only while the Host is locked, supports a Host with no Windows password (blank credential sealed as a DPAPI sentinel, click + Space + Enter on the lock screen), and reports the real result after polling the lock state. `LockApp`/`LogonUI` foreground detection closes the false "Host is not locked" result. The `Unlock` button now prompts for the Host password when none is stored and exposes a right-click "Update stored Windows password/PIN..." action. The per-user Agent still runs at medium integrity, so a true secure-desktop unlock on LockApp/Winlogon requires the SYSTEM helper described in Known Limitations.
- **Deployment/update truth:** the production Controller update feed (`latest.json`, `latest-safe.json`), Controller update ZIP and staged Controller package were corrected to `1.1.9.5`; the installed Controller was verified as `1.1.9.5`. The per-user Host Agent `1.3.10` remains the only Host capture owner. The previous feed still advertised `1.1.9.3`/staged `1.1.9.4`, which is why a `1.1.9.4` installation could not receive these changes.

---

# Release Notes - `1.1.9.4` (Host-Scoped Files, Unified Unlock, Camera Audio & UI Cleanup)

**Release Version:** Controller/backend `1.1.9.4`, per-user Host Agent `1.3.4`
**Overall Readiness Status:** **`DEVELOPMENT RELEASE - UNSIGNED`** *(Automated suites: Contracts 36/36, Security 70/70, Backend 146 passed / 4 skipped, Windows integration 201 passed / 3 external-Coturn skips in the full desktop suite, with 2 order-dependent desktop/media tests (adaptive-quality, relay-only or host-hook family) that pass in isolation and as a class (Phase2B5 9/9, HostControlPolicy 12/12). Live two-computer acceptance remains partially pending.)*
**Signing:** No code-signing certificate is available. This release is unsigned (`requireAuthenticodeSignature=false`); integrity is provided by SHA-256 manifests over every payload file. SmartScreen warnings are expected.

## New in `1.1.9.4`
- **Host-scoped local storage:** Gallery photos, camera videos and exported keylogs now live under `%USERPROFILE%\Leo Access Files\<account>\Hosts\<HostName>_<DeviceId8>\Gallery|Keylogs`, so two computers with the same display name can never share files. Existing `Pictures\LEO Access` captures are migrated once, and the old index rows are adopted.
- **Files UI:** added gallery rename with extension preservation and collision handling; host-ID filtering for Gallery and Keylogs; keylog text export; consistent list row/hover/selected styling across all data grids.
- **Single Remote Screen connection surface:** the Remote Screen now has a Host selector and dynamic Connect/Disconnect button. Duplicate Host Device controls (Connect, Wake, Approve, Reject, Run App, Keylog, Camera Photo/Video, Set Unlock PW, Remove Access and pre-connect mode/privacy pickers) were removed rather than hidden. Host Device detail keeps Rename, Delete, New Setup Code and merged Unlock.
- **Merged Unlock:** Unlock now wakes a sleeping Host first and then sends the sealed credential; it is driven by `RemoteUnlock`, while legacy `WakeOnLan` grants remain accepted by the backend. The Wake-on-LAN toggle is removed from invitation and permission UIs but existing legacy bits are preserved when saving.
- **Camera and audio controls:** compact camera toolbar; Host camera audio playback with a speaker mute control; separate Controller microphone send control (default OFF); floated/detached camera; camera media and microphone peers are torn down cleanly with the session.
- **Connection truth and privacy:** only an explicit `HostLocked` phase is authoritative, eliminating false unlock banners during capture-provider transitions; Host lock state is probed from the real input desktop and heartbeated; Privacy Screen now shows an explicit lock overlay instead of a stale desktop image.
- **Input latency and video stability:** high-frequency pointer motion now uses the SignalR send fast lane while clicks, keys and releases still await acknowledgement; the Controller coalesces movement to display refresh and bounds in-flight sends. Decoded-frame cursor updates are marshalled to the UI thread, which fixes the decode loop stalling after its first few frames. Remote viewer and detached viewer toolbars are movable and clamped inside the viewport.
- **Packaging:** Controller and Agent builds are version-stamped and SHA-256 manifested; both remain unsigned.
- **Windows Graphics Capture:** the capture border remains a documented limitation because borderless capture requires the packaged `graphicsCaptureWithoutBorder` capability and user consent; the current unpackaged Agent does not set it.

---

# Release Notes — `1.1.9.2` (Host Media Ownership, Capture Fallback & Pipeline Hardening)

**Release Version:** Controller/backend `1.1.9.2`, per-user Host Agent `1.3.2`  
**Overall Readiness Status:** **`DEVELOPMENT RELEASE — UNSIGNED`** *(Automated suites: Contracts 35/35, Security 70/70, Backend 146/150 (4 skips), Windows integration 201/205 (3 external/Coturn skips) with one order-dependent VP8-decode flake that passes in isolation. Live two-computer acceptance remains blocked because the reference Host `DESKTOP-619J3PN` is offline.)*
**Signing:** No code-signing certificate is available. This release is unsigned (`requireAuthenticodeSignature=false`); integrity is provided by SHA-256 manifests over every payload file. SmartScreen warnings are expected.

## New in `1.1.9.2`
- **Host architecture:** the per-user `LeoAccess.Host.Agent` is the sole owner of device identity, signalling, WebRTC media, desktop capture, and input. The legacy machine-wide service is now supervisor-only (`EnableBackendLoop=false`, `EnableWebRtcHostPipeline=false`) and no longer connects to signalling or captures the Session-0 desktop. Invitation documents and the website prefer the Agent ZIP.
- **Repeat invitations:** approval keeps every previously approved device key valid and promotes the staged key only after approval, so a pending repeat request cannot lock out the running Host.
- **Capture reliability:** new GDI BitBlt fallback produces first and continuous frames on static/locked-down desktops, composites the cursor, respects the privacy overlay, detects monitor/lock changes, caps media at 720p, and bounds provider init/frame/dispose with timeouts.
- **Session correctness:** one active Host media connection and one answer per offer, offer-cycle reset, Controller connect gate, termination of failed/Voice-only sessions, Controller-disconnect cleanup after 120s, and cleanup on window close/sign-out.
- **Updates and lifecycle:** file-level Host updater replaces only the agent EXE with rollback; installer/agent launches avoid shell execution; uninstall deletes only agent-owned files and does not unregister a DeviceId owned by another install; sleep prevention, WOL reporting, duplicate identity handling, and four-part version comparison fixed.
- **Packaging:** build scripts stamp the requested version into every published binary, hash every payload file, fail when the release manifest version differs from the staged binaries, and include/verify the Agent ZIP in the distribution bundle.
- **Operations:** backend deploys take a pre-migration database backup, run on `127.0.0.1:55181`, and nginx stops logging invitation tokens and SignalR JWTs; staged release `App_Data` is no longer tracked in Git.

---

# Release Notes — `1.1.0-universal` (One Universal Host Application, Host-Credit Wallet, Controller Autonomy, Optional Email 2FA & Safe Server Migration)

**Release Version:** `1.1.0-universal`  
**Overall Readiness Status:** **`UNIVERSAL HOST RELEASE READY`** *(All local builds, automated security/regression/master-spec test suites, and Windows packaging checks pass; Node.js web bundle rebuild, external VPS/Coturn deployment, commercial OV/EV Authenticode signing, and live international two-PC acceptance execution remain external steps.)*

## New in `1.1.0-universal`
- **Core Architectural Rule — One Universal Standard Host Application:**
  - Eliminated all per-invitation Host building, compiling, designing, and packaging (`HostProfilesController`, `HostIdentityBuildService`, `BuiltInHostIconCatalog`, `ServerImageToIcoConverter`, `HostIdentityContracts`, `HostBrandingRuntime`, `MainWindow.HostDesigner`, `ColorPickerDialog`, `HostDesignerPage`, and unused WiX template `LeoAccess.Host.wxs`).
  - All remote Windows machines install the single standard universal **Leo Access Host** application (`/download/host`, `LeoAccessHost-Setup.exe`). Administrators and Controllers simply generate revocable connection invitation links and configure expiry, connection limits (`TotalConnections` vs `SimultaneousUsers`), single-use/reusable policy, and permissions server-side.
- **Website, Official Controller Downloads & Activation Keys (Prompt 1):**
  - Public Controller download landing page (`/download/controller`), manifest (`/api/downloads/controller/manifest`), and Windows package endpoint (`/api/downloads/controller/package`) alongside the universal Host installer (`/download/host`), surfaced on `WelcomePage.tsx`.
  - Controller activation keys support initial Host-credit allocation (`InitialHostCredits`), controlled redemption policies, transactional credit issuance, activation timestamps (`ActivatedAt`), `Username`, duplicate-activation prevention, and verified email change synchronization across accounts, owned Hosts, workstations, and tokens.
- **Administrator People & Accounts & Host Separation (Prompt 2):**
  - Streamlined People & Accounts listing to display `Email`, `Username`, `Activated (UTC)`, and `Host Credits` (removing unnecessary `2FA` and `Disabled` columns from the main list).
  - Clicking an account row loads full details (`GET /api/users/{id}/details`): activation metadata, security/status controls, registered Hosts (with manage & connect actions), credit transaction history, and direct Administrator credit issuance (`POST /api/users/{id}/credits`) with automatic email notification.
  - Strict Host separation: Controller-owned Hosts no longer clutter the Administrator's main **Computers** dashboard (`GET /api/overview` / `GET /api/devices?scope=mine`) and are accessed exclusively via **People & Accounts -> Select Controller -> Hosts**.
- **Host-Credit Wallet & Single-Use Redemption Codes (Prompt 3):**
  - Credits deduct **strictly 1 credit per qualifying connected session** (`SessionState.Connected`) with per-session idempotency (`session-connect:{sessionId}`). Failed, rejected, or cancelled connections and invitation creation deduct 0 credits.
  - Zero-balance Controllers cannot generate new Host invitations (`402 PaymentRequired`, `host_credits_exhausted`) without interrupting already active sessions.
  - Administrators can generate single-use `CRD_...` credit redemption codes (with credit count, expiry, revocation, and audit logging); Controllers redeem codes atomically (`POST /api/credits/redeem`) with concurrency/replay protection and an immutable ledger.
- **Computers Dashboard & Genuine Availability Tracking (Prompt 5):**
  - Removed the `Unattended` column from the Ready to Connect listing; displays `Computer Name`, `Availability`, `Last Connected`, `Last Disconnected`, and `Last Seen`.
  - Added durable presence timestamps (`LastConnectedAt`, `LastDisconnectedAt`, `LastSeenAt`, `ReconnectedAt`) and automatic duplicate-free reconnection even after extended offline periods.
- **Controller Autonomy & Host Permissions (Prompt 6):**
  - Removed the Administrator-online approval bottleneck: a Controller's first workstation is auto-trusted, and owning Controllers can approve, reject, suspend, unsuspend, rename, revoke, and configure permissions (`ViewScreen`, `ControlMouse`, `ControlKeyboard`, `ClipboardAccess`, `FileTransfer`, `AudioAccess`) on their own Hosts within the Host-owner `ConsentedPermissions` ceiling.
  - Authorized Controllers see their own Hosts' genuine availability and `ObservedPublicIp`, while private LAN IPs, other Controllers' IPs, proxy headers, TURN internals, and network history remain strictly Administrator-only.
- **Remember Me (DPAPI) & Optional Email 2FA (Prompt 7):**
  - Desktop sign-in includes a **Remember Me** option storing an encrypted refresh token via Windows DPAPI (`ProtectedDataScope.CurrentUser`, never plaintext passwords), cleared automatically on logout or token revocation.
  - Optional **Email 2FA** toggle in My Profile / Security settings enforcing short-lived 6-digit OTP verification codes on login (10-minute expiry, 5 max attempts, 3 max resends with cooldown, and anti-enumeration protection).
- **Administrator Safe Server & Network Migration (Prompt 8):**
  - Added Administrator-only **Server & Network Configuration / Safe Migration** workflow (`/api/server-migration/status|test|stage|commit|rollback`) distributing HMAC-SHA256–signed runtime configuration (`GET /api/config/runtime`) automatically to Controllers and Host Services without reinstallation or data loss, with health-checked cutover and instant rollback. See [ServerMigrationAndRollbackGuide.md](ServerMigrationAndRollbackGuide.md).

---

# Release Notes — `1.0.0-stage2g1.5` (Final Platform Alignment & International Two-PC Pilot Readiness)

**Release Version:** `1.0.0-stage2g1.5`  
**Overall Readiness Status:** **`INTERNATIONAL PILOT READY`** *(All local builds, automated security/regression suites, and packaging checks pass; external VPS/Coturn deployment, commercial OV/EV Authenticode signing, and real two-country two-PC acceptance execution remain pending external execution.)*

## New in Stage 2G.1.5 (`1.0.0-stage2g1.5`)
- **Final Strict Three-Role Platform Hierarchy (`Administrator`, `Controller`, `Host`):**
  - Eliminated all obsolete `Operator`, `Viewer`, and `Technician` roles across Contracts, EF Core migrations/constraints, Security, Backend API, SignalR Hub, WPF Controller UI, Host Agent, WebDashboard, tests, and documentation.
  - Added non-destructive EF Core migration `20261127223500_Stage2G15ThreeRoleSingleAdminAndConsentCeiling` migrating `Admin -> Administrator` and `Operator/Viewer -> Controller` while preserving existing data and credentials.
- **Single-Administrator Enforcement Across All Layers:**
  - Enforced strictly one `Administrator` account via PostgreSQL partial unique index (`IX_users_SingleAdministrator`), table `CHECK` constraints (`CK_users_Role_Valid`, `CK_controller_activation_keys_TargetRole_ControllerOnly`), EF Core `SaveChanges` guard, provisioning logic, service-layer authorisation, API endpoints, and UI.
  - Verified against all 7 escalation attack vectors (public registration, activation keys, direct API, role manipulation, DB-level privilege manipulation, emergency account recovery, and 10-way concurrent registration storm) without locking out the legitimate Administrator.
- **Strict Controller IP Privacy & Audited Administrator Network Diagnostics:**
  - Stripped Host/Controller/proxy/TURN relay IP addresses from all non-Admin Controller API responses (`/api/devices`, `/api/overview`, `/api/network/controller/self`, `/api/network/controller/hosts/{id}`, `/api/config/runtime`), audit summaries (IPv4 + IPv6 redaction), session messages, and the WebRTC diagnostics HUD.
  - Preserved full audited Administrator visibility into distinct `ObservedPublicIp`, `ReportedPrivateIp`, `TurnRelayAddress`, `IntermediaryProxyAddress`, connection mode, and network history.
- **Adaptive International Connectivity (Direct WebRTC + STUN + Coturn TURN Fallback):**
  - Switched default transport mode to adaptive (`Relay:RelayOnly = false`, `iceTransportPolicy = "all"`) offering STUN + ephemeral HMAC-authenticated Coturn TURN (UDP/TCP 3478 + TLS 5349), while preserving dynamic Administrator `RelayOnly = true` override.
  - Removed hardcoded `localhost` defaults from Controller First-Run Wizard, MainWindow, and invitation link construction; added read-only `scripts\Test-ExternalDeploymentReadiness.ps1` and updated `deployment\vps\deploy-relay.sh` & `server.production.example.json`.
- **Host Consent Ceiling, Immediate Supervision Termination & Safe UAC Cancellation:**
  - Bound each enrolled Host to its Host-consented permission ceiling (`ConsentedPermissions`, `ConsentedUnattendedAccess`), blocking silent expansion beyond Host consent (`403`) while immediately terminating active sessions on permission restriction, unattended disable, Host suspension, or Controller suspension.
  - Streamlined friend Host onboarding (default `AutoApprove = true` upon explicit Host consent within Controller quota) and hardened UAC cancellation so temporary bootstrap files are deleted without consuming or failing the invitation (`InstallationStarted -> AwaitingHostConsent`).
  - Added Controller Activation Key mode directly to the WPF First-Run Wizard and added Suspend/Unsuspend Host controls to Controller & WebDashboard UIs.
- **International Two-PC Acceptance Kit:**
  - Added [Stage2G15_InternationalTwoPcAcceptanceKit.md](Stage2G15_InternationalTwoPcAcceptanceKit.md) covering Computer A (Admin + Controller) and Computer B (Friend 4-step remote onboarding) with all 18 numbered live tests tracked honestly as `PENDING LIVE EXECUTION`.

---

# Release Notes — `1.0.0-stage2g1.4` (Two-Link Distribution, Platform Identity, Network Visibility & Production Signing)

**Release Version:** `1.0.0-stage2g1.4`  
**Overall Readiness Status:** **`DEVELOPMENT & PILOT READY (PRODUCTION CODE SIGNING & TWO-PC / REAL-HOST OS VERIFICATION PENDING EXTERNAL REQUIREMENTS)`**

## New in Stage 2G.1.4 (`1.0.0-stage2g1.4`)
- **Accurate Multi-Indicator Windows OS Identity ([Invoke-HostInstallPreflight.ps1](../scripts/Invoke-HostInstallPreflight.ps1)):**
  - Fixed Outstanding Issue A where Windows 11 Build `26300` was misidentified as `"Windows 10 Pro"` due to Microsoft's legacy registry `ProductName` compatibility shim. Resolves `Windows 11` cleanly via build `>= 22000`, `InstallationType`, `ProductType`, Edition, DisplayVersion, and CIM `Win32_OperatingSystem`, preserves raw values, and fails closed on conflicting or missing OS indicators (`ConflictingIndicators` / `Unknown`).
- **Two Separate Official Distributions ([ControllerDistributionController.cs](../src/LeoAccess.Backend/Controllers/ControllerDistributionController.cs)):**
  - Public general Controller download landing page (`GET /download/controller`), integrity manifest (`GET /api/downloads/controller/manifest`), and package download (`POST /api/downloads/controller/package`) containing zero Host tokens, `.rdinvite` handoffs, or secrets.
  - Hardened single-use Host invitation link (`/invite/{token}`) remains strictly separate, expiring, revocable, quota-bounded for `Operator`, and blocked for `Viewer`.
- **Controller Activation Keys & Strict Role Boundaries ([ActivationKeysController.cs](../src/LeoAccess.Backend/Controllers/ActivationKeysController.cs) & [AuthController.cs](../src/LeoAccess.Backend/Controllers/AuthController.cs)):**
  - Administrator-issued `ACT_...` activation keys stored as SHA-256 hashes at rest (`MaxUses` atomic enforcement, expiry, revocation, audit redaction, URL query-parameter rejection) for provisioning `Operator` or `Viewer` accounts ONLY — Administrator activation via key is blocked (`403`).
  - Backend-enforced `MaxHostQuota`, Operator isolation, `AutoApprove=false` boundary for `Operator`, Host `suspend`/`unsuspend`, and visible Administrator identity on the Host Agent active-session banner.
- **Role-Restricted Network Visibility & Audited IP Diagnostics ([NetworkDiagnosticsController.cs](../src/LeoAccess.Backend/Controllers/NetworkDiagnosticsController.cs) & [NetworkObservationService.cs](../src/LeoAccess.Backend/Services/NetworkObservationService.cs)):**
  - Controllers see only their own workstation and authorised Host's current public/private IP and Direct vs TURN connection mode (zero IP history, zero other Controllers' IPs).
  - Administrators see Hosts + Controllers, distinct `ObservedPublicIp`, `ReportedPrivateIp`, `TurnRelayAddress`, `IntermediaryProxyAddress`, historical IP timeline, retention purge, and searchable Admin UI (`🌐 Network & IPs`) with every Admin query audited.
- **Authenticode Production Signing Pipeline & Outbound Firewall Compatibility ([Invoke-ArtifactSigning.ps1](../scripts/Invoke-ArtifactSigning.ps1) & [Test-FirewallConnectivity.ps1](../scripts/Test-FirewallConnectivity.ps1)):**
  - Explicit `Development` (`isDevelopmentUnsigned=true`) vs fail-closed `Production` signing modes supporting `signtool.exe` and external HSM/EV `-SigningCommand`, RFC3161 timestamping, chain trust, signer subject/thumbprint enforcement, and 12-case `AuthenticodePolicyEvaluator` + `ReleaseUpdateService` rejection matrix.
  - Read-only firewall profile inspection & outbound Backend/TURN reachability diagnostics preserving Windows Defender Firewall default inbound blocking.

## Previous Stage 2G.1.3.1 Baseline Preserved
- Fail-closed preflight readiness, canonical manifest path containment, and tri-state Windows service/task/registry probes.

## Known Limitations
1. Real commercial OV/EV Authenticode production signing is **blocked** locally without an organisation code-signing certificate (pipeline implemented & fixture-tested; shipped binaries remain `Development` unsigned).
2. Real `LeoAccessHostService` elevated OS installation was intentionally NOT executed on this everyday developer workstation.
3. Physical two-PC onboarding, cross-NAT WebRTC/TURN session verification, and external hosted Coturn validation remain pending operator two-machine execution.

**Release Version:** `1.0.0-stage2g1.3.1`  
**Overall Readiness Status:** **`READY FOR CONTROLLED REAL-INSTALLATION PILOT (PREFLIGHT HARDENED & VERIFIED; REAL ELEVATED OS RUN DEFERRED TO STAGE C)`**

## New in Stage 2G.1.3.1 (`1.0.0-stage2g1.3.1`)
- **Fail-Closed Preflight Readiness ([Invoke-HostInstallPreflight.ps1](file:///C:/Users/deenl/.gemini/antigravity/scratch/LeoAccess/scripts/Invoke-HostInstallPreflight.ps1)):**
  - Enforces fail-closed `PreflightReady=False` (exit `2`) when `-PackageDir` is omitted/missing, `host-package-manifest.json` is absent or malformed, schema fields (`product`, `version`, `runtime`, boolean `requireAuthenticodeSignature`, `generatedAtUtc`, `files`) are invalid, core Host executables are omitted, file sizes or SHA-256 digests mismatch, `requireAuthenticodeSignature=true` encounters unsigned or invalid-signature binaries, invitation handoff files are missing/invalid/expired (in default invitation mode; `-PackageOnly` explicitly scopes standalone bundle checks), or `-VerifyOnline` fails.
  - Converts all Windows probes (`sc.exe`, `schtasks.exe`, Uninstall registry, `EventLog\Application` registry, install/secrets directories) to tri-state probes so `UnknownAccessDenied` and `UnknownQueryError` are NEVER treated as confirmed absence and always force `PreflightReady=False`.
  - Refuses writing diagnostic reports unless `-OutputReportPath` is explicitly provided and outside protected LeoAccess directories.
- **Canonical Manifest Path Containment ([Invoke-HostInstallPreflight.ps1](file:///C:/Users/deenl/.gemini/antigravity/scratch/LeoAccess/scripts/Invoke-HostInstallPreflight.ps1) & [HostInvitationHandoff.cs](file:///C:/Users/deenl/.gemini/antigravity/scratch/LeoAccess/src/LeoAccess.Host.Installer/HostInvitationHandoff.cs)):**
  - Eliminated prefix-collision `StartsWith()` checks in both PowerShell preflight and C# `HostPackageVerifier`; enforces canonical trailing-separator root containment, rejects absolute, root-relative, drive-qualified, UNC, alternate data stream (`:`), parent-traversal (`..`), `.`, reparse point/symlink, and duplicate/ambiguous case/separator entries.
- **Automated PowerShell 5.1 & xUnit Security Tests ([Test-HostInstallPreflight.ps1](file:///C:/Users/deenl/.gemini/antigravity/scratch/LeoAccess/scripts/Test-HostInstallPreflight.ps1) & [Stage2G13HostInstallReadinessTests.cs](file:///C:/Users/deenl/.gemini/antigravity/scratch/LeoAccess/tests/LeoAccess.Windows.IntegrationTests/Stage2G13HostInstallReadinessTests.cs)):**
  - Added 12 Windows PowerShell 5.1 security test suites (wired into xUnit `Stage2G13`) plus C# containment regression coverage.

## Known Limitations
1. Real `LeoAccessHostService` installation was intentionally NOT executed on the developer's everyday workstation.
2. Release EXEs remain unsigned locally (`requireAuthenticodeSignature: false`); an EV/OV Authenticode code-signing certificate is required before public distribution.
3. Physical two-PC onboarding, elevated VM SCM service lifecycle verification, and live external Coturn relay across separate NATs remain deferred until external target execution.