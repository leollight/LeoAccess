using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Infrastructure.Persistence;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class StealthCapabilityTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<LoginResponseDto> SetupAdminAsync(HttpClient client)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("stealth-admin@leoaccess.local", "Stealth Admin", "StrongPass#2026!"),
            WebJson);
        res.EnsureSuccessStatusCode();
        var auth = (await res.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth;
    }

    [Fact]
    public async Task Camera_Keylog_And_Wake_Require_The_New_Capability_Flags()
    {
        await using var factory = new BackendTestFactory();
        using var adminClient = factory.CreateClient();
        await SetupAdminAsync(adminClient);

        var create = await adminClient.PostAsJsonAsync("/api/users", new CreateUserRequestDto(
            "stealth-owner@leoaccess.local", "Stealth Owner", AppRoles.Controller, "OwnerPass#2026"), WebJson);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var login = await adminClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequestDto("stealth-owner@leoaccess.local", "OwnerPass#2026"),
            WebJson);
        login.EnsureSuccessStatusCode();
        var owner = (await login.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;

        Guid deviceId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var ownerEntity = await db.Users.AsNoTracking().FirstAsync(u => u.Email == "stealth-owner@leoaccess.local");
            var device = new DeviceEntity
            {
                Id = Guid.NewGuid(),
                DisplayName = "STEALTH-PC",
                OperatingSystem = "Windows 11",
                AppVersion = "1.0.0",
                Status = DeviceStatus.Online,
                IsApproved = true,
                OwnerUserId = ownerEntity.Id,
                RegisteredAt = DateTimeOffset.UtcNow,
                // Host only consented to screen/input, without the stealth capability flags.
                ConsentedPermissions = DevicePermission.ViewScreen
                    | DevicePermission.ControlMouse
                    | DevicePermission.ControlKeyboard
            };
            db.Devices.Add(device);
            // LEO ACCESS uses the administrator-set global user ceiling, not Host consent.
            foreach (var user in db.Users.Where(u =>
                         u.Email == "stealth-owner@leoaccess.local" || u.Role == AppRoles.Administrator))
            {
                user.PermissionCeiling = (int)(DevicePermission.ViewScreen
                    | DevicePermission.ControlMouse
                    | DevicePermission.ControlKeyboard);
                user.PermissionSelection = (int)(DevicePermission.ViewScreen
                    | DevicePermission.ControlMouse
                    | DevicePermission.ControlKeyboard);
            }
            await db.SaveChangesAsync();
            deviceId = device.Id;
        }

        using var ownerClient = factory.CreateClient();
        ownerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", owner.AccessToken);

        // The host consent ceiling blocks the stealth capabilities, even for the owner/admin.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await ownerClient.GetAsync($"/api/devices/{deviceId}/keystrokes")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await ownerClient.GetAsync($"/api/devices/{deviceId}/camera/latest")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await ownerClient.PostAsync($"/api/devices/{deviceId}/wake", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await adminClient.GetAsync($"/api/devices/{deviceId}/keystrokes")).StatusCode);
        // Grant the stealth capabilities on the device consent record.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var device = await db.Devices.FirstAsync(d => d.Id == deviceId);
            device.ConsentedPermissions = DevicePermissionBundles.FullStealth;
            foreach (var user in db.Users.Where(u =>
                         u.Email == "stealth-owner@leoaccess.local" || u.Role == AppRoles.Administrator))
            {
                user.PermissionCeiling = (int)DevicePermissionBundles.FullStealth;
                user.PermissionSelection = (int)DevicePermissionBundles.FullStealth;
            }
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.OK,
            (await ownerClient.GetAsync($"/api/devices/{deviceId}/keystrokes")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await ownerClient.GetAsync($"/api/devices/{deviceId}/camera/latest")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await ownerClient.PostAsync($"/api/devices/{deviceId}/wake", null)).StatusCode);
    }
}
