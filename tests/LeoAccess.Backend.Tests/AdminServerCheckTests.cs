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

    [Fact]
    public async Task ServerEndpoints_AreForbiddenForSecondaryAdministrators()
    {
        await using var factory = new BackendTestFactory(turnConfigured: true, authRateLimitPermitCount: 200);
        using var primary = factory.CreateClient();
        var setup = await primary.PostAsJsonAsync("/api/auth/setup",
            new AdminSetupRequestDto("primary-server@example.com", "Primary Server Admin", "PrimaryServer#2026!"), WebJson);
        setup.EnsureSuccessStatusCode();
        var primaryAuth = (await setup.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        primary.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", primaryAuth.AccessToken);
        Assert.True(primaryAuth.IsPrimaryAdministrator);

        var create = await primary.PostAsJsonAsync("/api/users",
            new CreateUserRequestDto("secondary-server@example.com", "Secondary Server Admin", AppRoles.Controller, "SecondaryServer#2026!"), WebJson);
        create.EnsureSuccessStatusCode();
        var secondaryUser = (await create.Content.ReadFromJsonAsync<UserDto>(WebJson))!;
        (await primary.PatchAsJsonAsync(
            $"/api/users/{secondaryUser.Id}/role",
            new UpdateUserRoleDto(AppRoles.Administrator),
            WebJson)).EnsureSuccessStatusCode();

        using var secondary = factory.CreateClient();
        var login = await secondary.PostAsJsonAsync("/api/auth/login",
            new LoginRequestDto("secondary-server@example.com", "SecondaryServer#2026!", ExpectedRole: AppRoles.Administrator), WebJson);
        if (!login.IsSuccessStatusCode)
            throw new InvalidOperationException($"{(int)login.StatusCode} {await login.Content.ReadAsStringAsync()}");
        var secondaryAuth = (await login.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        secondary.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secondaryAuth.AccessToken);
        Assert.False(secondaryAuth.IsPrimaryAdministrator);

        foreach (var path in new[]
                 {
                     "/api/health/storage",
                     "/api/health/storage/dashboard",
                     "/api/server-migration/status",
                     "/api/server-migration/config"
                 })
        {
            var secondaryResponse = await secondary.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, secondaryResponse.StatusCode);
            var primaryResponse = await primary.GetAsync(path);
            Assert.True(primaryResponse.StatusCode == HttpStatusCode.OK,
                $"Primary administrator GET {path} returned {(int)primaryResponse.StatusCode} {await primaryResponse.Content.ReadAsStringAsync()}");
        }

        var deniedCleanup = await secondary.PostAsJsonAsync(
            "/api/health/storage/cleanup",
            new LeoAccess.Contracts.Diagnostics.ServerStorageCleanupRequestDto(
                IncludeTemporaryFiles: false,
                IncludeOldPackages: false,
                IncludePreviousBackups: false),
            WebJson);
        Assert.Equal(HttpStatusCode.Forbidden, deniedCleanup.StatusCode);

        var deniedRelay = await secondary.PutAsJsonAsync(
            "/api/config/relay",
            new LeoAccess.Contracts.Configuration.UpdateRelaySettingsDto(
                Environment: "Production",
                BackendBaseUrl: null,
                TurnHost: null,
                TurnPort: null,
                TurnTransport: null,
                TurnRealm: null),
            WebJson);
        Assert.Equal(HttpStatusCode.Forbidden, deniedRelay.StatusCode);
    }
}
