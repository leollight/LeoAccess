using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Security;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class InvitationLinkManagementTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task SetupAdminAsync(HttpClient client)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("link-admin@leoaccess.local", "Link Admin", "Link#2026!"),
            WebJson);
        res.EnsureSuccessStatusCode();
        var auth = (await res.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
    }

    [Fact]
    public async Task LinkNames_AreUniquePerType_CaseInsensitive_AndRenameable()
    {
        await using var factory = new BackendTestFactory();
        using var client = factory.CreateClient();
        await SetupAdminAsync(client);

        var meeting = await client.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "NAME-HOST",
            LinkKind: InvitationLinkKind.Zoom,
            LinkName: "Board Meeting"), WebJson);
        meeting.EnsureSuccessStatusCode();
        var created = (await meeting.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var duplicate = await client.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "NAME-HOST-2",
            LinkKind: InvitationLinkKind.Zoom,
            LinkName: "board meeting"), WebJson);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var rename = await client.PostAsJsonAsync(
            $"/api/invitations/{created.Invitation.Id}/rename",
            new RenameInvitationLinkRequestDto("Quarterly Board Meeting"),
            WebJson);
        rename.EnsureSuccessStatusCode();
        var renamed = (await rename.Content.ReadFromJsonAsync<InvitationSummaryDto>(WebJson))!;
        Assert.Equal("Quarterly Board Meeting", renamed.LinkName);
    }

    [Fact]
    public async Task LinkDelete_RequiresRevocation_AndLinkRevoke_DoesNotRevokeExistingHost()
    {
        await using var factory = new BackendTestFactory();
        using var admin = factory.CreateClient();
        await SetupAdminAsync(admin);

        var createdRes = await admin.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "EXISTING-HOST",
            AutoApprove: true,
            GrantedPermissions: DevicePermissionBundles.StandardRemoteControl), WebJson);
        createdRes.EnsureSuccessStatusCode();
        var created = (await createdRes.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var deleteBeforeRevoke = await admin.DeleteAsync($"/api/invitations/{created.Invitation.Id}/link");
        Assert.Equal(HttpStatusCode.Conflict, deleteBeforeRevoke.StatusCode);

        var identity = new DeviceIdentityService();
        var key = identity.CreateDeviceKeyPair();
        using var anon = factory.CreateClient();
        var enrol = await anon.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "EXISTING-HOST", "Windows 11", "1.1.7", key.PublicKeyBase64, created.RawToken,
            new DeviceCapabilitiesDto(1, true, true, "VP8", false, true), "HW-EXISTING-01"), WebJson);
        Assert.Equal(HttpStatusCode.Created, enrol.StatusCode);
        var device = (await enrol.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.True(device.IsApproved);

        var revokeLink = await admin.PostAsync($"/api/invitations/{created.Invitation.Id}/revoke?linkOnly=true", null);
        revokeLink.EnsureSuccessStatusCode();
        var summary = (await revokeLink.Content.ReadFromJsonAsync<InvitationSummaryDto>(WebJson))!;
        Assert.Equal(InvitationLifecycleState.Revoked, summary.LifecycleState);

        var devices = await admin.GetFromJsonAsync<List<DeviceDto>>("/api/devices", WebJson);
        var host = Assert.Single(devices!, d => d.Id == device.Id);
        Assert.True(host.IsApproved);
        Assert.False(host.IsRevoked);

        var deleteAfterRevoke = await admin.DeleteAsync($"/api/invitations/{created.Invitation.Id}/link");
        Assert.Equal(HttpStatusCode.NoContent, deleteAfterRevoke.StatusCode);
    }

    [Fact]
    public async Task ConnectionDelete_AllowsPreCompletion_ButRequiresRevokeAfterEnrolment()
    {
        await using var factory = new BackendTestFactory();
        using var admin = factory.CreateClient();
        await SetupAdminAsync(admin);

        var preRes = await admin.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "PRE-COMPLETE-HOST",
            AutoApprove: true), WebJson);
        preRes.EnsureSuccessStatusCode();
        var pre = (await preRes.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        using (var anon = factory.CreateClient())
        {
            var started = await anon.PostAsJsonAsync(
                "/api/invitations/lifecycle",
                new InvitationLifecycleReportDto(
                    pre.RawToken,
                    InvitationLifecycleState.InstallationStarted,
                    "Installing Host Agent files"),
                WebJson);
            started.EnsureSuccessStatusCode();
        }

        var deletePre = await admin.DeleteAsync($"/api/invitations/{pre.Invitation.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deletePre.StatusCode);

        var completedRes = await admin.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "COMPLETED-HOST",
            AutoApprove: true), WebJson);
        completedRes.EnsureSuccessStatusCode();
        var completed = (await completedRes.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var identity = new DeviceIdentityService();
        var key = identity.CreateDeviceKeyPair();
        using (var anon = factory.CreateClient())
        {
            var enrol = await anon.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
                "COMPLETED-HOST", "Windows 11", "1.3.100", key.PublicKeyBase64, completed.RawToken,
                new DeviceCapabilitiesDto(1, true, true, "VP8", false, true), "HW-COMPLETED-01"), WebJson);
            Assert.Equal(HttpStatusCode.Created, enrol.StatusCode);
        }

        var deleteCompleted = await admin.DeleteAsync($"/api/invitations/{completed.Invitation.Id}");
        Assert.Equal(HttpStatusCode.Conflict, deleteCompleted.StatusCode);

        var revoke = await admin.PostAsync(
            $"/api/invitations/{completed.Invitation.Id}/revoke",
            null);
        revoke.EnsureSuccessStatusCode();

        var deleteRevoked = await admin.DeleteAsync($"/api/invitations/{completed.Invitation.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteRevoked.StatusCode);
    }

    [Fact]
    public async Task NewInviteForConnectedHost_SupersedesOldToken_WithoutRevokingDevice()
    {
        await using var factory = new BackendTestFactory();
        using var admin = factory.CreateClient();
        await SetupAdminAsync(admin);

        var firstRes = await admin.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "REINVITE-HOST",
            AutoApprove: true), WebJson);
        firstRes.EnsureSuccessStatusCode();
        var first = (await firstRes.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var identity = new DeviceIdentityService();
        var firstKey = identity.CreateDeviceKeyPair();
        using var anon = factory.CreateClient();
        var firstEnrol = await anon.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "REINVITE-HOST", "Windows 11", "1.3.102", firstKey.PublicKeyBase64, first.RawToken,
            new DeviceCapabilitiesDto(1, true, true, "VP8", false, true), "HW-REINVITE-01"), WebJson);
        Assert.Equal(HttpStatusCode.Created, firstEnrol.StatusCode);
        var device = (await firstEnrol.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;

        var secondRes = await admin.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "REINVITE-HOST",
            AutoApprove: true), WebJson);
        secondRes.EnsureSuccessStatusCode();
        var second = (await secondRes.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var secondKey = identity.CreateDeviceKeyPair();
        using var anon2 = factory.CreateClient();
        var secondEnrol = await anon2.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "REINVITE-HOST", "Windows 11", "1.3.102", secondKey.PublicKeyBase64, second.RawToken,
            new DeviceCapabilitiesDto(1, true, true, "VP8", false, true), "HW-REINVITE-01",
            ExistingDeviceId: device.Id), WebJson);
        Assert.Equal(HttpStatusCode.Created, secondEnrol.StatusCode);

        var summaries = await admin.GetFromJsonAsync<List<InvitationSummaryDto>>("/api/invitations", WebJson);
        var oldSummary = Assert.Single(summaries!, i => i.Id == first.Invitation.Id);
        Assert.True(oldSummary.LifecycleState is InvitationLifecycleState.Revoked or InvitationLifecycleState.Failed);

        var afterUpdate = await admin.GetFromJsonAsync<List<DeviceDto>>("/api/devices", WebJson);
        var activeDevice = Assert.Single(afterUpdate!, d => d.Id == device.Id);
        Assert.True(activeDevice.IsApproved);
        Assert.False(activeDevice.IsRevoked);

        var deleteOld = await admin.DeleteAsync($"/api/invitations/{first.Invitation.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteOld.StatusCode);

        var afterDelete = await admin.GetFromJsonAsync<List<DeviceDto>>("/api/devices", WebJson);
        var stillActive = Assert.Single(afterDelete!, d => d.Id == device.Id);
        Assert.True(stillActive.IsApproved);
        Assert.False(stillActive.IsRevoked);
    }

    [Fact]
    public async Task LinkPermissionChanges_ApplyOnlyToFutureConnections()
    {
        await using var factory = new BackendTestFactory();
        using var admin = factory.CreateClient();
        await SetupAdminAsync(admin);

        var createdRes = await admin.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "PERM-HOST",
            AutoApprove: true,
            GrantedPermissions: DevicePermissionBundles.StandardRemoteControl), WebJson);
        createdRes.EnsureSuccessStatusCode();
        var created = (await createdRes.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var identity = new DeviceIdentityService();
        var key = identity.CreateDeviceKeyPair();
        using var anon = factory.CreateClient();
        var enrol = await anon.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "PERM-HOST", "Windows 11", "1.1.7", key.PublicKeyBase64, created.RawToken,
            new DeviceCapabilitiesDto(1, true, true, "VP8", false, true), "HW-PERM-01"), WebJson);
        enrol.EnsureSuccessStatusCode();
        var device = (await enrol.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.False(device.EffectivePermissions.HasFlag(DevicePermission.KeylogAccess));

        var update = await admin.PostAsJsonAsync(
            $"/api/invitations/{created.Invitation.Id}/permissions",
            new UpdateInvitationPermissionsRequestDto(
                DevicePermissionBundles.StandardRemoteControl | DevicePermission.KeylogAccess),
            WebJson);
        update.EnsureSuccessStatusCode();
        var updated = (await update.Content.ReadFromJsonAsync<InvitationSummaryDto>(WebJson))!;
        Assert.True(updated.GrantedPermissions.HasFlag(DevicePermission.KeylogAccess));

        var devices = await admin.GetFromJsonAsync<List<DeviceDto>>("/api/devices", WebJson);
        var host = Assert.Single(devices!, d => d.Id == device.Id);
        Assert.False(host.EffectivePermissions.HasFlag(DevicePermission.KeylogAccess));
    }
}
