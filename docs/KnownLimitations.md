# Known Limitations & Environment Prerequisites (`1.1.9.4`)

1. **Windows Graphics Capture yellow border (`BEST-EFFORT`):** Windows draws a system capture border. The unpackaged Host cannot declare the `graphicsCaptureWithoutBorder` package capability or obtain borderless consent, so the border remains until the Agent is packaged/MSIX-signed. The SDK 19041 projection exposes no `IsBorderRequired` property to set.
2. **TURN relay latency (`ENVIRONMENTAL`):** When direct WebRTC connectivity fails, media and input traverse the public Coturn relay; pointer/video latency is materially higher than on a direct LAN route. The new pointer fast lane reduces controller-side queueing but cannot remove relay transit time.
3. **Unsigned release (`BLOCKED - NO CERTIFICATE`):** Controller, Agent and installer binaries remain development-unsigned and use SHA-256 manifests only.
4. **Live two-computer acceptance (`PARTIAL`):** The deterministic suites pass; the full Windows desktop run can show two order-dependent desktop/media tests (adaptive-quality, relay-only or host-hook family); those tests pass in isolation and their classes pass separately (12/12 HostControlPolicyTests, 9/9 Stage2B5ResilienceIntegrationTests). Live screen video (1280x720 VP8 over TURN relay), camera video/audio, Controller microphone toggle, Privacy Screen activation, host-ID gallery save/rename and Agent 1.3.4 self-update were exercised against `DESKTOP-619J3PN`. WGC border removal, floating-viewer drag, merged Unlock against a locked Host and a full end-to-end session teardown pass remain final manual checks.

## Older Environment Prerequisites


1. **Web Dashboard Static Asset Rebuild (`REQUIRES NODE.JS`):**
   - All React/TypeScript sources under `web\LeoAccess.WebDashboard\src\` have been updated for `1.1.0-universal` (universal Host architecture, Controller download links, People & Accounts columns, Host credits, removal of Host Identity Designer). Because `node`/`npm` is not installed on this local build machine, running `npm ci && npm run build` inside `web\LeoAccess.WebDashboard` on a Node.js-enabled workstation/CI runner is required to refresh the compiled SPA bundle in `src\LeoAccess.Backend\wwwroot\assets\`.
   - Server-rendered ASP.NET Core endpoints (`/download/controller`, `/download/host`, `/invite/{token}`, and all `/api/*` endpoints) work immediately without Node.js.
2. **External VPS Backend & Public Coturn Deployment (`REQUIRED BEFORE LIVE TWO-PC TEST`):**
   - No live internet VPS, public DNS domain, or external Coturn server is provisioned inside this local workspace. Real international connectivity requires deploying `BackendDeployment\` + Coturn on an internet-reachable VPS and verifying it with `TestKit\Test-ExternalDeploymentReadiness.ps1`.
3. **Real Two-Computer International Acceptance Test (`PENDING LIVE EXECUTION`):**
   - Automated tests verify universal Host invitation workflows, Host credits, People & Accounts separation, Controller autonomy, Remember Me DPAPI storage, Email 2FA, signed server migration/rollback, and Host installer logic in isolated environments. Real cross-country two-PC connectivity has **not** yet been executed and is tracked in `docs\Stage2G15_InternationalTwoPcAcceptanceKit.md`.
4. **Commercial OV/EV Authenticode Code Signing (`BLOCKED — NO CERTIFICATE ON WORKSTATION`):**
   - The `Development` vs fail-closed `Production` signing pipeline (`Invoke-ArtifactSigning.ps1`, `AuthenticodePolicyEvaluator`, `HostPackageVerifier`, `ReleaseUpdateService`) is implemented and tested, but no commercial OV/EV code-signing certificate exists locally. Shipped `1.1.0-universal` Windows binaries are explicitly marked `Development` unsigned (`isDevelopmentUnsigned=true`, `requireAuthenticodeSignature=false`) and will trigger Windows SmartScreen warnings until commercially signed.
5. **Real Elevated Host Windows Service Install (`DEFERRED TO CLEAN TARGET PC`):**
   - In accordance with workstation safety constraints, `LeoAccessHostService` was intentionally NOT installed on the developer workstation. Live Session 0 -> Interactive Console Agent verification occurs during clean target PC or VM testing.
6. **PostgreSQL Live Tests Without `REMOTEDESKTOP_TEST_PG`:**
   - Dedicated `[PostgresFact]` tests skip cleanly when `REMOTEDESKTOP_TEST_PG` is unset (preserving the local PostgreSQL 17 instance untouched); all backend functional, migration, credit, 2FA, and security suites run against isolated EF Core InMemory databases.
7. **Linux Deployment Scripts:**
   - Linux `.sh` deployment scripts under `deployment\vps\` require an Ubuntu/Debian VPS host.
