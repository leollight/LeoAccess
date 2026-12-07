using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Security;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class AdminServerCheckTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task AdminServerCheck_IsForbiddenForOrdinaryUsers()
    {
        await using var factory = new BackendTestFactory(turnConfigured: true, authRateLimitPermitCount: 200);
        using var admin = factory.CreateClient();
        var setup = await admin.PostAsJsonAsync("/api/auth/setup",
            new AdminSetupRequestDto("health-admin@example.com", "Health Admin", "HealthPass#2026!"), WebJson);
        setup.EnsureSuccessStatusCode();
        var auth = (await setup.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var create = await admin.PostAsJsonAsync("/api/users",
            new CreateUserRequestDto("health-user@example.com", "Health User", AppRoles.Controller, "HealthUser#2026!"), WebJson);
        create.EnsureSuccessStatusCode();

        using var user = factory.CreateClient();
        var login = await user.PostAsJsonAsync("/api/auth/login",
            new LoginRequestDto("health-user@example.com", "HealthUser#2026!"), WebJson);
        if (!login.IsSuccessStatusCode)
            throw new InvalidOperationException($"{(int)login.StatusCode} {await login.Content.ReadAsStringAsync()}");
        var userAuth = (await login.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        user.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", userAuth.AccessToken);

        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/health/admin-check")).StatusCode);
        var adminCheck = await admin.GetAsync("/api/health/admin-check");
        Assert.True(adminCheck.StatusCode == HttpStatusCode.OK, $"{(int)adminCheck.StatusCode} {await adminCheck.Content.ReadAsStringAsync()}");
    }
}
