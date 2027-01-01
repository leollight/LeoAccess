using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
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

public sealed class KeylogEndpointTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<LoginResponseDto> SetupAdminAsync(HttpClient client)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("keylog-admin@leoaccess.local", "Keylog Admin", "StrongPass#2026!"),
            WebJson);
        res.EnsureSuccessStatusCode();
        var auth = (await res.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth;
    }

    private static async Task<LoginResponseDto> CreateAndLoginAsync(HttpClient adminClient, string email, string password)
    {
        var create = await adminClient.PostAsJsonAsync("/api/users", new CreateUserRequestDto(
            email, "Keylog Controller", AppRoles.Controller, password), WebJson);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var login = await adminClient.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(email, password), WebJson);
        login.EnsureSuccessStatusCode();
        return (await login.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
    }

    private static async Task<Guid> SeedDeviceWithKeystrokesAsync(BackendTestFactory factory, Guid ownerUserId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var device = new DeviceEntity
        {
            Id = Guid.NewGuid(),
            DisplayName = "KEYLOG-PC",
            OperatingSystem = "Windows 11",
            AppVersion = "1.0.0",
            Status = DeviceStatus.Online,
            IsApproved = true,
            OwnerUserId = ownerUserId,
            RegisteredAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow
        };
        db.Devices.Add(device);
        db.Keystrokes.Add(new KeystrokeEntity
        {
            Id = Guid.NewGuid(),
            DeviceId = device.Id,
            At = DateTimeOffset.UtcNow,
            Text = "hello world",
            WindowTitle = "Notepad"
        });
        await db.SaveChangesAsync();
        return device.Id;
    }

    [Fact]
    public async Task Keystrokes_AreScopedToOwnerOrAdmin_AndReturnedNewestFirst()
    {
        await using var factory = new BackendTestFactory();
        using var adminClient = factory.CreateClient();
        await SetupAdminAsync(adminClient);

        var owner = await CreateAndLoginAsync(adminClient, "keylog-owner@leoaccess.local", "OwnerPass#2026");
        var outsider = await CreateAndLoginAsync(adminClient, "keylog-outsider@leoaccess.local", "OutsiderPass#2026");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var ownerEntity = await db.Users.AsNoTracking().FirstAsync(u => u.Email == "keylog-owner@leoaccess.local");
        var deviceId = await SeedDeviceWithKeystrokesAsync(factory, ownerEntity.Id);

        using var ownerClient = factory.CreateClient();
        ownerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", owner.AccessToken);
        var ownerRes = await ownerClient.GetAsync($"/api/devices/{deviceId}/keystrokes");
        Assert.Equal(HttpStatusCode.OK, ownerRes.StatusCode);
        var entries = (await ownerRes.Content.ReadFromJsonAsync<List<KeylogEntryDto>>(WebJson))!;
        Assert.Single(entries);
        Assert.Equal("hello world", entries[0].Text);
        Assert.Equal("Notepad", entries[0].WindowTitle);

        var adminRes = await adminClient.GetAsync($"/api/devices/{deviceId}/keystrokes");
        Assert.Equal(HttpStatusCode.OK, adminRes.StatusCode);

        using var outsiderClient = factory.CreateClient();
        outsiderClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", outsider.AccessToken);
        var outsiderRes = await outsiderClient.GetAsync($"/api/devices/{deviceId}/keystrokes");
        Assert.Equal(HttpStatusCode.Forbidden, outsiderRes.StatusCode);

        var outsiderAggregate = await outsiderClient.GetFromJsonAsync<List<KeylogEntryDto>>(
            "/api/devices/keylogs", WebJson);
        Assert.NotNull(outsiderAggregate);
        Assert.Empty(outsiderAggregate!);

        var outsiderCamera = await outsiderClient.GetAsync($"/api/devices/{deviceId}/camera/latest");
        Assert.Equal(HttpStatusCode.Forbidden, outsiderCamera.StatusCode);

        var cameraRes = await ownerClient.GetAsync($"/api/devices/{deviceId}/camera/latest");
        Assert.Equal(HttpStatusCode.NotFound, cameraRes.StatusCode);
    }

    [Fact]
    public async Task AggregateKeylogs_IncludeHostNameAndDevice()
    {
        await using var factory = new BackendTestFactory();
        using var adminClient = factory.CreateClient();
        await SetupAdminAsync(adminClient);

        await CreateAndLoginAsync(adminClient, "keylog-aggregate@leoaccess.local", "OwnerPass#2026");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var ownerEntity = await db.Users.AsNoTracking().FirstAsync(u => u.Email == "keylog-aggregate@leoaccess.local");
            await SeedDeviceWithKeystrokesAsync(factory, ownerEntity.Id);
        }

        var aggregate = await adminClient.GetFromJsonAsync<List<KeylogEntryDto>>("/api/devices/keylogs", WebJson);
        Assert.NotNull(aggregate);
        var entry = Assert.Single(aggregate!);
        Assert.Equal("KEYLOG-PC", entry.HostName);
        Assert.NotNull(entry.HostDeviceId);
    }

    [Fact]
    public async Task KeystrokeUpload_IsIdempotent_WhenTheAgentRetriesSpooledRecords()
    {
        await using var factory = new BackendTestFactory();
        using var adminClient = factory.CreateClient();
        await SetupAdminAsync(adminClient);

        await CreateAndLoginAsync(adminClient, "keylog-retry@leoaccess.local", "OwnerPass#2026");

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKeyBase64 = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var deviceId = Guid.NewGuid();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var owner = await db.Users.AsNoTracking().FirstAsync(u => u.Email == "keylog-retry@leoaccess.local");
            db.Devices.Add(new DeviceEntity
            {
                Id = deviceId,
                DisplayName = "RETRY-PC",
                OperatingSystem = "Windows 11",
                AppVersion = "1.3.79",
                Status = DeviceStatus.Online,
                IsApproved = true,
                OwnerUserId = owner.Id,
                RegisteredAt = DateTimeOffset.UtcNow,
                LastSeenAt = DateTimeOffset.UtcNow
            });
            db.DeviceKeys.Add(new DeviceKeyEntity
            {
                Id = Guid.NewGuid(),
                DeviceId = deviceId,
                PublicKeyBase64 = publicKeyBase64,
                Fingerprint = "test",
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var anonClient = factory.CreateClient();
        var challengeRes = await anonClient.PostAsJsonAsync(
            "/api/devices/challenge",
            new DeviceChallengeRequestDto(deviceId),
            WebJson);
        challengeRes.EnsureSuccessStatusCode();
        var challenge = (await challengeRes.Content.ReadFromJsonAsync<DeviceChallengeDto>(WebJson))!;
        var signature = key.SignData(
            Convert.FromBase64String(challenge.NonceBase64),
            HashAlgorithmName.SHA256);
        var authRes = await anonClient.PostAsJsonAsync(
            "/api/devices/authenticate",
            new DeviceChallengeResponseDto(deviceId, challenge.NonceBase64, Convert.ToBase64String(signature)),
            WebJson);
        authRes.EnsureSuccessStatusCode();
        var auth = (await authRes.Content.ReadFromJsonAsync<DeviceAuthResponseDto>(WebJson))!;

        using var deviceClient = factory.CreateClient();
        deviceClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var recordId = Guid.NewGuid();
        var batch = new KeylogBatchDto(new[]
        {
            new KeylogEntryDto(
                DateTimeOffset.UtcNow,
                "{\"u\":\"retry@gmail.com\",\"p\":\"Retry#1\"}",
                "gmail.com",
                recordId)
        });

        var first = await deviceClient.PostAsJsonAsync($"/api/devices/{deviceId}/keystrokes", batch, WebJson);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstBody = await first.Content.ReadFromJsonAsync<StoredCountDto>(WebJson);
        Assert.Equal(1, firstBody!.Stored);

        var retry = await deviceClient.PostAsJsonAsync($"/api/devices/{deviceId}/keystrokes", batch, WebJson);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var retryBody = await retry.Content.ReadFromJsonAsync<StoredCountDto>(WebJson);
        Assert.Equal(0, retryBody!.Stored);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(1, await db.Keystrokes.CountAsync(k => k.DeviceId == deviceId));
        }
    }

    [Fact]
    public async Task AggregateKeylogs_IncludeRetiredDeviceRowsForTheSameHardwareId()
    {
        await using var factory = new BackendTestFactory();
        using var adminClient = factory.CreateClient();
        await SetupAdminAsync(adminClient);
        await CreateAndLoginAsync(adminClient, "keylog-family@leoaccess.local", "OwnerPass#2026");

        var activeId = Guid.NewGuid();
        var retiredId = Guid.NewGuid();
        var recordId = Guid.NewGuid();
        const string hardwareId = "hw-keylog-family";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var owner = await db.Users.AsNoTracking()
                .FirstAsync(u => u.Email == "keylog-family@leoaccess.local");
            db.Devices.Add(new DeviceEntity
            {
                Id = activeId,
                DisplayName = "DESKTOP-619J3PN",
                OperatingSystem = "Windows 11",
                AppVersion = "1.3.114",
                Status = DeviceStatus.Online,
                IsApproved = true,
                OwnerUserId = owner.Id,
                MachineHardwareId = hardwareId,
                RegisteredAt = DateTimeOffset.UtcNow,
                LastSeenAt = DateTimeOffset.UtcNow
            });
            db.Devices.Add(new DeviceEntity
            {
                Id = retiredId,
                DisplayName = "TEE MI",
                OperatingSystem = "Windows 11",
                AppVersion = "1.3.101",
                Status = DeviceStatus.Revoked,
                IsApproved = true,
                IsRevoked = true,
                OwnerUserId = owner.Id,
                MachineHardwareId = hardwareId,
                RegisteredAt = DateTimeOffset.UtcNow.AddDays(-3),
                LastSeenAt = DateTimeOffset.UtcNow.AddDays(-2)
            });
            db.Keystrokes.Add(new KeystrokeEntity
            {
                Id = recordId,
                DeviceId = retiredId,
                At = DateTimeOffset.UtcNow.AddDays(-2),
                Text = "{\"u\":\"family@example.test\",\"p\":\"Spooled#1\"}",
                WindowTitle = "Windows Lock Screen"
            });
            await db.SaveChangesAsync();
        }

        var aggregate = await adminClient.GetFromJsonAsync<List<KeylogEntryDto>>("/api/devices/keylogs", WebJson);
        Assert.NotNull(aggregate);
        var entry = Assert.Single(aggregate!);
        Assert.Equal(recordId, entry.Id);
        Assert.Equal(retiredId, entry.HostDeviceId);
        Assert.Equal("DESKTOP-619J3PN", entry.HostName);

        var direct = await adminClient.GetFromJsonAsync<List<KeylogEntryDto>>(
            $"/api/devices/{activeId}/keystrokes",
            WebJson);
        Assert.NotNull(direct);
        Assert.Single(direct!);

        var delete = await adminClient.PostAsJsonAsync(
            $"/api/devices/{activeId}/login-events/delete",
            new DeleteLoginEventsRequestDto(new[] { recordId }),
            WebJson);
        delete.EnsureSuccessStatusCode();
        var body = await delete.Content.ReadFromJsonAsync<DeleteLoginEventsResponseDto>(WebJson);
        Assert.Equal(1, body!.Deleted);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(0, await db.Keystrokes.CountAsync(k => k.Id == recordId));
        }
    }

    private sealed record StoredCountDto(int Stored);

    [Fact]
    public async Task KeystrokeUpload_RejectsNonDeviceCallers()
    {
        await using var factory = new BackendTestFactory();
        using var adminClient = factory.CreateClient();
        await SetupAdminAsync(adminClient);

        var owner = await CreateAndLoginAsync(adminClient, "keylog-uploader@leoaccess.local", "OwnerPass#2026");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var ownerEntity = await db.Users.AsNoTracking().FirstAsync(u => u.Email == "keylog-uploader@leoaccess.local");
        var deviceId = await SeedDeviceWithKeystrokesAsync(factory, ownerEntity.Id);

        using var userClient = factory.CreateClient();
        userClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", owner.AccessToken);
        var res = await userClient.PostAsJsonAsync($"/api/devices/{deviceId}/keystrokes",
            new KeylogBatchDto(new[] { new KeylogEntryDto(DateTimeOffset.UtcNow, "should-not-store") }), WebJson);
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }
}
