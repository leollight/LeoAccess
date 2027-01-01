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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class StageCRepeatInvitationsAndHistoryTests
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

    private static async Task<HttpStatusCode> TryAuthenticateDeviceAsync(HttpClient client, Guid deviceId, ECDsa key)
    {
        var chRes = await client.PostAsJsonAsync("/api/devices/challenge", new DeviceChallengeRequestDto(deviceId), WebJson);
        if (!chRes.IsSuccessStatusCode)
            return chRes.StatusCode;

        var ch = (await chRes.Content.ReadFromJsonAsync<DeviceChallengeDto>(WebJson))!;
        var sig = key.SignData(Convert.FromBase64String(ch.NonceBase64), HashAlgorithmName.SHA256);
        var authRes = await client.PostAsJsonAsync(
            "/api/devices/authenticate",
            new DeviceChallengeResponseDto(deviceId, ch.NonceBase64, Convert.ToBase64String(sig)),
            WebJson);
        return authRes.StatusCode;
    }

    [Fact]
    public async Task RepeatInvitation_IsAdoptedImmediately_AndSupersedesPriorInvitation()
    {
        await using var factory = new BackendTestFactory(turnConfigured: false);
        using var adminClient = factory.CreateClient();
        using var anonClient = factory.CreateClient();

        var setupRes = await adminClient.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("admin-immediate@leoaccess.local", "Immediate Admin", "StrongPass#2026!"),
            WebJson);
        setupRes.EnsureSuccessStatusCode();
        var auth = (await setupRes.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var inv1 = (await (await adminClient.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "IMMEDIATE-HOST",
            ExpiresInMinutes: 60,
            AutoApprove: true,
            EnableUnattended: true,
            GrantedPermissions: DevicePermissionBundles.FullStealth,
            LinkName: "Initial"))).Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var (key1, pub1) = CreateKeyPair();
        using var k1 = key1;
        var caps = new DeviceCapabilitiesDto(1, true, true, "VP8", false, true);
        var enrol1 = await anonClient.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "IMMEDIATE-HOST", "Windows 11", "1.1.6", pub1, inv1.RawToken, caps,
            MachineHardwareId: "hw-immediate-001"), WebJson);
        Assert.Equal(HttpStatusCode.Created, enrol1.StatusCode);
        var device = (await enrol1.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.True(device.IsApproved);

        var inv2 = (await (await adminClient.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "IMMEDIATE-HOST",
            ExpiresInMinutes: 60,
            AutoApprove: true,
            EnableUnattended: true,
            GrantedPermissions: DevicePermissionBundles.StandardRemoteControl,
            LinkKind: InvitationLinkKind.MicrosoftTeams,
            LinkName: "Teams Meeting"))).Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var (key2, pub2) = CreateKeyPair();
        using var k2 = key2;
        var enrol2 = await anonClient.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "IMMEDIATE-HOST", "Windows 11", "1.1.7", pub2, inv2.RawToken, caps,
            MachineHardwareId: "hw-immediate-001", ExistingDeviceId: device.Id), WebJson);
        Assert.Equal(HttpStatusCode.Created, enrol2.StatusCode);
        var adopted = (await enrol2.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;

        Assert.Equal(device.Id, adopted.Id);
        Assert.True(adopted.IsApproved);
        Assert.False(adopted.IsRepeatInvitationApproval);
        Assert.Null(adopted.PendingInvitationRequestId);
        Assert.Equal("Teams Meeting", adopted.DisplayName);
        Assert.Equal(DevicePermissionBundles.StandardRemoteControl, adopted.ConsentedPermissions);

        var pending = await adminClient.GetFromJsonAsync<List<DeviceDto>>("/api/devices/pending-invitation-requests", WebJson);
        Assert.Empty(pending!);

        var history = await adminClient.GetFromJsonAsync<List<HostInvitationRequestDto>>(
            $"/api/devices/{device.Id}/invitation-history", WebJson);
        Assert.NotNull(history);
        Assert.Contains(history!, h => h.EnrolmentTokenId == inv2.Invitation.Id && h.Status == HostInvitationRequestStatus.Approved);
        Assert.DoesNotContain(history!, h => h.Status == HostInvitationRequestStatus.PendingApproval && h.EnrolmentTokenId == inv2.Invitation.Id);

        // The newly adopted key authenticates; the old key remains valid so a running
        // Host never drops offline during the hand-off.
        Assert.Equal(HttpStatusCode.OK, await TryAuthenticateDeviceAsync(anonClient, device.Id, k2));
        Assert.Equal(HttpStatusCode.OK, await TryAuthenticateDeviceAsync(anonClient, device.Id, k1));

        // Renaming the Host propagates to invitation history and summary rows for the
        // same DeviceId without changing the identity.
        var renameRes = await adminClient.PatchAsJsonAsync(
            $"/api/devices/{device.Id}/rename",
            new RenameDeviceRequestDto("RENAMED-IMMEDIATE-HOST"),
            WebJson);
        Assert.Equal(HttpStatusCode.OK, renameRes.StatusCode);
        var renamed = (await renameRes.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.Equal("RENAMED-IMMEDIATE-HOST", renamed.DisplayName);
        Assert.Equal(device.Id, renamed.Id);

        var renamedHistory = await adminClient.GetFromJsonAsync<List<HostInvitationRequestDto>>(
            $"/api/devices/{device.Id}/invitation-history", WebJson);
        Assert.All(renamedHistory!, h => Assert.Equal("RENAMED-IMMEDIATE-HOST", h.DisplayName));

        var renamedInvitations = await adminClient.GetFromJsonAsync<List<InvitationSummaryDto>>(
            "/api/invitations", WebJson);
        Assert.Contains(renamedInvitations!,
            i => i.Id == inv2.Invitation.Id && i.TargetDeviceName == "RENAMED-IMMEDIATE-HOST");
    }

    [Fact]
    public async Task RepeatInvitation_StaysSeparateWhilePending_RejectKeepsActiveHost_ApproveReplacesAndPreservesFiles()
    {
        await using var factory = new BackendTestFactory(turnConfigured: false);
        using var adminClient = factory.CreateClient();
        using var anonClient = factory.CreateClient();

        var setupRes = await adminClient.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("admin-stagec@leoaccess.local", "StageC Admin", "StrongPass#2026!"),
            WebJson);
        setupRes.EnsureSuccessStatusCode();
        var auth = (await setupRes.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        // 1. Create initial invitation & enrol Host with Key 1
        var inv1Res = await adminClient.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "WORKSTATION-01",
            ExpiresInMinutes: 60,
            AutoApprove: false,
            EnableUnattended: false,
            GrantedPermissions: DevicePermissionBundles.FullStealth,
            LinkName: "Invite One"), WebJson);
        inv1Res.EnsureSuccessStatusCode();
        var inv1 = (await inv1Res.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var (key1, pub1) = CreateKeyPair();
        using var k1 = key1;
        var caps = new DeviceCapabilitiesDto(1, true, true, "VP8", false, true);
        const string hwId = "hw-stagec-unique-001";

        var enrol1Res = await anonClient.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "WORKSTATION-01",
            "Windows 11",
            "1.1.6",
            pub1,
            inv1.RawToken,
            caps,
            MachineHardwareId: hwId), WebJson);
        Assert.Equal(HttpStatusCode.Created, enrol1Res.StatusCode);
        var device1 = (await enrol1Res.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.False(device1.IsApproved);

        var approve1Res = await adminClient.PostAsync($"/api/devices/{device1.Id}/approve", null);
        approve1Res.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, await TryAuthenticateDeviceAsync(anonClient, device1.Id, k1));

        // Seed stored camera media + keylog entries on the approved device
        byte[] expectedSnapshot = [0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02, 0x03];
        byte[] expectedVideo = [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70];
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.DeviceCameraMedia.Add(new DeviceCameraMediaEntity
            {
                DeviceId = device1.Id,
                Snapshot = expectedSnapshot,
                Video = expectedVideo
            });
            db.Keystrokes.Add(new KeystrokeEntity
            {
                Id = Guid.NewGuid(),
                DeviceId = device1.Id,
                At = DateTimeOffset.UtcNow,
                Text = "preserved-keylog-entry",
                WindowTitle = "Notepad"
            });
            await db.SaveChangesAsync();
        }

        // 2. Submit repeat invitation with AutoApprove disabled so it awaits approval again.
        var inv2Res = await adminClient.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "WORKSTATION-01",
            ExpiresInMinutes: 60,
            AutoApprove: false,
            EnableUnattended: true,
            GrantedPermissions: DevicePermissionBundles.StandardRemoteControl,
            LinkName: "Invite Two"), WebJson);
        inv2Res.EnsureSuccessStatusCode();
        var inv2 = (await inv2Res.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var (key2, pub2) = CreateKeyPair();
        using var k2 = key2;
        var enrol2Res = await anonClient.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "WORKSTATION-01",
            "Windows 11",
            "1.1.6",
            pub2,
            inv2.RawToken,
            caps,
            MachineHardwareId: hwId,
            ExistingDeviceId: device1.Id), WebJson);
        Assert.Equal(HttpStatusCode.Created, enrol2Res.StatusCode);
        var repeatPending = (await enrol2Res.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.Equal(device1.Id, repeatPending.Id);
        Assert.True(repeatPending.IsRepeatInvitationApproval);
        Assert.NotNull(repeatPending.PendingInvitationRequestId);
        var req2Id = repeatPending.PendingInvitationRequestId!.Value;

        // Pending repeat request surfaces in Awaiting Approval queue
        var pendingQueue = await adminClient.GetFromJsonAsync<List<DeviceDto>>("/api/devices/pending-invitation-requests", WebJson);
        Assert.NotNull(pendingQueue);
        var queued2 = Assert.Single(pendingQueue!);
        Assert.Equal(req2Id, queued2.PendingInvitationRequestId);
        Assert.Equal(DeviceStatus.PendingApproval, queued2.Status);
        Assert.Equal("Invite Two", queued2.EnrolmentLinkName);

        // Existing approved device stays operational with NO duplicate records and Key 1 still works!
        var devicesList = await adminClient.GetFromJsonAsync<List<DeviceDto>>("/api/devices", WebJson);
        var activeDevice = Assert.Single(devicesList!);
        Assert.Equal(device1.Id, activeDevice.Id);
        Assert.True(activeDevice.IsApproved);
        Assert.False(activeDevice.IsRevoked);
        Assert.Equal(HttpStatusCode.OK, await TryAuthenticateDeviceAsync(anonClient, device1.Id, k1));
        Assert.NotEqual(HttpStatusCode.OK, await TryAuthenticateDeviceAsync(anonClient, device1.Id, k2));

        // 3. Reject repeat invitation -> existing approved computer & Key 1 stay completely active!
        var reject2Res = await adminClient.PostAsync($"/api/devices/{device1.Id}/invitation-requests/{req2Id}/reject", null);
        reject2Res.EnsureSuccessStatusCode();
        var rejectedDto = (await reject2Res.Content.ReadFromJsonAsync<HostInvitationRequestDto>(WebJson))!;
        Assert.Equal(HostInvitationRequestStatus.Rejected, rejectedDto.Status);

        var pendingAfterReject = await adminClient.GetFromJsonAsync<List<DeviceDto>>("/api/devices/pending-invitation-requests", WebJson);
        Assert.Empty(pendingAfterReject!);
        Assert.Equal(HttpStatusCode.OK, await TryAuthenticateDeviceAsync(anonClient, device1.Id, k1));

        // 4. Submit Invitation #3 & Approve -> replaces active invitation, updates key/permissions, preserves ID & files!
        var inv3Res = await adminClient.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "WORKSTATION-01-RENAMED",
            ExpiresInMinutes: 60,
            AutoApprove: false,
            EnableUnattended: true,
            GrantedPermissions: DevicePermissionBundles.StandardControl,
            LinkName: "Invite Three"), WebJson);
        inv3Res.EnsureSuccessStatusCode();
        var inv3 = (await inv3Res.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var (key3, pub3) = CreateKeyPair();
        using var k3 = key3;
        var enrol3Res = await anonClient.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "WORKSTATION-01-RENAMED",
            "Windows 11",
            "1.1.7",
            pub3,
            inv3.RawToken,
            caps,
            MachineHardwareId: hwId,
            ExistingDeviceId: device1.Id), WebJson);
        Assert.Equal(HttpStatusCode.Created, enrol3Res.StatusCode);
        var repeatPending3 = (await enrol3Res.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        var req3Id = repeatPending3.PendingInvitationRequestId!.Value;

        var approve3Res = await adminClient.PostAsync($"/api/devices/{device1.Id}/invitation-requests/{req3Id}/approve", null);
        approve3Res.EnsureSuccessStatusCode();
        var approved3 = (await approve3Res.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.Equal(device1.Id, approved3.Id);
        Assert.True(approved3.IsApproved);
        Assert.True(approved3.UnattendedAccessEnabled);
        Assert.Equal(DevicePermissionBundles.StandardControl, approved3.ConsentedPermissions);
        Assert.Equal("Invite Three", approved3.EnrolmentLinkName);

        // New Key 3 now authenticates; the machine service's established Key 1 remains valid so
        // it can keep reconnecting after the repeat invitation; still 1 device row!
        Assert.Equal(HttpStatusCode.OK, await TryAuthenticateDeviceAsync(anonClient, device1.Id, k3));
        Assert.Equal(HttpStatusCode.OK, await TryAuthenticateDeviceAsync(anonClient, device1.Id, k1));

        var finalDevices = await adminClient.GetFromJsonAsync<List<DeviceDto>>("/api/devices", WebJson);
        Assert.Single(finalDevices!);

        // Verify stored camera media & keylog files on device1.Id were NOT modified or deleted!
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var media = await db.DeviceCameraMedia.AsNoTracking().SingleAsync(m => m.DeviceId == device1.Id);
            Assert.Equal(expectedSnapshot, media.Snapshot);
            Assert.Equal(expectedVideo, media.Video);

            var strokes = await db.Keystrokes.AsNoTracking().Where(k => k.DeviceId == device1.Id).ToListAsync();
            var stroke = Assert.Single(strokes);
            Assert.Equal("preserved-keylog-entry", stroke.Text);
        }

        // Verify full per-invitation history is preserved and distinct across all 3 successive invitations
        var history = await adminClient.GetFromJsonAsync<List<HostInvitationRequestDto>>($"/api/devices/{device1.Id}/invitation-history", WebJson);
        Assert.NotNull(history);
        Assert.Equal(3, history!.Count);
        Assert.Equal(inv3.Invitation.Id, history[0].EnrolmentTokenId);
        Assert.Equal(HostInvitationRequestStatus.Approved, history[0].Status);
        Assert.True(history[0].IsRepeatInvitation);

        Assert.Equal(inv2.Invitation.Id, history[1].EnrolmentTokenId);
        Assert.Equal(HostInvitationRequestStatus.Rejected, history[1].Status);
        Assert.True(history[1].IsRepeatInvitation);

        Assert.Equal(inv1.Invitation.Id, history[2].EnrolmentTokenId);
        Assert.Equal(HostInvitationRequestStatus.Approved, history[2].Status);
        Assert.False(history[2].IsRepeatInvitation);
    }

    [Fact]
    public async Task ApprovingDevice_RoutesPendingRepeatInvitationThroughFullKeyRotation()
    {
        await using var factory = new BackendTestFactory(turnConfigured: false);
        using var adminClient = factory.CreateClient();
        using var anonClient = factory.CreateClient();

        var setupRes = await adminClient.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("admin-stagec-approve@leoaccess.local", "StageC Admin", "StrongPass#2026!"),
            WebJson);
        setupRes.EnsureSuccessStatusCode();
        var auth = (await setupRes.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var inv1Res = await adminClient.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "WORKSTATION-APPROVE",
            ExpiresInMinutes: 60,
            AutoApprove: false,
            EnableUnattended: false,
            GrantedPermissions: DevicePermissionBundles.FullStealth,
            LinkName: "Initial"), WebJson);
        inv1Res.EnsureSuccessStatusCode();
        var inv1 = (await inv1Res.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var (key1, pub1) = CreateKeyPair();
        using var k1 = key1;
        var caps = new DeviceCapabilitiesDto(1, true, true, "VP8", false, true);
        const string hwId = "hw-stagec-approve-001";

        var enrol1Res = await anonClient.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "WORKSTATION-APPROVE",
            "Windows 11",
            "1.1.6",
            pub1,
            inv1.RawToken,
            caps,
            MachineHardwareId: hwId), WebJson);
        Assert.Equal(HttpStatusCode.Created, enrol1Res.StatusCode);
        var device = (await enrol1Res.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        (await adminClient.PostAsync($"/api/devices/{device.Id}/approve", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, await TryAuthenticateDeviceAsync(anonClient, device.Id, k1));

        // A repeat invitation with AutoApprove disabled creates a pending request and leaves Key 1 active.
        var inv2Res = await adminClient.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "WORKSTATION-APPROVE",
            ExpiresInMinutes: 60,
            AutoApprove: false,
            EnableUnattended: true,
            GrantedPermissions: DevicePermissionBundles.StandardRemoteControl,
            LinkName: "Repeat"), WebJson);
        inv2Res.EnsureSuccessStatusCode();
        var inv2 = (await inv2Res.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var (key2, pub2) = CreateKeyPair();
        using var k2 = key2;
        var enrol2Res = await anonClient.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "WORKSTATION-APPROVE",
            "Windows 11",
            "1.1.9",
            pub2,
            inv2.RawToken,
            caps,
            MachineHardwareId: hwId,
            ExistingDeviceId: device.Id), WebJson);
        Assert.Equal(HttpStatusCode.Created, enrol2Res.StatusCode);
        var repeatPending = (await enrol2Res.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.True(repeatPending.IsRepeatInvitationApproval);
        var requestId = repeatPending.PendingInvitationRequestId!.Value;
        Assert.Equal(HttpStatusCode.OK, await TryAuthenticateDeviceAsync(anonClient, device.Id, k1));
        Assert.NotEqual(HttpStatusCode.OK, await TryAuthenticateDeviceAsync(anonClient, device.Id, k2));

        // Legacy/ambiguous path: approving the device must fully resolve the repeat request,
        // rotate the key, and apply the proposed metadata rather than half-approving it.
        var approveRes = await adminClient.PostAsync($"/api/devices/{device.Id}/approve", null);
        approveRes.EnsureSuccessStatusCode();
        var approved = (await approveRes.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.Equal(device.Id, approved.Id);
        Assert.True(approved.IsApproved);
        Assert.Equal("1.1.9", approved.AppVersion);
        Assert.Equal(DevicePermissionBundles.StandardRemoteControl, approved.ConsentedPermissions);

        Assert.Equal(HttpStatusCode.OK, await TryAuthenticateDeviceAsync(anonClient, device.Id, k2));
        // The established machine-service key remains valid alongside the new key.
        Assert.Equal(HttpStatusCode.OK, await TryAuthenticateDeviceAsync(anonClient, device.Id, k1));

        var history = await adminClient.GetFromJsonAsync<List<HostInvitationRequestDto>>(
            $"/api/devices/{device.Id}/invitation-history", WebJson);
        Assert.NotNull(history);
        Assert.Equal(requestId, history![0].Id);
        Assert.Equal(HostInvitationRequestStatus.Approved, history[0].Status);
        Assert.True(history[0].IsRepeatInvitation);

        var pendingQueue = await adminClient.GetFromJsonAsync<List<DeviceDto>>(
            "/api/devices/pending-invitation-requests", WebJson);
        Assert.Empty(pendingQueue!);
    }

    [Fact]
    public async Task UninstallUnregister_RetiresLinkedInvitations_AndFreshInstallGetsNewDeviceId()
    {
        await using var factory = new BackendTestFactory(turnConfigured: false);
        using var adminClient = factory.CreateClient();
        using var anonClient = factory.CreateClient();

        var setupRes = await adminClient.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("admin-uninstall@leoaccess.local", "Uninstall Admin", "StrongPass#2026!"),
            WebJson);
        setupRes.EnsureSuccessStatusCode();
        var auth = (await setupRes.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var caps = new DeviceCapabilitiesDto(1, true, true, "VP8", false, true);
        const string hardwareId = "hw-uninstall-fresh-001";
        var inv1 = (await (await adminClient.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "UNINSTALL-HOST",
            ExpiresInMinutes: 60,
            AutoApprove: true,
            EnableUnattended: true,
            GrantedPermissions: DevicePermissionBundles.FullStealth,
            LinkName: "Initial"))).Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;
        var (key1, pub1) = CreateKeyPair();
        using var k1 = key1;
        var enrol1 = await anonClient.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "UNINSTALL-HOST", "Windows 11", "1.1.6", pub1, inv1.RawToken, caps,
            MachineHardwareId: hardwareId), WebJson);
        Assert.Equal(HttpStatusCode.Created, enrol1.StatusCode);
        var device = (await enrol1.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;

        var chRes = await anonClient.PostAsJsonAsync("/api/devices/challenge",
            new DeviceChallengeRequestDto(device.Id), WebJson);
        var challenge = (await chRes.Content.ReadFromJsonAsync<DeviceChallengeDto>(WebJson))!;
        var signature = k1.SignData(Convert.FromBase64String(challenge.NonceBase64), HashAlgorithmName.SHA256);
        var authRes = await anonClient.PostAsJsonAsync("/api/devices/authenticate",
            new DeviceChallengeResponseDto(device.Id, challenge.NonceBase64, Convert.ToBase64String(signature)), WebJson);
        var deviceAuth = (await authRes.Content.ReadFromJsonAsync<DeviceAuthResponseDto>(WebJson))!;
        using (var unregister = new HttpRequestMessage(HttpMethod.Post, $"/api/devices/{device.Id}/unregister"))
        {
            unregister.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceAuth.AccessToken);
            var unregisterRes = await anonClient.SendAsync(unregister);
            Assert.Equal(HttpStatusCode.OK, unregisterRes.StatusCode);
        }

        var devicesAfterUnregister = await adminClient.GetFromJsonAsync<List<DeviceDto>>("/api/devices", WebJson);
        var revokedDevice = Assert.Single(devicesAfterUnregister!, d => d.Id == device.Id);
        Assert.True(revokedDevice.IsRevoked);
        var invitations = await adminClient.GetFromJsonAsync<List<InvitationSummaryDto>>("/api/invitations", WebJson);
        Assert.Contains(invitations!, i => i.Id == inv1.Invitation.Id
            && i.LifecycleState == InvitationLifecycleState.Revoked);

        // A fresh install with the same hardware ID must not reuse the revoked row.
        var inv2 = (await (await adminClient.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "UNINSTALL-HOST",
            ExpiresInMinutes: 60,
            AutoApprove: true,
            EnableUnattended: true,
            GrantedPermissions: DevicePermissionBundles.FullStealth,
            LinkName: "Fresh"))).Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;
        var (key2, pub2) = CreateKeyPair();
        using var k2 = key2;
        var enrol2 = await anonClient.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "UNINSTALL-HOST", "Windows 11", "1.3.113", pub2, inv2.RawToken, caps,
            MachineHardwareId: hardwareId, IsFreshInstall: true), WebJson);
        Assert.Equal(HttpStatusCode.Created, enrol2.StatusCode);
        var fresh = (await enrol2.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.NotEqual(device.Id, fresh.Id);
        Assert.True(fresh.IsApproved);
        Assert.NotEqual(device.PublicKeyFingerprint, fresh.PublicKeyFingerprint);

        // Offline old row (no unregister): the same fresh-install signal retires it.
        const string offlineHardwareId = "hw-uninstall-fresh-offline";
        var inv3 = (await (await adminClient.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "OFFLINE-HOST",
            ExpiresInMinutes: 60,
            AutoApprove: true,
            EnableUnattended: true))).Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;
        var (key3, pub3) = CreateKeyPair();
        using var k3 = key3;
        var offlineEnrol = await anonClient.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "OFFLINE-HOST", "Windows 11", "1.3.109", pub3, inv3.RawToken, caps,
            MachineHardwareId: offlineHardwareId), WebJson);
        var offlineDevice = (await offlineEnrol.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;

        var inv4 = (await (await adminClient.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "OFFLINE-HOST",
            ExpiresInMinutes: 60,
            AutoApprove: true,
            EnableUnattended: true))).Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;
        var (key4, pub4) = CreateKeyPair();
        using var k4 = key4;
        var freshOffline = await anonClient.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "OFFLINE-HOST", "Windows 11", "1.3.113", pub4, inv4.RawToken, caps,
            MachineHardwareId: offlineHardwareId, IsFreshInstall: true), WebJson);
        if (freshOffline.StatusCode != HttpStatusCode.Created)
            Assert.Fail(await freshOffline.Content.ReadAsStringAsync());
        var offFresh = (await freshOffline.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.NotEqual(offlineDevice.Id, offFresh.Id);
        var devicesAfterFresh = await adminClient.GetFromJsonAsync<List<DeviceDto>>("/api/devices", WebJson);
        var oldOffline = Assert.Single(devicesAfterFresh!, d => d.Id == offlineDevice.Id);
        Assert.True(oldOffline.IsRevoked);
    }

    [Fact]
    public void InvalidateObsoleteDeviceConnections_KeepsAllActiveKeyFingerprints()
    {
        var tracker = new SignallingConnectionTracker();
        var deviceId = Guid.NewGuid();
        tracker.RegisterDeviceConnection(deviceId, "service-connection", "service-key", "jti-service", () => { });
        tracker.RegisterDeviceConnection(deviceId, "agent-connection", "agent-key", "jti-agent", () => { });

        // Repeat approval keeps both identities active, so neither connection is obsolete.
        var removed = tracker.InvalidateObsoleteDeviceConnections(
            deviceId,
            ["service-key", "agent-key"]);
        Assert.Empty(removed);
        Assert.True(tracker.HasActiveDeviceConnection(deviceId));

        // A later explicit rotation can still retire the old service identity.
        var removedAfterRotation = tracker.InvalidateObsoleteDeviceConnections(
            deviceId,
            ["agent-key"]);
        var retired = Assert.Single(removedAfterRotation);
        Assert.Equal("service-key", retired.Fingerprint);
        Assert.True(tracker.HasActiveDeviceConnection(deviceId));
    }
}
