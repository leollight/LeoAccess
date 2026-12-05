# VS Code Developer & Debugging Guide (`1.0.0-stage2f`)

## Recommended Extensions
- **C# Dev Kit** (`ms-dotnettools.csdevkit`) + **C#** (`ms-dotnettools.csharp`)
- **PowerShell** (`ms-vscode.PowerShell`)
- Optional for frontend edits: **ESLint** / TypeScript support built into VS Code

## 1. Open Workspace & Inspect Environment
1. Open the repository root folder (`File -> Open Folder...` -> `LeoAccess`).
2. Open the integrated terminal (``Ctrl+` ``) and run the non-destructive kit diagnostics:
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Run-UserValidationKit.ps1 -Mode Diagnostics
   ```

## 2. Build & Run Automated Tests from Integrated Terminal
```powershell
dotnet restore LeoAccess.sln
dotnet build LeoAccess.sln -c Debug --no-restore
dotnet build LeoAccess.sln -c Release --no-restore

dotnet test tests\LeoAccess.Contracts.Tests\LeoAccess.Contracts.Tests.csproj -c Debug --no-build
dotnet test tests\LeoAccess.Security.Tests\LeoAccess.Security.Tests.csproj -c Debug --no-build
dotnet test tests\LeoAccess.Backend.Tests\LeoAccess.Backend.Tests.csproj -c Debug --no-build
dotnet test tests\LeoAccess.Windows.IntegrationTests\LeoAccess.Windows.IntegrationTests.csproj -c Debug --no-build
```

## 3. Debugging in VS Code
- **Backend API:** Launch `dotnet run --project src\LeoAccess.Backend\LeoAccess.Backend.csproj` or attach using C# Dev Kit **Run and Debug -> .NET Launch (Backend)**.
- **Test Debugging:** Use C# Dev Kit **Testing** sidebar (beaker icon) -> click **Debug Test** next to any unit or integration `[Fact]`.
- **WPF Controller:** Run cleanly via `dotnet run --project src\LeoAccess.Controller\LeoAccess.Controller.csproj` or attach to `LeoAccess.Controller.exe`.

## 4. WebDashboard (`web/LeoAccess.WebDashboard`, requires Node.js 20+)
```powershell
cd web\LeoAccess.WebDashboard
npm ci
npm run build
```
