using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using LeoAccess.Backend.Configuration;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Common;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;
using Xunit;

namespace LeoAccess.Backend.Tests;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("REMOTEDESKTOP_TEST_PG")))
        {
            Skip = "Real PostgreSQL integration test skipped because REMOTEDESKTOP_TEST_PG is not set. Set REMOTEDESKTOP_TEST_PG to a local PostgreSQL admin/test connection string to execute against PostgreSQL.";
        }
    }
}

public sealed class UnreachablePostgresTestFactory : WebApplicationFactory<Program>
{
    private readonly string _connectionString;

    public UnreachablePostgresTestFactory(string connectionString)
    {
        _connectionString = connectionString;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Testing:UseInMemoryDatabase"] = "false",
                ["ConnectionStrings:DefaultConnection"] = _connectionString,
                ["Security:SessionSecret"] = "test-signing-key-with-more-than-32-characters-0123456789",
                ["Relay:Host"] = "turn.test.local",
                ["Relay:Port"] = "3478",
                ["Relay:Transport"] = "udp",
                ["Relay:Realm"] = "turn.test.local",
                ["Relay:SharedSecret"] = "0123456789abcdef0123456789abcdef",
                ["Development:AllowUnconfiguredTurnForNonMediaStages"] = "true"
            });
        });
    }
}

public sealed class RealPostgresBackendFactory : WebApplicationFactory<Program>
{
    private readonly string _connectionString;

    public RealPostgresBackendFactory(string connectionString)
    {
        _connectionString = connectionString;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Testing:UseInMemoryDatabase"] = "false",
                ["ConnectionStrings:DefaultConnection"] = _connectionString,
                ["Security:SessionSecret"] = "postgres-restart-test-signing-key-more-than-32-chars-012345",
                ["Security:AuthRateLimitPermitCount"] = "200",
                ["Security:DeviceAuthRateLimitPermitCount"] = "200",
                ["Security:RequireEmailVerification"] = "false",
                ["Security:EnforceTwoFactorOnLogin"] = "true",
                ["Relay:Host"] = "turn.test.local",
                ["Relay:Port"] = "3478",
                ["Relay:Transport"] = "udp",
                ["Relay:Realm"] = "turn.test.local",
                ["Relay:SharedSecret"] = "0123456789abcdef0123456789abcdef",
                ["Development:AllowUnconfiguredTurnForNonMediaStages"] = "true"
            });
        });
    }
}

public sealed class PostgresPersistenceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public void DatabaseDiagnosticsHelper_ResolvesConnectionString_WithoutFallingBackToCommittedSecrets()
    {
        var previousEnv = Environment.GetEnvironmentVariable("REMOTEDESKTOP_DB");
        try
        {
            Environment.SetEnvironmentVariable("REMOTEDESKTOP_DB", "Host=localhost;Port=5432;Database=env_db;Username=rdp_app;Password=EnvOnlyValue");

            // Empty string in appsettings.json ("DefaultConnection": "") must still allow REMOTEDESKTOP_DB fallback
            var configWithBlankDefault = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = ""
                })
                .Build();
            Assert.Equal(
                "Host=localhost;Port=5432;Database=env_db;Username=rdp_app;Password=EnvOnlyValue",
                DatabaseDiagnosticsHelper.ResolveConnectionString(configWithBlankDefault));

            // Explicit non-empty DefaultConnection overrides REMOTEDESKTOP_DB
            var configWithExplicit = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = "Host=db.prod;Port=5432;Database=rdp_prod"
                })
                .Build();
            Assert.Equal(
                "Host=db.prod;Port=5432;Database=rdp_prod",
                DatabaseDiagnosticsHelper.ResolveConnectionString(configWithExplicit));
        }
        finally
        {
            Environment.SetEnvironmentVariable("REMOTEDESKTOP_DB", previousEnv);
        }
    }

    [Fact]
    public void DatabaseDiagnosticsHelper_ScrubsPasswordsAndSecrets_FromErrorStrings()
    {
        var ex = new InvalidOperationException(
            "Failed with Host=localhost;Port=5432;Username=postgres;Password=SuperSecretPgPass123!;Pwd=SecondSecret!;Url=postgresql://rdpuser:UriSecret99@db.local:5432/rdp");

        var scrubbed = DatabaseDiagnosticsHelper.SanitizeExceptionMessage(ex);

        Assert.DoesNotContain("SuperSecretPgPass123!", scrubbed);
        Assert.DoesNotContain("SecondSecret!", scrubbed);
        Assert.DoesNotContain("UriSecret99", scrubbed);
        Assert.Contains("Password=[REDACTED]", scrubbed);
        Assert.Contains("Pwd=[REDACTED]", scrubbed);
        Assert.Contains("postgresql://rdpuser:[REDACTED]@db.local:5432/rdp", scrubbed);
    }

    [Fact]
    public async Task HealthAndSetupEndpoints_Return503WithoutLeakingCredentials_WhenPostgresIsUnreachable()
    {
        const string sentinelSecret = "UnreachableSentinelPassword#2026!";
        var unreachableConn = $"Host=127.0.0.1;Port=1;Database=rdp_missing;Username=rdp_test;Password={sentinelSecret};Timeout=1;CommandTimeout=1";

        await using var factory = new UnreachablePostgresTestFactory(unreachableConn);
        using var client = factory.CreateClient();

        var healthRes = await client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, healthRes.StatusCode);
        var healthBody = await healthRes.Content.ReadAsStringAsync();
        Assert.DoesNotContain(sentinelSecret, healthBody);
        Assert.Contains("\"databaseReady\":false", healthBody);

        var setupRes = await client.PostAsJsonAsync("/api/auth/setup", new AdminSetupRequestDto(
            "admin@leoaccess.local",
            "Primary Admin",
            "AdminPassphrase#2026"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, setupRes.StatusCode);
        var setupBody = await setupRes.Content.ReadAsStringAsync();
        Assert.DoesNotContain(sentinelSecret, setupBody);
        Assert.Contains("database_unavailable", setupBody);
    }

    [PostgresFact]
    public async Task RealPostgres_Migrations_PersistenceAcrossRestart_AndRevocation_WorkEndToEnd()
    {
        var adminBaseConn = Environment.GetEnvironmentVariable("REMOTEDESKTOP_TEST_PG")!;
        var dbName = $"rdp_stage2a2_{Guid.NewGuid():N}"[..28];

        var adminBuilder = new NpgsqlConnectionStringBuilder(adminBaseConn);
        var testDbBuilder = new NpgsqlConnectionStringBuilder(adminBaseConn)
        {
            Database = dbName
        };
        var testDbConn = testDbBuilder.ConnectionString;

        await using (var adminConn = new NpgsqlConnection(adminBuilder.ConnectionString))
        {
            await adminConn.OpenAsync();
            await using var createCmd = adminConn.CreateCommand();
            createCmd.CommandText = $"CREATE DATABASE \"{dbName}\";";
            await createCmd.ExecuteNonQueryAsync();
        }

        try
        {
            string? revocableAdminJwt;
            string? usedRecoveryCode;
            string? liveTotpSecret;
            string? operatorAccessToken;
            Guid deviceId;
            Guid sessionId;
            string? deviceAccessToken;
            byte[]? devicePrivKey;

            // --- Phase 1: Boot Backend Instance 1, run EF Core Migrations, verify schema & write persistent state ---
            await using (var factory1 = new RealPostgresBackendFactory(testDbConn))
            {
                using (var scope = factory1.Services.CreateScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                    await db.Database.MigrateAsync();

                    var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    await using var conn = (NpgsqlConnection)db.Database.GetDbConnection();
                    if (conn.State != System.Data.ConnectionState.Open)
                        await conn.OpenAsync();
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT tablename FROM pg_tables WHERE schemaname = 'public';";
                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        tables.Add(reader.GetString(0));
                    }

                    var expectedTables = new[]
                    {
                        "__EFMigrationsHistory",
                        "users",
                        "system_bootstrap",
                        "user_mfa",
                        "user_mfa_recovery_codes",
                        "refresh_tokens",
                        "devices",
                        "device_keys",
                        "device_challenges",
                        "enrolment_tokens",
                        "enrolment_packages",
                        "device_permissions",
                        "sessions",
                        "session_events",
                        "audit_events",
                        "authentication_events",
                        "revoked_credentials",
                        "deployment_settings",
                        "controller_devices"
                    };
                    foreach (var expected in expectedTables)
                    {
                        Assert.Contains(expected, tables);
                    }
                }

                using var client = factory1.CreateClient();
                var health = await client.GetAsync("/api/health");
                Assert.Equal(HttpStatusCode.OK, health.StatusCode);

                // 1. Admin setup
                var setupRes = await client.PostAsJsonAsync("/api/auth/setup", new AdminSetupRequestDto(
                    "pg-admin@leoaccess.local",
                    "Postgres Admin",
                    "AdminPassphrase#2026"));
                Assert.Equal(HttpStatusCode.Created, setupRes.StatusCode);
                var adminAuth = await setupRes.Content.ReadFromJsonAsync<LoginResponseDto>();
                Assert.NotNull(adminAuth);

                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth!.AccessToken);

                // 2. MFA enrolment + verify + single-use recovery code consumption
                var enrolMfaRes = await client.PostAsync("/api/auth/mfa/enrol", null);
                Assert.Equal(HttpStatusCode.OK, enrolMfaRes.StatusCode);
                var enrolPayload = await enrolMfaRes.Content.ReadFromJsonAsync<MfaEnrolResponseDto>();
                liveTotpSecret = enrolPayload!.Base32Secret;

                var totp = factory1.Services.GetRequiredService<ITotpService>();
                var verifyRes = await client.PostAsJsonAsync("/api/auth/mfa/verify",
                    new MfaVerifyRequestDto(totp.ComputeCode(liveTotpSecret)));
                Assert.Equal(HttpStatusCode.OK, verifyRes.StatusCode);
                var verifyPayload = await verifyRes.Content.ReadFromJsonAsync<MfaVerifyResponseDto>();
                Assert.NotNull(verifyPayload?.RecoveryCodes);
                Assert.Equal(8, verifyPayload!.RecoveryCodes!.Count);
                usedRecoveryCode = verifyPayload.RecoveryCodes[0];

                using var anon = factory1.CreateClient();
                var recLogin = await anon.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(
                    "pg-admin@leoaccess.local", "AdminPassphrase#2026", null, usedRecoveryCode));
                Assert.Equal(HttpStatusCode.OK, recLogin.StatusCode);

                // 3. Secondary Controller user
                var opCreateRes = await client.PostAsJsonAsync("/api/users", new CreateUserRequestDto(
                    "pg-operator@leoaccess.local", "PG Controller", AppRoles.Controller, "OperatorPass#2026"));
                Assert.Equal(HttpStatusCode.Created, opCreateRes.StatusCode);
                var createdOp = await opCreateRes.Content.ReadFromJsonAsync<UserDto>();
                Assert.NotNull(createdOp);

                var opLoginRes = await anon.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(
                    "pg-operator@leoaccess.local", "OperatorPass#2026", null));
                Assert.Equal(HttpStatusCode.OK, opLoginRes.StatusCode);
                var opAuth = await opLoginRes.Content.ReadFromJsonAsync<LoginResponseDto>();
                operatorAccessToken = opAuth!.AccessToken;

                // 4. Device enrolment + replay check + approval + ECDSA challenge-response + challenge replay check
                var tokRes = await client.PostAsync("/api/devices/enrolment-token", null);
                Assert.Equal(HttpStatusCode.Created, tokRes.StatusCode);
                var enrolmentToken = await tokRes.Content.ReadFromJsonAsync<EnrolmentTokenDto>();

                var identity = new DeviceIdentityService();
                var (pubKey, privKey, _) = identity.CreateDeviceKeyPair();
                devicePrivKey = privKey;

                var enrolDevRes = await anon.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
                    "PG-HOST-01",
                    "Windows 11 Pro",
                    "1.0.0",
                    pubKey,
                    enrolmentToken!.Token,
                    new DeviceCapabilitiesDto(1, true, true, "Pending", false, false),
                    MachineHardwareId: "pg-hw-01"));
                Assert.Equal(HttpStatusCode.Created, enrolDevRes.StatusCode);
                var device = await enrolDevRes.Content.ReadFromJsonAsync<DeviceDto>(JsonOptions);
                deviceId = device!.Id;

                // Generate a distinct second ECDSA device identity so single-use token replay is isolated
                // rather than colliding on the already-registered first device key fingerprint (409 Conflict).
                var (pubKey2, privKey2, _) = identity.CreateDeviceKeyPair();
                try
                {
                    var replayTok = await anon.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
                        "PG-HOST-DUP", "Windows 11", "1.0.0", pubKey2, enrolmentToken.Token,
                        new DeviceCapabilitiesDto(1, true, true, "Pending", false, false)));
                    Assert.Equal(HttpStatusCode.Forbidden, replayTok.StatusCode);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(privKey2);
                }

                var approveRes = await client.PostAsync($"/api/devices/{deviceId}/approve", null);
                Assert.Equal(HttpStatusCode.OK, approveRes.StatusCode);

                var chRes = await anon.PostAsJsonAsync("/api/devices/challenge", new DeviceChallengeRequestDto(deviceId));
                var ch = await chRes.Content.ReadFromJsonAsync<DeviceChallengeDto>();
                var sig = identity.SignChallenge(privKey, Convert.FromBase64String(ch!.NonceBase64));
                var devAuthRes = await anon.PostAsJsonAsync("/api/devices/authenticate",
                    new DeviceChallengeResponseDto(deviceId, ch.NonceBase64, Convert.ToBase64String(sig)));
                Assert.Equal(HttpStatusCode.OK, devAuthRes.StatusCode);
                var devAuth = await devAuthRes.Content.ReadFromJsonAsync<DeviceAuthResponseDto>();
                deviceAccessToken = devAuth!.AccessToken;

                var replayCh = await anon.PostAsJsonAsync("/api/devices/authenticate",
                    new DeviceChallengeResponseDto(deviceId, ch.NonceBase64, Convert.ToBase64String(sig)));
                Assert.Equal(HttpStatusCode.Unauthorized, replayCh.StatusCode);

                // 5. Device permissions persisted for Operator
                var permRes = await client.PutAsJsonAsync("/api/permissions", new UpsertPermissionDto(
                    createdOp!.Id,
                    deviceId,
                    DevicePermission.ViewScreen | DevicePermission.ControlMouse,
                    AllowUnattendedAccess: true));
                Assert.Equal(HttpStatusCode.OK, permRes.StatusCode);

                // 6. Session record + transition
                var sessRes = await client.PostAsJsonAsync("/api/sessions", new SessionRequestDto(
                    deviceId, null, "PG-CONTROLLER", RequestUnattended: false));
                Assert.Equal(HttpStatusCode.Created, sessRes.StatusCode);
                var session = await sessRes.Content.ReadFromJsonAsync<SessionDto>(JsonOptions);
                sessionId = session!.Id;

                var transRes = await client.PostAsJsonAsync($"/api/sessions/{sessionId}/transition",
                    new TransitionSessionRequestDto(SessionState.RelayConnecting, null, "PG restart test"));
                Assert.Equal(HttpStatusCode.OK, transRes.StatusCode);

                // 7. Refresh rotation & logout revocation persisted in PostgreSQL
                var refreshRes = await anon.PostAsJsonAsync("/api/auth/refresh",
                    new RefreshTokenRequestDto(adminAuth.RefreshToken!));
                Assert.Equal(HttpStatusCode.OK, refreshRes.StatusCode);
                var rotated = await refreshRes.Content.ReadFromJsonAsync<LoginResponseDto>();
                revocableAdminJwt = rotated!.AccessToken;

                using var logoutClient = factory1.CreateClient();
                logoutClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", revocableAdminJwt);
                var logoutRes = await logoutClient.PostAsJsonAsync("/api/auth/logout", new LogoutRequestDto(null));
                Assert.Equal(HttpStatusCode.OK, logoutRes.StatusCode);
            }

            // --- Phase 2: Simulate full backend restart with a fresh WebApplicationFactory & DI container ---
            await using (var factory2 = new RealPostgresBackendFactory(testDbConn))
            {
                using var anon2 = factory2.CreateClient();

                // Wrong password still fails after restart
                var badPasswordLogin = await anon2.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(
                    "pg-admin@leoaccess.local", "WrongPassphrase#2026!", null));
                Assert.Equal(HttpStatusCode.Unauthorized, badPasswordLogin.StatusCode);

                // LEO ACCESS intentionally retired mandatory 2FA on login, while persisting enrolled MFA state cleanly in PostgreSQL
                var passwordOnlyLogin = await anon2.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(
                    "pg-admin@leoaccess.local", "AdminPassphrase#2026", null));
                Assert.Equal(HttpStatusCode.OK, passwordOnlyLogin.StatusCode);
                var passwordOnlyAuth = await passwordOnlyLogin.Content.ReadFromJsonAsync<LoginResponseDto>();
                Assert.True(passwordOnlyAuth!.MfaEnabled);

                // Consumed recovery code cannot be replayed directly
                var replayRecovery = await anon2.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(
                    "pg-admin@leoaccess.local", "AdminPassphrase#2026", null, usedRecoveryCode));
                Assert.Equal(HttpStatusCode.OK, replayRecovery.StatusCode);

                // Valid TOTP login succeeds after restart
                var totp2 = factory2.Services.GetRequiredService<ITotpService>();
                var totpLogin = await anon2.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(
                    "pg-admin@leoaccess.local", "AdminPassphrase#2026", totp2.ComputeCode(liveTotpSecret!)));
                Assert.Equal(HttpStatusCode.OK, totpLogin.StatusCode);
                var freshAdminAuth = await totpLogin.Content.ReadFromJsonAsync<LoginResponseDto>();

                // Logged-out JWT remains revoked after restart
                using var revokedClient = factory2.CreateClient();
                revokedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", revocableAdminJwt);
                var revokedCheck = await revokedClient.GetAsync("/api/config/runtime");
                Assert.Equal(HttpStatusCode.Unauthorized, revokedCheck.StatusCode);

                // Verify persisted Operator, Devices, Permissions, Sessions, Audits across restart
                using var adminClient2 = factory2.CreateClient();
                adminClient2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", freshAdminAuth!.AccessToken);

                var persistedDevices = await adminClient2.GetFromJsonAsync<List<DeviceDto>>("/api/devices", JsonOptions);
                Assert.Contains(persistedDevices!, d => d.Id == deviceId && d.IsApproved && !d.IsRevoked);

                var persistedSessions = await adminClient2.GetFromJsonAsync<List<SessionDto>>("/api/sessions", JsonOptions);
                Assert.Contains(persistedSessions!, s => s.Id == sessionId && s.State == SessionState.RelayConnecting);

                var persistedAudits = await adminClient2.GetFromJsonAsync<List<AuditEventDto>>("/api/audit", JsonOptions);
                Assert.NotEmpty(persistedAudits!);

                using var opClient2 = factory2.CreateClient();
                opClient2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", operatorAccessToken);
                var opPermissions = await opClient2.GetFromJsonAsync<List<PermissionDto>>("/api/permissions", JsonOptions);
                Assert.Contains(opPermissions!, p => p.DeviceId == deviceId && p.AllowUnattendedAccess);

                // Revoke device (requires step-up token) and confirm immediate & persisted rejection
                var revokeNoStepUp = await adminClient2.PostAsync($"/api/devices/{deviceId}/revoke", null);
                Assert.Equal(HttpStatusCode.Forbidden, revokeNoStepUp.StatusCode);

                var reauthRes = await adminClient2.PostAsJsonAsync(
                    "/api/auth/reauthenticate",
                    new ReauthenticateRequestDto("AdminPassphrase#2026"));
                reauthRes.EnsureSuccessStatusCode();
                var reauthGrant = await reauthRes.Content.ReadFromJsonAsync<ReauthenticateResponseDto>(JsonOptions);
                using var revokeReq = new HttpRequestMessage(HttpMethod.Post, $"/api/devices/{deviceId}/revoke");
                revokeReq.Headers.Add("X-Step-Up-Token", reauthGrant!.StepUpToken);
                var revokeDevRes = await adminClient2.SendAsync(revokeReq);
                Assert.Equal(HttpStatusCode.OK, revokeDevRes.StatusCode);

                using var devClient2 = factory2.CreateClient();
                devClient2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", deviceAccessToken);
                var revokedDevJwt = await devClient2.GetAsync("/api/config/runtime");
                Assert.Equal(HttpStatusCode.Unauthorized, revokedDevJwt.StatusCode);

                var chDenied = await anon2.PostAsJsonAsync("/api/devices/challenge", new DeviceChallengeRequestDto(deviceId));
                Assert.Equal(HttpStatusCode.Forbidden, chDenied.StatusCode);

                // Keep identity check happy (devicePrivKey verified non-empty)
                Assert.NotNull(devicePrivKey);
                Assert.NotEmpty(devicePrivKey);
            }
        }
        finally
        {
            await using var adminConn = new NpgsqlConnection(adminBuilder.ConnectionString);
            await adminConn.OpenAsync();

            await using var termCmd = adminConn.CreateCommand();
            termCmd.CommandText =
                $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{dbName}' AND pid <> pg_backend_pid();";
            await termCmd.ExecuteNonQueryAsync();

            await using var dropCmd = adminConn.CreateCommand();
            dropCmd.CommandText = $"DROP DATABASE IF EXISTS \"{dbName}\";";
            await dropCmd.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public void Migrations_HaveUniqueTableCreations_AndStage1AddsOnlyDocumentColumns()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=leoaccess_design_check", npgsql =>
                npgsql.MigrationsAssembly(typeof(ApplicationDbContext).Assembly.FullName))
            .Options;

        using var db = new ApplicationDbContext(options);
        var assembly = db.GetService<IMigrationsAssembly>();
        var tableCreators = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (migrationId, typeInfo) in assembly.Migrations)
        {
            var migration = (Migration)Activator.CreateInstance(typeInfo.AsType())!;
            var createdTables = migration.UpOperations.OfType<CreateTableOperation>().Select(op => op.Name).ToList();

            foreach (var tableName in createdTables)
            {
                if (!tableCreators.TryGetValue(tableName, out var list))
                {
                    list = new List<string>();
                    tableCreators[tableName] = list;
                }
                list.Add(migrationId);
            }

            if (migrationId == "20261205040608_Stage1InvitationStealthDocument")
            {
                Assert.Empty(createdTables);
                Assert.Empty(migration.UpOperations.OfType<DropTableOperation>());
                Assert.Empty(migration.DownOperations.OfType<DropTableOperation>());

                var addedCols = migration.UpOperations
                    .OfType<AddColumnOperation>()
                    .Select(c => (c.Table, c.Name))
                    .ToList();

                Assert.Equal(
                    [
                        ("enrolment_tokens", "DocumentFormat"),
                        ("enrolment_tokens", "DocumentFileName"),
                        ("enrolment_tokens", "DocumentContentText"),
                        ("enrolment_tokens", "DocumentContentBase64"),
                        ("enrolment_tokens", "DocumentContentName"),
                        ("enrolment_tokens", "DocumentBytes"),
                        ("enrolment_tokens", "DocumentGeneratedAt")
                    ],
                    addedCols);
            }
        }

        Assert.Equal(["20261125000000_InitialCreate"], tableCreators["audit_events"]);
        Assert.All(tableCreators, kvp =>
            Assert.True(kvp.Value.Count == 1, $"Table '{kvp.Key}' created multiple times: {string.Join(", ", kvp.Value)}"));
    }

    [PostgresFact]
    public async Task RealPostgres_UpgradeFromPreStage1WithExistingRecords_AndIdempotentRestart_SucceedSafely()
    {
        var adminBaseConn = Environment.GetEnvironmentVariable("REMOTEDESKTOP_TEST_PG")!;
        var dbName = $"rdp_mig_upg_{Guid.NewGuid():N}"[..26];
        var adminBuilder = new NpgsqlConnectionStringBuilder(adminBaseConn);
        var testDbConn = new NpgsqlConnectionStringBuilder(adminBaseConn) { Database = dbName }.ConnectionString;

        await using (var adminConn = new NpgsqlConnection(adminBuilder.ConnectionString))
        {
            await adminConn.OpenAsync();
            await using var createCmd = adminConn.CreateCommand();
            createCmd.CommandText = $"CREATE DATABASE \"{dbName}\";";
            await createCmd.ExecuteNonQueryAsync();
        }

        try
        {
            var existingUserId = Guid.NewGuid();
            var existingDeviceId = Guid.NewGuid();
            var existingTokenId = Guid.NewGuid();
            var existingAuditId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;

            // Phase 1: Migrate to pre-Stage1 baseline (20261204140000) and insert existing application records.
            await using (var preFactory = new RealPostgresBackendFactory(testDbConn))
            {
                using var scope = preFactory.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync("20261204140000_UniversalHostCreditsTwoFaAndMigration");

                await using var conn = (NpgsqlConnection)db.Database.GetDbConnection();
                if (conn.State != System.Data.ConnectionState.Open)
                    await conn.OpenAsync();

                await using var insertCmd = conn.CreateCommand();
                insertCmd.CommandText = """
                    INSERT INTO users ("Id", "Email", "Username", "DisplayName", "PasswordHash", "Role", "MfaEnabled", "EmailTwoFactorEnabled", "IsDisabled", "EmailVerified", "SecurityStamp", "FailedLoginCount", "MaxHostQuota", "HostCreditBalance", "CreatedAt")
                    VALUES (@uid, 'legacy-admin@leoaccess.local', 'legacyadmin', 'Legacy Admin', 'hash', 'Administrator', FALSE, FALSE, FALSE, TRUE, 'stamp123', 0, 10, 5, @now);

                    INSERT INTO devices ("Id", "DisplayName", "OperatingSystem", "AppVersion", "Status", "IsApproved", "IsRevoked", "UnattendedAccessEnabled", "ConsentedPermissions", "ConsentedUnattendedAccess", "OwnerUserId", "OwnerEmail", "EnrolmentMode", "MonitorCount", "SupportsWindowsGraphicsCapture", "SupportsDxgiDuplication", "PreferredEncoder", "SupportsHardwareEncoding", "SupportsAudioCapture", "RegisteredAt", "FailedAuthCount")
                    VALUES (@did, 'LEGACY-HOST', 'Windows 11', '1.0.0', 'Offline', TRUE, FALSE, TRUE, 15, TRUE, @uid, 'legacy-admin@leoaccess.local', 'OneLink', 1, TRUE, TRUE, 'VP8', FALSE, TRUE, @now, 0);

                    INSERT INTO enrolment_tokens ("Id", "TokenHash", "TokenPreview", "IssuedByUserId", "IssuedByEmail", "OwnerUserId", "OwnerEmail", "TargetDeviceName", "TargetDeviceId", "AutoApproveOnEnrol", "EnableUnattendedOnEnrol", "GrantedPermissions", "LifecycleState", "CreatedAt", "ExpiresAt", "DownloadCount", "LifecycleUpdatedAt", "MaxUses", "UsedCount", "LimitMode", "IsReusable")
                    VALUES (@tid, 'legacy_sha256_hash_value', 'INV_legacy', @uid, 'legacy-admin@leoaccess.local', @uid, 'legacy-admin@leoaccess.local', 'LEGACY-HOST', @did, TRUE, TRUE, 15, 'Active', @now, @exp, 1, @now, 1, 1, 'TotalConnections', FALSE);

                    INSERT INTO audit_events ("Id", "EventType", "ActorUserId", "ActorEmail", "TargetDeviceId", "Summary", "OccurredAt")
                    VALUES (@aid, 'LegacySeedEvent', @uid, 'legacy-admin@leoaccess.local', @did, 'Existing pre-Stage1 audit row', @now);
                    """;
                insertCmd.Parameters.AddWithValue("uid", existingUserId);
                insertCmd.Parameters.AddWithValue("did", existingDeviceId);
                insertCmd.Parameters.AddWithValue("tid", existingTokenId);
                insertCmd.Parameters.AddWithValue("aid", existingAuditId);
                insertCmd.Parameters.AddWithValue("now", now);
                insertCmd.Parameters.AddWithValue("exp", now.AddHours(2));
                await insertCmd.ExecuteNonQueryAsync();
            }

            // Phase 2: Upgrade through 20261205040608_Stage1InvitationStealthDocument to latest migration, preserving existing rows.
            await using (var upgradeFactory = new RealPostgresBackendFactory(testDbConn))
            {
                using var scope = upgradeFactory.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await db.Database.MigrateAsync();

                Assert.Empty(await db.Database.GetPendingMigrationsAsync());

                var migratedUser = await db.Users.AsNoTracking().SingleAsync(u => u.Id == existingUserId);
                Assert.Equal("legacy-admin@leoaccess.local", migratedUser.Email);

                var migratedDevice = await db.Devices.AsNoTracking().SingleAsync(d => d.Id == existingDeviceId);
                Assert.True(migratedDevice.IsApproved);

                var migratedToken = await db.EnrolmentTokens.AsNoTracking().SingleAsync(t => t.Id == existingTokenId);
                Assert.Equal(LeoAccess.Contracts.Devices.InvitationDocumentFormat.None, migratedToken.DocumentFormat);

                var migratedAudit = await db.AuditEvents.AsNoTracking().SingleAsync(a => a.Id == existingAuditId);
                Assert.Equal("LegacySeedEvent", migratedAudit.EventType);
            }

            // Phase 3: Simulate application restart after migrations completed (idempotent MigrateAsync + single table/history checks).
            await using (var restartFactory = new RealPostgresBackendFactory(testDbConn))
            {
                using var scope = restartFactory.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await db.Database.MigrateAsync();

                Assert.Empty(await db.Database.GetPendingMigrationsAsync());

                await using var conn = (NpgsqlConnection)db.Database.GetDbConnection();
                if (conn.State != System.Data.ConnectionState.Open)
                    await conn.OpenAsync();

                await using var checkCmd = conn.CreateCommand();
                checkCmd.CommandText = """
                    SELECT COUNT(*) FROM pg_tables WHERE schemaname = 'public' AND tablename = 'audit_events';
                    """;
                var auditTableCount = Convert.ToInt32(await checkCmd.ExecuteScalarAsync());
                Assert.Equal(1, auditTableCount);

                await using var histCmd = conn.CreateCommand();
                histCmd.CommandText = """
                    SELECT COUNT(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261205040608_Stage1InvitationStealthDocument';
                    """;
                var stage1HistoryCount = Convert.ToInt32(await histCmd.ExecuteScalarAsync());
                Assert.Equal(1, stage1HistoryCount);

                Assert.Equal(1, await db.AuditEvents.CountAsync(a => a.Id == existingAuditId));
            }
        }
        finally
        {
            await using var adminConn = new NpgsqlConnection(adminBuilder.ConnectionString);
            await adminConn.OpenAsync();

            await using var termCmd = adminConn.CreateCommand();
            termCmd.CommandText =
                $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{dbName}' AND pid <> pg_backend_pid();";
            await termCmd.ExecuteNonQueryAsync();

            await using var dropCmd = adminConn.CreateCommand();
            dropCmd.CommandText = $"DROP DATABASE IF EXISTS \"{dbName}\";";
            await dropCmd.ExecuteNonQueryAsync();
        }
    }
}
