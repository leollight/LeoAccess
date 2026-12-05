# Leo Access (`1.1.0-universal`)

LeoAccess / Leo Access solution using the **One Universal Host Application** architecture.

## Key Features (`1.1.0-universal`)
- **Universal Host Application**: One standard Windows Host Agent and installer (`LeoAccessHost-Setup.exe`) used across all computers — no per-invitation Host executable builders.
- **Connection Invitations**: Time-limited, usage-limited, revocable server-enforced invitations generated from Administrator and Controller desktop apps.
- **Controller Onboarding & Activation**: Website download flow, Administrator-issued activation keys, initial Host credits, and verified email changes.
- **People & Accounts Management**: Account listings with credit balances, transaction history, direct credit issuance with email notifications, and separated Controller-owned Hosts.
- **Host-Credit Wallet & Redemption Codes**: Transactional credit ledger, single-use random redemption codes, idempotent consumption on qualifying connections, and zero-balance enforcement.
- **Real-Time Host Presence**: Live presence resolution with stale-session cleanup and startup reconciliation so only genuinely connected Hosts show as online.
- **Security & 2FA**: Optional/enforced TOTP 2FA, recovery codes, device approvals, audit logs, and zero-secret configuration templates.

## Repository Layout
- `LeoAccess.sln` — .NET solution file
- `src/LeoAccess.Backend/` — ASP.NET Core backend API, SignalR hubs, EF Core PostgreSQL/SQLite migrations, and hosted Web Dashboard static bundle (`wwwroot/`)
- `src/LeoAccess.Controller/` — Windows WPF Controller / Administrator desktop application
- `src/LeoAccess.Host.Service/` & `src/LeoAccess.Host.Agent/` — Universal Windows Host service and agent
- `src/LeoAccess.Host.Installer/` & `src/LeoAccess.Controller.Installer/` — Standard Windows installers
- `src/LeoAccess.Shared/`, `src/LeoAccess.Security/`, `src/LeoAccess.Protocol/`, `src/LeoAccess.Media/` — Shared contracts, security, protocol, and media libraries
- `web/LeoAccess.WebDashboard/` — React + TypeScript web dashboard source
- `tests/` — Unit and Windows integration tests
- `deployment/`, `installer/`, `scripts/`, `docs/` — Deployment templates, packaging scripts, and architecture docs

## Compiled Installers & Distribution
Large compiled binaries (`.exe`, `.zip`) are excluded from Git commits and published under **GitHub Releases**:
- [`v1.1.0-universal`](https://github.com/leollight/LeoAccess/releases/tag/v1.1.0-universal) — contains `LeoAccessHost-Setup.exe` and `LeoAccess-1.1.0-Universal-Windows-Distribution.zip`
