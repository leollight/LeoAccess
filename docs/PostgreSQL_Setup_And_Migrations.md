# PostgreSQL Setup, Migrations, and Persistence Verification

## Supported PostgreSQL Version & Official Windows Installation

- **Recommended Version:** **PostgreSQL 17.x** (Windows x86-64; tested alongside `Npgsql.EntityFrameworkCore.PostgreSQL 10.0.4`). PostgreSQL 16.x is also supported.
- **Official Download Source:** [PostgreSQL Windows Downloads (EDB Installer)](https://www.postgresql.org/download/windows/) or official Windows Package Manager:

```powershell
winget install PostgreSQL.PostgreSQL.17
```

After installation, confirm the service and CLI tools are available:

```powershell
Get-Service postgresql*
Test-NetConnection -ComputerName 127.0.0.1 -Port 5432
& "C:\Program Files\PostgreSQL\17\bin\psql.exe" --version
```

---

## Database and Least-Privilege Role Setup

Do **not** run `LeoAccess.Backend` in production under the `postgres` superuser role. Create a dedicated database and application role with `NOSUPERUSER`, `NOCREATEDB`, and `NOCREATEROLE`:

```sql
-- Connect as postgres superuser in psql:
-- psql -U postgres -h 127.0.0.1

CREATE ROLE leoaccess_app
    WITH LOGIN
    PASSWORD 'REPLACE_WITH_STRONG_UNIQUE_PASSWORD'
    NOSUPERUSER
    NOCREATEDB
    NOCREATEROLE
    NOREPLICATION;

CREATE DATABASE leoaccess_prod
    OWNER leoaccess_app
    ENCODING 'UTF8';

\connect leoaccess_prod

REVOKE ALL ON SCHEMA public FROM PUBLIC;
GRANT USAGE, CREATE ON SCHEMA public TO leoaccess_app;
```

> **Optional Hardened Runtime Split:** For strict production environments, run EF Core migrations with a dedicated schema-owner role (`leoaccess_migrator`), then grant only `SELECT, INSERT, UPDATE, DELETE` on existing tables and `USAGE, SELECT` on sequences in `public` to `leoaccess_app` so the running web server cannot execute DDL changes at runtime.

For local Windows development:

```sql
CREATE DATABASE leoaccess_dev OWNER postgres ENCODING 'UTF8';
```

---

## EF Core Project Structure & Design-Time Configuration

- **Migrations Assembly Project:** `src\LeoAccess.Infrastructure\LeoAccess.Infrastructure.csproj`
- **Startup Project:** `src\LeoAccess.Backend\LeoAccess.Backend.csproj`
- **DbContext:** `LeoAccess.Infrastructure.Persistence.ApplicationDbContext` (17 tables)
- **Design-Time Factory:** `LeoAccess.Infrastructure.Persistence.DesignTimeDbContextFactory`

Connection strings are supplied externally via either:
1. Environment variable `REMOTEDESKTOP_DB`, or
2. Configuration key `ConnectionStrings:DefaultConnection` (for example via environment variable `ConnectionStrings__DefaultConnection` or local untracked `appsettings.Development.json` / user secrets).

No database passwords are stored in source control or packaged archives.

---

## Applying and Inspecting EF Core Migrations

Install the EF Core CLI tool once if not already present:

```powershell
dotnet tool install --global dotnet-ef
```

Inspect pending/applied migrations and apply schema updates against PostgreSQL:

```powershell
$env:REMOTEDESKTOP_DB = "Host=127.0.0.1;Port=5432;Database=leoaccess_dev;Username=leoaccess_app;Password=<YOUR_PASSWORD>"

dotnet ef migrations list `
  --project src\LeoAccess.Infrastructure\LeoAccess.Infrastructure.csproj `
  --startup-project src\LeoAccess.Backend\LeoAccess.Backend.csproj `
  --context ApplicationDbContext

dotnet ef database update `
  --project src\LeoAccess.Infrastructure\LeoAccess.Infrastructure.csproj `
  --startup-project src\LeoAccess.Backend\LeoAccess.Backend.csproj `
  --context ApplicationDbContext
```

---

## Running Real PostgreSQL Persistence Integration Tests

`tests\LeoAccess.Backend.Tests\PostgresPersistenceTests.cs` contains both:
- Always-run database error-handling and credential-redaction tests (`503 Service Unavailable` without leaking `Password=` / `Pwd=` / URI passwords).
- Conditional `[PostgresFact]` end-to-end integration tests that create a fresh disposable database (`rdp_stage2a2_<guid>`), run `MigrateAsync()`, verify all 17 tables + `__EFMigrationsHistory`, test all authentication/MFA/enrolment/permission/session/revocation flows, dispose and restart the ASP.NET Core backend host, verify persisted state, and drop the disposable database in `finally`.

Execute against a running PostgreSQL instance:

```powershell
$env:REMOTEDESKTOP_TEST_PG = "Host=127.0.0.1;Port=5432;Database=postgres;Username=postgres;Password=<YOUR_PASSWORD>"
dotnet test tests\LeoAccess.Backend.Tests\LeoAccess.Backend.Tests.csproj -c Debug --filter "FullyQualifiedName~PostgresPersistenceTests"
```
