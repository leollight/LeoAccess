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

/// <summary>
/// Proves the ordinary-user authorization boundary across devices, invitations, files and
/// administrative endpoints. Each positive check prevents a blanket-forbid implementation from
/// passing the negative checks accidentally.
/// </summary>
public sealed class AuthorizationBoundaryTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<LoginResponseDto> SetupAdminAsync(HttpClient client)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("boundary-admin@leoaccess.local", "Boundary Admin", "StrongPass#2026!"),
            WebJson);
        res.EnsureSuccessStatusCode();
        var auth = (await res.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth;
    }

    private static async Task<LoginResponseDto> CreateControllerAsync(
        BackendTestFactory factory,
        HttpClient adminClient,
        string email,
        string password)
    {
        var create = await adminClient.PostAsJsonAsync("/api/users", new CreateUserRequestDto(
            email, "Boundary Controller", AppRoles.Controller, password), WebJson);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        using var loginClient = factory.CreateClient();
        var login = await loginClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequestDto(email, password, null),
            WebJson);
        login.EnsureSuccessStatusCode();
        return (await login.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
    }

    private static HttpClient AuthenticatedClient(BackendTestFactory factory, LoginResponseDto auth)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    [Fact]
    public async Task OrdinaryUser_CannotCrossDeviceUserInvitationOrAdminBoundaries()
    {
        await using var factory = new BackendTestFactory();
        using var adminClient = factory.CreateClient();
        await SetupAdminAsync(adminClient);

        var owner = await CreateControllerAsync(
            factory, adminClient, "boundary-owner@leoaccess.local", "OwnerPass#2026!");
        var outsider = await CreateControllerAsync(
            factory, adminClient, "boundary-outsider@leoaccess.local", "OutsiderPass#2026!");

        using var ownerClient = AuthenticatedClient(factory, owner);
        using var outsiderClient = AuthenticatedClient(factory, outsider);

        var targetId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Devices.Add(new DeviceEntity
            {
                Id = targetId,
                DisplayName = "BOUNDARY-HOST",
                OperatingSystem = "Windows 11",
                AppVersion = "1.3.32",
                Status = DeviceStatus.PendingApproval,
                IsApproved = false,
                OwnerUserId = owner.UserId,
                OwnerEmail = owner.Email,
                ConsentedPermissions = DevicePermissionBundles.FullStealth,
                RegisteredAt = DateTimeOffset.UtcNow,
                LastReportedPrivateIp = "192.168.10.20"
            });
            await db.SaveChangesAsync();
        }

        // Outsider cannot see the owner's pending Host or take over its approval.
        var outsiderDevicesBefore = await outsiderClient.GetFromJsonAsync<List<DeviceDto>>("/api/devices", WebJson);
        Assert.DoesNotContain(outsiderDevicesBefore!, d => d.Id == targetId);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await outsiderClient.PostAsync($"/api/devices/{targetId}/approve", null)).StatusCode);

        // The owner can approve a Host they own.
        var ownerApprove = await ownerClient.PostAsync($"/api/devices/{targetId}/approve", null);
        Assert.Equal(HttpStatusCode.OK, ownerApprove.StatusCode);

        Assert.Contains(
            (await ownerClient.GetFromJsonAsync<List<DeviceDto>>("/api/devices", WebJson))!,
            d => d.Id == targetId);
        Assert.DoesNotContain(
            (await outsiderClient.GetFromJsonAsync<List<DeviceDto>>("/api/devices", WebJson))!,
            d => d.Id == targetId);

        // Outsider cannot read the owner's camera, key logs, or wake the Host.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await outsiderClient.GetAsync($"/api/devices/{targetId}/camera/latest")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await outsiderClient.GetAsync($"/api/devices/{targetId}/keystrokes")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await outsiderClient.PostAsync($"/api/devices/{targetId}/wake", null)).StatusCode);

        // The owner can reach their own camera/keylog endpoints (404 means authorised but empty).
        Assert.Equal(HttpStatusCode.NotFound,
            (await ownerClient.GetAsync($"/api/devices/{targetId}/camera/latest")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await ownerClient.GetAsync($"/api/devices/{targetId}/keystrokes")).StatusCode);

        // Owner creates an invitation document; the outsider must not be able to download it.
        var invitationResponse = await ownerClient.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "BOUNDARY-INVITE",
            DocumentFormat: InvitationDocumentFormat.DocmAutoRun,
            DocumentContentText: "Confidential boundary marker",
            DocumentFileName: "Boundary"), WebJson);
        Assert.Equal(HttpStatusCode.Created, invitationResponse.StatusCode);
        var invitation = (await invitationResponse.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        Assert.Equal(HttpStatusCode.NotFound,
            (await outsiderClient.GetAsync($"/api/invitations/{invitation.Invitation.Id}/document")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await ownerClient.GetAsync($"/api/invitations/{invitation.Invitation.Id}/document")).StatusCode);

        // Outsider cannot change another user's permissions or reach administrative data.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await outsiderClient.PutAsJsonAsync(
                $"/api/users/{owner.UserId}/permission-selection",
                new UpdateUserPermissionSelectionDto(DevicePermission.None),
                WebJson)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await outsiderClient.GetAsync("/api/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await outsiderClient.GetAsync("/api/audit")).StatusCode);

        // Self-service still works for the owner.
        Assert.Equal(HttpStatusCode.OK,
            (await ownerClient.PutAsJsonAsync(
                $"/api/users/{owner.UserId}/permission-selection",
                new UpdateUserPermissionSelectionDto(DevicePermission.ViewScreen),
                WebJson)).StatusCode);
    }
}
