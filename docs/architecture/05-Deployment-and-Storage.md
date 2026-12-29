# 05 — Deployment and Storage

The VPS separates replaceable application binaries from persistent runtime data.
Nginx is the only public entry point; the backend runs as an unprivileged service;
PostgreSQL and Coturn are local services.

## VPS topology

```mermaid
flowchart TB
    INTERNET["Public HTTPS / WSS clients"]

    subgraph VPS["Ubuntu VPS"]
        NGX["Nginx<br/>TLS + reverse proxy"]
        CERT["Certbot<br/>managed certificate"]
        subgraph APP["Replaceable application tree"]
            BIN["/opt/leoaccess/app<br/>published backend binaries"]
            PREV["/opt/leoaccess/app-pre-*<br/>rollback binaries"]
        end
        subgraph SYSTEMD["systemd"]
            SVC["leoaccess-backend.service<br/>unprivileged leoaccess user"]
            SOCK["leoaccess-system-clean.socket<br/>root:leoaccess 0660"]
            CLEAN["leoaccess-system-clean@.service<br/>root helper"]
        end
        subgraph DATA["Persistent data"]
            APPDATA["/var/lib/leoaccess/App_Data<br/>installers / release feed / signing / history"]
            BACKUPS["/var/backups/leoaccess<br/>database and deployment backups"]
        end
        PG[("PostgreSQL<br/>leoaccess_prod")]
        COTURN["Coturn<br/>STUN / TURN<br/>3478, 5349, relay UDP range"]
        TURNCONF["/etc/turnserver.conf<br/>TLS certificates"]
        ENV["/etc/leoaccess/leoaccess.env<br/>root:root 0600"]
        DEPLOY["deployment/vps/deploy-backend.sh<br/>staging publish + migration + swap"]
        OSCACHE["OS caches<br/>journald / apt / snap / old public files"]
    end

    INTERNET -->|HTTPS| NGX
    INTERNET ==>|WSS| NGX
    NGX -->|/api/*, /, /invite/*| BIN
    NGX ==>|/hubs/signalling| BIN
    CERT -.-> NGX
    SVC --> BIN
    SVC --> APPDATA
    SVC --> PG
    SVC -->|connect socket| SOCK
    SOCK --> CLEAN
    CLEAN --> OSCACHE
    DEPLOY -->|publish staging| BIN
    DEPLOY -->|preserve link| APPDATA
    DEPLOY -->|migrate| PG
    DEPLOY -->|restart / health| SVC
    DEPLOY -->|retain previous tree| PREV
    BIN -.->|HostInstaller / ControllerPackage / Releases| APPDATA
    PG --- BACKUPS
    COTURN --- TURNCONF

    classDef public fill:#F1F3F4,stroke:#5F6368,color:#202124
    classDef app fill:#E8F0FE,stroke:#1769FF,color:#0B1F4D
    classDef system fill:#FCE8E6,stroke:#C5221F,color:#4A0B0A
    classDef data fill:#F3E8FD,stroke:#7B1FA2,color:#2A0B3A
    classDef deploy fill:#FFF4E5,stroke:#B06000,color:#4A2A00
    class INTERNET public
    class NGX,CERT,BIN,PREV app
    class SVC,SOCK,CLEAN system
    class APPDATA,BACKUPS,PG,COTURN,TURNCONF,ENV,OSCACHE data
    class DEPLOY deploy
```

## Persistent data contract

| Path | Owner / mode | Contents |
| --- | --- | --- |
| `/var/lib/leoaccess/App_Data` | `leoaccess:leoaccess`, `0750` | `HostInstaller`, `ControllerPackage`, `Releases`, signing key, storage history |
| `/opt/leoaccess/app/App_Data` | symlink to the persistent directory | Application-compatible `App_Data` path |
| `/etc/leoaccess/leoaccess.env` | `root:root`, `0600` | Production environment; parsed literally by the deploy script |
| `/etc/leoaccess` | `root:leoaccess`, `0750` | Environment directory |
| `/var/backups/leoaccess` | operator-managed | Pre-migration dumps and deployment backups |

The application reads `App_Data` through its content root. The deploy script creates
the symlink in the live and staged trees, and keeps rollback trees binary-only so a
storage cleanup cannot traverse into persistent data.

## Deploy sequence

`deployment/vps/deploy-backend.sh <backend-domain>` performs these verified steps:

1. Parse `KEY=VALUE` entries from `leoaccess.env` without `source`/shell evaluation.
2. Publish to `/opt/leoaccess/app-staging-*` and verify `LeoAccess.Backend.dll`.
3. Take a pre-migration PostgreSQL dump when `pg_dump` is available.
4. Stop `leoaccess-backend`, apply EF Core migrations, and prepare the persistent
   `App_Data` link. A legacy in-tree `App_Data` is copied, verified by file/byte
   count, retained as a recovery copy, and replaced by a symlink.
5. Move the previous binary tree to `/opt/leoaccess/app-pre-*`, activate the staged
   tree, install the systemd unit and start the service.
6. Probe `/api/health`; a failed start or health check restores the previous binary
   tree and restarts the old service. The EXIT trap removes staging only.
7. Preserve an existing Certbot-managed Nginx site on port 443; `LEOACCESS_FORCE_NGINX=1`
   is required to replace it with the HTTP bootstrap template.

Migrations must remain additive/backward-compatible because rollback restores
binaries while the database schema stays at the new version.

## Package and release storage

- `HostInstaller` holds the staged Host package, `host-package-manifest.json` and
  `host-agent-manifest.json`.
- `ControllerPackage` holds the staged Controller installer, payload and manifests.
- `Releases` holds `latest.json`, `latest-safe.json`, the Controller update/setup ZIPs
  and the release feed.
- `HostUpdatePackageService` validates the staged Host package and broadcasts
  `HostUpdateAvailable` over the `all-devices` hub group.
- `InvitationsController` streams EXE, provider ZIP, CAB and ISO artifacts from
  disk-backed temporary files and computes their SHA-256 headers.
- `ControllerDistributionController` streams the Controller setup ZIP; it removes
  temporary files on completion or failure.

## Privilege model

- Backend: `leoaccess` user, `NoNewPrivileges=true`, `RestrictSUIDSGID=true`,
  `ProtectSystem=strict`; writable paths are `/var/lib/leoaccess` and
  `/opt/leoaccess` for rollback-tree maintenance.
- OS cache cleanup: root-owned socket `leoaccess-system-clean.socket`; per-connection
  `leoaccess-system-clean@.service` runs the narrowly scoped helper as root.
- Coturn and PostgreSQL are separate system services; their secrets stay in
  `/etc/leoaccess/leoaccess.env` or `/etc/turnserver.conf`, never in this diagram.
- Nginx/TLS certificates are managed by Certbot; the deploy script preserves the
  Certbot-managed HTTPS site.

## Related diagrams

- [System Overview](01-System-Overview.md)
- [Windows Runtime](04-Windows-Runtime.md)
- [Session Lifecycle](06-Session-Lifecycle.md)
