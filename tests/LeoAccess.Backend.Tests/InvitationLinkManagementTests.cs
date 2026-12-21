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
