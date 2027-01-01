using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Common;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Contracts.Credits;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Network;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class Stage2G15PlatformAlignmentTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<LoginResponseDto> ProvisionPrimaryAdminAsync(
        HttpClient client,
        string email = "owner-admin@platform.local",
        string password = "OwnerAdminPass#2026!")
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto(email, "Platform Owner", password),
            WebJson);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var auth = (await res.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        Assert.Equal(AppRoles.Administrator, auth.Role);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth;
    }

    [Fact]
    public async Task TwoRolesAndMultipleAdministrators_PromotionDemotionAndKeyBoundaries_Work()
    {
        await using var factory = new BackendTestFactory(turnConfigured: true, authRateLimitPermitCount: 200);
        using var anon = factory.CreateClient();
        using var admin = factory.CreateClient();
        var adminAuth = await ProvisionPrimaryAdminAsync(admin);

        var create = await admin.PostAsJsonAsync("/api/users", new CreateUserRequestDto(
            "promote-me@platform.local", "Promote Me", AppRoles.User, "PromotePass#2026!"), WebJson);
        create.EnsureSuccessStatusCode();
        var created = (await create.Content.ReadFromJsonAsync<UserDto>(WebJson))!;
        Assert.Equal(AppRoles.User, created.Role);

        var login = await anon.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(
            "promote-me@platform.local", "PromotePass#2026!"), WebJson);
        login.EnsureSuccessStatusCode();
        var userAuth = (await login.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;

        // Administrator promotion is explicit, audited, and supported alongside multiple Administrators.
        var promote = await admin.PatchAsJsonAsync($"/api/users/{userAuth.UserId}/role", new UpdateUserRoleDto(AppRoles.Administrator), WebJson);
        Assert.Equal(HttpStatusCode.OK, promote.StatusCode);
        var promoted = (await promote.Content.ReadFromJsonAsync<UserDto>(WebJson))!;
        Assert.Equal(AppRoles.Administrator, promoted.Role);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(2, await db.Users.CountAsync(u => u.Role == AppRoles.Administrator));
            Assert.Contains(await db.AuditEvents.ToListAsync(), a => a.EventType == "AdministratorPrivilegesGranted");
        }

        // The promoted account can sign in as Administrator; the old token is invalidated by the security stamp rotation.
        var promotedLogin = await anon.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(
            "promote-me@platform.local", "PromotePass#2026!", ExpectedRole: AppRoles.Administrator), WebJson);
        promotedLogin.EnsureSuccessStatusCode();
        var promotedSession = (await promotedLogin.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        using var promotedClient = factory.CreateClient();
        promotedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", promotedSession.AccessToken);

        // Only the protected primary Administrator may manage Administrator roles.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await promotedClient.PatchAsJsonAsync($"/api/users/{adminAuth.UserId}/role", new UpdateUserRoleDto(AppRoles.User), WebJson)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await admin.PatchAsJsonAsync($"/api/users/{adminAuth.UserId}/role", new UpdateUserRoleDto(AppRoles.User), WebJson)).StatusCode);

        // A non-primary Administrator cannot suspend the primary Administrator.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await promotedClient.PatchAsJsonAsync($"/api/users/{adminAuth.UserId}/status", new UpdateUserStatusDto(true), WebJson)).StatusCode);
        // The primary Administrator cannot suspend itself.
        Assert.Equal(HttpStatusCode.Conflict,
            (await admin.PatchAsJsonAsync($"/api/users/{adminAuth.UserId}/status", new UpdateUserStatusDto(true), WebJson)).StatusCode);

        var beforeSuspend = (await admin.GetFromJsonAsync<ControllerAccountDetailDto>(
            $"/api/users/{promotedSession.UserId}/details", WebJson))!;
        Assert.Equal(HttpStatusCode.OK,
            (await admin.PatchAsJsonAsync($"/api/users/{promotedSession.UserId}/status", new UpdateUserStatusDto(true), WebJson)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await admin.PatchAsJsonAsync($"/api/users/{promotedSession.UserId}/status", new UpdateUserStatusDto(false), WebJson)).StatusCode);
        var afterRestore = (await admin.GetFromJsonAsync<ControllerAccountDetailDto>(
            $"/api/users/{promotedSession.UserId}/details", WebJson))!;
        Assert.Equal(beforeSuspend.HostCreditBalance, afterRestore.HostCreditBalance);

        var demote = await admin.PatchAsJsonAsync($"/api/users/{promotedSession.UserId}/role", new UpdateUserRoleDto(AppRoles.User), WebJson);
        Assert.Equal(HttpStatusCode.OK, demote.StatusCode);

        // Direct-create/activation-key Administrator escalation remains prohibited.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await admin.PostAsJsonAsync("/api/users", new CreateUserRequestDto("admin2@platform.local", "Admin Two", AppRoles.Administrator, "StrongPass#2026!"), WebJson)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await admin.PostAsJsonAsync("/api/activation-keys", new CreateActivationKeyRequestDto(TargetRole: AppRoles.Administrator), WebJson)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.PatchAsJsonAsync($"/api/users/{userAuth.UserId}/role", new UpdateUserRoleDto("Operator"), WebJson)).StatusCode);

        // Invalid database roles still fail closed.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var user = await db.Users.SingleAsync(u => u.Id == userAuth.UserId);
            user.Role = "Operator";
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    [Trait("Category", "Stage2G15")]
    public async Task ThreeRoleHierarchy_HostConsentCeiling_AndImmediateSessionTerminationOnRestrictionOrSuspension()
    {
        await using var factory = new BackendTestFactory(turnConfigured: true, authRateLimitPermitCount: 200, relayOnly: false);
        using var admin = factory.CreateClient();
        using var anon = factory.CreateClient();
        await ProvisionPrimaryAdminAsync(admin);

        // Create Controller account
        var ctrlUserRes = await admin.PostAsJsonAsync("/api/users",
            new CreateUserRequestDto("controller@pilot.local", "Pilot Controller", AppRoles.Controller, "PilotCtrlPass#2026!"), WebJson);
        Assert.Equal(HttpStatusCode.Created, ctrlUserRes.StatusCode);
        var ctrlUser = (await ctrlUserRes.Content.ReadFromJsonAsync<UserDto>(WebJson))!;

        var ctrlLogin = (await (await anon.PostAsJsonAsync("/api/auth/login",
            new LoginRequestDto("controller@pilot.local", "PilotCtrlPass#2026!", null), WebJson))
            .Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        using var ctrl = factory.CreateClient();
        ctrl.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ctrlLogin.AccessToken);

        // Register & approve Controller workstation
        var ctrlDeviceId = Guid.NewGuid();
        (await ctrl.PostAsJsonAsync("/api/controller-devices/register",
            new RegisterControllerDeviceRequestDto(ctrlDeviceId, "PILOT-CTRL-PC", "Windows 11", "1.0.0-stage2g1.5",
                new DeviceIdentityService().CreateDeviceKeyPair().Fingerprint, "10.0.0.15"), WebJson)).EnsureSuccessStatusCode();
        (await admin.PostAsync($"/api/controller-devices/{ctrlDeviceId}/approve", null)).EnsureSuccessStatusCode();

        // Controller creates a Host invitation with ViewScreen | ControlMouse | ControlKeyboard (NO AudioAccess, NO Unattended)
        var consentedMask = DevicePermission.ViewScreen | DevicePermission.ControlMouse | DevicePermission.ControlKeyboard;
        var invRes = await ctrl.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "FRIEND-PC",
            ExpiresInMinutes: 60,
            AutoApprove: true,
            EnableUnattended: false,
            GrantedPermissions: consentedMask), WebJson);
        Assert.Equal(HttpStatusCode.Created, invRes.StatusCode);
        var inv = (await invRes.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        // Friend's Host consents & enrols directly -> immediately approved for Controller without Admin bottleneck
        var hostIdSvc = new DeviceIdentityService();
        var hostKp = hostIdSvc.CreateDeviceKeyPair();
        var enrolRes = await anon.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "FRIEND-PC", "Windows 11 Home", "1.0.0-stage2g1.5", hostKp.PublicKeyBase64, inv.RawToken,
            new DeviceCapabilitiesDto(1, true, true, "VP8", false, true), "HW-FRIEND-01", "192.168.1.44"), WebJson);
        Assert.Equal(HttpStatusCode.Created, enrolRes.StatusCode);
        var hostDevice = (await enrolRes.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.True(hostDevice.IsApproved);
        Assert.Equal(consentedMask, hostDevice.ConsentedPermissions);
        Assert.False(hostDevice.ConsentedUnattendedAccess);

        // Host authenticates and comes Online
        var ch = (await (await anon.PostAsJsonAsync("/api/devices/challenge", new DeviceChallengeRequestDto(hostDevice.Id), WebJson))
            .Content.ReadFromJsonAsync<DeviceChallengeDto>(WebJson))!;
        var sig = hostIdSvc.SignChallenge(hostKp.ProtectedPrivateKey, Convert.FromBase64String(ch.NonceBase64));
        var hostAuth = (await (await anon.PostAsJsonAsync("/api/devices/authenticate",
            new DeviceChallengeResponseDto(hostDevice.Id, ch.NonceBase64, Convert.ToBase64String(sig)), WebJson))
            .Content.ReadFromJsonAsync<DeviceAuthResponseDto>(WebJson))!;
        using var hostClient = factory.CreateClient();
        hostClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hostAuth.AccessToken);
        (await hostClient.PatchAsJsonAsync($"/api/devices/{hostDevice.Id}/status",
            new UpdateDeviceStatusDto(DeviceStatus.Online, "192.168.1.44"), WebJson)).EnsureSuccessStatusCode();

        // Host appears in Controller's device list
        var ctrlDevices = (await ctrl.GetFromJsonAsync<IReadOnlyList<DeviceDto>>("/api/devices", WebJson))!;
        var visibleHost = Assert.Single(ctrlDevices, d => d.Id == hostDevice.Id);
        Assert.Equal(DeviceStatus.Online, visibleHost.Status);

        // The invitation consent is a hard ceiling. Camera/audio was OFF at invite time,
        // so expanding the Host grant to StandardRemoteControl must be rejected.
        var consentBlocked = await admin.PutAsJsonAsync("/api/permissions", new UpsertPermissionDto(
            ctrlUser.Id, hostDevice.Id, DevicePermissionBundles.StandardRemoteControl, AllowUnattendedAccess: false), WebJson);
        Assert.Equal(HttpStatusCode.Forbidden, consentBlocked.StatusCode);

        var expandPermRes = await admin.PutAsJsonAsync("/api/permissions", new UpsertPermissionDto(
            ctrlUser.Id, hostDevice.Id, DevicePermissionBundles.StandardControl, AllowUnattendedAccess: false), WebJson);
        Assert.Equal(HttpStatusCode.OK, expandPermRes.StatusCode);

        var expandUnattendedRes = await admin.PatchAsJsonAsync($"/api/devices/{hostDevice.Id}/unattended",
            new ToggleUnattendedDto(true), WebJson);
        Assert.Equal(HttpStatusCode.OK, expandUnattendedRes.StatusCode);

        // Controller starts active session -> Admin restricts permissions to ViewScreen only -> active session immediately revoked
        var sess1Res = await ctrl.PostAsJsonAsync("/api/sessions",
            new SessionRequestDto(hostDevice.Id, ctrlDeviceId, "PILOT-CTRL-PC", RequestUnattended: false), WebJson);
        sess1Res.EnsureSuccessStatusCode();
        var sess1 = (await sess1Res.Content.ReadFromJsonAsync<SessionDto>(WebJson))!;
        Assert.Equal(DevicePermissionBundles.StandardControl, sess1.GrantedPermissions);

        var restrictRes = await admin.PutAsJsonAsync("/api/permissions", new UpsertPermissionDto(
            ctrlUser.Id, hostDevice.Id, DevicePermission.ViewScreen, AllowUnattendedAccess: false), WebJson);
        Assert.Equal(HttpStatusCode.OK, restrictRes.StatusCode);

        var sess1AfterRestrict = (await admin.GetFromJsonAsync<SessionDto>($"/api/sessions/{sess1.Id}", WebJson))!;
        Assert.Equal(SessionState.Revoked, sess1AfterRestrict.State);

        // Controller starts second session (now ViewScreen only) -> Admin suspends Controller -> active session immediately revoked
        var sess2Res = await ctrl.PostAsJsonAsync("/api/sessions",
            new SessionRequestDto(hostDevice.Id, ctrlDeviceId, "PILOT-CTRL-PC", RequestUnattended: false), WebJson);
        sess2Res.EnsureSuccessStatusCode();
        var sess2 = (await sess2Res.Content.ReadFromJsonAsync<SessionDto>(WebJson))!;
        Assert.Equal(DevicePermission.ViewScreen, sess2.GrantedPermissions);

        var suspendCtrlRes = await admin.PatchAsJsonAsync($"/api/users/{ctrlUser.Id}/status", new UpdateUserStatusDto(true), WebJson);
        Assert.Equal(HttpStatusCode.OK, suspendCtrlRes.StatusCode);

        var sess2AfterSuspend = (await admin.GetFromJsonAsync<SessionDto>($"/api/sessions/{sess2.Id}", WebJson))!;
        Assert.Equal(SessionState.Revoked, sess2AfterSuspend.State);

        // Suspended Controller cannot sign in (403 account_disabled) or use existing JWT to create sessions (401)
        Assert.Equal(HttpStatusCode.Forbidden,
            (await anon.PostAsJsonAsync("/api/auth/login", new LoginRequestDto("controller@pilot.local", "PilotCtrlPass#2026!", null), WebJson)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await ctrl.PostAsJsonAsync("/api/sessions", new SessionRequestDto(hostDevice.Id, ctrlDeviceId, "PILOT-CTRL-PC", RequestUnattended: false), WebJson)).StatusCode);
    }

    [Fact]
    [Trait("Category", "Stage2G15")]
    public async Task ControllerIpPrivacy_ZeroIpOrRelayLeakAcrossAllControllerEndpoints_WhileAdminRetainsFullAuditedVisibility()
    {
        await using var factory = new BackendTestFactory(turnConfigured: true, authRateLimitPermitCount: 200, relayOnly: false);
        using var admin = factory.CreateClient();
        using var anon = factory.CreateClient();
        await ProvisionPrimaryAdminAsync(admin, "privacy-admin@pilot.local");

        var ctrlUser = (await (await admin.PostAsJsonAsync("/api/users",
            new CreateUserRequestDto("privacy-ctrl@pilot.local", "Privacy Controller", AppRoles.Controller, "PrivCtrlPass#2026!"), WebJson))
            .Content.ReadFromJsonAsync<UserDto>(WebJson))!;
        var ctrlLogin = (await (await anon.PostAsJsonAsync("/api/auth/login",
            new LoginRequestDto("privacy-ctrl@pilot.local", "PrivCtrlPass#2026!", null), WebJson))
            .Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        using var ctrl = factory.CreateClient();
        ctrl.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ctrlLogin.AccessToken);

        var ctrlDevId = Guid.NewGuid();
        (await ctrl.PostAsJsonAsync("/api/controller-devices/register",
            new RegisterControllerDeviceRequestDto(ctrlDevId, "PRIV-CTRL", "Windows 11", "1.0.0-stage2g1.5",
                new DeviceIdentityService().CreateDeviceKeyPair().Fingerprint, "10.99.4.22"), WebJson)).EnsureSuccessStatusCode();
        (await admin.PostAsync($"/api/controller-devices/{ctrlDevId}/approve", null)).EnsureSuccessStatusCode();

        // Enrol a Host owned by Controller with private IP 192.168.88.14
        var inv = (await (await ctrl.PostAsJsonAsync("/api/invitations",
            new CreateInvitationRequestDto("PRIV-HOST", ExpiresInMinutes: 60, AutoApprove: true, EnableUnattended: true), WebJson))
            .Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;
        var idSvc = new DeviceIdentityService();
        var kp = idSvc.CreateDeviceKeyPair();
        var host = (await (await anon.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "PRIV-HOST", "Windows 11", "1.0.0-stage2g1.5", kp.PublicKeyBase64, inv.RawToken,
            new DeviceCapabilitiesDto(1, true, true, "VP8", false, true), "HW-PRIV-1", "192.168.88.14"), WebJson))
            .Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;

        // Seed public IPv4 + IPv6 + proxy + TURN observations and an audit event mentioning IPs
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var devEntity = await db.Devices.SingleAsync(d => d.Id == host.Id);
            devEntity.LastObservedPublicIp = "203.0.113.42";
            devEntity.LastReportedPrivateIp = "192.168.88.14";
            devEntity.Status = DeviceStatus.Online;

            var ctrlEntity = await db.ControllerDevices.SingleAsync(c => c.Id == ctrlDevId);
            ctrlEntity.LastObservedPublicIp = "2001:db8::42";
            ctrlEntity.LastReportedPrivateIp = "10.99.4.22";

            db.NetworkObservations.Add(new NetworkObservationEntity
            {
                Id = Guid.NewGuid(),
                EntityKind = NetworkObservationKind.Host,
                DeviceId = host.Id,
                DeviceName = host.DisplayName,
                UserId = ctrlUser.Id,
                ObservedPublicIp = "203.0.113.42",
                ReportedPrivateIp = "192.168.88.14",
                TurnRelayAddress = "turn.test.local:3478",
                IntermediaryProxyAddress = "198.51.100.5",
                ConnectionMode = NetworkConnectionMode.TurnRelay,
                IsCurrent = true,
                FirstObservedAt = DateTimeOffset.UtcNow,
                LastObservedAt = DateTimeOffset.UtcNow
            });

            db.AuditEvents.Add(new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "DiagnosticNetworkEvent",
                ActorUserId = ctrlUser.Id,
                ActorEmail = ctrlLogin.Email,
                TargetDeviceId = host.Id,
                Summary = "Host connected from 203.0.113.42 (private 192.168.88.14, ipv6 2001:db8::42) via turn.test.local:3478.",
                OccurredAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // Prompt 6: Authorized Controller may see their own Host's ObservedPublicIp (203.0.113.42),
        // while private LAN IPs, other Controllers' IPs, proxy headers, and internal TURN endpoints remain strictly Admin-only.
        string[] alwaysForbiddenSecrets = ["192.168.88.14", "10.99.4.22", "2001:db8::42", "198.51.100.5", "turn.test.local"];
        string[] controllerReadPaths =
        [
            "/api/devices",
            "/api/overview",
            "/api/network/controller/self",
            $"/api/network/controller/hosts/{host.Id}",
            "/api/config/runtime"
        ];

        foreach (var path in controllerReadPaths)
        {
            var resp = await ctrl.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var raw = await resp.Content.ReadAsStringAsync();
            foreach (var secret in alwaysForbiddenSecrets)
            {
                Assert.DoesNotContain(secret, raw, StringComparison.OrdinalIgnoreCase);
            }

            if (path is "/api/devices" or "/api/overview" || path.StartsWith("/api/network/controller/hosts/", StringComparison.Ordinal))
            {
                Assert.Contains("203.0.113.42", raw, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                Assert.DoesNotContain("203.0.113.42", raw, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Controller denied on all Admin network endpoints
        Assert.Equal(HttpStatusCode.Forbidden, (await ctrl.GetAsync("/api/network/admin/devices")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ctrl.GetAsync("/api/network/admin/history")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await ctrl.PostAsJsonAsync("/api/network/admin/retention/purge", new NetworkRetentionPurgeRequestDto(7), WebJson)).StatusCode);

        // Administrator retains full distinct IP, TURN relay, proxy, and audit visibility
        var adminDevices = (await admin.GetFromJsonAsync<IReadOnlyList<AdminNetworkDeviceSummaryDto>>("/api/network/admin/devices", WebJson))!;
        var adminHost = Assert.Single(adminDevices, d => d.DeviceId == host.Id && d.EntityKind == NetworkObservationKind.Host);
        Assert.Equal("203.0.113.42", adminHost.Current.ObservedPublicIp);
        Assert.Equal("192.168.88.14", adminHost.Current.ReportedPrivateIp);
        Assert.Equal("turn.test.local:3478", adminHost.Current.TurnRelayAddress);
        Assert.Equal("198.51.100.5", adminHost.Current.IntermediaryProxyAddress);

        var adminCtrlRow = Assert.Single(adminDevices, d => d.DeviceId == ctrlDevId && d.EntityKind == NetworkObservationKind.Controller);
        Assert.Equal("2001:db8::42", adminCtrlRow.Current.ObservedPublicIp);
        Assert.Equal("10.99.4.22", adminCtrlRow.Current.ReportedPrivateIp);
    }

    [Fact]
    [Trait("Category", "Stage2G15")]
    public async Task AdaptiveConnectivity_DirectStunAndTurnFallback_DefaultToAllPolicy_AndSupportRelayOnlyOverride()
    {
        await using var factory = new BackendTestFactory(turnConfigured: true, authRateLimitPermitCount: 200, relayOnly: false);
        using var admin = factory.CreateClient();
        using var anon = factory.CreateClient();
        await ProvisionPrimaryAdminAsync(admin, "adaptive-admin@pilot.local");

        // 1. Health reports adaptive mode ("all") by default
        var health = await anon.GetFromJsonAsync<JsonElement>("/api/health", WebJson);
        Assert.True(health.GetProperty("ready").GetBoolean());
        Assert.True(health.GetProperty("turnConfigured").GetBoolean());
        Assert.False(health.GetProperty("relayOnly").GetBoolean());
        Assert.Equal("all", health.GetProperty("iceTransportPolicy").GetString());

        // Enrol an online Host
        var inv = (await (await admin.PostAsJsonAsync("/api/invitations",
            new CreateInvitationRequestDto("ADAPTIVE-HOST", ExpiresInMinutes: 60, AutoApprove: true, EnableUnattended: true), WebJson))
            .Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;
        var idSvc = new DeviceIdentityService();
        var kp = idSvc.CreateDeviceKeyPair();
        var host = (await (await anon.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "ADAPTIVE-HOST", "Windows 11", "1.0.0-stage2g1.5", kp.PublicKeyBase64, inv.RawToken,
            new DeviceCapabilitiesDto(1, true, true, "VP8", false, true), "HW-ADAPT-1", "192.168.10.10"), WebJson))
            .Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        (await admin.PatchAsJsonAsync($"/api/devices/{host.Id}/status", new UpdateDeviceStatusDto(DeviceStatus.Online), WebJson)).EnsureSuccessStatusCode();

        // 2. Session 1: Adaptive Direct WebRTC (STUN + TURN offered; direct srflx pair accepted)
        var sess1 = (await (await admin.PostAsJsonAsync("/api/sessions",
            new SessionRequestDto(host.Id, null, "ADMIN-CTRL", RequestUnattended: true), WebJson))
            .Content.ReadFromJsonAsync<SessionDto>(WebJson))!;
        Assert.False(sess1.RelayOnlyEnforced);

        var iceCfg = (await (await admin.PostAsync($"/api/sessions/{sess1.Id}/ice-config", null))
            .Content.ReadFromJsonAsync<IceServerConfigDto>(WebJson))!;
        Assert.Equal("all", iceCfg.IceTransportPolicy);
        Assert.NotEmpty(iceCfg.StunUrls);
        Assert.NotEmpty(iceCfg.TurnUrls);
        Assert.False(string.IsNullOrWhiteSpace(iceCfg.TurnUsername));
        Assert.False(string.IsNullOrWhiteSpace(iceCfg.TurnCredential));

        (await admin.PostAsJsonAsync($"/api/sessions/{sess1.Id}/transition",
            new TransitionSessionRequestDto(SessionState.RelayConnecting, null, "ICE gathering"), WebJson)).EnsureSuccessStatusCode();
        var directConn = await admin.PostAsJsonAsync($"/api/sessions/{sess1.Id}/transition",
            new TransitionSessionRequestDto(
                SessionState.Connected,
                new SelectedCandidatePairDto(sess1.Id, "srflx", "srflx", "udp", string.Empty, "succeeded"),
                "Direct WebRTC established via STUN"), WebJson);
        Assert.Equal(HttpStatusCode.OK, directConn.StatusCode);

        // Terminate session 1 cleanly before testing TURN relay fallback (Connected -> Disconnected -> Completed)
        (await admin.PostAsJsonAsync($"/api/sessions/{sess1.Id}/transition",
            new TransitionSessionRequestDto(SessionState.Disconnected, null, "Disconnecting direct test"), WebJson)).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync($"/api/sessions/{sess1.Id}/transition",
            new TransitionSessionRequestDto(SessionState.Completed, null, "Completed direct test"), WebJson)).EnsureSuccessStatusCode();

        // 3. Session 2: TURN relay fallback under adaptive policy
        var sess2 = (await (await admin.PostAsJsonAsync("/api/sessions",
            new SessionRequestDto(host.Id, null, "ADMIN-CTRL", RequestUnattended: true), WebJson))
            .Content.ReadFromJsonAsync<SessionDto>(WebJson))!;
        (await admin.PostAsJsonAsync($"/api/sessions/{sess2.Id}/transition",
            new TransitionSessionRequestDto(SessionState.RelayConnecting, null, "Falling back to TURN"), WebJson)).EnsureSuccessStatusCode();
        var turnConn = await admin.PostAsJsonAsync($"/api/sessions/{sess2.Id}/transition",
            new TransitionSessionRequestDto(
                SessionState.Connected,
                new SelectedCandidatePairDto(sess2.Id, "relay", "relay", "tls", "turn.test.local:5349", "succeeded"),
                "Automatic TURN TLS fallback succeeded"), WebJson);
        Assert.Equal(HttpStatusCode.OK, turnConn.StatusCode);
        (await admin.PostAsJsonAsync($"/api/sessions/{sess2.Id}/transition",
            new TransitionSessionRequestDto(SessionState.Disconnected, null, "Disconnecting TURN test"), WebJson)).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync($"/api/sessions/{sess2.Id}/transition",
            new TransitionSessionRequestDto(SessionState.Completed, null, "Completed TURN test"), WebJson)).EnsureSuccessStatusCode();

        // 4. Administrator switches RelayOnly = true via /api/config/relay -> new sessions enforce relay-only
        var toggleRelayRes = await admin.PutAsJsonAsync("/api/config/relay", new UpdateRelaySettingsDto(
            Environment: "Development",
            BackendBaseUrl: "https://rdp.pilot.example",
            TurnHost: "turn.test.local",
            TurnPort: 3478,
            TurnTransport: "udp",
            TurnRealm: "turn.test.local",
            LoadProfileDefaults: false,
            RelayOnly: true,
            StunUrls: ["stun:turn.test.local:3478"]), WebJson);
        Assert.Equal(HttpStatusCode.OK, toggleRelayRes.StatusCode);

        var sess3 = (await (await admin.PostAsJsonAsync("/api/sessions",
            new SessionRequestDto(host.Id, null, "ADMIN-CTRL", RequestUnattended: true), WebJson))
            .Content.ReadFromJsonAsync<SessionDto>(WebJson))!;
        Assert.True(sess3.RelayOnlyEnforced);
        var iceCfgRelay = (await (await admin.PostAsync($"/api/sessions/{sess3.Id}/ice-config", null))
            .Content.ReadFromJsonAsync<IceServerConfigDto>(WebJson))!;
        Assert.Equal("relay", iceCfgRelay.IceTransportPolicy);
    }
}
