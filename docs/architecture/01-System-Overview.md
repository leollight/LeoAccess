# 01 — System Overview

This is the current, implemented architecture on `antigravity-remote-fixes`.
It describes runtime relationships verified in the source, not a proposed design.
All components and paths below are existing implementation; no proposed architecture
is mixed into these diagrams.

## Main diagram

```mermaid
flowchart LR
    User(["Operator"])

    subgraph CTRL["Controller — Windows workstation"]
        MW["Main Window<br/>WPF"]
        AVM["ControllerAdminViewModel"]
        SC["SessionClient"]
        WCM["WebRtcControllerMediaSession<br/>decode / audio / render"]
        MW --> AVM
        AVM --> SC
        MW --> SC
        SC --> WCM
    end

    subgraph VPS["VPS — Ubuntu control plane"]
        NGX["Nginx<br/>TLS reverse proxy"]
        BE["LeoAccess Backend<br/>ASP.NET Core"]
        AUTH["Authentication<br/>JWT + refresh + device ECDSA"]
        DEV["Devices Controller"]
        INV["Invitations Controller"]
        SES["Sessions Controller"]
        HUB["Signalling Hub<br/>/hubs/signalling"]
        CREDIT["Host Credit Service"]
        PG[("PostgreSQL")]
        DATA[("Persistent App_Data<br/>installers / feeds / history")]
        TURN["Coturn<br/>STUN / TURN"]
        CLEAN["System cleanup service<br/>root socket helper"]
        NGX --> BE
        BE --- AUTH
        BE --- DEV
        BE --- INV
        BE --- SES
        BE --- HUB
        BE --- CREDIT
        BE --> PG
        BE --> DATA
        BE --> CLEAN
        BE -.->|shared TURN secret / ICE config| TURN
    end

    subgraph HOST["Windows Host"]
        INST["Host Installer<br/>elevated setup / update"]
        subgraph USER["Interactive user session"]
            AGENT["LeoAccess Host Agent"]
            MEDIA["WebRTC Host Media<br/>VP8 / Opus"]
            CAP["Windows desktop capture<br/>DXGI / WGC / GDI"]
            INPUT["Input + keylog<br/>SendInput"]
            AGENT --> MEDIA
            MEDIA --> CAP
            AGENT --> INPUT
        end
        subgraph SYSTEM["SYSTEM boundary"]
            WORKER["Host Worker<br/>LeoAccessHostService"]
            SECURE["Secure Desktop Helper<br/>LeoAccessSecureDesktop"]
        end
        INST -.->|registers service / task| WORKER
        INST -.->|registers helper service| SECURE
        INST -.->|installs and starts| AGENT
        WORKER -.->|launches / supervises| AGENT
        AGENT <-.->|authenticated named-pipe IPC / grants| WORKER
        AGENT <-.->|secure-desktop pipe| SECURE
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
    class NGX,BE,AUTH,DEV,INV,SES,HUB,CREDIT,CLEAN vps
    class INST,AGENT,MEDIA,CAP,INPUT host
    class WORKER,SECURE system
    class PG,DATA,TURN data
    class User external
```

## Communication legend

| Style | Path | Meaning |
| --- | --- | --- |
| Solid line | Controller/Host to Nginx/Backend; in-process calls | HTTPS API request, JWT/device authentication, and local component calls as labelled |
| Thick line | Controller/Host to Nginx and Signalling Hub | Full-duplex SignalR over WSS (`/hubs/signalling`); SDP, ICE, input, status and control events |
| Dashed line, direct | Controller and Host | Bidirectional WebRTC media direct between peers; SRTP/VP8 video and Opus audio |
| Dashed line, via Coturn | Controller and Coturn and Host | Bidirectional TURN-relayed WebRTC media when direct connectivity is unavailable |
| Dashed line, local | Agent and Host Worker / Secure Desktop Helper | Authenticated local named-pipe IPC; no network hop |
| Line to database | Backend to PostgreSQL | EF Core / Npgsql persistence |
| Line to persistent data | Backend to App_Data | Disk-backed package, release-feed, signing and history storage |
| Dashed setup arrows | Host Installer to services/Agent | Windows service registration, scheduled-task creation and binary installation |

`Host Worker` is the legacy machine service supervisor. In the current production
configuration it has `EnableBackendLoop = false` and `EnableWebRtcHostPipeline = false`;
the interactive Agent is the sole signalling/media/input owner. The Worker still
launches/supervises the Agent and verifies the authenticated named-pipe connection.

## Component map

| Zone | Component | Source / responsibility |
| --- | --- | --- |
| Controller | Main Window | `src/LeoAccess.Controller/MainWindow.xaml.cs` — WPF shell, session viewport, controls |
| Controller | Admin View Model | `src/LeoAccess.Controller/ViewModels/ControllerAdminViewModel.cs` — devices, invitations, sessions, users, audit |
| Controller | Session Client | `src/LeoAccess.Controller/Services/SessionClient.cs` — HTTP API, SignalR, session recovery, controller media lifecycle |
| Controller | WebRTC Controller Media | `src/LeoAccess.Media/WebRtc/WebRtcControllerMediaSession.cs` — VP8 decode, Opus playback/capture, ICE |
| VPS | Nginx | TLS termination, API and WebSocket reverse proxy, public website |
| VPS | LeoAccess Backend | `src/LeoAccess.Backend` — ASP.NET Core, EF Core, SignalR, background services |
| VPS | Authentication | `AuthController`, token service, device challenge/authentication |
| VPS | Devices Controller | Enrolment, approval, presence, re-enrolment, wake support |
| VPS | Invitations Controller | DOCM/DOCX generation, landing pages, installer downloads and overlays |
| VPS | Sessions Controller | Session request, state transitions, ICE/TURN credentials, participant checks |
| VPS | Signalling Hub | `Hubs/SignallingHub.cs` — device/user groups, session channels, offer/answer/ICE relay |
| VPS | Host Credit Service | Reservation, charge, release, wallet and audit records |
| VPS | PostgreSQL | Authoritative users, devices, sessions, invitations, credits and audit data |
| VPS | Persistent App_Data | `/var/lib/leoaccess/App_Data` linked as the application's `App_Data` |
| VPS | Coturn | STUN/TURN service; direct and relayed media paths |
| VPS | System cleanup service | `leoaccess-system-clean.socket` → root per-connection helper |
| Host | Host Installer | `src/LeoAccess.Host.Installer` — elevated install/upgrade, service and task setup |
| Host | Interactive Agent | `src/LeoAccess.Host.Agent` — per-user signalling, WebRTC media, input, keylog, updates |
| Host | Host Worker | `src/LeoAccess.Host.Service` — SYSTEM supervisor and authenticated Agent IPC |
| Host | Secure Desktop Helper | `LeoAccessSecureDesktop` service using the same helper executable on the secure desktop |
| Host | WebRTC Host Media | `src/LeoAccess.Media/WebRtc/WebRtcHostMediaSession.cs` — capture, VP8 encode, Opus audio, RTP |
| Host | Windows desktop capture | DXGI Desktop Duplication, Windows Graphics Capture and GDI/lock-screen fallbacks |

## Related diagrams

- [Control Plane](02-Control-Plane.md)
- [Media Plane](03-Media-Plane.md)
- [Windows Runtime](04-Windows-Runtime.md)
- [Deployment and Storage](05-Deployment-and-Storage.md)
- [Session Lifecycle](06-Session-Lifecycle.md)
