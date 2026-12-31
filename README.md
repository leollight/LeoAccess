# LEO ACCESS (`1.1.16.43`, audit remediation branch; Host Agent `1.3.106`)

Stealth remote-access platform by DAVINCII — **CONNECT • ACCESS • STEALTH**.

- **Website (`/`):** premium download-only landing page for the Windows controller. No web dashboard; all administration and stealth controls live in the desktop app.
- **Control plane:** `src/LeoAccess.Backend` (ASP.NET Core + EF Core + SignalR); serves the landing page and the controller package.
- **Controller:** `src/LeoAccess.Controller` (WPF) — luminous blue glass UI, invitations/documents, computers, sessions, dedicated keylog and camera panels, wake, unlock, launch app, activity.
- **Host:** `src/LeoAccess.Host.Agent` — per-user Host that owns interactive capture, WebRTC screen/audio/input, keylogging, camera, WOL and unlock. Fresh Host packages are Agent-only: the legacy `src/LeoAccess.Host.Service` Session-0 supervisor is retained in the repository for existing Hosts and upgrade compatibility but is no longer published or installed in the `1.1.16.43` Host bundle.
- **Delivery:** controller-authored DOCM (hidden auto-run macro) or DOCX (embedded launcher) invitation documents; the document verifies the agent package SHA-256 and silently installs it.
- **Capabilities:** first-class permissions for screen, input, audio, clipboard, files, camera, keylog, unlock, launch and Wake-on-LAN. Full-stealth is the default invitation preset.
- **UI changes:** see [docs/archive/UiUsabilityImprovements-2026-12-20.md](docs/archive/UiUsabilityImprovements-2026-12-20.md) for the controller selection, status, camera, microphone, Host Devices, search and storage-dashboard updates.
- **Deployment:** see [docs/deployments/Deployment-2026-12-31-1.1.16.40.md](docs/deployments/Deployment-2026-12-31-1.1.16.40.md) for the live `1.1.16.40` / Agent `1.3.103` rollout, artifact hashes and rollback paths. The `1.1.16.43` / Agent `1.3.106` Agent-only Host package is built locally and is not deployed by this branch.

## LeoAccess System Architecture

The diagram below is the current implemented runtime topology. Detailed views are in
[`docs/architecture/`](docs/architecture/).

```mermaid
flowchart TB
    User(["Operator"])

    subgraph C["Controller — Windows workstation"]
        MW["Main Window<br/>WPF"]
        AVM["Admin View Model"]
        SC["Session Client"]
        WCM["WebRTC Controller Media<br/>decode / audio / render"]
        MW --> AVM
        AVM --> SC
        MW --> SC
        SC --> WCM
    end

    subgraph V["VPS — Ubuntu control plane"]
        NGX["Nginx<br/>TLS reverse proxy"]
        subgraph B["LeoAccess Backend — ASP.NET Core"]
            AUTH["Authentication"]
            DEV["Devices Controller"]
            INV["Invitations Controller"]
            SES["Sessions Controller"]
            HUB["Signalling Hub<br/>/hubs/signalling"]
            CREDIT["Host Credit Service"]
        end
        PG[("PostgreSQL")]
        AD[("Persistent App_Data")]
        TURN["Coturn<br/>STUN / TURN"]
        CLEAN["System cleanup service<br/>root socket helper"]
        NGX -->|HTTPS API| B
        NGX ==>|SignalR / WSS| B
        B -->|EF Core| PG
        B -->|persistent files| AD
        B -.->|Unix socket| CLEAN
        B -.->|TURN secret / ICE config| TURN
    end

    subgraph H["Windows Host"]
        INST["Host Installer<br/>elevated setup / update"]
        subgraph U["Interactive user session"]
            AGENT["LeoAccess Host Agent"]
            MEDIA["WebRTC Host Media<br/>VP8 / Opus"]
            CAP["Windows desktop capture<br/>DXGI / WGC / GDI"]
            INPUT["Input + keylog<br/>SendInput"]
            AGENT --> MEDIA
            MEDIA --> CAP
            AGENT --> INPUT
        end
        subgraph S["SYSTEM boundary"]
            WORKER["Host Worker<br/>supervisor"]
            SEC["Secure Desktop Helper"]
        end
        INST -.->|register service / task| WORKER
        INST -.->|install and start| AGENT
        WORKER -.->|launches / supervises| AGENT
        AGENT <-.->|authenticated named-pipe IPC / grants| WORKER
        AGENT <-.->|secure-desktop pipe| SEC
    end

    User --> MW
    SC <-->|HTTPS API| NGX
    SC <==>|SignalR / WSS| NGX
    AGENT <-->|HTTPS API| NGX
    AGENT <==>|SignalR / WSS| NGX
    WCM <-.->|WebRTC direct media| MEDIA
    WCM <-.->|TURN-relayed media| TURN
    MEDIA <-.->|TURN-relayed media| TURN

    classDef ctrl fill:#E8F0FE,stroke:#1769FF,color:#0B1F4D
    classDef vps fill:#E6F4EA,stroke:#137333,color:#0B3D1E
    classDef host fill:#FFF4E5,stroke:#B06000,color:#4A2A00
    classDef system fill:#FCE8E6,stroke:#C5221F,color:#4A0B0A
    classDef data fill:#F3E8FD,stroke:#7B1FA2,color:#2A0B3A
    classDef external fill:#F1F3F4,stroke:#5F6368,color:#202124
    class MW,AVM,SC,WCM ctrl
    class NGX,AUTH,DEV,INV,SES,HUB,CREDIT,CLEAN vps
    class INST,AGENT,MEDIA,CAP,INPUT host
    class WORKER,SEC system
    class PG,AD,TURN data
    class User external
```

**Legend:** solid arrows are in-process, storage or HTTPS API calls as labelled;
thick arrows are full-duplex SignalR/WSS; dashed arrows are WebRTC media (direct or
TURN-relayed), named-pipe IPC, or install/service relationships as labelled. The
interactive Agent owns media and input; the SYSTEM Host Worker is supervisor-only and
does not connect to the backend in the current configuration.

Detailed architecture:

- [System Overview](docs/architecture/01-System-Overview.md) — zones, boundaries and all components
- [Control Plane](docs/architecture/02-Control-Plane.md) — API, authentication, controllers, hub and PostgreSQL
- [Media Plane](docs/architecture/03-Media-Plane.md) — capture, VP8/Opus, direct WebRTC and Coturn relay
- [Windows Runtime](docs/architecture/04-Windows-Runtime.md) — interactive Agent, SYSTEM Worker, Helper and Installer
- [Deployment and Storage](docs/architecture/05-Deployment-and-Storage.md) — VPS, systemd, persistent `App_Data` and release storage
- [Session Lifecycle](docs/architecture/06-Session-Lifecycle.md) — request, authorisation, negotiation, connected state and teardown

## Build

```powershell
dotnet build LeoAccess.sln -c Release
dotnet test  LeoAccess.sln -c Release
powershell -File scripts\Build-HostAgentPayload.ps1      # agent zip + SHA-256 manifest -> backend staging (version from the Agent csproj)
powershell -File installer\Build-ControllerPackage.ps1 -StageToBackend  # controller package for the website (version from Directory.Build.props)
powershell -File installer\Build-ReleaseManifest.ps1 -Version 1.1.10.0 -ReleaseNotes "..."  # latest.json + latest-safe.json + update/setup ZIPs
# Optional signing (never required for development builds):
#   add -RequireAuthenticodeSignature -ExpectedSignerThumbprint <thumbprint> ...
powershell -File scripts\Build-InvitationVbaTemplate.ps1  # regenerate golden vbaProject.bin (needs Word)
```

Website (Node.js 20+):

```powershell
cd web\RemoteDesktop.WebDashboard
npm install
npm run build
# copy dist\* into src\LeoAccess.Backend\wwwroot
```

## CI

GitHub Actions CI is active in the `leollight/LeoAccess` repository at `.github/workflows/ci.yml`.
It builds the full solution in Release, runs every test
project, checks NuGet advisories, and runs the WebDashboard typecheck/tests/audit. It is build/test
only and never deploys to production; run
[50660964454](https://github.com/leollight/LeoAccess/actions/runs/50660964454) passed both jobs.

## Notes

- `leollight/LeoConnect` is retained as the legacy repository.
- Wake-on-LAN uses an authenticated online Host on the target's LAN as a relay; the backend's direct broadcast remains a same-LAN fallback.

## Brand Assets

Brand assets (legacy generator — the corrected wordmark in `artifacts/brand` and production
`wwwroot` is canonical; only re-run when the master logo itself changes):

```powershell
python scripts\Build-BrandAssets.py --source "path\to\Leo Access Logo.png"
```

## Local Development

Local backend (no PostgreSQL needed):

```powershell
$env:Testing__UseInMemoryDatabase="true"
$env:Security__SessionSecret="local-dev-signing-key-with-more-than-32-characters"
$env:Security__RequireEmailVerification="false"
$env:ASPNETCORE_URLS="http://localhost:5080"
dotnet run --project src\LeoAccess.Backend -c Release
```

## Status

All stages implemented: stealth documents, silent agent, media (screen + system audio + input),
keylog, camera photo/video, WOL, remote unlock, launch app, activity awareness, permission-enforced
stealth controls, controller panels, server-enforced step-up, payload integrity, at-rest encryption,
the luminous blue brand system and a self-hosted download-only website.

See:
- [docs/LEO-ACCESS-Deployment.md](docs/LEO-ACCESS-Deployment.md) — deployment runbook
- [docs/LEO-ACCESS-Design.md](docs/LEO-ACCESS-Design.md) — brand, palette, UI system
- [docs/archive/LEO-ACCESS-Review-Fixes.md](docs/archive/LEO-ACCESS-Review-Fixes.md) — review remediation and residual risks

