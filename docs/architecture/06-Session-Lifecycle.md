# 06 — Session Lifecycle

A remote session starts as an authorised control-plane record, then negotiates
WebRTC media, then transitions to `Connected` after the Controller has actually
decoded and rendered a frame. The backend's stale-session service closes abandoned
records.

## End-to-end sequence

```mermaid
sequenceDiagram
    autonumber
    participant UI as Controller UI
    participant SC as SessionClient
    participant NGX as Nginx
    participant SES as SessionsController
    participant HUB as SignallingHub
    participant DB as PostgreSQL
    participant HA as Host Agent
    participant HM as Host WebRTC Media
    participant TURN as Coturn

    UI->>SC: Connect to selected Host
    SC->>NGX: HTTPS POST /api/sessions
    NGX->>SES: RequestSession
    SES->>DB: Validate device, trust, invitation limits, permissions
    SES->>DB: Reserve 1 Leon (billable user)
    SES->>DB: Persist session as Authorised
    SES-->>HUB: SessionAuthorised grant to device group
    HUB-->>HA: SessionAuthorised
    HA->>HUB: JoinSessionChannel(sessionId)
    SC->>HUB: JoinSessionChannel(sessionId)
    SC->>NGX: HTTPS POST /api/sessions/{id}/ice-config
    NGX->>SES: GetIceServerConfig
    SES-->>NGX: ICE servers + relay policy
    NGX-->>SC: ICE servers + relay policy
    HA->>NGX: HTTPS POST /api/sessions/{id}/ice-config
    NGX->>SES: GetIceServerConfig
    SES-->>NGX: ICE servers + relay policy
    NGX-->>HA: ICE servers + relay policy

    SC->>HUB: ForwardOffer(SDP)
    HUB-->>HA: ReceiveOffer
    HA->>HM: ApplyRemoteOfferAndCreateAnswer
    HM-->>HA: Answer SDP
    HA->>HUB: ForwardAnswer
    HUB-->>SC: ReceiveAnswer
    SC->>HUB: ForwardIceCandidate
    HA->>HUB: ForwardIceCandidate
    HUB-->>SC: ReceiveIceCandidate
    HUB-->>HA: ReceiveIceCandidate

    alt Direct media (ICE policy All)
        SC->>HM: WebRTC direct SRTP VP8 video / Opus audio
        HM-->>SC: WebRTC direct SRTP media
    else Relay-only media (default policy)
        SC->>TURN: TURN allocation / relayed SRTP
        HA->>TURN: TURN allocation / relayed SRTP
        TURN-->>SC: Relayed media
        TURN-->>HA: Relayed media
    end

    SC->>NGX: HTTPS transition RelayConnecting
    NGX->>SES: TransitionSession
    SC->>NGX: HTTPS transition Connected (after first rendered frame)
    NGX->>SES: TransitionSession
    SES->>DB: Persist Connected + selected candidate pair
    SES-->>HUB: SessionUpdated / media state
    HUB-->>SC: SessionUpdated
    SC-->>UI: Update session status

    loop While connected
        UI->>SC: Mouse / keyboard / clipboard
        SC->>HUB: ForwardRemoteInput / ForwardClipboardText
        HUB-->>HA: ReceiveRemoteInput / ReceiveClipboardText
        HA->>HA: HostInputController / Win32 SendInput
    end

    UI->>SC: Disconnect
    SC->>HUB: LeaveSessionChannel
    SC->>NGX: HTTPS transition Completed / Cancelled
    NGX->>SES: TransitionSession
    SES->>DB: Persist terminal state + release/charge credit
    SES-->>HUB: SessionUpdated / SessionEnded
    HUB-->>SC: SessionUpdated
    SC-->>UI: Show ended state
```

## State machine

```mermaid
stateDiagram-v2
    [*] --> Created
    Created --> AuthorisationPending
    Created --> Authorised
    Created --> Rejected
    Created --> Cancelled
    Created --> Failed
    AuthorisationPending --> Authorised
    AuthorisationPending --> Rejected
    AuthorisationPending --> TimedOut
    AuthorisationPending --> Cancelled
    AuthorisationPending --> Revoked
    Authorised --> RelayConnecting
    Authorised --> Cancelled
    Authorised --> Revoked
    Authorised --> Failed
    RelayConnecting --> Connected
    RelayConnecting --> Failed
    RelayConnecting --> TimedOut
    RelayConnecting --> Cancelled
    RelayConnecting --> Revoked
    Connected --> Disconnected
    Connected --> Revoked
    Connected --> Failed
    Disconnected --> Completed
    Disconnected --> RelayConnecting
    Disconnected --> Connected
    Disconnected --> TimedOut
    Disconnected --> Cancelled
    Disconnected --> Failed
    Disconnected --> Revoked
    Completed --> [*]
    Rejected --> [*]
    TimedOut --> [*]
    Cancelled --> [*]
    Failed --> [*]
    Revoked --> [*]
```

These transitions are defined by `SessionStateTransitions` in
`src/LeoAccess.Contracts/Sessions/SessionContracts.cs`. A terminal state invalidates
cached signalling membership and is broadcast to both participants.

## Lifecycle responsibilities

| Phase | Controller | Backend | Host |
| --- | --- | --- | --- |
| Request | Selects an approved, online Host and calls `POST /api/sessions` | Checks workstation trust, device state, invitation limits, permissions and Leon reservation | — |
| Authorisation | Joins the session channel and starts controller media | Persists `Authorised`, emits the grant to the device group, attaches the Host connection to the session channel | Receives `SessionAuthorised`, joins the channel and opens media |
| Negotiation | Sends SDP offer and ICE candidates; fetches ICE/TURN config | Relays SDP/ICE only; validates candidate policy | Answers offer, gathers candidates, applies remote candidates |
| Media | Decodes VP8 and plays Opus; reports first rendered frame | Transitions `RelayConnecting` then `Connected`; records candidate pair | Captures, encodes and sends VP8/Opus; injects input |
| Recovery | ICE restart, hub reconnect, session recovery loop | Forwards restart events, updates state and presence | Recreates the DTLS/peer session when the offer fingerprint changes |
| End | Leaves the channel and posts a terminal transition | Releases or charges the reservation, broadcasts terminal state | Tears down media, input and privacy/control state |

## Related diagrams

- [Control Plane](02-Control-Plane.md)
- [Media Plane](03-Media-Plane.md)
- [Windows Runtime](04-Windows-Runtime.md)
