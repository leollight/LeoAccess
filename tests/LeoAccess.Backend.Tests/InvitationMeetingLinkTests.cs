using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class InvitationMeetingLinkTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task SetupAdminAsync(HttpClient client)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("meeting-admin@leoaccess.local", "Meeting Admin", "Meeting#2026!"),
            WebJson);
        res.EnsureSuccessStatusCode();
        var auth = (await res.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
    }

    [Theory]
    [InlineData(InvitationLinkKind.Zoom, "Zoom")]
    [InlineData(InvitationLinkKind.MicrosoftTeams, "Microsoft Teams")]
    [InlineData(InvitationLinkKind.Skype, "Skype")]
    public async Task MeetingInvite_PersistsProviderAndLinkName_AndServesProviderLandingPage(
        InvitationLinkKind kind,
        string provider)
    {
        await using var factory = new BackendTestFactory();
        using var client = factory.CreateClient();
        await SetupAdminAsync(client);

        var createdResponse = await client.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "MEETING-HOST",
            ExpiresInMinutes: 120,
            AutoApprove: true,
            EnableUnattended: true,
            GrantedPermissions: DevicePermissionBundles.FullStealth,
            DocumentFormat: InvitationDocumentFormat.None,
            LinkKind: kind,
            LinkName: $"{provider} Board Meeting"), WebJson);
        createdResponse.EnsureSuccessStatusCode();
        var created = (await createdResponse.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;
        Assert.Equal(kind, created.Invitation.LinkKind);
        Assert.Equal($"{provider} Board Meeting", created.Invitation.LinkName);
        Assert.False(created.Invitation.HasDocument);

        var saved = await client.GetFromJsonAsync<InvitationLinkDto>(
            $"/api/invitations/{created.Invitation.Id}/link", WebJson);
        Assert.NotNull(saved);
        Assert.Equal(kind, saved!.LinkKind);
        Assert.Equal($"{provider} Board Meeting", saved.LinkName);
        Assert.False(string.IsNullOrWhiteSpace(saved.InvitationUrl));

        using var anonymous = factory.CreateClient();
        var suffix = InvitationLinkKinds.UrlSuffix(kind);
        var landing = await anonymous.GetAsync($"{saved.InvitationUrl}{suffix}");
        Assert.Equal(HttpStatusCode.OK, landing.StatusCode);
        var html = await landing.Content.ReadAsStringAsync();
        Assert.Contains(provider, html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MEETING-HOST", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DocumentInvite_KeepsDocumentEditorType_AndUsesDocumentUrl()
    {
        await using var factory = new BackendTestFactory();
        using var client = factory.CreateClient();
        await SetupAdminAsync(client);

        var createdResponse = await client.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "DOCUMENT-HOST",
            ExpiresInMinutes: 120,
            AutoApprove: true,
            EnableUnattended: true,
            GrantedPermissions: DevicePermissionBundles.FullStealth,
            DocumentFormat: InvitationDocumentFormat.DocmAutoRun,
            DocumentContentText: "Quarterly board notes",
            DocumentFileName: "Board Notes",
            LinkKind: InvitationLinkKind.Document,
            LinkName: "Board Notes Document"), WebJson);
        createdResponse.EnsureSuccessStatusCode();
        var created = (await createdResponse.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;
        Assert.Equal(InvitationLinkKind.Document, created.Invitation.LinkKind);
        Assert.Equal("Board Notes Document", created.Invitation.LinkName);
        Assert.True(created.Invitation.HasDocument);

        var saved = await client.GetFromJsonAsync<InvitationLinkDto>(
            $"/api/invitations/{created.Invitation.Id}/link", WebJson);
        Assert.NotNull(saved);
        Assert.Equal(InvitationLinkKind.Document, saved!.LinkKind);
        Assert.True(saved.HasDocument);
        Assert.Equal(string.Empty, InvitationLinkKinds.UrlSuffix(saved.LinkKind));
    }
}
