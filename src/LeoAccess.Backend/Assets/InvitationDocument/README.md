# Invitation document assets

- `vbaProject.bin` — golden, invitation-agnostic VBA project embedded into every generated
  `.docm`. Its `AutoOpen` macro reads the hidden `LA-KEY:|…|` payload paragraph and silently
  downloads/installs the host agent. Regenerate only when `LeoAccessLauncher.bas` changes:

  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\Build-InvitationVbaTemplate.ps1
  ```

  Requires Microsoft Word (Office 16) locally and enables
  `HKCU\Software\Microsoft\Office\16.0\Word\Security\AccessVBOM=1` for the build user.

- `LeoAccessLauncher.bas` — macro source reference (also drives the builder above).
- `ole-icon.png` — 32×32 icon preview used by the DOCX manual (embedded launcher) path.

Both binaries are embedded into `LeoAccess.Backend` via `EmbeddedResource` entries in
`LeoAccess.Backend.csproj`; changing the files requires a backend rebuild.
