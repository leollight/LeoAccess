using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Notifications;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Updates;
using LeoAccess.Infrastructure.Persistence;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class Stage12NotificationsAndReleaseTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<(HttpClient Client, LoginResponseDto Login)> SetupAdminAsync(
        BackendTestFactory factory,
        string email = "stage12-admin@example.com")
    {
        using var anon = factory.CreateClient();
        var setup = await anon.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto(email, "Stage 12 Admin", "Stage12Admin#2026!"),
            WebJson);
        setup.EnsureSuccessStatusCode();
        var login = (await setup.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        return (client, login);
    }

    [Fact]
    [Trait("Category", "Notifications")]
    public async Task Notifications_PersistDedupeMarkReadAndClear()
    {
        await using var factory = new BackendTestFactory(
            authRateLimitPermitCount: 200,
            requireEmailVerification: false,
            cooldownSeconds: 0);
        var (admin, _) = await SetupAdminAsync(factory);

        var first = await admin.PostAsJsonAsync(
            "/api/notifications/software-update",
            new CreateSoftwareUpdateNotificationRequestDto("1.0.0", "Stage 12 notification test."),
            WebJson);
        first.EnsureSuccessStatusCode();
        var firstDto = (await first.Content.ReadFromJsonAsync<UserNotificationDto>(WebJson))!;
        Assert.Equal(NotificationEventTypes.SoftwareUpdate, firstDto.EventType);
        Assert.False(firstDto.IsRead);

        // Retrying the same event must not duplicate the notification.
        var duplicate = await admin.PostAsJsonAsync(
            "/api/notifications/software-update",
            new CreateSoftwareUpdateNotificationRequestDto("1.0.0", "Stage 12 notification test."),
            WebJson);
        duplicate.EnsureSuccessStatusCode();
        var duplicateDto = (await duplicate.Content.ReadFromJsonAsync<UserNotificationDto>(WebJson))!;
        Assert.Equal(firstDto.Id, duplicateDto.Id);

        var list = await admin.GetFromJsonAsync<UserNotificationListDto>("/api/notifications", WebJson);
        Assert.NotNull(list);
        Assert.Single(list!.Notifications);
        Assert.Equal(1, list.UnreadCount);

        var markRead = await admin.PostAsync($"/api/notifications/{firstDto.Id}/read", null);
        markRead.EnsureSuccessStatusCode();
        var marked = (await markRead.Content.ReadFromJsonAsync<MarkNotificationsReadResponseDto>(WebJson))!;
        Assert.Equal(0, marked.UnreadCount);
        Assert.Equal(1, marked.MarkedCount);

        var clear = await admin.DeleteAsync("/api/notifications/read");
        clear.EnsureSuccessStatusCode();
        var clearedJson = await clear.Content.ReadFromJsonAsync<JsonElement>(WebJson);
        Assert.Equal(1, clearedJson.GetProperty("cleared").GetInt32());
        Assert.Empty((await admin.GetFromJsonAsync<UserNotificationListDto>("/api/notifications", WebJson))!.Notifications);
    }

    [Fact]
    [Trait("Category", "PeopleAccounts")]
    public async Task PrimaryAdministrator_IsDisplayedExactlyAndGuardedServerSide()
    {
        await using var factory = new BackendTestFactory(
            authRateLimitPermitCount: 200,
            requireEmailVerification: false,
            cooldownSeconds: 0);
        var (primary, primaryLogin) = await SetupAdminAsync(factory);

        var users = await primary.GetFromJsonAsync<List<UserDto>>("/api/users", WebJson);
        var primaryDto = Assert.Single(users!, u => u.Id == primaryLogin.UserId);
        Assert.Equal("PRIMARY ADMINISTRATOR", primaryDto.RoleDisplay);
        Assert.True(primaryDto.IsPrimaryAdministrator);

        var create = await primary.PostAsJsonAsync(
            "/api/users",
            new CreateUserRequestDto("stage12-secondary@example.com", "Secondary Admin", AppRoles.Controller, "Secondary#2026!", InitialHostCredits: 0),
            WebJson);
        create.EnsureSuccessStatusCode();
        var secondary = (await create.Content.ReadFromJsonAsync<UserDto>(WebJson))!;
        await SetEmailVerifiedAsync(factory, secondary.Email);
        var promote = await primary.PatchAsJsonAsync(
            $"/api/users/{secondary.Id}/role",
            new UpdateUserRoleDto(AppRoles.Administrator),
            WebJson);
        promote.EnsureSuccessStatusCode();

        using var secondaryClient = factory.CreateClient();
        var secondaryLogin = await secondaryClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequestDto(secondary.Email, "Secondary#2026!", ExpectedRole: AppRoles.Administrator),
            WebJson);
        secondaryLogin.EnsureSuccessStatusCode();
        var secondaryLoginDto = (await secondaryLogin.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        Assert.False(secondaryLoginDto.IsPrimaryAdministrator);
        secondaryClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secondaryLoginDto.AccessToken);

        var secondaryUsers = await secondaryClient.GetFromJsonAsync<List<UserDto>>("/api/users", WebJson);
        Assert.Equal("ADMINISTRATOR", Assert.Single(secondaryUsers!, u => u.Id == secondary.Id).RoleDisplay);

        // Secondary Administrators cannot demote, suspend, delete or transfer the protected account.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await secondaryClient.PatchAsJsonAsync(
                $"/api/users/{primaryLogin.UserId}/role",
                new UpdateUserRoleDto(AppRoles.User),
                WebJson)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await secondaryClient.PatchAsJsonAsync(
                $"/api/users/{primaryLogin.UserId}/status",
                new UpdateUserStatusDto(true),
                WebJson)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await secondaryClient.DeleteAsync($"/api/users/{primaryLogin.UserId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await secondaryClient.PostAsync($"/api/users/{primaryLogin.UserId}/transfer-administrator", null)).StatusCode);

        // The primary account remains impossible to demote, suspend or delete.
        Assert.Equal(HttpStatusCode.Conflict,
            (await primary.PatchAsJsonAsync(
                $"/api/users/{primaryLogin.UserId}/role",
                new UpdateUserRoleDto(AppRoles.User),
                WebJson)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await primary.PatchAsJsonAsync(
                $"/api/users/{primaryLogin.UserId}/status",
                new UpdateUserStatusDto(true),
                WebJson)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await primary.DeleteAsync($"/api/users/{primaryLogin.UserId}")).StatusCode);
    }

    [Fact]
    [Trait("Category", "Hosts")]
    public async Task HardDeleteHost_RemovesDependentRecordsAndWritesDeletionAudit()
    {
        await using var factory = new BackendTestFactory(
            authRateLimitPermitCount: 200,
            requireEmailVerification: false,
            cooldownSeconds: 0);
        var (admin, adminLogin) = await SetupAdminAsync(factory);
        var deviceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Devices.Add(new DeviceEntity
            {
                Id = deviceId,
                DisplayName = "STAGE12-HARD-DELETE",
                OperatingSystem = "Windows 11",
                AppVersion = "1.0.0",
                Status = DeviceStatus.Online,
                IsApproved = true,
                OwnerUserId = adminLogin.UserId,
                RegisteredAt = now,
                LastSeenAt = now,
                MacAddress = "00:11:22:33:44:55"
            });
            db.DeviceKeys.Add(new DeviceKeyEntity
            {
                Id = Guid.NewGuid(),
                DeviceId = deviceId,
                PublicKeyBase64 = "test-key",
                Fingerprint = "stage12-fingerprint",
                CreatedAt = now
            });
            db.DevicePermissions.Add(new DevicePermissionEntity
            {
                Id = Guid.NewGuid(),
                UserId = adminLogin.UserId,
                DeviceId = deviceId,
                Permissions = DevicePermissionBundles.FullStealth,
                AllowUnattendedAccess = true,
                GrantedAt = now
            });
            db.DeviceChallenges.Add(new DeviceChallengeEntity
            {
                Id = Guid.NewGuid(),
                DeviceId = deviceId,
                NonceHash = "stage12-challenge",
                CreatedAt = now,
                ExpiresAt = now.AddMinutes(5)
            });
            db.Keystrokes.Add(new KeystrokeEntity
            {
                Id = Guid.NewGuid(),
                DeviceId = deviceId,
                At = now,
                Text = "secret",
                WindowTitle = "Test"
            });
            db.DeviceCameraMedia.Add(new DeviceCameraMediaEntity
            {
                DeviceId = deviceId,
                Snapshot = new byte[] { 1, 2, 3 }
            });
            db.NetworkObservations.Add(new NetworkObservationEntity
            {
                Id = Guid.NewGuid(),
                EntityKind = "Host",
                DeviceId = deviceId,
                DeviceName = "STAGE12-HARD-DELETE",
                ObservedPublicIp = "203.0.113.10",
                FirstObservedAt = now,
                LastObservedAt = now,
                IsCurrent = true
            });
            db.Sessions.Add(new SessionEntity
            {
                Id = Guid.NewGuid(),
                HostDeviceId = deviceId,
                ControllerUserId = adminLogin.UserId,
                ControllerDeviceId = Guid.NewGuid(),
                ControllerDeviceName = "Stage 12 Controller",
                State = SessionState.Connected,
                CreatedAt = now,
                ConnectedAt = now
            });
            db.EnrolmentTokens.Add(new EnrolmentTokenEntity
            {
                Id = Guid.NewGuid(),
                TokenHash = "stage12-invitation",
                TokenPreview = "STAGE12",
                IssuedByUserId = adminLogin.UserId,
                IssuedByEmail = adminLogin.Email,
                TargetDeviceId = deviceId,
                UsedByDeviceId = deviceId,
                CreatedAt = now,
                ExpiresAt = now.AddHours(1),
                LifecycleUpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        int auditCountBefore;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            auditCountBefore = await db.AuditEvents.CountAsync();
        }

        var response = await admin.DeleteAsync($"/api/devices/{deviceId}");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.False(await db.Devices.AnyAsync(d => d.Id == deviceId));
            Assert.False(await db.DeviceKeys.AnyAsync(k => k.DeviceId == deviceId));
            Assert.False(await db.DevicePermissions.AnyAsync(p => p.DeviceId == deviceId));
            Assert.False(await db.DeviceChallenges.AnyAsync(c => c.DeviceId == deviceId));
            Assert.False(await db.Keystrokes.AnyAsync(k => k.DeviceId == deviceId));
            Assert.False(await db.DeviceCameraMedia.AnyAsync(m => m.DeviceId == deviceId));
            Assert.False(await db.NetworkObservations.AnyAsync(o => o.DeviceId == deviceId));
            Assert.False(await db.Sessions.AnyAsync(s => s.HostDeviceId == deviceId));
            var token = await db.EnrolmentTokens.SingleAsync(t => t.TokenHash == "stage12-invitation");
            Assert.Null(token.TargetDeviceId);
            Assert.Null(token.UsedByDeviceId);
            Assert.Equal(auditCountBefore + 1, await db.AuditEvents.CountAsync());
            Assert.True(await db.AuditEvents.AnyAsync(a => a.EventType == "DeviceDeleted" && a.TargetDeviceId == deviceId));
        }
    }

    [Fact]
    [Trait("Category", "ReleaseFeed")]
    public async Task UpdateFeed_ServesTheSameManifestAndSetupPackage()
    {
        await using var factory = new BackendTestFactory(
            authRateLimitPermitCount: 200,
            requireEmailVerification: false,
            cooldownSeconds: 0);
        using var anon = factory.CreateClient();
        var environment = factory.Services.GetRequiredService<IWebHostEnvironment>();
        var releaseDir = Path.Combine(environment.ContentRootPath, "App_Data", "Releases");
        Directory.CreateDirectory(releaseDir);

        var packageBytes = new byte[] { 80, 75, 3, 4, 1, 2, 3, 4 };
        var packageHash = Convert.ToHexString(SHA256.HashData(packageBytes)).ToLowerInvariant();
        var packagePath = Path.Combine(releaseDir, "ControllerSetup.zip");
        var manifestPath = Path.Combine(releaseDir, "latest.json");
        // The test host may use the real backend content root; preserve the staged release feed.
        var packageBackup = File.Exists(packagePath) ? await File.ReadAllBytesAsync(packagePath) : null;
        var manifestBackup = File.Exists(manifestPath) ? await File.ReadAllBytesAsync(manifestPath) : null;
        await File.WriteAllBytesAsync(packagePath, packageBytes);

        var manifest = new ReleaseManifestDto(
            "LeoAccess.Controller",
            "1.0.0",
            "17763",
            "/api/downloads/controller/update-package",
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            8,
            "Stage 12 release feed verification.",
            false,
            DateTimeOffset.UtcNow,
            InstallerDownloadUrl: "/api/downloads/controller/package",
            InstallerSha256: packageHash,
            InstallerExpectedBytes: packageBytes.Length);
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, WebJson));

        try
        {
            var latest = await anon.GetFromJsonAsync<ReleaseManifestDto>("/api/updates/latest", WebJson);
            Assert.NotNull(latest);
            Assert.Equal("1.0.0", latest!.Version);
            Assert.StartsWith("http", latest.DownloadUrl, StringComparison.Ordinal);
            Assert.StartsWith("http", latest.InstallerDownloadUrl, StringComparison.Ordinal);
            Assert.EndsWith("/api/downloads/controller/package", latest.InstallerDownloadUrl, StringComparison.Ordinal);
            Assert.Equal(packageHash, latest.InstallerSha256);

            var download = await anon.GetAsync("/api/downloads/controller/package");
            download.EnsureSuccessStatusCode();
            Assert.Equal(packageBytes, await download.Content.ReadAsByteArrayAsync());
        }
        finally
        {
            if (packageBackup is not null)
                await File.WriteAllBytesAsync(packagePath, packageBackup);
            else if (File.Exists(packagePath))
                File.Delete(packagePath);

            if (manifestBackup is not null)
                await File.WriteAllBytesAsync(manifestPath, manifestBackup);
            else if (File.Exists(manifestPath))
                File.Delete(manifestPath);
        }
    }

    private static async Task SetEmailVerifiedAsync(BackendTestFactory factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var user = await db.Users.SingleAsync(u => u.Email == email.Trim().ToLowerInvariant());
        user.EmailVerified = true;
        user.EmailVerifiedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
    }
}
