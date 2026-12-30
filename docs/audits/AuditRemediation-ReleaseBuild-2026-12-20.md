# Unsigned Release Build Validation — 20 December 2026

**Source:** `antigravity-remote-fixes` at commit `bd460dd4ddafd4cadef0644e01007a523fc947a4`
**Build mode:** Release, `Development` signing (unsigned; no Authenticode certificate)
**Controller/backend:** `1.1.10.0`
**Host Agent:** `1.3.33`

All artifacts were built locally and staged under the repository's ignored `artifacts/` and
`src/LeoAccess.Backend/App_Data/` directories. **Nothing was uploaded to or deployed on production.**

## Artifacts

| Artifact | Size | SHA-256 |
|---|---:|---|
| Host Agent ZIP | 73,306,239 bytes | `b5ae2efbc00fb8fc8a66594aa98f3a8ffeedefd30ce6b466e4bbfc793c83510b` |
| Controller update ZIP | 84,601,316 bytes | `62dc4d526506e7881bba1c6b6a9617f6339b29848d465450936fc192aab1870a` |
| Controller setup ZIP | 152,120,363 bytes | `203cf8dead260e9ab0edf1665db0609bdacc8971aa7eda7cd3131ea25c80af0e` |
| Controller installer EXE | 73,461,724 bytes | `6ba517bfbe9306502410914ff453f3b7d5e5bc1468056c47316bdcecbf231471` |

File versions verified:

- `LeoAccess.Controller.exe` / installer: `1.1.10.0`
- `LeoAccess.Host.Agent.exe`: `1.3.33`
- Host Agent `minControllerVersion`: `1.1.10.0`
- All packages: `requireAuthenticodeSignature=false`, `isDevelopmentUnsigned=true`

## Validation

- [x] Host Agent ZIP contains the single-file Agent and reports version `1.3.33`.
- [x] Controller update ZIP contains `LeoAccess.Controller.exe`, deps/runtime config, SIPSorcery,
      WebView2 and required native runtime files.
- [x] Controller setup ZIP contains `Install LEO ACCESS.exe`, `README.txt`, Payload, and package/version
      metadata.
- [x] `latest.json` and `latest-safe.json` match each other and the ZIP bytes (version, SHA-256, size).
- [x] Both feeds validated against the actual staged ZIPs using the same logic as the backend
      `ReleaseManifestIntegrityService`.
- [x] Authenticode status verified as `NotSigned` (`Development` build).

## Important limitations

- The packages are **unsigned**; Windows SmartScreen/unknown-publisher warnings are expected.
- The Controller setup payload includes development PDB symbols. They are not required at runtime and
  can be removed in a later packaging cleanup, but they do not affect startup or integrity.
- The local feeds are validation artifacts only. Production still serves the older
  `latest-safe.json`/`latest.json` pair described in
  `docs/archive/ProductionStateAndRemediation-2026-12-20.md`.
- Deployment requires explicit approval; the local build has not been copied to the VPS.

## Reproduction

```powershell
powershell -File scripts\Build-HostAgentPayload.ps1
powershell -File installer\Build-ControllerPackage.ps1 -StageToBackend
powershell -File installer\Build-ReleaseManifest.ps1 `
  -Version 1.1.10.0 `
  -ReleaseNotes "1.1.10.0 audit remediation build (unsigned development package)."
```
