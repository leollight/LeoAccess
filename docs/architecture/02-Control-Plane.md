# 02 — Control Plane

The control plane is the authoritative ASP.NET Core backend, its PostgreSQL
database and the SignalR signalling hub. All HTTP API and WSS traffic enters through
Nginx.

## Request and signalling paths

```mermaid
flowchart LR
    subgraph C["Controller"]
        UI["Main Window / Admin View Model"]
        SC["SessionClient"]
        UI --> SC
    end

    subgraph P["VPS — Nginx"]
        NGX["TLS reverse proxy<br/>HTTPS + WSS"]
    end

    subgraph B["LeoAccess Backend"]
        AUTH["AuthController<br/>/api/auth/*"]
        DEV["DevicesController<br/>/api/devices/*"]
        INV["InvitationsController<br/>/api/invitations/*"]
        SES["SessionsController<br/>/api/sessions/*"]
        HUB["SignallingHub<br/>/hubs/signalling"]
        CREDIT["HostCreditService"]
        NOTIFY["ControlPlaneNotifier"]
        CLEAN["StaleSessionCleanupService"]
        AUTH --- NOTIFY
        DEV --- NOTIFY
        INV --- NOTIFY
        SES --- CREDIT
        SES --- NOTIFY
        HUB --- NOTIFY
        CLEAN --- CREDIT
    end

    DB[("PostgreSQL<br/>users / devices / sessions / invitations / credits / audit")]
    FILES[("App_Data<br/>staged installers / documents / release feed")]

    SC -->|HTTPS JSON + JWT| NGX
    SC ==>|SignalR / WSS| NGX
    NGX --> AUTH
    NGX --> DEV
    NGX --> INV
    NGX --> SES
    NGX ==> HUB
    AUTH --> DB
    DEV --> DB
    INV --> DB
    SES --> DB
    CREDIT --> DB
    CLEAN --> DB
    INV --> FILES
    HUB --> DB
    NOTIFY ==>|group events| HUB
    HUB ==>|WSS events / replies| NGX

    classDef ctrl fill:#E8F0FE,stroke:#1769FF,color:#0B1F4D
    classDef proxy fill:#E6F4EA,stroke:#137333,color:#0B3D1E
    classDef api fill:#E8F0FE,stroke:#1769FF,color:#0B1F4D
    classDef data fill:#F3E8FD,stroke:#7B1FA2,color:#2A0B3A
    classDef bg fill:#FFF4E5,stroke:#B06000,color:#4A2A00
    class UI,SC ctrl
    class NGX proxy
    class AUTH,DEV,INV,SES,HUB api
    class CREDIT,NOTIFY,CLEAN bg
    class DB,FILES data
```

## Endpoint ownership

| Route | Controller | Responsibility |
| --- | --- | --- |
| `/api/auth/*` | `AuthController` | Setup, login, refresh, verify/reset account, controller activation, step-up grants |
| `/api/devices/*` | `DevicesController` | Device enrolment/challenge, approval, presence, re-enrolment, wake support |
| `/api/invitations/*`, `/invite/{token}`, `/install/{token}` | `InvitationsController` | Invitation lifecycle, DOCM/DOCX documents, landing page, installer handoff and downloads |
| `/api/sessions/*` | `SessionsController` | Session request, participant authorisation, state transitions, ICE/TURN configuration |
| `/hubs/signalling` | `SignallingHub` | Device/user groups, session channels, SDP/ICE relay, input, status and control events |
| `/api/health` | `HealthController` | Liveness, database readiness, relay configuration summary |

## Authentication and authorisation

- Users authenticate with `POST /api/auth/login`; access tokens are short-lived
  JWTs and refresh tokens are single-use, rotating and database-backed.
- The backend validates issuer, audience, expiry, signing key and `jti` revocation.
- Windows Hosts use an ECDSA P-256 device identity. `POST /api/devices/challenge`
  issues a nonce and `POST /api/devices/authenticate` proves possession before the
  device is admitted to the hub.
- Controller workstations have a persistent per-user ECDSA identity and a
  `PendingApproval` / `Trusted` / `Revoked` trust status. A non-trusted workstation
  cannot start a session.
- Session participation is checked by `SessionParticipantAuthorizer`; device
  permission flags, invitation grants, host consent and unattended policy are
  resolved server-side.
- Sensitive host commands use server-enforced step-up tokens (`EnsureStepUpAsync`)
  in addition to normal JWT authentication.

## Signalling hub groups

| Group | Membership | Purpose |
| --- | --- | --- |
| `control-plane-observers` | Authenticated users; administrators subscribe explicitly | Device, session, invitation, audit, controller and notification updates |
| `all-devices` | Authenticated Host device connections | Host update announcements |
| `device-{deviceId}` | All live connections for one Host | Device-targeted commands and results |
| `user-{userId}` | All live connections for one user | User-targeted notifications and invitation updates |
| `session-{sessionId}` | Authorised Controller and Host participants | SDP, ICE, media state, input, clipboard, camera and recovery events |

## Invitations and credit control

- `InvitationsController` creates DOCM/DOCX invitation documents, renders the
  `/invite/{token}` landing page, verifies staged package manifests and streams
  invitation-specific installers. Overlay generation is disk-backed for EXE, ZIP,
  CAB and ISO downloads.
- `HostCreditService` reserves one Leon before a billable session starts, converts
  the reservation into the final charge when the session reaches `Connected`, and
  releases it when the session fails, is cancelled or times out.
- `StaleSessionCleanupService` reconciles abandoned sessions and host presence on a
  background interval, releases reservations and broadcasts terminal state changes.

## Related diagrams

- [System Overview](01-System-Overview.md)
- [Media Plane](03-Media-Plane.md)
- [Session Lifecycle](06-Session-Lifecycle.md)
