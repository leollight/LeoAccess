# LEO ACCESS — Brand & UI System

## Identity

- Name: **LEO ACCESS**
- Tagline: **CONNECT • ACCESS • STEALTH**
- Signature: **by DAVINCII**
- Master artwork: `C:\Users\deenl\Downloads\Leo Access Logo.png` (source reference)
- Generated assets: `artifacts/brand/` (emblem, wordmark composite, PNG icon ladder, multi-size ICO, favicon)

### Asset map

| Asset | Use |
|---|---|
| `leo-access-emblem.png` | WPF login/wizard/panels, app mark |
| `leo-access-icon-{16..512}.png` | Website, favicon, installer |
| `leo-access.ico` | Controller / agent / installer executables |
| `leo-access-logo.png` / `-white.png` | Documents, OG image, brand reference |
| `favicon.svg` | Website favicon |

Regenerate after changing the master image (legacy generator — visually diff the result
against the corrected production assets before deploying):

```powershell
python scripts\Build-BrandAssets.py --source "C:\Users\deenl\Downloads\Leo Access Logo.png"
```

## Palette (luminous blue system)

| Token | Value | Use |
|---|---|---|
| Royal Sapphire | `#123BCE` | deep gradient foundation |
| Electric Blue | `#1769FF` | primary brand/action |
| Brilliant Azure | `#00AFFF` | highlights |
| Ice Cyan | `#00E5FF` | luminous accents/focus |
| Electric Indigo | `#6657FF` | secondary gradient |
| Glacier White | `#EAF4FF` | light canvas |
| Pure White | `#FFFFFF` | glass cards |
| Emerald | `#20C997` | success/live |
| Soft Slate | `#426080` | secondary text |

Primary gradient: `linear-gradient(115deg,#123BCE 0%,#1769FF 38%,#00AFFF 72%,#00E5FF 100%)`.
The master logo keeps its own emerald/lime arrow accents; UI green is reserved for success,
live status and the wordmark’s `ACCESS` segment.

## WPF implementation

- Tokens live in `src\LeoAccess.Controller\Styles\AdminTheme.xaml` (light) and `DarkTheme.xaml`.
- Shared resources: `BrandGradientBrush`, `GlassPanelBrush`, `CardGlow`, `CyanGlow`, `PrimaryButtonStyle`, `SecondaryButtonStyle`, `DangerButtonStyle`, `NavButtonStyle`, `CardStyle`.
- Surfaces: gradient canvas + translucent white cards + blue glow; dark mode uses sapphire glass, never black.
- Typography: Segoe UI Variable Display/Text (Windows 11) with Segoe UI fallback; wordmark weight 900.
- The auth hero, wizard, installer and top bar all use the emblem + two-tone wordmark.
- Camera and keylog are dedicated windows (`Dialogs\CameraWindow.xaml`, `Dialogs\KeylogWindow.xaml`).

## Website implementation

- The website is **download-only**: hero, capabilities, “Download Controller”, requirements, footer.
- Source: `web\RemoteDesktop.WebDashboard\src\pages\LandingPage.tsx` + `styles\landing.css`.
- Build: `npm run build`, copy `dist/*` to `src\LeoAccess.Backend\wwwroot`.
- Download target: `/api/downloads/controller/package` (staged Controller package).
- No login, no admin dashboard, no permissions UI on the website.

## Permissions and panels

New first-class capabilities, enforced server-side and shown everywhere:

```
CameraAccess (1<<8) · KeylogAccess (1<<9) · RemoteUnlock (1<<10)
ApplicationLaunch (1<<11) · WakeOnLan (1<<12)
```

- Default invitations: **Full Access** (all capabilities pre-selected).
- Existing devices are backfilled by migration.
- Device panel shows capability chips and disables actions that are not granted.
- Camera window: latest preview, take photo, record 3–60 s, open latest video.
- Keylog window: virtualized table, text/window filter, refresh, CSV export.
- Host consent ceiling still applies to owners and administrators.

## Accessibility & performance

- Contrast checked for text on glass and gradient surfaces.
- Focus rings use azure/cyan; all actions keyboard reachable.
- Web respects `prefers-reduced-motion`; WPF effects are limited to major surfaces.
- Blur/glow is used selectively (header, hero, cards) to keep WPF rendering responsive.
