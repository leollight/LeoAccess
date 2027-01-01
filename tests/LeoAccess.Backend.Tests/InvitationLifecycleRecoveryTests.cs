using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Infrastructure.Persistence;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class InvitationLifecycleRecoveryTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static (ECDsa Key, string PublicKeyBase64) CreateKeyPair()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
    }

    private static async Task<DeviceAuthResponseDto> AuthenticateDeviceAsync(HttpClient client, Guid deviceId, ECDsa key)
    {
        var chRes = await client.PostAsJsonAsync("/api/devices/challenge", new DeviceChallengeRequestDto(deviceId), WebJson);
        chRes.EnsureSuccessStatusCode();
        var ch = (await chRes.Content.ReadFromJsonAsync<DeviceChallengeDto>(WebJson))!;
        var sig = key.SignData(Convert.FromBase64String(ch.NonceBase64), HashAlgorithmName.SHA256);
        var authRes = await client.PostAsJsonAsync(
            "/api/devices/authenticate",
            new DeviceChallengeResponseDto(deviceId, ch.NonceBase64, Convert.ToBase64String(sig)),
            WebJson);
        authRes.EnsureSuccessStatusCode();
        return (await authRes.Content.ReadFromJsonAsync<DeviceAuthResponseDto>(WebJson))!;
    }

    [Fact]
    public async Task InvitationLifecycle_ProgressHeartbeats_StallDetection_Reconciliation_AndNonAdminSignalR_WorkEndToEnd()
    {
        await using var factory = new BackendTestFactory(turnConfigured: false);
        await RunLifecycleScenarioAsync(
            factory.Services,
            () => factory.CreateClient(),
            () => factory.Server.CreateHandler(),
            new Uri(factory.Server.BaseAddress, "/hubs/signalling"));
    }

    [PostgresFact]
    public async Task RealPostgres_InvitationLifecycle_Progress_Reconciliation_Cancellation_AndStallRecovery_WorkEndToEnd()
    {
        var adminBaseConn = Environment.GetEnvironmentVariable("REMOTEDESKTOP_TEST_PG")!;
        var dbName = $"rdp_invlife_{Guid.NewGuid():N}"[..28];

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
            await using var factory = new RealPostgresBackendFactory(testDbConn);
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await db.Database.MigrateAsync();
            }

            await RunLifecycleScenarioAsync(
                factory.Services,
                () => factory.CreateClient(),
                () => factory.Server.CreateHandler(),
                new Uri(factory.Server.BaseAddress, "/hubs/signalling"));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var adminConn = new NpgsqlConnection(adminBuilder.ConnectionString);
            await adminConn.OpenAsync();
            await using (var termCmd = adminConn.CreateCommand())
            {
                termCmd.CommandText = $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{dbName}' AND pid <> pg_backend_pid();";
                await termCmd.ExecuteNonQueryAsync();
            }
            await using (var dropCmd = adminConn.CreateCommand())
            {
                dropCmd.CommandText = $"DROP DATABASE IF EXISTS \"{dbName}\";";
                await dropCmd.ExecuteNonQueryAsync();
            }
        }
    }

    private static async Task RunLifecycleScenarioAsync(
        IServiceProvider services,
        Func<HttpClient> createClient,
        Func<HttpMessageHandler> createHubHandler,
        Uri hubUri)
    {
        using var adminClient = createClient();
        using var ownerClient = createClient();
        using var anonClient = createClient();

        // 1. Setup primary administrator and a non-admin controller user who owns invitations.
        var setupRes = await adminClient.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("admin-inv@leoaccess.local", "Lifecycle Admin", "StrongPass#2026!"),
            WebJson);
        setupRes.EnsureSuccessStatusCode();
        var adminAuth = (await setupRes.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);

        var createUserRes = await adminClient.PostAsJsonAsync(
            "/api/users",
            new CreateUserRequestDto("controller-inv@leoaccess.local", "Controller Owner", AppRoles.Controller, "ControllerPass#2026!"),
            WebJson);
        createUserRes.EnsureSuccessStatusCode();
        var ownerUser = (await createUserRes.Content.ReadFromJsonAsync<UserDto>(WebJson))!;

        var ownerLoginRes = await ownerClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequestDto("controller-inv@leoaccess.local", "ControllerPass#2026!"),
            WebJson);
        ownerLoginRes.EnsureSuccessStatusCode();
        var ownerAuth = (await ownerLoginRes.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        ownerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ownerAuth.AccessToken);

        // Connect non-admin owner to SignalR hub to prove non-admin owners receive InvitationUpdated in real time.
        var ownerUpdates = new List<InvitationSummaryDto>();
        var ownerUpdateSignal = new SemaphoreSlim(0);
        await using var ownerHub = new HubConnectionBuilder()
            .WithUrl(hubUri, options =>
            {
                options.AccessTokenProvider = () => Task.FromResult<string?>(ownerAuth.AccessToken);
                options.HttpMessageHandlerFactory = _ => createHubHandler();
            })
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .Build();
        ownerHub.On<InvitationSummaryDto>("InvitationUpdated", inv =>
        {
            lock (ownerUpdates) ownerUpdates.Add(inv);
            ownerUpdateSignal.Release();
        });
        await ownerHub.StartAsync();

        // 2. Non-admin creates Invitation 1 -> starts installation -> sends progress heartbeat -> stalls -> recovers -> enrols -> connects -> Active!
        var inv1Res = await ownerClient.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "LIFE-HOST-01",
            ExpiresInMinutes: 60,
            AutoApprove: true,
            EnableUnattended: true,
            GrantedPermissions: DevicePermissionBundles.FullStealth,
            LinkName: "Lifecycle Doc 1"), WebJson);
        inv1Res.EnsureSuccessStatusCode();
        var inv1 = (await inv1Res.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        // Report initial InstallationStarted + progress heartbeat (must be idempotent, not 409 Conflict!)
        var startRes = await anonClient.PostAsJsonAsync(
            "/api/invitations/lifecycle",
            new InvitationLifecycleReportDto(inv1.RawToken, InvitationLifecycleState.InstallationStarted, "Installing Host Agent files"),
            WebJson);
        Assert.Equal(HttpStatusCode.OK, startRes.StatusCode);

        var heartbeatRes = await anonClient.PostAsJsonAsync(
            "/api/invitations/lifecycle",
            new InvitationLifecycleReportDto(inv1.RawToken, InvitationLifecycleState.InstallationStarted, "Registering Host device with server"),
            WebJson);
        Assert.Equal(HttpStatusCode.OK, heartbeatRes.StatusCode);
        var heartbeatSummary = (await heartbeatRes.Content.ReadFromJsonAsync<InvitationSummaryDto>(WebJson))!;
        Assert.Equal(InvitationLifecycleState.InstallationStarted, heartbeatSummary.LifecycleState);
        Assert.Contains("Registering Host device", heartbeatSummary.LastLifecycleError);
        Assert.NotNull(heartbeatSummary.LifecycleUpdatedAt);

        // Verify non-admin owner received real-time InvitationUpdated broadcasts!
        Assert.True(await ownerUpdateSignal.WaitAsync(TimeSpan.FromSeconds(5)), "Non-admin owner must receive real-time InvitationUpdated broadcasts.");

        // Simulate communication loss past the configured 30-minute stall timeout via
        // StaleSessionCleanupService (the default is Invitations:InstallationStallTimeoutSeconds=1800).
        var cleanup = services.GetRequiredService<IStaleSessionCleanupService>();
        await cleanup.RunSweepAsync(nowOverride: DateTimeOffset.UtcNow.AddMinutes(31));

        var stalledList = await ownerClient.GetFromJsonAsync<List<InvitationSummaryDto>>("/api/invitations", WebJson);
        var stalledInv1 = Assert.Single(stalledList!, x => x.Id == inv1.Invitation.Id);
        Assert.Equal(InvitationLifecycleState.InstallationStarted, stalledInv1.LifecycleState);
        Assert.StartsWith(InvitationLifecycleTransitions.ConnectionLostReasonPrefix, stalledInv1.LastLifecycleError, StringComparison.OrdinalIgnoreCase);

        // Communication resumes: Host sends a progress update -> clears stale "Connection lost:" notice!
        var resumedRes = await anonClient.PostAsJsonAsync(
            "/api/invitations/lifecycle",
            new InvitationLifecycleReportDto(inv1.RawToken, InvitationLifecycleState.InstallationStarted, "Retrying Host registration"),
            WebJson);
        resumedRes.EnsureSuccessStatusCode();
        var resumedSummary = (await resumedRes.Content.ReadFromJsonAsync<InvitationSummaryDto>(WebJson))!;
        Assert.StartsWith(InvitationLifecycleTransitions.ProgressReasonPrefix, resumedSummary.LastLifecycleError, StringComparison.OrdinalIgnoreCase);

        // Host completes enrolment -> clears LastLifecycleError and transitions out of InstallationStarted!
        var (key1, pub1) = CreateKeyPair();
        using var k1 = key1;
        var caps = new DeviceCapabilitiesDto(1, true, true, "VP8", false, true);
        var enrol1Res = await anonClient.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "LIFE-HOST-01",
            "Windows 11",
            "1.1.8",
            pub1,
            inv1.RawToken,
            caps,
            MachineHardwareId: "hw-invlife-01"), WebJson);
        Assert.Equal(HttpStatusCode.Created, enrol1Res.StatusCode);
        var dev1 = (await enrol1Res.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;

        var afterEnrolList = await ownerClient.GetFromJsonAsync<List<InvitationSummaryDto>>("/api/invitations", WebJson);
        var inv1AfterEnrol = Assert.Single(afterEnrolList!, x => x.Id == inv1.Invitation.Id);
        Assert.NotEqual(InvitationLifecycleState.InstallationStarted, inv1AfterEnrol.LifecycleState);
        Assert.Equal(dev1.Id, inv1AfterEnrol.EnrolledDeviceId);
        Assert.Null(inv1AfterEnrol.LastLifecycleError);

        // Host authenticates and connects over SignalR -> SignallingHub.OnConnectedAsync transitions invitation to Active!
        var dev1Auth = await AuthenticateDeviceAsync(anonClient, dev1.Id, k1);
        await using var hostHub = new HubConnectionBuilder()
            .WithUrl(hubUri, options =>
            {
                options.AccessTokenProvider = () => Task.FromResult<string?>(dev1Auth.AccessToken);
                options.HttpMessageHandlerFactory = _ => createHubHandler();
            })
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .Build();
        await hostHub.StartAsync();

        var afterConnectList = await ownerClient.GetFromJsonAsync<List<InvitationSummaryDto>>("/api/invitations", WebJson);
        var inv1Active = Assert.Single(afterConnectList!, x => x.Id == inv1.Invitation.Id);
        Assert.Equal(InvitationLifecycleState.Active, inv1Active.LifecycleState);
        Assert.Equal(DeviceStatus.Online, inv1Active.EnrolledDeviceStatus);

        // Verify an already-enrolled Active invitation is NOT overwritten as Expired after ExpiresAt passes!
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var tokenRow = await db.EnrolmentTokens.AsNoTracking().SingleAsync(t => t.Id == inv1.Invitation.Id);
            var devRow = await db.Devices.AsNoTracking().SingleAsync(d => d.Id == dev1.Id);
            var futureDto = EntityMappers.ToInvitationSummaryDto(tokenRow, devRow, tokenRow.ExpiresAt.AddHours(2));
            Assert.Equal(InvitationLifecycleState.Active, futureDto.LifecycleState);
        }

        // 3. Invitation 2: Recipient starts installation then cancels -> confirmed Failed (distinguished from connection loss) and preserved in DB.
        var inv2Res = await ownerClient.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "LIFE-HOST-CANCEL",
            ExpiresInMinutes: 60,
            AutoApprove: true,
            EnableUnattended: true,
            GrantedPermissions: DevicePermissionBundles.FullStealth,
            LinkName: "Cancelled Invite"), WebJson);
        inv2Res.EnsureSuccessStatusCode();
        var inv2 = (await inv2Res.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var inv2Start = await anonClient.PostAsJsonAsync(
            "/api/invitations/lifecycle",
            new InvitationLifecycleReportDto(inv2.RawToken, InvitationLifecycleState.InstallationStarted, "Running silent Host installation"),
            WebJson);
        inv2Start.EnsureSuccessStatusCode();

        var inv2Cancel = await anonClient.PostAsJsonAsync(
            "/api/invitations/lifecycle",
            new InvitationLifecycleReportDto(inv2.RawToken, InvitationLifecycleState.Failed, "Installation cancelled by user at UAC prompt."),
            WebJson);
        inv2Cancel.EnsureSuccessStatusCode();
        var inv2Summary = (await inv2Cancel.Content.ReadFromJsonAsync<InvitationSummaryDto>(WebJson))!;
        Assert.Equal(InvitationLifecycleState.Failed, inv2Summary.LifecycleState);
        Assert.Contains("cancelled", inv2Summary.LastLifecycleError, StringComparison.OrdinalIgnoreCase);

        // 4. Invitation 3: AutoApprove repeat invitation on the already-enrolled device -> Approved!
        var inv3Res = await ownerClient.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "LIFE-HOST-01",
            ExpiresInMinutes: 60,
            AutoApprove: true,
            EnableUnattended: true,
            GrantedPermissions: DevicePermissionBundles.FullStealth,
            LinkName: "Repeat Invite"), WebJson);
        inv3Res.EnsureSuccessStatusCode();
        var inv3 = (await inv3Res.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var inv3Start = await anonClient.PostAsJsonAsync(
            "/api/invitations/lifecycle",
            new InvitationLifecycleReportDto(inv3.RawToken, InvitationLifecycleState.InstallationStarted, "Submitting repeat invitation request"),
            WebJson);
        inv3Start.EnsureSuccessStatusCode();

        var (key2, pub2) = CreateKeyPair();
        using var k2 = key2;
        var enrol3Res = await anonClient.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "LIFE-HOST-01",
            "Windows 11",
            "1.1.8",
            pub2,
            inv3.RawToken,
            caps,
            MachineHardwareId: "hw-invlife-01",
            ExistingDeviceId: dev1.Id), WebJson);
        Assert.Equal(HttpStatusCode.Created, enrol3Res.StatusCode);

        var finalList = await ownerClient.GetFromJsonAsync<List<InvitationSummaryDto>>("/api/invitations", WebJson);
        var inv3After = Assert.Single(finalList!, x => x.Id == inv3.Invitation.Id);
        // Immediate adoption may already mark the Host Active when its device is online.
        Assert.True(inv3After.LifecycleState is InvitationLifecycleState.Approved or InvitationLifecycleState.Active,
            $"Expected Approved or Active, got {inv3After.LifecycleState}.");
        Assert.Null(inv3After.LastLifecycleError);

        // Ensure zero invitations were deleted during reconciliation/sweeps.
        Assert.Contains(finalList!, x => x.Id == inv1.Invitation.Id);
        Assert.Contains(finalList!, x => x.Id == inv2.Invitation.Id);
        Assert.Contains(finalList!, x => x.Id == inv3.Invitation.Id);
        Assert.Equal(ownerUser.Id, inv1Active.OwnerUserId);
    }
}
