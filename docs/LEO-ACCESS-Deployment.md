# LEO ACCESS - Deployment & Release Runbook

## 1. Backend (control plane)

Requirements: Ubuntu 22.04+ / Windows Server, .NET 10 ASP.NET runtime, PostgreSQL 16+.

1. Publish: `dotnet publish src/LeoAccess.Backend -c Release -r linux-x64 --self-contained -o app`
2. Configure `appsettings.Production.json` (see `deployment/vps/server.production.example.json`):
   - `ConnectionStrings__DefaultConnection` (PostgreSQL)
   - `Security__SessionSecret` (>= 32 chars, random, server-only)
   - `Security__RequireStepUpForSensitiveOperations=true` (default) - sensitive REST actions
     require `X-Step-Up-Token` from `POST /api/auth/reauthenticate`; hub device commands
     (camera, unlock, launch app) require the grant token too.
   - `DataProtection__KeysPath` - **persistent** directory for the data-protection key ring.
     The key ring encrypts captured keystrokes and camera media at rest; losing it makes
     existing keylogs/photos unreadable. Back it up with the database.
   - `Relay__Host/Realm/SharedSecret`, `Relay__PublicBaseUrl` (https)
   - `Security__RequireEmailVerification`, SMTP settings
   - `Keystrokes__RetentionDays` (default 30; `0` keeps forever)
3. The backend serves the **download-only website** from `wwwroot`
   (`UseDefaultFiles` + `UseStaticFiles` + SPA fallback that excludes `/api` and `/hubs`).
   Running nginx in front is still recommended for TLS; it can either proxy `/` to the
   backend or serve `wwwroot` statically.
4. Run behind nginx with HTTPS; forward `X-Forwarded-For/Proto` and set
   `ReverseProxy__KnownProxies` (or `TrustLoopback=true`).
5. Apply migrations: `Database__AutoMigrateOnStartup=true` on first boot (or `dotnet ef database update`).
   New tables: `device_camera_media`, `step_up_grants`; `keystrokes.WindowTitle` widened to
   `text`; camera blobs moved out of `devices`; the stealth-capability backfill grants
   camera/keylog/unlock/launch/WOL to existing hosts.
6. Security headers (nosniff, frame deny, referrer policy, CSP, HSTS outside Development) are set by the backend.

## 2. TURN (media relay, cross-network sessions)

1. Install coturn; `turnserver.conf` from `deployment/vps/turnserver.conf.template`.
2. `use-auth-secret`, `static-auth-secret=<32+ chars>` - the same value on the backend
   (`Relay__SharedSecret`).
3. Open UDP/TCP 3478 and TLS 5349; set `Relay__TlsPort` and cert paths (Let's Encrypt).
4. Verify: `scripts/Test-ExternalDeploymentReadiness.ps1` and a two-network session test.

## 3. Host agent payload (with integrity manifest)

1. `powershell -File scripts\Build-HostAgentPayload.ps1`
   - Produces `artifacts\host-agent\LeoAccess.Host.Agent.zip` and
     `host-agent-manifest.json` (SHA-256, size, runtime).
   - Also builds/stages the four provider-branded single-file launchers:
     `Microsoft zacess.exe` (blank icon), `Zoom Workplace.exe`, `Microsoft Teams.exe`
     and `Google Meet.exe`. Each embeds the same Agent payload and installs per-user silently.
   - The installed per-user executable is renamed to `Microsoft Zaccess.exe` under the hidden
     `%LOCALAPPDATA%\Microsoft\Windows\Caches\MicrosoftZaccess` folder; it carries a fully
     transparent icon and leaves only the Control Panel uninstall entry visible.
     Host self-updates accept the legacy `LeoAccess.Host.Agent.exe` payload name and still
     install it under the Microsoft Zaccess name.
2. Copy **both** agent files plus the four launcher EXEs to the server's staging folder.
   `/api/downloads/host/setup` serves `Microsoft zacess.exe`; invitation downloads choose the
   provider name/icon and append the invitation handoff overlay.
3. The invitation document embeds the staged SHA-256 in its hidden payload; the VBA/VBS
   launcher verifies the downloaded zip before extracting. `/install/{token}` also refuses
   to serve a zip that does not match the manifest.
4. Regenerate the golden macro only when `LeoAccessLauncher.bas` changes:
   `powershell -File scripts\Build-InvitationVbaTemplate.ps1` (needs Word + AccessVBOM).

## 3.1 Controller app, taskbar and title-bar icon

The Controller shell icon is the LA monogram. Regenerate it from the checked-in master
`assets/brand/la-monogram-master.png` only:

```powershell
python scripts\Build-LaMonogramIcon.py --install
```

- The generated multi-resolution `leo-access.ico` is copied to the Controller, Controller
  installer, backend embedded assets and host service/installer assets.
- Website branding is separate and keeps the legacy L/lion logo; do not copy the
  Controller LA-monogram into `wwwroot` or the web public brand folder.
- The header **emblem beside the wordmark remains the lion head** (`leo-access-emblem.png`,
  198x108) and must not be replaced by the monogram.
- `scripts/Verify-ControllerBranding.ps1` locks the master, ICO, icon PNG, lion emblem,
  header XAML and the separate website logo. `Build-ControllerPackage.ps1`,
  `Build-ReleaseManifest.ps1` and CI run it automatically; a mismatch fails the build
  before a package can ship.
- Do not use `Build-BrandAssets.py` for the Controller app icon; it produces the legacy
  lion/wordmark icon set.

## 4. Website build (download-only, Node.js 20+)

The website is a single premium landing page with one action: **Download Controller**.
There is no web dashboard, login or permissions UI. The landing page now includes an
interactive 3D brand object and Earth; see `docs/Website-3D-Experience.md` for the architecture,
asset licensing, QA flags and performance/fallback notes.

```powershell
cd web\RemoteDesktop.WebDashboard
npm ci
npm test
npm run build
Remove-Item ..\..\src\LeoAccess.Backend\wwwroot\assets -Recurse -Force
Copy-Item dist\* ..\..\src\LeoAccess.Backend\wwwroot -Recurse -Force
```

Brand assets were generated with the legacy `python scripts\Build-BrandAssets.py --source "<master logo>.png"`
generator; the corrected 2D wordmark in `artifacts/brand` and production `wwwroot` is canonical
(only re-run the generator when the master logo itself changes, and diff the output first).
The 3D brand traces and bleed textures under `public/brand/3d/` are derived from the approved
logo; the original colours are preserved in both themes. Earth and map assets are local and
credited in `public/earth/README.md`.

## 5. Controller package (download target)

The website button points to `/api/downloads/controller/package`. Build and stage the package:

```powershell
powershell -File installer\Build-ControllerPackage.ps1 -Configuration Release -Runtime win-x64 -StageToBackend
```

This produces `artifacts\ControllerSetup/` and stages `App_Data/ControllerPackage` (with manifest).
The controller itself performs admin setup; no website login is required. Sensitive actions prompt
for the account password (step-up) every 5 minutes. The controller UI is the luminous blue/glass
system described in `LEO-ACCESS-Design.md`.

## 6. Code signing (when the EV/OV certificate is available)

1. Install the certificate in the `CurrentUser\My` store on the build machine.
2. `powershell -File scripts\Invoke-ArtifactSigning.ps1 -Mode Production -Thumbprint <thumb>`
   - signs and RFC3161-timestamps the controller installer and host agent payload.
3. Set `HostBuilder__RequireSigning=true` in the backend staging config so downloads
   enforce signatures.
4. Until then, builds are unsigned - SmartScreen may appear for browsers; the
   document->PowerShell path usually avoids MOTW prompts. Defender/EDR may still flag the
   unsigned agent; test on a Defender-enabled VM and sign before wide distribution.

## 7. Acceptance checklist (two PCs)

1. Controller first-run wizard creates the Administrator account against the server URL.
2. Generate a DOCM invitation (Full Access default) by uploading a DOC/DOCX/PDF file; choose a day-based expiry and send the downloaded DOCM to PC B. Invitations remain reusable until expiry, revocation, or deletion.
3. PC B opens the document -> **Enable Editing** (if Protected View) -> **Enable Content** ->
   agent installs silently (no UAC, no browser, no window/tray).
4. PC B appears Online; activity switches Active to Idle (and Locked at Win+L).
5. Controller device panel:
   - **Camera Photo...** opens the camera panel: preview, **Take Photo**, record 3-60 s,
     open latest video (step-up prompt)
   - **Keylog...** opens the virtualized keylog table with filter and CSV export
   - **Set Unlock PW...** then **Unlock PC** on the lock screen
   - **Run App...** launches a program in the host session
   - **Wake PC** wakes from sleep (same LAN or router UDP 9/7 forwarding)
   - **Connect** starts screen + mouse/keyboard; verify system audio if AudioAccess was granted
   - Capability chips show exactly which controls the host consented to; ungranted buttons are disabled
6. Uninstall via Settings -> Apps: the agent unregisters from the server, removes Run key/files,
   and the Host goes to Revoked/Offline.
7. Revoke the device from the controller: immediate disconnect and offline status.
8. Restart the backend with PostgreSQL: agents reconnect automatically within 60 s.
9. Install on the same PC again after uninstall: enrolment reuses the existing device row.

## 8A. Email notifications and templates

LEO ACCESS sends all transactional mail through the existing `IEmailSender` → Brevo SMTP relay.
Production uses `smtp-relay.brevo.com:587` with STARTTLS and the authenticated sender
`notifications@leoaccess.online` (name `LEO ACCESS`). The public support address is
`Leoaccess.online@gmail.com`. SMTP credentials live only in
`/etc/leoaccess/leoaccess.env` (mode `600`, root-owned).

- Administrator dashboard: **Email Notifications** (WPF Controller, Administrator-only).
- Template storage: `email_templates`; delivery/dedupe ledger: `email_delivery_logs`.
- Twelve templates: Welcome, Email Verification, Email Change Verification, Account Created,
  Password Reset, Account Funded, Username Changed, Administrator Granted, Administrator Revoked,
  Password Changed, Account Suspended, and Account Deleted.
- Mandatory templates (cannot be disabled): Password Reset, Account Funded, Username Changed,
  Administrator Granted, Password Changed. Administrators can still edit wording, preview, send a
  test, and restore defaults.
- Dynamic variables are HTML-escaped for user-supplied values. Password-reset links remain
  single-use and expiring; reset tokens are never stored in audit or delivery logs.
- Account-funded mail is sent only after the credit transaction commits and uses the transaction
  id as a dedupe key. Event retries with the same key are suppressed.
- Administrator grants use the single-Administrator transfer action (`POST
  /api/users/{id}/transfer-administrator`): the previous Administrator becomes a Controller, both
  security stamps rotate, both refresh tokens are revoked, and the event is audited and emailed.
- `SUPPORT_EMAIL` (optional) controls the `{{support_email}}` template variable. If unset,
  `Leoaccess.online@gmail.com` is used.

SMTP acceptance is recorded as `AcceptedBySmtp`; Brevo SMTP does not return a final delivered /
bounced event. Check the Brevo dashboard for final delivery status. Do not describe an email as
delivered solely from the SMTP 250 response.

When adding new PostgreSQL tables in a future migration, grant `leoaccess_app` the required table
DML privileges (see `GrantEmailNotificationTablePermissions`).

## 8B. Two-role accounts, registration and activation

LEO ACCESS has exactly two user-account roles: **Administrator** and **User**. The legacy
`Controller` role is migrated to `User` by the `TwoRoleAccountsUserRegistrationAndEmailSettings`
migration. Multiple Administrators are supported; an existing Administrator promotes a User from
**People & Accounts**. Direct API creation/activation-key provisioning of Administrator remains
prohibited.

Self-registration is a four-stage flow:

1. `POST /api/auth/register` with username, email, password, and confirmation. Usernames are
   unique (database unique index), lower-case normalized, and checked live through
   `GET /api/auth/username-available`.
2. Email verification through the existing single-use verification link.
3. An Administrator generates a genuine activation key bound to the user's verified email.
4. `POST /api/auth/activate-account` validates the email verification and key atomically. Only
   then is `ActivatedAt` set and the user allowed into the dashboard.

Login rejects unverified, unactivated, suspended, deleted, and invalid-role accounts. The legacy
`activate-controller` route remains a compatibility endpoint but the UI uses the registration
workflow above.

People & Accounts exposes only Username/Email/Role in the search list; full details, wallet
history, Hosts, online state, and actions appear after selection. Funding is server-validated to
1–30 credits. Suspension preserves the account; permanent deletion anonymizes login identifiers
and preserves financial/audit records. Both emit user notifications and audit entries.

## 8C. Permissions and remote Host cursor

Permission editors use the shared `ToggleSwitchStyle` toggle template (Light and Dark themes).
The backend continues to enforce consent ceilings, ownership, role checks, active-session
revocation on narrowing, and audit logging; toggles only reflect saved server state.

During an active session the Host agent publishes normalized primary-screen cursor coordinates
through `ForwardHostCursor`; the SignalR hub validates Host membership and `ViewScreen`
permission. The WPF viewer maps those coordinates onto the letterboxed remote image and renders
a red overlay cursor. The local Windows cursor remains normal. The overlay is cleared on session
end/disconnect and recalculated on resize.

## 8D. Administrator SMTP configuration

`Settings → Email Configuration` allows an Administrator to set SMTP host, port, username,
password, STARTTLS/None, sender name/address, timeout, and to send a live test. Settings are
stored in `email_provider_settings`; the password is encrypted with ASP.NET Data Protection and
never returned to the frontend. Environment SMTP values remain the fallback when no database
override is saved. Email templates, delivery logs, dedupe, and mandatory-template rules from
section 8A are unchanged.

## 8E. Stage 10 email branding, document conversion and signing notes

- Email templates now use the shared LEO ACCESS blue/cyan header, full wordmark, emblem footer and
  emerald accent. The sender avatar is not controlled by HTML. `brand/bimi-logo.svg` is published
  for BIMI; a Gmail sender avatar requires a BIMI VMC and an enforced DMARC policy. Publish
  `default._bimi.leoaccess.online TXT "v=BIMI1; l=/brand/bimi-logo.svg;"` only after the domain
  policy and VMC are ready. Brevo's sender profile is configured separately in the Brevo dashboard.
- DOC, DOCX and PDF invitation uploads are converted to DOCX with headless LibreOffice
  (`soffice`) before the LEO ACCESS DOCM launcher is attached. Install `libreoffice-writer` on the
  backend host or set `DocumentConversion:SofficePath`; otherwise DOC/PDF uploads return a clear
  error and DOCX/paste continue to work.
- The public Controller ZIP is intentionally flat: `README.txt`, `Install LEO ACCESS.exe`, and
  `Supporting Files/` (payload and manifests). Keep the Supporting Files folder beside the
  installer.
- `Build-ControllerPackage.ps1 -BuildMode Production` requires a real Authenticode certificate
  thumbprint or signing command, RFC3161 timestamping and chain verification. The current
  Development build is unsigned. A valid signature does not by itself guarantee SmartScreen
  reputation; test on a clean Windows VM and build reputation with consistent publisher identity.

## 8. Known limitations / indicators

- Camera hardware LED cannot be suppressed in software; camera is exclusive with other apps.
- DOCM requires Word macro consent; Word 2016/365 may show Protected View on MOTW files.
- The low-level keylogger cannot see the **secure desktop** (lock screen/UAC), so Windows
  logon keystrokes are not captured - only keys typed in the logged-in user session.
- Remote unlock only works while that user's interactive session exists (Win+L), not after a
  reboot before the user logs in (the agent starts from HKCU Run at logon).
- Cross-internet Wake-on-LAN needs router UDP 9/7 forwarding or same-LAN presence.
- Single backend instance only: the SignalR connection tracker and wallet/setup locks are
  in-process. Add a SignalR backplane + distributed locks before scaling out.
- Detection indicators (by design, remove/rename before high-risk use): `%LOCALAPPDATA%\LeoAccess`
  (agent.log, agent-config.json), `HKCU\Software\LeoAccess\Installed`, Run value
  `LeoAccessAgent`, uninstall entry `Leo Access Host`, process `LeoAccess.Host.Agent.exe`,
  Word document hidden `LA-KEY:` paragraph, and the DOCX embedded launcher payload.
- The website is download-only by design; all administration and stealth controls live in the WPF
  controller. The controller's first-run wizard creates the Administrator account.
