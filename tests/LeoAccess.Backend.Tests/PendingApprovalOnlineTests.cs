using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class PendingApprovalOnlineTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task ApprovingAHeartbeatingPendingHost_MovesItToOnlineImmediately()
    {
        await using var factory = new BackendTestFactory(turnConfigured: true);
        using var admin = factory.CreateClient();
        var setup = await admin.PostAsJsonAsync("/api/auth/setup",
            new AdminSetupRequestDto("approval-admin@leoaccess.local", "Approval Admin", "ApprovalPass#2026!"), WebJson);
        setup.EnsureSuccessStatusCode();
        var auth = (await setup.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var invite = (await (await admin.PostAsJsonAsync("/api/invitations",
            new CreateInvitationRequestDto("ONLINE-AFTER-APPROVAL", AutoApprove: false), WebJson))
            .Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        using var anon = factory.CreateClient();
        var key = new DeviceIdentityService().CreateDeviceKeyPair();
        var enrol = await anon.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "ONLINE-AFTER-APPROVAL", "Windows 11", "1.1.0-test", key.PublicKeyBase64, invite.RawToken,
            new DeviceCapabilitiesDto(1, true, true, "VP8", false, true), "HW-APPROVAL-ONLINE"), WebJson);
        Assert.Equal(HttpStatusCode.Created, enrol.StatusCode);
        var pending = (await enrol.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.Equal(DeviceStatus.PendingApproval, pending.Status);
        Assert.False(pending.IsApproved);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var entity = await db.Devices.SingleAsync(d => d.Id == pending.Id);
            entity.LastSeenAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        var approve = await admin.PostAsync($"/api/devices/{pending.Id}/approve", null);
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        var approved = (await approve.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;
        Assert.True(approved.IsApproved);
        Assert.Equal(DeviceStatus.Online, approved.Status);
    }
}
