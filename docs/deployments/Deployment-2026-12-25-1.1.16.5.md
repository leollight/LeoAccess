# Deployment Record - 25 December 2026 (`1.1.16.5` / Host Agent `1.3.41`)

## Result

Production is live on `https://connect.leoaccess.online`:

- Backend/Controller: `1.1.16.5`
- Host package/installer: `1.1.16.5`
- Per-user Host Agent: `1.3.41`
- Database: `leoaccess_prod`, `databaseReady=true`
- Schema: unchanged; no EF migration was applied
- External health: `status=ok`, `ready=true`, `databaseReady=true`

## Changes

- Keyboard input now sends the Controller's actual Unicode result for printable keys, so Caps Lock, Shift, symbols and layout differences no longer invert case or choose the wrong character on the Host. Shortcuts and navigation keys still use virtual-key events. Host keyloggers translate literal Unicode events.
- Remote Screen always draws the Host pointer in red, including Privacy Mode where the captured system cursor is blank. The header session lamp now reflects this Controller's own session and disappears immediately on disconnect.
- Invitation previews no longer reload or flash on every refresh, stay inside their panel, and have a close X. Expired documents and meeting links show an explicit expiry message, disable copy/download, and are refused by the management document endpoints with HTTP 410.
- List clicks, headers, empty space and outside clicks now follow the requested selection rules; Revoke/Delete labels show the actual selected row count.
- Host permission presets always keep exactly one of Full Access, Standard Control or View Only highlighted. Unsaved changes are reported and prompted before switching Hosts, and the camera window uses the saved grant instead of the balance-downgraded session tier (fixing the false camera-disabled error).
- Header notifications are narrower, centred and collapsible; long text expands on click and stays expanded until closed or actioned. Close is a far-right X and actions remove the notification immediately.
- Leon History removes the separate selectable history panel and adds spreadsheet-friendly copy icons for Credits, Debits and All Administrators' Funding Transactions, with multi-row selection and minus signs for reversed amounts.
- Only the first Profile summary panel and the first People & Accounts info panel use selectable read-only text; other static panels remain normal text. Administrator Contact places email and WhatsApp side by side, centres/fits the fields, and reports "No changes to save." instead of making an unchanged API call.
- Updates preserve Host identity, configuration and approval. `TEE MI` updated from Agent `1.3.40` to `1.3.41` and remains approved.
- Every Controller, Host Agent, Host Installer, Host Service and Zaccess tray icon now uses the new L artwork at multiple resolutions. Update launchers explicitly refresh packaged icon files so future updates cannot retain an old icon beside the new executable.
- The read-only storage audit is in `docs/archive/StorageAudit-2026-12-25.md`.

## Published files

- Controller update ZIP: 84,783,646 bytes,
  SHA-256 `59cb83b77b7cdd00a26f47eb1b234cd884d08a70e9e04c4f7e5f6b91b20aa45b`
- Controller setup ZIP: 152,317,750 bytes,
  SHA-256 `8066337902abbc062fb63467a1c1685c2666b83dbde70cc8b3849a3fa1655e58`
- Host Agent ZIP: 73,473,776 bytes,
  SHA-256 `1acaf627b1daf3b713db4c749723e07730c1c71a64ab8d0cafbc70a54f25b954`
- Host installer setup: 153,000,960 bytes,
  SHA-256 `5a05893e5b09e9251b57f3aab8f4b550706e3783ee5769640ecfdbf04cc4cb79`
- Deployment payload tar: 781,893,335 bytes,
  SHA-256 `55457d1be6ddadd844ce30784dd4124a4bb2200154d1bcfc6f9fc783f9053989`
- Deployed HostInstaller directory: 466 M
- Deployed ControllerPackage directory: 259 M
- Deployed release feed directory: 227 M
- Release feed manifests: 1,168 bytes each,
  SHA-256 `7a2f78e794982538e9ff26c9ddfa849d68d89333692a9685bd4228c98e3da954`

## Backups and rollback

- Database: `/var/backups/leoaccess/leoaccess_prod-pre-11165-20261225T195449Z.dump`
  (7,430,494 bytes plus `.sha256`; SHA-256
  `1e1cac2160845435715e43e26b88393b1bd0631df277e8d9b71cb7bc33adc2be`)
- Previous backend binaries: `/opt/leoaccess/app-pre-11165-20261225T195449Z`
  (51 M; App_Data removed after health verification)
- Previous HostInstaller: `App_Data/HostInstaller.bak-1341-20261225T195449Z` (465 M)
- Previous Controller package: `App_Data/ControllerPackage.bak-11165-20261225T195449Z` (259 M)
- Previous release feed: `App_Data/Releases.bak-11165-20261225T195449Z` (226 M)

Rollback uses the same directory-swap procedure as the previous deployment record; the schema is unchanged.

## Verification

- Full local suite: 555 passed / 7 skipped / 0 failed
- Debug and Release builds: 0 warnings / 0 errors
- Production health reports `version=1.1.16.5`, `ready=true`, `databaseReady=true`.
- Served Controller update, Controller setup, Host Agent ZIP and machine-wide Host setup bytes match the published hashes above.
- `/api/updates/latest` reports `1.1.16.5`; `/api/downloads/host-agent/manifest` reports Agent `1.3.41`.
- `TEE MI` moved to Agent `1.3.41`, remained approved (`IsApproved=true`, `IsRevoked=false`) and is online.
- The read-only storage audit was produced before this deployment. No audited staging directory was deleted. Only this deployment's temporary upload and the duplicate full `App_Data` copy inside `app-pre-11165` were removed after the health check.
