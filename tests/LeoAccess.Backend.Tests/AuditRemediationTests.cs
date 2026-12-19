using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Updates;
using LeoAccess.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class AuditRemediationTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public void ReleaseManifest_ValidatesHashAndByteCountAgainstActualPackage()
    {
        var root = CreateTempDirectory();
        try
        {
            var package = Path.Combine(root, "ControllerUpdate.zip");
            File.WriteAllBytes(package, CreateBytes(4096, seed: 7));
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(package))).ToLowerInvariant();
            var manifest = new ReleaseManifestDto(
                "LeoAccess.Controller", "1.1.9.9", "17763",
                "/api/downloads/controller/update-package",
                hash, new FileInfo(package).Length, "test", false, DateTimeOffset.UtcNow);
            var manifestPath = Path.Combine(root, "latest.json");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, WebJson));

            var service = new ReleaseManifestIntegrityService();
            Assert.True(service.TryLoadValidated(manifestPath, package, null, out var loaded, out var error), error);
            Assert.Equal("1.1.9.9", loaded!.Version);

            // Flip one byte without changing the length so the hash check is exercised.
            var bytes = File.ReadAllBytes(package);
            bytes[0] ^= 0xFF;
            File.WriteAllBytes(package, bytes);
            File.SetLastWriteTimeUtc(package, DateTime.UtcNow.AddSeconds(2));
            Assert.False(service.TryLoadValidated(manifestPath, package, null, out _, out var mismatch));
            Assert.Contains("SHA-256", mismatch, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReleaseManifest_RejectsMissingHashOrByteCount()
    {
        var root = CreateTempDirectory();
        try
        {
            var package = Path.Combine(root, "ControllerUpdate.zip");
            File.WriteAllBytes(package, CreateBytes(512, seed: 21));
            var manifestPath = Path.Combine(root, "latest.json");
            var missing = new ReleaseManifestDto(
                "LeoAccess.Controller", "1.1.9.9", "17763", "/x", string.Empty, 0,
                "test", false, DateTimeOffset.UtcNow);
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(missing, WebJson));
            var service = new ReleaseManifestIntegrityService();
            Assert.False(service.TryLoadValidated(manifestPath, package, null, out _, out var error));
            Assert.Contains("byte count", error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReleaseManifest_CachedHashInvalidatesWhenPackageChanges()
    {
        var root = CreateTempDirectory();
        var package = Path.Combine(root, "ControllerSetup.zip");
        try
        {
            File.WriteAllBytes(package, CreateBytes(1024, seed: 3));
            var service = new ReleaseManifestIntegrityService();
            var first = service.GetSha256Cached(package);
            Assert.Equal(first, service.GetSha256Cached(package));

            File.WriteAllBytes(package, CreateBytes(1024, seed: 4));
            File.SetLastWriteTimeUtc(package, DateTime.UtcNow.AddSeconds(2));
            Assert.NotEqual(first, service.GetSha256Cached(package));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void HostArchive_AllowlistExcludesBackupsSymbolsAndHistoricalArchives()
    {
        var root = CreateTempDirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Payload", "runtimes"));
            Directory.CreateDirectory(Path.Combine(root, "agent-archives"));
            File.WriteAllBytes(Path.Combine(root, "LeoAccess.Host.Installer.exe"), CreateBytes(128, 1));
            File.WriteAllBytes(Path.Combine(root, "host-package-manifest.json"), CreateBytes(64, 2));
            File.WriteAllBytes(Path.Combine(root, "Payload", "runtime.dll"), CreateBytes(512, 3));
            File.WriteAllBytes(Path.Combine(root, "Payload", "runtimes", "native.dll"), CreateBytes(512, 4));
            File.WriteAllBytes(Path.Combine(root, "Payload", "debug.pdb"), CreateBytes(2048, 5));
            File.WriteAllBytes(Path.Combine(root, "LeoAccess.Host.Agent.zip.bak-1195"), CreateBytes(2048, 6));
            File.WriteAllBytes(Path.Combine(root, "agent-archives", "old.zip"), CreateBytes(2048, 7));
            File.WriteAllBytes(Path.Combine(root, "Unrelated.exe"), CreateBytes(2048, 8));

            var entries = HostPackageArchive.SelectEntries(root);
            var names = entries.Select(e => e.EntryName).ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.Contains("LeoAccess.Host.Installer.exe", names);
            Assert.Contains("host-package-manifest.json", names);
            Assert.Contains("Payload/runtime.dll", names);
            Assert.Contains("Payload/runtimes/native.dll", names);
            Assert.DoesNotContain(names, name => name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(names, name => name.Contains("bak-", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(names, name => name.Contains("agent-archives", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain("Unrelated.exe", names);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task HostArchive_StreamsConcurrentPackagesWithoutSharedState()
    {
        var root = CreateTempDirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Payload"));
            for (var i = 0; i < 4; i++)
                File.WriteAllBytes(Path.Combine(root, "Payload", $"runtime-{i}.dll"), CreateBytes(64 * 1024, i + 1));
            File.WriteAllBytes(Path.Combine(root, "LeoAccess.Host.Installer.exe"), CreateBytes(32 * 1024, 9));

            var entries = HostPackageArchive.SelectEntries(root);
            var tasks = Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
            {
                var zip = StreamingZipBuilder.CreateTempZip(entries, CancellationToken.None);
                try
                {
                    using var archive = ZipFile.OpenRead(zip);
                    Assert.Contains(archive.Entries, e => e.FullName == "LeoAccess.Host.Installer.exe");
                    Assert.Contains(archive.Entries, e => e.FullName == "Payload/runtime-0.dll");
                    Assert.Equal(5, archive.Entries.Count);
                }
                finally
                {
                    StreamingZipBuilder.TryDelete(zip);
                }
            })).ToArray();

            await Task.WhenAll(tasks);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void StreamingZip_DeletesTemporaryFileWhenCancelled()
    {
        var root = CreateTempDirectory();
        try
        {
            var source = Path.Combine(root, "LeoAccess.Host.Installer.exe");
            File.WriteAllBytes(source, CreateBytes(1024 * 1024, 11));
            var entries = new[] { new PackageFileEntry(source, "LeoAccess.Host.Installer.exe") };
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Assert.Throws<OperationCanceledException>(() =>
                StreamingZipBuilder.CreateTempZip(entries, cts.Token));

            var leftovers = Directory.EnumerateFiles(Path.GetTempPath(), "leoaccess-package-*.zip").Count();
            Assert.True(leftovers < 50, $"Unexpected package temp file accumulation: {leftovers}.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task HealthStorage_ReportsFreeSpaceAndThresholds()
    {
        await using var factory = new BackendTestFactory(turnConfigured: false);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/health/storage");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.True(root.GetProperty("totalBytes").GetInt64() > 0);
        Assert.True(root.GetProperty("freeBytes").GetInt64() >= 0);
        Assert.Contains(root.GetProperty("status").GetString(), new[] { "ok", "warning", "critical", "unknown" });
        Assert.InRange(root.GetProperty("warningFreePercent").GetInt32(), 1, 99);
        Assert.InRange(root.GetProperty("criticalFreePercent").GetInt32(), 1, 99);
    }

    [Fact]
    public async Task OpenAccount_UsesNonceBasedCspAndSecurityHeaders()
    {
        await using var factory = new BackendTestFactory(turnConfigured: false);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/open/account?target=account");
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("script-src 'nonce-", csp, StringComparison.Ordinal);
        Assert.Contains("object-src", csp, StringComparison.OrdinalIgnoreCase);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("nonce=", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://169.254.169.254")]
    [InlineData("https://10.0.0.5")]
    [InlineData("https://192.168.1.20")]
    [InlineData("https://metadata.google.internal")]
    [InlineData("https://[fc00::1]")]
    [InlineData("https://[fd12:3456:789a::1]")]
    [InlineData("https://[::ffff:10.0.0.5]")]
    public void ServerMigration_RejectsPrivateAndMetadataTargets(string url)
    {
        Assert.False(ServerMigrationService.TryValidateEndpointUrl(
            url, allowHttpLoopback: false, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void ServerMigration_AllowsPublicHttpsAndDevelopmentLoopback()
    {
        Assert.True(ServerMigrationService.TryValidateEndpointUrl(
            "https://rdp-next.example.com", allowHttpLoopback: false, out _, out _));
        Assert.True(ServerMigrationService.TryValidateEndpointUrl(
            "http://localhost:5099", allowHttpLoopback: true, out _, out _));
    }

    [Fact]
    public async Task UsersController_AllowsOwnPermissionSelection_ButKeepsAdminEndpointsAdminOnly()
    {
        await using var factory = new BackendTestFactory(turnConfigured: false);
        using var adminClient = factory.CreateClient();
        var setup = await adminClient.PostAsJsonAsync("/api/auth/setup",
            new AdminSetupRequestDto("audit-admin@test.local", "Audit Admin", "AuditAdmin#2026"));
        setup.EnsureSuccessStatusCode();
        var adminAuth = (await setup.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        adminClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);

        var create = await adminClient.PostAsJsonAsync("/api/users",
            new CreateUserRequestDto("audit-controller@test.local", "Audit Controller",
                AppRoles.Controller, "AuditController#2026"), WebJson);
        create.EnsureSuccessStatusCode();
        var controller = (await create.Content.ReadFromJsonAsync<UserDto>(WebJson))!;

        var login = await adminClient.PostAsJsonAsync("/api/auth/login",
            new LoginRequestDto("audit-controller@test.local", "AuditController#2026"), WebJson);
        login.EnsureSuccessStatusCode();
        var controllerAuth = (await login.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;

        using var controllerClient = factory.CreateClient();
        controllerClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", controllerAuth.AccessToken);

        var self = await controllerClient.PutAsJsonAsync(
            $"/api/users/{controller.Id}/permission-selection",
            new UpdateUserPermissionSelectionDto(DevicePermission.None), WebJson);
        Assert.Equal(HttpStatusCode.OK, self.StatusCode);

        var list = await controllerClient.GetAsync("/api/users");
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);

        var other = await controllerClient.PutAsJsonAsync(
            $"/api/users/{adminAuth.UserId}/permission-selection",
            new UpdateUserPermissionSelectionDto(DevicePermission.None), WebJson);
        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
    }

    [Fact]
    public async Task StaleSessionCleanup_MeasuresGraceFromActualControllerDisconnect()
    {
        await using var factory = new BackendTestFactory(turnConfigured: false);
        var now = DateTimeOffset.UtcNow;
        var hostId = Guid.NewGuid();
        var freshSessionId = Guid.NewGuid();
        var oldSessionId = Guid.NewGuid();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Devices.Add(new DeviceEntity
            {
                Id = hostId,
                DisplayName = "AUDIT-HOST",
                OperatingSystem = "Windows 11",
                AppVersion = "1.3.32",
                Status = DeviceStatus.Online,
                IsApproved = true,
                IsRevoked = false,
                RegisteredAt = now.AddDays(-1),
                LastOnlineAt = now
            });

            foreach (var (sessionId, disconnectedAt) in new[]
                     {
                         (freshSessionId, now.AddSeconds(-10)),
                         (oldSessionId, now.AddMinutes(-10))
                     })
            {
                db.Sessions.Add(new SessionEntity
                {
                    Id = sessionId,
                    HostDeviceId = hostId,
                    ControllerUserId = Guid.NewGuid(),
                    ControllerDeviceId = Guid.NewGuid(),
                    ControllerDeviceName = "AUDIT-CONTROLLER",
                    State = SessionState.Connected,
                    CreatedAt = now.AddHours(-2),
                    ConnectedAt = now.AddHours(-2)
                });
                db.SessionEvents.Add(new SessionEventEntity
                {
                    Id = Guid.NewGuid(),
                    SessionId = sessionId,
                    PreviousState = SessionState.Connected,
                    NewState = SessionState.Connected,
                    ActorIdentity = "controller:disconnect",
                    Note = "Controller signalling connection closed.",
                    OccurredAt = disconnectedAt
                });
            }

            await db.SaveChangesAsync();
        }

        var cleanup = new StaleSessionCleanupService(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            factory.Services.GetRequiredService<SignallingConnectionTracker>(),
            factory.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(),
            NullLogger<StaleSessionCleanupService>.Instance);
        await cleanup.RunSweepAsync(now);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(SessionState.Connected, (await db.Sessions.SingleAsync(s => s.Id == freshSessionId)).State);
            Assert.Equal(SessionState.TimedOut, (await db.Sessions.SingleAsync(s => s.Id == oldSessionId)).State);
        }
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"leo-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static byte[] CreateBytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
