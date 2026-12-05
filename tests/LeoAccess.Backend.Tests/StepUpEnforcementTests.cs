using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Infrastructure.Persistence;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class StepUpEnforcementTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<(LoginResponseDto Auth, HttpClient Client)> SetupAdminAsync(HttpClient client)
    {
        var res = await client.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("stepup-admin@leoaccess.local", "Step-Up Admin", "StrongPass#2026!"),
            WebJson);
        res.EnsureSuccessStatusCode();
        var auth = (await res.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return (auth, client);
    }

    [Fact]
    public async Task Sensitive_Revoke_Requires_Server_Verified_Step_Up()
    {
        await using var baseFactory = new BackendTestFactory();
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, cfg) =>
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Security:RequireStepUpForSensitiveOperations"] = "true"
                })));

        using var client = factory.CreateClient();
        var (auth, authedClient) = await SetupAdminAsync(client);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Devices.Add(new DeviceEntity
            {
                Id = Guid.NewGuid(),
                DisplayName = "STEP-UP-PC",
                OperatingSystem = "Windows 11",
                AppVersion = "1.0.0",
                Status = DeviceStatus.Online,
                IsApproved = true,
                OwnerUserId = auth.UserId,
                RegisteredAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        Guid deviceId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            deviceId = await db.Devices.Select(d => d.Id).FirstAsync();
        }

        // Without a step-up grant the server now rejects the sensitive action.
        var withoutStepUp = await authedClient.PostAsync($"/api/devices/{deviceId}/revoke", null);
        Assert.Equal(HttpStatusCode.Forbidden, withoutStepUp.StatusCode);
        var body = await withoutStepUp.Content.ReadAsStringAsync();
        Assert.Contains("step_up_required", body);

        // Re-authenticate to obtain a short-lived grant.
        var reauth = await authedClient.PostAsJsonAsync(
            "/api/auth/reauthenticate",
            new ReauthenticateRequestDto("StrongPass#2026!"),
            WebJson);
        reauth.EnsureSuccessStatusCode();
        var grant = (await reauth.Content.ReadFromJsonAsync<ReauthenticateResponseDto>(WebJson))!;
        Assert.False(string.IsNullOrWhiteSpace(grant.StepUpToken));

        using var withStepUpRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/devices/{deviceId}/revoke");
        withStepUpRequest.Headers.Add("X-Step-Up-Token", grant.StepUpToken);
        var withStepUp = await authedClient.SendAsync(withStepUpRequest);
        Assert.Equal(HttpStatusCode.OK, withStepUp.StatusCode);

        // An expired/invalid token must not work.
        using var replayRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/devices/{deviceId}/suspend");
        replayRequest.Headers.Add("X-Step-Up-Token", "STP_not-a-real-token");
        var replay = await authedClient.SendAsync(replayRequest);
        Assert.Equal(HttpStatusCode.Forbidden, replay.StatusCode);
    }
}
