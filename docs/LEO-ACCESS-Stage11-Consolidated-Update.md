# LEO ACCESS Stage 11 Consolidated Update

## Scope delivered

- WPF desktop operator experience, shared backend APIs, database, embedded Email Designer and approved brand assets.
- The React dashboard remains unrouted; its obsolete `Network & IP Audit` navigation and page were removed for consistency.

## Accounts and security

- Added `users.LastKnownIp` (admin-visible actual observed account IP; backfilled from refresh-token history).
- Activation keys now allocate exactly **1 Leon**, once. Existing unused keys were normalised to 1.
- `AccountIdentity.DisplayUsername` renders uppercase usernames without changing canonical lowercase storage or case-insensitive authentication.
- `AccountIdentity.DisplayEmail` capitalises only the first displayed character; canonical email identity is unchanged.
- Added `UserDto.IsPrimaryAdministrator` and protected primary-admin checks in `UsersController`.
- Removed the Update Role UI. The protected primary Administrator gets Make Administrator / Remove Administrator actions.
- Primary Administrator cannot be suspended or deleted by any caller and cannot be demoted through the role endpoint.
- Non-primary Administrators cannot suspend, delete or demote other Administrators.
- Restore remains idempotent and never reissues the activation allowance.
- Leon reservations are released when a session is revoked before connection (permission restriction, suspension or account deletion).

## People & Accounts

- Status filter, improved search, active/suspended badges, primary-admin indicator, last-known IP and responsive list/detail layout.
- Administrator accounts show no wallet, Leon balance, funding history or Top Up controls.
- Ordinary-user accounts keep Leon balance, history and the existing administrator issue-Leon control.
- Deleted accounts disappear immediately; suspended accounts remain visible with Restore.

## Hosts and Remote Screen

- Added canonical host states: IN USE, HIBERNATING, IDLE, SCREEN LOCKED, SWITCHED OFF, UNKNOWN/UNAVAILABLE. Hibernation is derived from Windows sleep/suspend, separate from input inactivity.
- Selected-host header has one actions dropdown: Connect, Rename, Delete Host.
- Delete Host uses the exact approved confirmation copy.
- Connections shows Computer, State, IP Address and Permissions only.
- Removed the Network & IPs navigation and WPF view; web page/nav also removed.
- Remote Screen shows actual connected/disconnected/reconnecting state, host IP, Start/Stop Input, Audio On/Off, Camera Open/Close with a half-screen photo/video panel, and contextual Wake/Unlock.
- Wake reports dispatch plus a real online-poll result; Unlock waits for the host agent's command acknowledgement and displays the real success/failure.

## Help, Support and deep links

- Help & Support is visible to ordinary users only. Diagnostics moved to administrator Settings and `DiagnosticsController` is now `AdminOnly`.
- Rewrote Help content for LEO ACCESS.
- Added Contact Admin mailto with subject `Need Admin Support – USERNAME`, actual username, user ID, account email and blank message; copy fallback included.
- Added Top Up mailto with subject `USERNAME Requests Funding`, actual username, user ID, account email and blank Leon amount; no automatic credit; copy fallback included.
- Added `/open/account`: Windows tries the installed `leoaccess://` handler and falls back to the landing page; mobile and unsupported devices go to the landing page.
- Registered the `leoaccess:` per-user URI scheme in the Controller installer/self-installer.
- Single-instance forwarding uses a local named pipe; deep links carry only whitelisted page slugs and no authentication tokens.

## Email Designer

- Removed Desktop/Mobile preview controls, Undo/Redo, Insert Image and Upload Image.
- Fixed email-width canvas with direct inline editing and Bold/Italic selection actions; font family, size, colour and spacing remain in the style panel.
- Approved image blocks remain; upload picker removed.
- Saved body keeps its CSS and approved branding URLs so it renders in sent email.

## Branding and wording

- Generated 640×190 horizontal logo, 180×180 emblem, 1024 emblem master and multi-resolution `.ico` (16–256) from the approved source.
- Updated auth/welcome, installer, taskbar/title-bar and web/email branding.
- Standardised Leon wording, Full Access labels and removed `(Confirmation Required)` labels.
- Removed obsolete Network/IP and Update Role user-facing labels.

## Database migration

`20261206170633_Stage11AccountSecurityHostStateAndExactlyOneLeon`

- `users.LastKnownIp` nullable varchar(64), with refresh-token backfill.
- `controller_activation_keys.InitialHostCredits` default changed to 1; existing rows normalised to 1.
- No destructive column drops.
- Script: `artifacts/Stage11-migration.sql`.
- Pre-change asset/migration backup: `artifacts/stage11-backups/pre-stage11-assets-and-migrations.zip`.

## Verification

- `dotnet build LeoAccess.sln -c Debug`: passed, 0 warnings/errors.
- Tests: 11 contracts, 56 security, 101 backend, 144 Windows integration passed; 5 environment-dependent tests skipped.
- Email Designer WebView2 smoke test: `ready:"LEO ACCESS Email Designer"`.
- New tests cover username/email display, host-state mapping, deep-link validation and primary-admin/Leon restore restrictions.
- Production deployment: backend and Stage 11 migration applied; health endpoint reports `ok`, database ready and relay configured.
- Production notification links verified: mobile/unsupported redirects to `https://connect.leoaccess.online/`; Windows receives `leoaccess://open?target=account`.
- Production backups: `/var/backups/leoaccess/stage11/` (database dump, application archive, env and service file).

## Build/deployment artifacts

- Backend deploy package: `artifacts/stage11-deploy/backend/` and `backend-stage11.tar.gz`.
- Controller package: `artifacts/ControllerSetup/` and `artifacts/stage11-deploy/controller-setup.tar.gz`.
- Host package: `artifacts/HostInstaller/` and `artifacts/stage11-deploy/host-installer.tar.gz`.
- Host agent payload: `artifacts/host-agent/LeoAccess.Host.Agent.zip`.

## Notes

- The React dashboard was not rebuilt because Node/npm is not installed in this environment; it remains unrouted. Its obsolete Network page was deleted and navigation/strings aligned.
- Production has one Administrator account (`leollight@gmail.com`) recorded as `PRIMARY_ADMIN` in `system_bootstrap`; the configured support address remains `Leoaccess.online@gmail.com`. The guard protects the recorded primary identity and any account matching the configured address.
- The production backend was deployed to `https://connect.leoaccess.online` and verified healthy after migration.
