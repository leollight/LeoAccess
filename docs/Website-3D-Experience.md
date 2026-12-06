# LEO ACCESS — 3D landing experience

The public landing page is a React 18 / Vite 6 application with a Three.js + React Three Fiber
experience layered over the existing marketing, download, authentication and account routes.

## What is rendered

- **Hero brand object** — the approved LEO ACCESS emblem and wordmark are traced into an
  extruded, beveled 3D object floating directly on the page background, with no enclosing panel
  or decorative HUD. The rear is a solid mirrored artwork cap using the same approved textures,
  so the design remains visible from front, side and rear. The original approved artwork is used
  as the colour source; subtle theme-aware glints add occasional reflections without recolouring
  the logo. Drag/swipe rotation, damping, inertia, idle float and studio lighting are preserved.
- **Earth section** — a locally hosted Earth with NASA day/night imagery, clouds, elevation,
  ocean roughness, atmosphere, country boundaries from Natural Earth, decorative city nodes and
  great-circle arcs. It supports 360° rotation, vertical inspection, damped zoom, country
  selection and a smooth return to the global view. The Earth container has a dark orbital
  background in Dark Mode and a soft ice-blue background in Light Mode.
- **Full-screen mobile Earth** — the inline mobile globe is a passive preview; a dedicated
  full-screen overlay enables touch rotation, pinch zoom and country selection without capturing
  normal page scrolling. Escape or the close control exits.
- **UI/scroll motion** — GSAP scroll reveals/parallax, Framer Motion navigation and panels, CSS
  transitions, a short boot animation and reduced-motion handling.

The network arcs and city nodes remain decorative and use Natural Earth geography; the visible
technical HUD captions were removed in the refinement. Country facts come from the Natural Earth
1:110m dataset. The Africa preset selects Nigeria.

## Assets and licensing

Everything is served locally from `public/`. No Cesium ion, Mapbox, Google Maps, CDN token or
paid API key is required.

| Asset | Source | Notes |
| --- | --- | --- |
| `earth/hd|sd/day.webp` | NASA Visible Earth — Blue Marble | NASA attribution |
| `earth/hd|sd/night.webp` | NASA SVS — Black Marble 2016 | NASA attribution |
| `earth/hd|sd/clouds.webp`, `elevation.webp` | NASA cloud/topography derivatives | NASA attribution |
| `earth/hd|sd/roughness.webp` | Derived locally from the water mask | NASA-derived |
| `earth/earth-poster*.webp` | Rendered locally from the day/night textures | NASA-derived |
| `data/ne_110m_admin_0_countries.json` | Natural Earth 1:110m Admin 0 Countries | Public domain |
| `brand/3d/*` | Vector traces / colour-bleed textures from the approved LEO ACCESS logo | Brand asset |

See `public/earth/README.md` for source links and the exact transformation notes.

## Build and test

```powershell
cd web\RemoteDesktop.WebDashboard
npm ci
npm run typecheck
npm test
npm run build
```

`npm test` runs the existing connection-status tests plus geometry and quality-tier unit tests.
The production website build output is `dist/`; only these static files are deployed.

## QA flags

- `?no3d=1` — force static brand/Earth fallbacks.
- `?quality=low|medium|high` — override the device quality profile.
- `?motion=off` — disable cinematic/scroll motion and continuous 3D animation.
- `prefers-reduced-motion: reduce` — supported automatically.

## Runtime and performance

- WebGL availability is checked before importing the 3D chunks.
- The hero 3D chunk is loaded lazily; the Earth chunk, textures and country data load only when
  the network section approaches the viewport.
- DPR and scene quality are tiered by device; both scenes reduce DPR after sustained low frame
  rates. The Earth scene also drops bloom/vignette in performance mode.
- Rendering pauses when the tab is hidden or the relevant canvas is off-screen.
- Textures, geometries, materials and render targets are disposed on unmount/retry.
- If WebGL, textures or shaders fail, a static approved brand mark/globe poster is shown and all
  page content, navigation and download links remain usable.

## Security and deployment

The backend CSP is `script-src 'self'`; the theme bootstrap is therefore an external
`public/theme-init.js` file rather than an inline script. No backend, API, database, authentication
or Nginx configuration is changed by this website work.

Deployment is a static replacement of `src/LeoAccess.Backend/wwwroot`:
back up the current directory, copy the new `dist/` output, and keep the previous build for
rollback. The running backend serves the new files without a schema or service change.
