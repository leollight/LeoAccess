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

public sealed class WakeOnLanEndpointTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<LoginResponseDto> SetupAdminAsync(HttpClient client)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("wol-admin@leoaccess.local", "WOL Admin", "StrongPass#2026!"),
            WebJson);
        res.EnsureSuccessStatusCode();
        var auth = (await res.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth;
    }

    [Fact]
    public async Task Wake_RequiresMacAndOwnerOrAdmin()
    {
        await using var factory = new BackendTestFactory();
        using var adminClient = factory.CreateClient();
        await SetupAdminAsync(adminClient);

        // Create two controllers so ownership can be tested.
        foreach (var (email, password) in new[]
                 {
                     ("wol-owner@leoaccess.local", "OwnerPass#2026"),
                     ("wol-outsider@leoaccess.local", "OutsiderPass#2026")
                 })
        {
            var created = await adminClient.PostAsJsonAsync("/api/users", new CreateUserRequestDto(
                email, "WOL Controller", AppRoles.Controller, password), WebJson);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var owner = await db.Users.AsNoTracking().FirstAsync(u => u.Email == "wol-owner@leoaccess.local");

        var device = new DeviceEntity
        {
            Id = Guid.NewGuid(),
            DisplayName = "WOL-PC",
            OperatingSystem = "Windows 11",
            AppVersion = "1.0.0",
            Status = DeviceStatus.Offline,
            IsApproved = true,
            OwnerUserId = owner.Id,
            RegisteredAt = DateTimeOffset.UtcNow,
            LastReportedPrivateIp = "192.168.1.50"
        };
        db.Devices.Add(device);
        await db.SaveChangesAsync();

        async Task<HttpResponseMessage> WakeAsync(string email, string password)
        {
            using var loginClient = factory.CreateClient();
            var login = await loginClient.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(email, password), WebJson);
            login.EnsureSuccessStatusCode();
            var auth = (await login.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
            return await client.PostAsync($"/api/devices/{device.Id}/wake", null);
        }

        // No MAC yet -> 409 Conflict for the owner.
        var noMac = await WakeAsync("wol-owner@leoaccess.local", "OwnerPass#2026");
        Assert.Equal(HttpStatusCode.Conflict, noMac.StatusCode);

        // Ordinary user without ownership or an explicit grant is denied before any Host I/O.
        var outsider = await WakeAsync("wol-outsider@leoaccess.local", "OutsiderPass#2026");
        Assert.Equal(HttpStatusCode.Forbidden, outsider.StatusCode);

        // With a MAC the owner's request is accepted (200) or fails gracefully if the
        // test host blocks broadcast UDP (503) - never an auth/validation error.
        using (var scope2 = factory.Services.CreateScope())
        {
            var db2 = scope2.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var tracked = await db2.Devices.FirstAsync(d => d.Id == device.Id);
            tracked.MacAddress = "AA-BB-CC-DD-EE-FF";
            await db2.SaveChangesAsync();
        }

        var withMac = await WakeAsync("wol-owner@leoaccess.local", "OwnerPass#2026");
        Assert.True(
            withMac.StatusCode == HttpStatusCode.OK || withMac.StatusCode == HttpStatusCode.ServiceUnavailable,
            $"Unexpected wake status {(int)withMac.StatusCode}");
    }

    [Fact]
    public async Task Wake_DispatchesToOnlineRelayOnTheSamePublicIp()
    {
        await using var factory = new BackendTestFactory();
        using var adminClient = factory.CreateClient();
        await SetupAdminAsync(adminClient);

        var targetId = Guid.NewGuid();
        var relayId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Devices.AddRange(
                new DeviceEntity
                {
                    Id = targetId,
                    DisplayName = "SLEEPING-PC",
                    OperatingSystem = "Windows 11",
                    AppVersion = "1.3.32",
                    Status = DeviceStatus.Sleeping,
                    IsApproved = true,
                    RegisteredAt = DateTimeOffset.UtcNow,
                    LastObservedPublicIp = "198.51.100.10",
                    LastReportedPrivateIp = "192.168.10.20",
                    MacAddress = "AA-BB-CC-DD-EE-FF"
                },
                new DeviceEntity
                {
                    Id = relayId,
                    DisplayName = "LAN-RELAY-PC",
                    OperatingSystem = "Windows 11",
                    AppVersion = "1.3.32",
                    Status = DeviceStatus.Online,
                    IsApproved = true,
                    RegisteredAt = DateTimeOffset.UtcNow,
                    LastObservedPublicIp = "198.51.100.10",
                    LastReportedPrivateIp = "192.168.10.21"
                });
            await db.SaveChangesAsync();
        }

        var response = await adminClient.PostAsync($"/api/devices/{targetId}/wake", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(1, json.RootElement.GetProperty("relayCount").GetInt32());
        Assert.Contains(
            json.RootElement.GetProperty("relays").EnumerateArray(),
            relay => relay.GetProperty("id").GetGuid() == relayId);
    }

    [Fact]
    public async Task Wake_DoesNotUseRelayFromADifferentPublicIp()
    {
        await using var factory = new BackendTestFactory();
        using var adminClient = factory.CreateClient();
        await SetupAdminAsync(adminClient);

        var targetId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Devices.AddRange(
                new DeviceEntity
                {
                    Id = targetId,
                    DisplayName = "OTHER-NETWORK-PC",
                    OperatingSystem = "Windows 11",
                    AppVersion = "1.3.32",
                    Status = DeviceStatus.Sleeping,
                    IsApproved = true,
                    RegisteredAt = DateTimeOffset.UtcNow,
                    LastObservedPublicIp = "198.51.100.10",
                    LastReportedPrivateIp = "192.168.10.20",
                    MacAddress = "AA-BB-CC-DD-EE-FF"
                },
                new DeviceEntity
                {
                    Id = Guid.NewGuid(),
                    DisplayName = "FAR-RELAY-PC",
                    OperatingSystem = "Windows 11",
                    AppVersion = "1.3.32",
                    Status = DeviceStatus.Online,
                    IsApproved = true,
                    RegisteredAt = DateTimeOffset.UtcNow,
                    LastObservedPublicIp = "203.0.113.99",
                    LastReportedPrivateIp = "10.0.0.5"
                });
            await db.SaveChangesAsync();
        }

        var response = await adminClient.PostAsync($"/api/devices/{targetId}/wake", null);
        Assert.True(
            response.StatusCode is HttpStatusCode.OK or HttpStatusCode.ServiceUnavailable,
            $"Unexpected wake status {(int)response.StatusCode}");

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(0, json.RootElement.GetProperty("relayCount").GetInt32());
    }
}
