using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Configuration;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class AdministratorContactTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task PrimaryAdministrator_CanReadAndSaveContactDetails_AndTheyPersist()
    {
        await using var factory = new BackendTestFactory();
        using var client = factory.CreateClient();

        var setup = await client.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("contact-admin@leoaccess.local", "Contact Admin", "Contact#2026!"),
            WebJson);
        setup.EnsureSuccessStatusCode();
        var auth = (await setup.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;

        var anon = factory.CreateClient();
        var defaults = await anon.GetFromJsonAsync<AdministratorContactDto>(
            "/api/config/administrator-contact", WebJson);
        Assert.NotNull(defaults);
        Assert.False(string.IsNullOrWhiteSpace(defaults!.Email));

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        var save = await client.PutAsJsonAsync(
            "/api/config/administrator-contact",
            new UpdateAdministratorContactRequestDto("helpdesk@example.com", "+44 7700 900123"),
            WebJson);
        save.EnsureSuccessStatusCode();
        var saved = (await save.Content.ReadFromJsonAsync<AdministratorContactDto>(WebJson))!;
        Assert.Equal("helpdesk@example.com", saved.Email);
        Assert.Equal("+447700900123", saved.WhatsAppNumber);

        var reloaded = await anon.GetFromJsonAsync<AdministratorContactDto>(
            "/api/config/administrator-contact", WebJson);
        Assert.Equal("helpdesk@example.com", reloaded!.Email);
        Assert.Equal("+447700900123", reloaded.WhatsAppNumber);
    }
}
