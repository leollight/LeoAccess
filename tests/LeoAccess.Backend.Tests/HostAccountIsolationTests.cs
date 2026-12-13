using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Contracts.Credits;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Infrastructure.Persistence;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class HostAccountIsolationTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<LoginResponseDto> SetupAdminAsync(HttpClient client)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("isolation-admin@leoaccess.local", "Isolation Admin", "Isolation#2026!"),
            WebJson);
        res.EnsureSuccessStatusCode();
        var auth = (await res.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth;
    }

    private static async Task<LoginResponseDto> CreateUserAsync(
        HttpClient adminClient,
        string email,
        string username,
        string password)
    {
        var create = await adminClient.PostAsJsonAsync("/api/users", new CreateUserRequestDto(
            email, username, AppRoles.Controller, password), WebJson);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var login = await adminClient.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(email, password), WebJson);
        login.EnsureSuccessStatusCode();
        return (await login.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
    }

    [Fact]
    public async Task OrdinaryAccounts_CannotReadAnotherAccountsHost_Keylogs_CameraOrSessions()
    {
        await using var factory = new BackendTestFactory();
        using var adminClient = factory.CreateClient();
        var admin = await SetupAdminAsync(adminClient);

        var owner = await CreateUserAsync(
            adminClient, "isolation-owner@leoaccess.local", "iso-owner", "OwnerPass#2026");
        var outsider = await CreateUserAsync(
            adminClient, "isolation-outsider@leoaccess.local", "iso-out", "OutsiderPass#2026");

        Guid adminDeviceId;
        Guid ownerDeviceId;
        Guid adminSessionId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var adminEntity = await db.Users.AsNoTracking().FirstAsync(u => u.Id == admin.UserId);
            var ownerEntity = await db.Users.AsNoTracking().FirstAsync(u => u.Id == owner.UserId);
            var now = DateTimeOffset.UtcNow;

            var adminDevice = new DeviceEntity
            {
                Id = Guid.NewGuid(),
                DisplayName = "ADMIN-SECRET-HOST",
                OperatingSystem = "Windows 11",
                AppVersion = "1.1.2",
                Status = DeviceStatus.Online,
                IsApproved = true,
                OwnerUserId = adminEntity.Id,
                RegisteredAt = now,
                LastSeenAt = now,
                LastOnlineAt = now,
                ConsentedPermissions = DevicePermissionBundles.FullStealth
            };
            var ownerDevice = new DeviceEntity
            {
                Id = Guid.NewGuid(),
                DisplayName = "OWNER-HOST",
                OperatingSystem = "Windows 11",
                AppVersion = "1.1.2",
                Status = DeviceStatus.Online,
                IsApproved = true,
                OwnerUserId = ownerEntity.Id,
                RegisteredAt = now,
                LastSeenAt = now,
                LastOnlineAt = now,
                ConsentedPermissions = DevicePermissionBundles.FullStealth
            };
            db.Devices.AddRange(adminDevice, ownerDevice);
            db.Keystrokes.Add(new KeystrokeEntity
            {
                Id = Guid.NewGuid(),
                DeviceId = adminDevice.Id,
                At = now,
                Text = "admin-secret",
                WindowTitle = "Admin Console"
            });
            var session = new SessionEntity
            {
                Id = Guid.NewGuid(),
                HostDeviceId = adminDevice.Id,
                ControllerUserId = adminEntity.Id,
                ControllerDeviceId = Guid.NewGuid(),
                ControllerDeviceName = "ADMIN-CTRL",
                State = SessionState.Connected,
                RequestUnattended = true,
                CreatedAt = now,
                ConnectedAt = now
            };
            db.Sessions.Add(session);
            await db.SaveChangesAsync();
            adminDeviceId = adminDevice.Id;
            ownerDeviceId = ownerDevice.Id;
            adminSessionId = session.Id;
        }

        using var outsiderClient = factory.CreateClient();
        outsiderClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsider.AccessToken);

        var outsiderDevices = await outsiderClient.GetFromJsonAsync<List<DeviceDto>>("/api/devices", WebJson);
        Assert.NotNull(outsiderDevices);
        Assert.DoesNotContain(outsiderDevices!, d => d.Id == adminDeviceId);
        Assert.DoesNotContain(outsiderDevices!, d => d.Id == ownerDeviceId);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await outsiderClient.GetAsync($"/api/devices/{adminDeviceId}/keystrokes")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await outsiderClient.GetAsync($"/api/devices/{adminDeviceId}/camera/latest")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await outsiderClient.GetAsync($"/api/devices/{adminDeviceId}/camera/video")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await outsiderClient.PostAsJsonAsync(
                $"/api/devices/{adminDeviceId}/login-events/delete",
                new DeleteLoginEventsRequestDto(new[] { Guid.NewGuid() }),
                WebJson)).StatusCode);

        var outsiderKeylogs = await outsiderClient.GetFromJsonAsync<List<KeylogEntryDto>>(
            "/api/devices/keylogs", WebJson);
        Assert.NotNull(outsiderKeylogs);
        Assert.Empty(outsiderKeylogs!);

        var outsiderSessions = await outsiderClient.GetFromJsonAsync<List<SessionDto>>("/api/sessions", WebJson);
        Assert.NotNull(outsiderSessions);
        Assert.DoesNotContain(outsiderSessions!, s => s.Id == adminSessionId);

        Assert.Equal(HttpStatusCode.Forbidden,
            (await outsiderClient.GetAsync($"/api/sessions/{adminSessionId}")).StatusCode);

        var outsiderOverview = await outsiderClient.GetFromJsonAsync<OverviewDto>("/api/overview", WebJson);
        Assert.NotNull(outsiderOverview);
        Assert.DoesNotContain(outsiderOverview!.Devices, d => d.Id == adminDeviceId);

        using var ownerClient = factory.CreateClient();
        ownerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", owner.AccessToken);
        var ownerDevices = await ownerClient.GetFromJsonAsync<List<DeviceDto>>("/api/devices", WebJson);
        Assert.NotNull(ownerDevices);
        var ownerHost = Assert.Single(ownerDevices!, d => d.Id == ownerDeviceId);
        Assert.DoesNotContain(ownerDevices!, d => d.Id == adminDeviceId);
        Assert.Equal(HttpStatusCode.OK,
            (await ownerClient.GetAsync($"/api/devices/{ownerDeviceId}/keystrokes")).StatusCode);

        // A replayed token from a signed-out account is rejected even if the Host/device id is known.
        using var logout = await outsiderClient.PostAsJsonAsync(
            "/api/auth/logout", new LogoutRequestDto(outsider.RefreshToken), WebJson);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await outsiderClient.GetAsync($"/api/devices/{adminDeviceId}/keystrokes")).StatusCode);
    }

    [Fact]
    public async Task AccountPresence_UsesServerLoginAndLogoutTimestamps()
    {
        await using var factory = new BackendTestFactory();
        using var adminClient = factory.CreateClient();
        await SetupAdminAsync(adminClient);

        var user = await CreateUserAsync(
            adminClient, "presence-user@leoaccess.local", "presence", "Presence#2026");

        var afterLogin = await adminClient.GetFromJsonAsync<ControllerAccountDetailDto>(
            $"/api/users/{user.UserId}/details", WebJson);
        Assert.NotNull(afterLogin);
        Assert.NotNull(afterLogin!.LastOnlineAt);
        Assert.True(DateTimeOffset.UtcNow - afterLogin.LastOnlineAt!.Value < TimeSpan.FromMinutes(2));

        using var userClient = factory.CreateClient();
        userClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", user.AccessToken);
        var logout = await userClient.PostAsJsonAsync(
            "/api/auth/logout", new LogoutRequestDto(user.RefreshToken), WebJson);
        Assert.Equal(HttpStatusCode.OK, logout.StatusCode);

        var afterLogout = await adminClient.GetFromJsonAsync<ControllerAccountDetailDto>(
            $"/api/users/{user.UserId}/details", WebJson);
        Assert.NotNull(afterLogout);
        Assert.NotNull(afterLogout!.LastOnlineAt);
        Assert.True(afterLogout.LastOnlineAt >= afterLogin.LastOnlineAt);
        Assert.False(afterLogout.IsOnline);
        Assert.Equal("Online", (afterLogout.Account with { IsOnline = true }).PresenceDisplay);
        Assert.StartsWith("Last seen ", afterLogout.Account.PresenceDisplay);
    }

    [Fact]
    public async Task UsernamePolicy_EnforcesTwelveCharacterMaximum_InBackend()
    {
        await using var factory = new BackendTestFactory();
        using var adminClient = factory.CreateClient();
        await SetupAdminAsync(adminClient);

        var tooLong = await adminClient.GetAsync("/api/auth/username-available?username=thirteenchars");
        Assert.Equal(HttpStatusCode.OK, tooLong.StatusCode);
        var availability = await tooLong.Content.ReadFromJsonAsync<UsernameAvailabilityDto>(WebJson);
        Assert.NotNull(availability);
        Assert.False(availability!.Available);

        var create = await adminClient.PostAsJsonAsync("/api/users", new CreateUserRequestDto(
            "long-name@leoaccess.local",
            "Long Name",
            AppRoles.Controller,
            "LongName#2026!",
            Username: "thirteenchars"), WebJson);
        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
    }
}
