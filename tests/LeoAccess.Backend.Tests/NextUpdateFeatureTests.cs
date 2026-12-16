using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.EmailNotifications;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Updates;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class NextUpdateFeatureTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<LoginResponseDto> SetupAdminAsync(HttpClient client, string email)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto(email, "NextUpdate Admin", "NextUpdate#2026!"),
            WebJson);
        res.EnsureSuccessStatusCode();
        var auth = (await res.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth;
    }

    private static string StageTestControllerPackageDir(string rootDir, string version = "1.1.7")
    {
        var dir = Path.Combine(rootDir, "ControllerPackage");
        var payload = Path.Combine(dir, "Payload");
        Directory.CreateDirectory(payload);
        File.WriteAllBytes(Path.Combine(dir, "LeoAccess.Controller.Installer.exe"), "MZ-ctrl-setup-117"u8.ToArray());
        File.WriteAllBytes(Path.Combine(payload, "LeoAccess.Controller.exe"), "MZ-ctrl-app-117"u8.ToArray());

        static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        static long Len(string path) => new FileInfo(path).Length;

        var installerPath = Path.Combine(dir, "LeoAccess.Controller.Installer.exe");
        var appPath = Path.Combine(payload, "LeoAccess.Controller.exe");
        var manifest = new ControllerPackageManifestDto(
            Product: "LeoAccess.Controller",
            Version: version,
            Runtime: "win-x64",
            MinimumOsBuild: "17763",
            RequireAuthenticodeSignature: false,
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Files:
            [
                new HostPackageManifestEntryDto("LeoAccess.Controller.Installer.exe", Sha(installerPath), Len(installerPath)),
                new HostPackageManifestEntryDto("Payload/LeoAccess.Controller.exe", Sha(appPath), Len(appPath))
            ],
            IsDevelopmentUnsigned: true);
        File.WriteAllText(Path.Combine(dir, "controller-package-manifest.json"), JsonSerializer.Serialize(manifest, WebJson));
        return dir;
    }

    [Fact]
    public async Task DownloadRoutes_Manifest_AndCentralZip_ServeConsistentVersionAndHash()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leoaccess-dl-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var pkgDir = StageTestControllerPackageDir(root, "1.1.7");
            await using var baseFactory = new BackendTestFactory(turnConfigured: true);
            using var factory = baseFactory.WithWebHostBuilder(b =>
            {
                b.UseContentRoot(root);
                b.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ControllerPackage:Directory"] = pkgDir,
                        ["ControllerPackage:RequireStagedBinaries"] = "true"
                    });
                });
            });
            using var client = factory.CreateClient();

            foreach (var route in new[] { "/download", "/download/controller" })
            {
                var pageRes = await client.GetAsync(route);
                Assert.Equal(HttpStatusCode.OK, pageRes.StatusCode);
                var html = await pageRes.Content.ReadAsStringAsync();
                Assert.Contains("1.1.7", html, StringComparison.Ordinal);
                Assert.Contains("/api/downloads/controller/package", html, StringComparison.Ordinal);
            }

            var manifestRes = await client.GetAsync("/api/downloads/controller/manifest");
            Assert.Equal(HttpStatusCode.OK, manifestRes.StatusCode);
            var manifest = (await manifestRes.Content.ReadFromJsonAsync<ControllerPackageManifestDto>(WebJson))!;
            Assert.Equal("1.1.7", manifest.Version);
            Assert.Equal(2, manifest.Files.Count);

            var zipRes = await client.PostAsync("/api/downloads/controller/package", null);
            Assert.Equal(HttpStatusCode.OK, zipRes.StatusCode);
            var zipBytes = await zipRes.Content.ReadAsByteArrayAsync();
            using var ms = new MemoryStream(zipBytes);
            using var archive = new ZipArchive(ms, ZipArchiveMode.Read);

            var installerEntry = archive.GetEntry("Install LEO ACCESS.exe");
            Assert.NotNull(installerEntry);
            using var entryStream = installerEntry!.Open();
            using var entryMs = new MemoryStream();
            await entryStream.CopyToAsync(entryMs);
            var actualSha = Convert.ToHexString(SHA256.HashData(entryMs.ToArray())).ToLowerInvariant();
            var manifestEntry = Assert.Single(manifest.Files, f => f.RelativePath == "Install LEO ACCESS.exe");
            Assert.Equal(manifestEntry.Sha256, actualSha);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AutoApproveSetting_TrueVsFalse_EnforcesApprovalBeforeSessionStart()
    {
        await using var factory = new BackendTestFactory(turnConfigured: true);
        using var admin = factory.CreateClient();
        await SetupAdminAsync(admin, "auto-approve-admin@leoaccess.local");

        var ctrlKey = new DeviceIdentityService().CreateDeviceKeyPair();
        var ctrlId = Guid.NewGuid();
        var ctrlRes = await admin.PostAsJsonAsync(
            "/api/controller-devices/register",
            new RegisterControllerDeviceRequestDto(ctrlId, "CTRL-WORKSTATION", "Windows 11", "1.1.7", ctrlKey.Fingerprint, "127.0.0.1"),
            WebJson);
        ctrlRes.EnsureSuccessStatusCode();
        var ctrlDevice = (await ctrlRes.Content.ReadFromJsonAsync<ControllerDeviceDto>(WebJson))!;
        (await admin.PostAsync($"/api/controller-devices/{ctrlId}/approve", null)).EnsureSuccessStatusCode();

        var identity = new DeviceIdentityService();
        using var anon = factory.CreateClient();

        // Case 1: AutoApprove = false -> Host stays PendingApproval even after authenticated heartbeats,
        // and session creation is rejected until an authorised admin explicitly approves it.
        var manualInvite = (await (await admin.PostAsJsonAsync("/api/invitations",
            new CreateInvitationRequestDto(
                TargetDeviceName: "MANUAL-HOST",
                ExpiresInMinutes: 30,
                AutoApprove: false,
                EnableUnattended: true,
                GrantedPermissions: DevicePermissionBundles.StandardRemoteControl), WebJson))
            .Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var manualKey = identity.CreateDeviceKeyPair();
        var manualEnrol = await anon.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "MANUAL-HOST", "Windows 11", "1.1.7", manualKey.PublicKeyBase64, manualInvite.RawToken,
            new DeviceCapabilitiesDto(1, true, true, "VP8", false, true), "HW-MANUAL-01"), WebJson);
        Assert.Equal(HttpStatusCode.Created, manualEnrol.StatusCode);
        var manualHost = (await manualEnrol.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.False(manualHost.IsApproved);
        Assert.Equal(DeviceStatus.PendingApproval, manualHost.Status);

        // Unapproved host cannot authenticate or start a session while PendingApproval.
        var chResBlocked = await anon.PostAsJsonAsync("/api/devices/challenge", new DeviceChallengeRequestDto(manualHost.Id), WebJson);
        chResBlocked.EnsureSuccessStatusCode();
        var chBlocked = (await chResBlocked.Content.ReadFromJsonAsync<DeviceChallengeDto>(WebJson))!;
        var sigBlocked = identity.SignChallenge(manualKey.ProtectedPrivateKey, Convert.FromBase64String(chBlocked.NonceBase64));
        var authBlocked = await anon.PostAsJsonAsync("/api/devices/authenticate",
            new DeviceChallengeResponseDto(manualHost.Id, chBlocked.NonceBase64, Convert.ToBase64String(sigBlocked)), WebJson);
        Assert.Equal(HttpStatusCode.Forbidden, authBlocked.StatusCode);

        var devicesBefore = (await admin.GetFromJsonAsync<List<DeviceDto>>("/api/devices", WebJson))!;
        var checkManual = Assert.Single(devicesBefore, d => d.Id == manualHost.Id);
        Assert.False(checkManual.IsApproved);
        Assert.Equal(DeviceStatus.PendingApproval, checkManual.Status);

        var blockedSession = await admin.PostAsJsonAsync("/api/sessions",
            new SessionRequestDto(manualHost.Id, ctrlDevice.Id, "CTRL-WORKSTATION", false), WebJson);
        Assert.False(blockedSession.IsSuccessStatusCode);

        var approveRes = await admin.PostAsync($"/api/devices/{manualHost.Id}/approve", null);
        approveRes.EnsureSuccessStatusCode();
        var approvedHost = (await approveRes.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.True(approvedHost.IsApproved);

        var chRes = await anon.PostAsJsonAsync("/api/devices/challenge", new DeviceChallengeRequestDto(manualHost.Id), WebJson);
        chRes.EnsureSuccessStatusCode();
        var ch = (await chRes.Content.ReadFromJsonAsync<DeviceChallengeDto>(WebJson))!;
        var sig = identity.SignChallenge(manualKey.ProtectedPrivateKey, Convert.FromBase64String(ch.NonceBase64));
        var authRes = await anon.PostAsJsonAsync("/api/devices/authenticate",
            new DeviceChallengeResponseDto(manualHost.Id, ch.NonceBase64, Convert.ToBase64String(sig)), WebJson);
        authRes.EnsureSuccessStatusCode();
        var hostAuth = (await authRes.Content.ReadFromJsonAsync<DeviceAuthResponseDto>(WebJson))!;

        using (var hostClient = factory.CreateClient())
        {
            hostClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hostAuth.AccessToken);
            var statusAfterApprove = await hostClient.PatchAsJsonAsync($"/api/devices/{manualHost.Id}/status",
                new UpdateDeviceStatusDto(DeviceStatus.Online, "127.0.0.1"), WebJson);
            statusAfterApprove.EnsureSuccessStatusCode();
            var onlineHost = (await statusAfterApprove.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
            Assert.Equal(DeviceStatus.Online, onlineHost.Status);
        }

        var allowedSession = await admin.PostAsJsonAsync("/api/sessions",
            new SessionRequestDto(manualHost.Id, ctrlDevice.Id, "CTRL-WORKSTATION", false), WebJson);
        var allowedBody = await allowedSession.Content.ReadAsStringAsync();
        Assert.True(allowedSession.IsSuccessStatusCode, $"Expected session start to succeed after approve, got {(int)allowedSession.StatusCode}: {allowedBody}");

        // Case 2: AutoApprove = true -> Host is approved immediately upon enrolment, can authenticate, and can start sessions.
        var autoInvite = (await (await admin.PostAsJsonAsync("/api/invitations",
            new CreateInvitationRequestDto(
                TargetDeviceName: "AUTO-HOST",
                ExpiresInMinutes: 30,
                AutoApprove: true,
                EnableUnattended: true,
                GrantedPermissions: DevicePermissionBundles.StandardRemoteControl), WebJson))
            .Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var autoKey = identity.CreateDeviceKeyPair();
        var autoEnrol = await anon.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "AUTO-HOST", "Windows 11", "1.1.7", autoKey.PublicKeyBase64, autoInvite.RawToken,
            new DeviceCapabilitiesDto(1, true, true, "VP8", false, true), "HW-AUTO-01"), WebJson);
        Assert.Equal(HttpStatusCode.Created, autoEnrol.StatusCode);
        var autoHost = (await autoEnrol.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.True(autoHost.IsApproved);

        var autoChRes = await anon.PostAsJsonAsync("/api/devices/challenge", new DeviceChallengeRequestDto(autoHost.Id), WebJson);
        autoChRes.EnsureSuccessStatusCode();
        var autoCh = (await autoChRes.Content.ReadFromJsonAsync<DeviceChallengeDto>(WebJson))!;
        var autoSig = identity.SignChallenge(autoKey.ProtectedPrivateKey, Convert.FromBase64String(autoCh.NonceBase64));
        var autoAuthRes = await anon.PostAsJsonAsync("/api/devices/authenticate",
            new DeviceChallengeResponseDto(autoHost.Id, autoCh.NonceBase64, Convert.ToBase64String(autoSig)), WebJson);
        autoAuthRes.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task EmailTemplates_EditPreviewSaveAndReload_PreservesOtherTemplates()
    {
        await using var factory = new BackendTestFactory();
        using var admin = factory.CreateClient();
        await SetupAdminAsync(admin, "email-designer-admin@leoaccess.local");

        var listBefore = (await admin.GetFromJsonAsync<List<EmailTemplateSummaryDto>>("/api/email-notifications/templates", WebJson))!;
        Assert.Contains(listBefore, t => t.Key == EmailTemplateKeys.Welcome);
        Assert.Contains(listBefore, t => t.Key == EmailTemplateKeys.PasswordReset);

        var originalOther = (await admin.GetFromJsonAsync<EmailTemplateDto>($"/api/email-notifications/templates/{EmailTemplateKeys.PasswordReset}", WebJson))!;
        var originalWelcome = (await admin.GetFromJsonAsync<EmailTemplateDto>($"/api/email-notifications/templates/{EmailTemplateKeys.Welcome}", WebJson))!;

        var newSubject = $"{originalWelcome.Subject} — Verified";
        var newHtml = originalWelcome.HtmlBody.Replace("</body>", "<p>Custom Welcome Banner</p></body>", StringComparison.OrdinalIgnoreCase);

        var previewRes = await admin.PostAsJsonAsync(
            $"/api/email-notifications/templates/{EmailTemplateKeys.Welcome}/preview",
            new PreviewEmailTemplateRequestDto(newSubject, newHtml),
            WebJson);
        Assert.Equal(HttpStatusCode.OK, previewRes.StatusCode);
        var preview = (await previewRes.Content.ReadFromJsonAsync<RenderedEmailPreviewDto>(WebJson))!;
        Assert.Contains("Custom Welcome Banner", preview.HtmlBody, StringComparison.Ordinal);

        var saveRes = await admin.PutAsJsonAsync(
            $"/api/email-notifications/templates/{EmailTemplateKeys.Welcome}",
            new UpdateEmailTemplateRequestDto(newSubject, newHtml, originalWelcome.IsEnabled, "{\"blocks\":[]}"),
            WebJson);
        Assert.Equal(HttpStatusCode.OK, saveRes.StatusCode);

        var reloadedWelcome = (await admin.GetFromJsonAsync<EmailTemplateDto>($"/api/email-notifications/templates/{EmailTemplateKeys.Welcome}", WebJson))!;
        Assert.Equal(newSubject, reloadedWelcome.Subject);
        Assert.Equal(newHtml, reloadedWelcome.HtmlBody);

        var reloadedOther = (await admin.GetFromJsonAsync<EmailTemplateDto>($"/api/email-notifications/templates/{EmailTemplateKeys.PasswordReset}", WebJson))!;
        Assert.Equal(originalOther.Subject, reloadedOther.Subject);
        Assert.Equal(originalOther.HtmlBody, reloadedOther.HtmlBody);
    }

    [Fact]
    public async Task WakeEndpoint_ReturnsNormalizedMacAndReportedIpPayload()
    {
        await using var factory = new BackendTestFactory();
        using var admin = factory.CreateClient();
        await SetupAdminAsync(admin, "wol-payload-admin@leoaccess.local");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var adminUser = await db.Users.AsNoTracking().SingleAsync(u => u.Email == "wol-payload-admin@leoaccess.local");
        var device = new DeviceEntity
        {
            Id = Guid.NewGuid(),
            DisplayName = "LAB-WAKE-PC",
            OperatingSystem = "Windows 11",
            AppVersion = "1.1.7",
            Status = DeviceStatus.Offline,
            IsApproved = true,
            OwnerUserId = adminUser.Id,
            RegisteredAt = DateTimeOffset.UtcNow,
            MacAddress = "10:20:30:40:50:60",
            LastReportedPrivateIp = "192.168.50.25"
        };
        db.Devices.Add(device);
        await db.SaveChangesAsync();

        var res = await admin.PostAsync($"/api/devices/{device.Id}/wake", null);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.Equal("10:20:30:40:50:60", doc.RootElement.GetProperty("macAddress").GetString());
        Assert.Equal("192.168.50.25", doc.RootElement.GetProperty("reportedPrivateIp").GetString());
        Assert.Equal("LAB-WAKE-PC", doc.RootElement.GetProperty("deviceName").GetString());
    }

    [Fact]
    public async Task UpdatesLatestFeed_ProtectsLegacy116Clients_AndServesSafeChannelToModernClients()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leoaccess-feed-gate-{Guid.NewGuid():N}");
        var relDir = Path.Combine(root, "App_Data", "Releases");
        Directory.CreateDirectory(relDir);
        try
        {
            var legacyManifest = new ReleaseManifestDto(
                "LeoAccess.Controller", "1.1.6", "17763", "/api/downloads/controller/update-package",
                new string('a', 64), 1024, "Safe 1.1.6 pinned baseline", false, DateTimeOffset.UtcNow);
            var nextManifest = new ReleaseManifestDto(
                "LeoAccess.Controller", "1.1.9", "17763", "/api/downloads/controller/update-package",
                new string('b', 64), 2048, "Safe update for 1.1.8+", false, DateTimeOffset.UtcNow);

            await File.WriteAllTextAsync(Path.Combine(relDir, "latest.json"), JsonSerializer.Serialize(legacyManifest, WebJson));
            await File.WriteAllTextAsync(Path.Combine(relDir, "latest-safe.json"), JsonSerializer.Serialize(nextManifest, WebJson));

            await using var baseFactory = new BackendTestFactory();
            using var factory = baseFactory.WithWebHostBuilder(b => b.UseContentRoot(root));
            using var client = factory.CreateClient();

            // Unheadered (legacy 1.1.6) request must only receive 1.1.6
            var legacyDto = await client.GetFromJsonAsync<ReleaseManifestDto>("/api/updates/latest", WebJson);
            Assert.NotNull(legacyDto);
            Assert.Equal("1.1.6", legacyDto!.Version);

            // Explicit < 1.1.7 clientVersion request must also remain pinned at 1.1.6
            using var req116 = new HttpRequestMessage(HttpMethod.Get, "/api/updates/latest");
            req116.Headers.Add("X-LeoAccess-Client-Version", "1.1.6");
            var res116 = await client.SendAsync(req116);
            res116.EnsureSuccessStatusCode();
            var dto116 = await res116.Content.ReadFromJsonAsync<ReleaseManifestDto>(WebJson);
            Assert.Equal("1.1.6", dto116!.Version);

            // Modern 1.1.8 client advertising its version header receives the safe channel 1.1.9 feed
            using var req118 = new HttpRequestMessage(HttpMethod.Get, "/api/updates/latest");
            req118.Headers.Add("X-LeoAccess-Client-Version", "1.1.8");
            var res118 = await client.SendAsync(req118);
            res118.EnsureSuccessStatusCode();
            var dto118 = await res118.Content.ReadFromJsonAsync<ReleaseManifestDto>(WebJson);
            Assert.Equal("1.1.9", dto118!.Version);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
