using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Updates;
using LeoAccess.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class StageDHostUpdateTests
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

    private static string StageFakeHostUpdatePackage(string directory, string version, out string zipSha256, out long zipBytes)
    {
        Directory.CreateDirectory(directory);
        var payloadContentDir = Path.Combine(Path.GetTempPath(), $"leoaccess-staged-payload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(payloadContentDir);
        try
        {
            File.WriteAllText(Path.Combine(payloadContentDir, "LeoAccess.Host.Agent.exe"), $"FAKE-EXE-{version}");
            File.WriteAllText(Path.Combine(payloadContentDir, "version.txt"), version);

            var zipPath = Path.Combine(directory, "LeoAccess.Host.Agent.zip");
            if (File.Exists(zipPath)) File.Delete(zipPath);
            ZipFile.CreateFromDirectory(payloadContentDir, zipPath);

            zipBytes = new FileInfo(zipPath).Length;
            zipSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zipPath))).ToLowerInvariant();

            var manifestJson = JsonSerializer.Serialize(new
            {
                fileName = "LeoAccess.Host.Agent.zip",
                version,
                minControllerVersion = "1.1.0",
                minimumOsBuild = "17763",
                runtime = "win-x64",
                sizeBytes = zipBytes,
                sha256 = zipSha256,
                generatedAtUtc = DateTimeOffset.UtcNow.ToString("O")
            });
            File.WriteAllText(Path.Combine(directory, "host-agent-manifest.json"), manifestJson);
            return zipPath;
        }
        finally
        {
            try { Directory.Delete(payloadContentDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task HostUpdateEndpoints_NotifyOnlineHosts_AndUpdateReconnectingOfflineHost_AndPreserveRegistration()
    {
        var tempStageDir = Path.Combine(Path.GetTempPath(), $"leoaccess-host-stage-{Guid.NewGuid():N}");
        StageFakeHostUpdatePackage(tempStageDir, "1.2.0", out var expectedSha, out var expectedBytes);

        try
        {
            await using var baseFactory = new BackendTestFactory(turnConfigured: false);
            using var factory = baseFactory.WithWebHostBuilder(b => b.UseSetting("HostInstaller:Directory", tempStageDir));

            using var adminClient = factory.CreateClient();
            using var devClient = factory.CreateClient();
            using var anonClient = factory.CreateClient();

            var setupRes = await adminClient.PostAsJsonAsync(
                "/api/auth/setup",
                new AdminSetupRequestDto("admin-staged@leoaccess.local", "StageD Admin", "StrongPass#2026!"),
                WebJson);
            setupRes.EnsureSuccessStatusCode();
            var adminAuth = (await setupRes.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
            adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);

            // Anonymous calls to authenticated host update feed/package must be rejected
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync("/api/updates/host/latest")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync("/api/updates/host/package")).StatusCode);

            // Enrol and approve an older host (1.1.6)
            var invRes = await adminClient.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
                TargetDeviceName: "UPDATE-HOST-01",
                ExpiresInMinutes: 60,
                AutoApprove: true,
                EnableUnattended: true,
                GrantedPermissions: DevicePermissionBundles.FullStealth,
                LinkName: "StageD Invite"), WebJson);
            invRes.EnsureSuccessStatusCode();
            var inv = (await invRes.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

            var (key, pub) = CreateKeyPair();
            using var _ = key;
            var enrolRes = await anonClient.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
                "UPDATE-HOST-01",
                "Windows 11",
                "1.1.6",
                pub,
                inv.RawToken,
                new DeviceCapabilitiesDto(1, true, true, "VP8", false, true),
                MachineHardwareId: "hw-staged-01"), WebJson);
            Assert.Equal(HttpStatusCode.Created, enrolRes.StatusCode);
            var device = (await enrolRes.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
            Assert.True(device.IsApproved);

            var devAuth = await AuthenticateDeviceAsync(devClient, device.Id, key);
            devClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", devAuth.AccessToken);

            // 1. Offline/reconnecting host connects to SignalR -> immediately receives HostUpdateAvailable because AppVersion (1.1.6) < 1.2.0
            var initialNoticeTcs = new TaskCompletionSource<HostUpdateNotificationDto>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var hostHub = new HubConnectionBuilder()
                .WithUrl(new Uri(factory.Server.BaseAddress, "/hubs/signalling"), opt =>
                {
                    opt.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                    opt.AccessTokenProvider = () => Task.FromResult<string?>(devAuth.AccessToken);
                })
                .AddJsonProtocol(opt => opt.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
                .Build();

            hostHub.On<HostUpdateNotificationDto>("HostUpdateAvailable", n => initialNoticeTcs.TrySetResult(n));
            await hostHub.StartAsync();

            var initialNotice = await initialNoticeTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("1.2.0", initialNotice.Version);
            Assert.Equal(expectedSha, initialNotice.Sha256);
            Assert.Equal(expectedBytes, initialNotice.ExpectedBytes);

            // 2. Host checks feed and downloads/verifies/stages via ReleaseUpdateService cleanly over TestServer HttpClient
            var updateService = new ReleaseUpdateService(devClient, allowInsecureLoopbackForTesting: true);
            var feedUrl = new Uri(factory.Server.BaseAddress, "/api/updates/host/latest").ToString();
            var check = await updateService.CheckForUpdateAsync(feedUrl, "1.1.6", CancellationToken.None);
            Assert.True(check.UpdateAvailable, check.UserMessage);
            Assert.NotNull(check.Manifest);
            Assert.Equal("1.2.0", check.Manifest!.Version);

            var staged = await updateService.DownloadAndStageUpdateAsync(
                check.Manifest,
                "LeoAccess.Host.Agent.exe",
                progress: null,
                CancellationToken.None);
            Assert.True(staged.Success, staged.Message);
            Assert.NotNull(staged.PayloadDirectory);
            Assert.True(File.Exists(Path.Combine(staged.PayloadDirectory!, "LeoAccess.Host.Agent.exe")));
            if (!string.IsNullOrWhiteSpace(staged.StagingRoot) && Directory.Exists(staged.StagingRoot))
                Directory.Delete(staged.StagingRoot, recursive: true);

            // 3. Admin notifies connected hosts when a newer release (1.2.1) is staged
            StageFakeHostUpdatePackage(tempStageDir, "1.2.1", out var sha121, out var _);
            var pushNoticeTcs = new TaskCompletionSource<HostUpdateNotificationDto>(TaskCreationOptions.RunContinuationsAsynchronously);
            hostHub.Remove("HostUpdateAvailable");
            hostHub.On<HostUpdateNotificationDto>("HostUpdateAvailable", n => pushNoticeTcs.TrySetResult(n));

            var notifyRes = await adminClient.PostAsync("/api/updates/host/notify", null);
            notifyRes.EnsureSuccessStatusCode();

            var pushedNotice = await pushNoticeTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("1.2.1", pushedNotice.Version);
            Assert.Equal(sha121, pushedNotice.Sha256);

            // 4. Updated host reports new AppVersion -> device record preserves DeviceId, identity key fingerprint, permissions & unattended state
            var statusRes = await devClient.PatchAsJsonAsync(
                $"/api/devices/{device.Id}/status",
                new UpdateDeviceStatusDto(DeviceStatus.Online, PowerState: "Awake", AppVersion: "1.2.1"),
                WebJson);
            statusRes.EnsureSuccessStatusCode();
            var updatedDevice = (await statusRes.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
            Assert.Equal(device.Id, updatedDevice.Id);
            Assert.Equal("1.2.1", updatedDevice.AppVersion);
            // A binary update may only change the reported version; administrator approval
            // must survive the restart and must never be inferred again from an invitation.
            Assert.True(updatedDevice.IsApproved);
            Assert.Equal(device.PublicKeyFingerprint, updatedDevice.PublicKeyFingerprint);
            Assert.Equal(device.ConsentedPermissions, updatedDevice.ConsentedPermissions);
            Assert.Equal(device.ConsentedUnattendedAccess, updatedDevice.ConsentedUnattendedAccess);
        }
        finally
        {
            try { Directory.Delete(tempStageDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void VersionCompatibilityHelper_DistinguishesCompatibleMinorDiffs_FromBreakingMajorChanges()
    {
        var same = VersionCompatibilityHelper.Evaluate("1.1.6", "1.1.6");
        Assert.True(same.IsCompatible);
        Assert.False(same.UpdateRecommended);

        var minorBehind = VersionCompatibilityHelper.Evaluate("1.2.0", "1.1.6");
        Assert.True(minorBehind.IsCompatible);
        Assert.True(minorBehind.UpdateRecommended);
        Assert.False(string.IsNullOrWhiteSpace(minorBehind.WarningMessage));

        var majorMismatch = VersionCompatibilityHelper.Evaluate("2.0.0", "1.9.5");
        Assert.False(majorMismatch.IsCompatible);
        Assert.True(majorMismatch.UpdateRecommended);
    }

    [Fact]
    public async Task HostUpdateEndpoints_RejectMissingInvalidOrMismatchedVersions_NeverFallingBackToBackendVersion()
    {
        var tempStageDir = Path.Combine(Path.GetTempPath(), $"leoaccess-host-strictver-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempStageDir);

        static byte[] BuildMinimalPeWithVersion(int major, int minor, int patch)
        {
            // Minimal valid PE with a single .rsrc section carrying VS_FIXEDFILEINFO + LeoAccess.Host.Agent marker.
            const int eLfaNew = 0x80;
            const int optSize = 0x70;
            const int secOffset = eLfaNew + 24 + optSize;
            const int rsrcRawPtr = 0x200;
            var rsrcData = new byte[512];
            rsrcData[0] = 0xBD; rsrcData[1] = 0x04; rsrcData[2] = 0xEF; rsrcData[3] = 0xFE;
            uint verMs = ((uint)major << 16) | (uint)minor;
            uint verLs = ((uint)patch << 16);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(rsrcData.AsSpan(8, 4), verMs);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(rsrcData.AsSpan(12, 4), verLs);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(rsrcData.AsSpan(16, 4), verMs);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(rsrcData.AsSpan(20, 4), verLs);
            var marker = System.Text.Encoding.Unicode.GetBytes("OriginalFilename\0LeoAccess.Host.Agent.dll\0ProductName\0Leo Access\0");
            Buffer.BlockCopy(marker, 0, rsrcData, 64, marker.Length);

            var pe = new byte[rsrcRawPtr + rsrcData.Length];
            pe[0] = (byte)'M'; pe[1] = (byte)'Z';
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(0x3C, 4), eLfaNew);
            pe[eLfaNew] = (byte)'P'; pe[eLfaNew + 1] = (byte)'E';
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(eLfaNew + 6, 2), 1);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(eLfaNew + 20, 2), optSize);
            var secName = System.Text.Encoding.ASCII.GetBytes(".rsrc\0\0\0");
            Buffer.BlockCopy(secName, 0, pe, secOffset, 8);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(secOffset + 16, 4), (uint)rsrcData.Length);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(secOffset + 20, 4), rsrcRawPtr);
            Buffer.BlockCopy(rsrcData, 0, pe, rsrcRawPtr, rsrcData.Length);
            return pe;
        }

        static (string Sha, long Bytes) WritePeZipAndManifest(string dir, int peMaj, int peMin, int pePatch, string? manifestVersion, string? minCtrl = "1.1.9")
        {
            var zipPath = Path.Combine(dir, "LeoAccess.Host.Agent.zip");
            if (File.Exists(zipPath)) File.Delete(zipPath);
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("LeoAccess.Host.Agent.exe", CompressionLevel.NoCompression);
                using var s = entry.Open();
                var peBytes = BuildMinimalPeWithVersion(peMaj, peMin, pePatch);
                s.Write(peBytes, 0, peBytes.Length);
            }
            var rawZip = File.ReadAllBytes(zipPath);
            var sha = Convert.ToHexString(SHA256.HashData(rawZip)).ToLowerInvariant();
            var manifestPath = Path.Combine(dir, "host-agent-manifest.json");
            var obj = new Dictionary<string, object?>
            {
                ["fileName"] = "LeoAccess.Host.Agent.zip",
                ["runtime"] = "win-x64",
                ["sizeBytes"] = rawZip.LongLength,
                ["sha256"] = sha,
                ["minimumOsBuild"] = "17763",
                ["generatedAtUtc"] = DateTimeOffset.UtcNow.ToString("O")
            };
            if (manifestVersion is not null)
                obj["version"] = manifestVersion;
            if (minCtrl is not null)
                obj["minControllerVersion"] = minCtrl;
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(obj));
            // Bump last write time so cache checks never alias within the same filesystem tick.
            var tick = DateTime.UtcNow.AddSeconds(Random.Shared.Next(10, 500));
            File.SetLastWriteTimeUtc(manifestPath, tick);
            File.SetLastWriteTimeUtc(zipPath, tick);
            return (sha, rawZip.LongLength);
        }

        try
        {
            await using var baseFactory = new BackendTestFactory(turnConfigured: false);
            using var factory = baseFactory.WithWebHostBuilder(b => b.UseSetting("HostInstaller:Directory", tempStageDir));
            using var adminClient = factory.CreateClient();

            var setupRes = await adminClient.PostAsJsonAsync(
                "/api/auth/setup",
                new AdminSetupRequestDto("strict-host-ver@leoaccess.local", "Strict Admin", "StrongPass#2026!"),
                WebJson);
            setupRes.EnsureSuccessStatusCode();
            var adminAuth = (await setupRes.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
            adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);

            // 1. Missing version in manifest (the exact production 1.1.6 bug) -> MUST return 503, NEVER Backend version!
            WritePeZipAndManifest(tempStageDir, 1, 1, 6, manifestVersion: null);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await adminClient.GetAsync("/api/updates/host/latest")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await adminClient.GetAsync("/api/updates/host/package")).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await adminClient.GetAsync("/api/downloads/host-agent/manifest")).StatusCode);

            // 2. Invalid/malformed version string -> MUST return 503!
            WritePeZipAndManifest(tempStageDir, 1, 1, 9, manifestVersion: "not-a-semver");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await adminClient.GetAsync("/api/updates/host/latest")).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await adminClient.GetAsync("/api/downloads/host-agent/manifest")).StatusCode);

            // 3. Invalid minControllerVersion -> MUST return 503!
            WritePeZipAndManifest(tempStageDir, 1, 1, 9, manifestVersion: "1.1.9", minCtrl: "bad-ctrl");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await adminClient.GetAsync("/api/updates/host/latest")).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await adminClient.GetAsync("/api/downloads/host-agent/manifest")).StatusCode);

            // 4. Manifest claims 1.1.9 while PE executable inside zip is 1.1.6 -> MUST refuse to serve (503 / 404)!
            WritePeZipAndManifest(tempStageDir, 1, 1, 6, manifestVersion: "1.1.9", minCtrl: "1.1.9");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await adminClient.GetAsync("/api/updates/host/latest")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await adminClient.GetAsync("/api/updates/host/package")).StatusCode);

            // 5. Valid 1.1.9 PE executable + matching 1.1.9 manifest + 1.1.9 minControllerVersion -> 200 OK & serves exact bytes!
            var (validSha, validBytes) = WritePeZipAndManifest(tempStageDir, 1, 1, 9, manifestVersion: "1.1.9", minCtrl: "1.1.9");
            var latestRes = await adminClient.GetAsync("/api/updates/host/latest");
            Assert.Equal(HttpStatusCode.OK, latestRes.StatusCode);
            var latestDto = (await latestRes.Content.ReadFromJsonAsync<ReleaseManifestDto>(WebJson))!;
            Assert.Equal("1.1.9", latestDto.Version);
            Assert.Equal(validSha, latestDto.Sha256);
            Assert.Equal(validBytes, latestDto.ExpectedBytes);
            Assert.Contains("1.1.9+", latestDto.ReleaseNotes);

            var pkgRes = await adminClient.GetAsync("/api/updates/host/package");
            Assert.Equal(HttpStatusCode.OK, pkgRes.StatusCode);
            var downloadedBytes = await pkgRes.Content.ReadAsByteArrayAsync();
            Assert.Equal(validBytes, downloadedBytes.LongLength);
            Assert.Equal(validSha, Convert.ToHexString(SHA256.HashData(downloadedBytes)).ToLowerInvariant());

            var dlManifestRes = await adminClient.GetAsync("/api/downloads/host-agent/manifest");
            Assert.Equal(HttpStatusCode.OK, dlManifestRes.StatusCode);
            var dlManifest = (await dlManifestRes.Content.ReadFromJsonAsync<HostAgentManifestDto>(WebJson))!;
            Assert.Equal("1.1.9", dlManifest.Version);
            Assert.Equal("1.1.9", dlManifest.MinControllerVersion);
            Assert.Equal(validSha, dlManifest.Sha256);
        }
        finally
        {
            try { Directory.Delete(tempStageDir, recursive: true); } catch { }
        }
    }
}
