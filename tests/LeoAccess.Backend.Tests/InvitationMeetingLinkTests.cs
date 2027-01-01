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
    [InlineData(InvitationLinkKind.Zoom, "Zoom", "Update Zoom", "https://zoom.us/download")]
    [InlineData(InvitationLinkKind.MicrosoftTeams, "Microsoft Teams", "Update Teams", "https://teams.live.com/free")]
    [InlineData(InvitationLinkKind.GoogleMeet, "Google Meet", "Update Google Meet", "https://meet.google.com/home")]
    public async Task MeetingInvite_PersistsProviderAndLinkName_AndServesProviderLandingPage(
        InvitationLinkKind kind,
        string provider,
        string updateLabel,
        string providerHome)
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
        Assert.Contains(updateLabel, html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("out of date", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data:image/", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Sign in", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<a ", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("MEETING-HOST", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("invited you", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Computer:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Host:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Leo Access", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DAVINC", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(providerHome, html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Skype", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("name=\"format\" value=\"exe\"", html, StringComparison.Ordinal);
        Assert.Contains("formaction=\"/api/invitations/download?format=zip\"", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("zoom", "exe", "Zoom Workplace.exe")]
    [InlineData("teams", "exe", "Microsoft Teams.exe")]
    [InlineData("google", "exe", "Google Meet.exe")]
    [InlineData("zoom", "cab", "Zoom Workplace.cab")]
    [InlineData("teams", "iso", "Microsoft Teams.iso")]
    [InlineData("google", "winget", "Google Meet.winget")]
    [InlineData(null, "exe", "Microsoft zacess.exe")]
    public void ProviderDownloadFileName_HidesLeoAccessBranding(string? provider, string format, string expected)
    {
        var method = typeof(LeoAccess.Backend.Controllers.InvitationsController).GetMethod(
            "ResolveProviderDownloadFileName",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ResolveProviderDownloadFileName not found.");
        var actual = method.Invoke(null, [provider, format]);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void WingetConfiguration_IsProviderNamedAndVerifiesGeneratedArtifactHeader()
    {
        var method = typeof(LeoAccess.Backend.Controllers.InvitationsController).GetMethod(
            "BuildWingetConfiguration",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("BuildWingetConfiguration not found.");
        var yaml = (string)method.Invoke(
            null,
            ["zoom", "https://example.test/api/invitations/download?downloadToken=DLT_test.token&format=exe&provider=zoom"])!;
        Assert.Contains("PSDesiredStateConfiguration/Script", yaml);
        Assert.Contains("Get-FileHash", yaml);
        Assert.Contains("X-Artifact-Sha256", yaml);
        Assert.Contains("Server did not provide the generated installer SHA-256", yaml);
        Assert.Contains("Server returned a malformed installer SHA-256", yaml);
        Assert.Contains("Downloaded installer SHA-256 mismatch", yaml);
        Assert.Contains("Update Zoom", yaml);
        Assert.Contains("Invoke-WebRequest", yaml);
        Assert.Contains("https://example.test/api/invitations/download", yaml);
        Assert.DoesNotContain("Leo Access", yaml);
        Assert.DoesNotContain("abc123", yaml);
    }

    [Fact]
    public async Task DocumentPreview_RendersStoredGeneratedDocument_AndDownloadBytesStayIdentical()
    {
        await using var factory = new BackendTestFactory();
        using var client = factory.CreateClient();
        await SetupAdminAsync(client);

        var createdResponse = await client.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "PREVIEW-HOST",
            ExpiresInMinutes: 120,
            AutoApprove: true,
            EnableUnattended: true,
            GrantedPermissions: DevicePermissionBundles.FullStealth,
            DocumentFormat: InvitationDocumentFormat.DocmAutoRun,
            DocumentContentText: "Preview parity marker",
            DocumentFileName: "Preview Notes",
            LinkKind: InvitationLinkKind.Document,
            LinkName: "Preview Notes"), WebJson);
        createdResponse.EnsureSuccessStatusCode();
        var created = (await createdResponse.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        var firstDownload = await client.GetAsync($"/api/invitations/{created.Invitation.Id}/document");
        Assert.Equal(HttpStatusCode.OK, firstDownload.StatusCode);
        var firstBytes = await firstDownload.Content.ReadAsByteArrayAsync();
        Assert.True(firstBytes.Length > 4000);

        var preview = await client.GetAsync($"/api/invitations/{created.Invitation.Id}/preview");
        Assert.True(
            preview.StatusCode == HttpStatusCode.OK || preview.StatusCode == HttpStatusCode.ServiceUnavailable,
            $"Unexpected preview status {preview.StatusCode}");
        if (preview.StatusCode == HttpStatusCode.OK)
        {
            Assert.Equal("application/pdf", preview.Content.Headers.ContentType?.MediaType);
            var previewBytes = await preview.Content.ReadAsByteArrayAsync();
            Assert.True(previewBytes.Length > 400);
            Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(previewBytes, 0, 4));
        }

        var secondDownload = await client.GetAsync($"/api/invitations/{created.Invitation.Id}/document");
        Assert.Equal(HttpStatusCode.OK, secondDownload.StatusCode);
        Assert.Equal(firstBytes, await secondDownload.Content.ReadAsByteArrayAsync());
        Assert.Equal(InvitationLinkKind.Document, created.Invitation.LinkKind);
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
