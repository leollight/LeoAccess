using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Credits;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class FundingAuditTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<LoginResponseDto> SetupAdminAsync(HttpClient client)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("funding-admin@leoaccess.local", "Funding Admin", "StrongPass#2026!"),
            WebJson);
        res.EnsureSuccessStatusCode();
        var auth = (await res.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return auth;
    }

    [Fact]
    public async Task AdministratorFundingHistory_IsPersistentAndScopedToTheActingAdministrator()
    {
        await using var factory = new BackendTestFactory();
        using var admin = factory.CreateClient();
        await SetupAdminAsync(admin);

        var create = await admin.PostAsJsonAsync(
            "/api/users",
            new CreateUserRequestDto("funded@leoaccess.local", "Funded User", AppRoles.Controller, "FundedPass#2026"),
            WebJson);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var user = (await create.Content.ReadFromJsonAsync<UserDto>(WebJson))!;

        var issue = await admin.PostAsJsonAsync(
            $"/api/users/{user.Id}/credits",
            new IssueHostCreditsRequestDto(7, "Administrator top-up"),
            WebJson);
        issue.EnsureSuccessStatusCode();

        var history = await admin.GetFromJsonAsync<List<AdminFundingAuditDto>>(
            "/api/users/funding-history", WebJson);
        Assert.NotNull(history);
        var row = Assert.Single(history!);
        Assert.Equal("funded@leoaccess.local", row.Email);
        Assert.Equal(7, row.Amount);
        Assert.Equal("FUNDED", row.UsernameDisplay);
        Assert.Equal("Funded@leoaccess.local", row.EmailDisplay);
        Assert.Equal("7 Leon", row.AmountDisplay);
        Assert.NotEqual(default, row.CreatedAt);

        using var userClient = factory.CreateClient();
        var login = await userClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequestDto("funded@leoaccess.local", "FundedPass#2026"),
            WebJson);
        login.EnsureSuccessStatusCode();
        var auth = (await login.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        userClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await userClient.GetAsync("/api/users/funding-history")).StatusCode);
    }
}
