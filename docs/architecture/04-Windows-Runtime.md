# 04 — Windows Runtime

The Windows Host is deliberately split into a per-user interactive process, a SYSTEM
supervisor, and a SYSTEM secure-desktop helper. The split prevents Session 0 from
capturing the desktop or answering WebRTC offers a second time.

## Process and boundary map

```mermaid
flowchart TB
    INSTALLER["Host Installer<br/>elevated install / upgrade"]

    subgraph MACHINE["Windows Host machine"]
        FILES[("Program Files/LeoAccess/Host<br/>binaries")]
        PROGRAMDATA[("ProgramData/LeoAccess<br/>HostSecrets / Logs")]
        TASK["Scheduled Task<br/>LeoAccessInteractiveAgent"]

        subgraph SYSTEM["SYSTEM boundary — Session 0"]
            WORKER["LeoAccessHostService<br/>HostWorker<br/>supervisor"]
            HELPER["LeoAccessSecureDesktop<br/>Secure Desktop Helper"]
            SERVICE[("Windows SCM<br/>service control")]
        end

        subgraph USER["Interactive user session"]
            AGENT["LeoAccess Host Agent<br/>AgentRuntime"]
            MEDIA["AgentMediaBridge<br/>WebRTC host media"]
            INPUT["HostInputMonitor<br/>HostInputController"]
            KEYLOG["Keylogger / Spool"]
            CAMERA["CameraCapture / CameraRecorder"]
            UNLOCK["UnlockManager"]
            UPDATER["HostUpdateLauncher"]
            AGENT --> MEDIA
            AGENT --> INPUT
            AGENT --> KEYLOG
            AGENT --> CAMERA
            AGENT --> UNLOCK
            AGENT --> UPDATER
        end

        INSTALLER -->|installs binaries| FILES
        INSTALLER -->|writes identity/config/logs| PROGRAMDATA
        INSTALLER -->|creates/updates| TASK
        INSTALLER -->|registers/starts| SERVICE
        SERVICE --> WORKER
        SERVICE --> HELPER
        TASK -->|starts at logon| AGENT
        WORKER -->|launches active console Agent| AGENT
        WORKER -.->|signed named-pipe IPC<br/>challenge / grants / revocations| AGENT
        AGENT -.->|heartbeat / media / diagnostics| WORKER
        HELPER -.->|secure-desktop pipe| AGENT
        AGENT -.->|UNLOCK / INPUT / KEYLOG| HELPER
        UPDATER -->|replaces Agent binary at restart| AGENT
    end

    BACKEND["Backend<br/>/api/* + /hubs/signalling"]
    AGENT -->|HTTPS device API| BACKEND
    AGENT ==>|SignalR / WSS| BACKEND

    classDef install fill:#F1F3F4,stroke:#5F6368,color:#202124
    classDef system fill:#FCE8E6,stroke:#C5221F,color:#4A0B0A
    classDef user fill:#FFF4E5,stroke:#B06000,color:#4A2A00
    classDef data fill:#F3E8FD,stroke:#7B1FA2,color:#2A0B3A
    classDef backend fill:#E6F4EA,stroke:#137333,color:#0B3D1E
    class INSTALLER install
    class WORKER,HELPER,SERVICE,TASK system
    class AGENT,MEDIA,INPUT,KEYLOG,CAMERA,UNLOCK,UPDATER user
    class FILES,PROGRAMDATA data
    class BACKEND backend
```

## Lifecycles

### Host Installer

`HostInstallationEngine` performs the elevated setup:

1. Validates the payload, copies the Host binaries, and preserves identity/config/logs
   across upgrades.
2. Creates `LeoAccessHostService` with automatic start, a dependency on `Tcpip`,
   least-privilege service permissions and SCM failure recovery.
3. Creates/refreshes `LeoAccessSecureDesktop` (`LocalSystem`) running the helper in
   `--secure-desktop-helper --service` mode.
4. Creates the `LeoAccessInteractiveAgent` logon task for the interactive user.
5. Starts the service and, where permitted, launches the Agent in the active console
   session.

The per-user Agent installer registers run-at-logon/watchdog entries and the
user-scoped secure-desktop helper refresh; it does not require a machine-wide
service.

### SYSTEM Host Worker

`LeoAccessHostService` runs `HostWorker` in Session 0. In the current production
configuration:

- `EnableBackendLoop = false`
- `EnableWebRtcHostPipeline = false`
- `EnableConsoleAgentSupervision = true`
- `EnablePipeServerLoop = true`

The Worker therefore supervises the interactive Agent and owns the authenticated
named pipe, but it does not connect to SignalR, answer WebRTC offers, or capture
Session 0.

The pipe (`LeoAccess.Host.AgentIpc`) uses a restricted ACL, process/session
verification, a service challenge, an `AgentHello` response, HMAC-authenticated
envelopes, sequence numbers and bounded payloads. The Worker sends session grants,
revocations, remote input, and control requests; the Agent sends heartbeat, media
status, capture preview frames, diagnostics and local stop requests.

### Interactive Agent

The Agent runs in the logged-in user's desktop session:

- `AgentRuntime` owns the hub connection, device authentication, reconnect/recovery,
  update checks, tray state and lifecycle.
- `AgentMediaBridge` owns the screen/audio WebRTC session and input authority.
- `CaptureManager` selects DXGI Desktop Duplication, Windows Graphics Capture, GDI,
  or lock-screen providers.
- `Vp8VideoEncoderAdapter` / `OpusAudioCodecAdapter` encode media; SIPSorcery carries
  SRTP/RTP.
- `HostInputController` executes remote input through Win32 `SendInput`.
- `Keylogger`, `CameraCapture`, `CameraRecorder`, `UnlockManager` and
  `HostUpdateLauncher` are Agent-side features.

### Secure Desktop Helper

`LeoAccessSecureDesktop` runs as `LocalSystem` and serves the
`LeoAccess.SecureDesktop` pipe. It handles `UNLOCK`, `INPUT`, `KEYLOG`,
`REGISTER-CLIENT` and `PRUNE-CLIENT` requests, can launch Winlogon child processes
(`--winlogon-type`, `--winlogon-keylog`, `--lock-capture`), and supports the
user-session input pump on the secure desktop. `secure-desktop-clients.json` is
SYSTEM-owned; registration is accepted only over the authenticated pipe from the
currently trusted Agent, only for that Agent's exact image path, and only with a
valid SHA-256 and no reparse points. The Agent uses `SecureDesktopPipeClient` with
bounded timeouts, cancellation and concurrent stdout/stderr draining when a relay
process is required.

## Update path

`HostUpdatePackageService` validates staged `host-agent-manifest.json` and the ZIP
hash/byte count. The Agent checks `/api/updates/host/latest`, downloads and verifies
the package, then `HostUpdateLauncher` replaces only the Agent executable, icon and a
staged `Helper.next` directory, preserving `agent-config.json`, `HostSecrets`, the
Controller sibling directory and user files. The updater relaunches with a validated
HTTPS `--server` value and pauses the watchdog during the swap. The elevated
`--install-secure-desktop-helper` one-shot stops `LeoAccessSecureDesktop`, swaps the
helper directory, re-registers the Agent hash and restarts the service. A 1.3.99 to
1.3.100 bootstrap uses the same elevated one-shot because the old helper predates
`REGISTER-CLIENT`; later updates register over the authenticated pipe.

## Related diagrams

- [System Overview](01-System-Overview.md)
- [Media Plane](03-Media-Plane.md)
- [Deployment and Storage](05-Deployment-and-Storage.md)
