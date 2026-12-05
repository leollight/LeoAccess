# Uninstallation Guide

## 1. Standard Windows Uninstallation (Settings / Control Panel)
The unattended Host installer registers a standard Windows Add/Remove Programs entry (`LeoAccess Unattended Host`).
1. Open **Windows Settings -> Apps -> Installed apps** (or `appwiz.cpl`).
2. Select **LeoAccess Unattended Host** and click **Uninstall**.
3. Approve the standard Windows UAC elevation prompt.

## 2. Command-Line / Silent Uninstallation
From an elevated PowerShell prompt:
- **Standard uninstall** (stops and removes `LeoAccessHostService`, stops `LeoAccess.Host.Agent`, removes scheduled logon task, removes `%ProgramFiles%\LeoAccess\Host`, removes ARP registry entry, preserves logs/config):
  ```powershell
  & "$env:ProgramFiles\LeoAccess\Host\LeoAccess.Host.Installer.exe" --uninstall --silent
  ```
- **Full purge uninstall** (also deletes `%ProgramData%\LeoAccess`, including the DPAPI-protected ECDSA device private key and logs):
  ```powershell
  & "$env:ProgramFiles\LeoAccess\Host\LeoAccess.Host.Installer.exe" --uninstall --purge --silent
  ```

## 3. Revoking the Device on the Control Plane
Uninstalling the Host software stops local connectivity, and revoking the device in the Admin Dashboard (**Devices -> Revoke**) additionally marks the device and its ECDSA public keys as revoked in PostgreSQL and terminates any active sessions.

## 4. Uninstalling the Windows Controller
`LeoAccess.Controller` is portable and requires no Windows service. Delete the extracted `Controller` folder and, if desired, remove `%LOCALAPPDATA%\LeoAccess\controller-config.json`.
