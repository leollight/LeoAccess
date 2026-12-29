# 03 — Media Plane

Video, audio and remote input use two separate planes:

- **Signalling** — HTTPS and SignalR/WSS through Nginx and `SignallingHub`.
- **Media** — WebRTC SRTP between Controller and Host, either directly or through
  Coturn when the configured ICE policy requires a relay.

## Media and signalling paths

```mermaid
flowchart LR
    subgraph C["Controller — interactive user"]
        SC["SessionClient"]
        CM["WebRtcControllerMediaSession"]
        DEC["VP8 decoder<br/>process-isolated"]
        AUD["Opus audio<br/>playback / microphone"]
        RENDER["Video renderer / viewport"]
        SC --> CM
        CM --> DEC
        CM --> AUD
        DEC --> RENDER
    end

    subgraph V["VPS"]
        NGX["Nginx<br/>WSS reverse proxy"]
        HUB["SignallingHub"]
        ICE["SessionsController<br/>ICE / TURN credentials"]
        TURN["Coturn<br/>STUN + TURN"]
        NGX ==> HUB
        ICE ==>|session updated / authorisation events| HUB
        ICE -.->|TURN static-auth secret| TURN
    end

    subgraph H["Host — interactive Agent"]
        AG["Host Agent"]
        HM["WebRtcHostMediaSession"]
        CAP["CaptureManager<br/>DXGI → WGC → GDI / lock-screen"]
        ENC["VP8 encoder"]
        HA["Opus audio capture<br/>WASAPI loopback / microphone"]
        INPUT["HostInputController<br/>Win32 SendInput"]
        AG --> HM
        HM --> CAP
        HM --> ENC
        HM --> HA
        AG --> INPUT
    end

    SC <==>|SDP / ICE / control over WSS| NGX
    AG <==>|SDP / ICE / control over WSS| NGX
    HUB <==>|ReceiveOffer / ReceiveAnswer / ICE| SC
    HUB <==>|ReceiveOffer / ReceiveAnswer / ICE| AG
    CM <-.->|WebRTC direct SRTP<br/>VP8 + Opus| HM
    CM <-.->|TURN-relayed SRTP<br/>VP8 + Opus| TURN
    HM <-.->|TURN-relayed SRTP<br/>VP8 + Opus| TURN
    SC -->|remote input events| HUB
    HUB -->|ReceiveRemoteInput| AG
    AG --> INPUT

    classDef ctrl fill:#E8F0FE,stroke:#1769FF,color:#0B1F4D
    classDef vps fill:#E6F4EA,stroke:#137333,color:#0B3D1E
    classDef host fill:#FFF4E5,stroke:#B06000,color:#4A2A00
    classDef data fill:#F3E8FD,stroke:#7B1FA2,color:#2A0B3A
    class SC,CM,DEC,AUD,RENDER ctrl
    class NGX,HUB,ICE,TURN vps
    class AG,HM,CAP,ENC,HA,INPUT host
```

## Capture, encode and render

| Stage | Host component | Controller component |
| --- | --- | --- |
| Screen capture | `CaptureManager` selects DXGI Desktop Duplication, Windows Graphics Capture, GDI, or the lock-screen providers | — |
| Video encode | `Vp8VideoEncoderAdapter` converts BGRA→I420 and encodes VP8 | — |
| Video transport | SIPSorcery peer connection, SRTP, RTP | SIPSorcery peer connection, SRTP, RTP |
| Video decode | — | `Vp8VideoDecoderAdapter`, isolated in a child process when enabled |
| Render | — | `MainWindow` viewport / video renderer |
| Host audio | WASAPI loopback, optional microphone, `MixedAudioCaptureSource`, Opus | Opus playback via WASAPI |
| Controller microphone | — | Opus capture and send; Host playback sink |
| Remote input | `HostInputController` → Win32 `SendInput` | Mouse/keyboard events sent over the session hub |

The Host Agent is the sole media/input owner in the current runtime. The SYSTEM
`HostWorker` has `EnableWebRtcHostPipeline = false`; its legacy media code is not used
in the production service configuration.

## ICE policy and failure recovery

- `SessionsController` returns `IceServerConfigDto` from `/api/sessions/{id}/ice-config`
  and TURN credentials from `/api/sessions/{id}/turn-credentials`.
- `Relay:RelayOnly` is enforced by the backend and by `SignallingHub` candidate
  filtering. In relay-only mode, accepted local and remote candidates must both be
  relay candidates. When policy is `All`, direct host candidates are permitted.
- `WebRtcControllerMediaSession` and `WebRtcHostMediaSession` both support ICE
  restart, DTLS fingerprint replacement, bounded queues and authenticated media
  acknowledgement.
- `SignallingHub` forwards `RequestIceRestart`, negotiation state, candidate pairs
  and media acknowledgements to the other session participant.
- Coturn carries media only; it is not on the signalling path.

## Camera path

`CameraWebRtcSession` is a separate Host media session for camera snapshots and
recordings. It uses the same `SignallingHub` session channel and the
`StartCameraStream` / `ForwardCameraOffer` / `ForwardCameraAnswer` /
`ForwardCameraIceCandidate` methods, but negotiates its own peer connection and does
not share the screen-video track.

## Legend

| Style | Path |
| --- | --- |
| Thick line | Full-duplex SignalR/WSS signalling and control |
| Dashed line | Bidirectional WebRTC media; direct peer-to-peer or via Coturn relay |
| Solid thin line | Local media pipeline inside one process |
| Labelled API line | ICE/TURN configuration fetched from the `SessionsController` |

## Related diagrams

- [System Overview](01-System-Overview.md)
- [Control Plane](02-Control-Plane.md)
- [Windows Runtime](04-Windows-Runtime.md)
- [Session Lifecycle](06-Session-Lifecycle.md)
