using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class InvitationLifecycleSupersessionTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<HttpClient> CreateAdminAsync(BackendTestFactory factory)
    {
        var client = factory.CreateClient();
        var res = await client.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("supersede-admin@leoaccess.local", "Supersede Admin", "Supersede#2026!"),
            WebJson);
        res.EnsureSuccessStatusCode();
        var auth = (await res.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    private static async Task<InvitationSummaryDto> ReportAsync(
        HttpClient client,
        string token,
        InvitationLifecycleState state,
        string host,
        string? supersededToken = null)
    {
        var response = await client.PostAsJsonAsync(
            "/api/invitations/lifecycle",
            new InvitationLifecycleReportDto(
                token,
                state,
                Reason: state == InvitationLifecycleState.Failed ? "declined" : null,
                HostName: host,
                MachineHardwareId: "HW-SUPERSEDE-TEST",
                SupersededToken: supersededToken),
            WebJson);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<InvitationSummaryDto>(WebJson))!;
    }

    [Fact]
    public async Task FailedAndConsentReports_DoNotSupersedeEarlierInvite_UntilInstallStarts()
    {
        await using var factory = new BackendTestFactory();
        using var admin = await CreateAdminAsync(factory);

        var firstRes = await admin.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "SAME-HOST",
            AutoApprove: true), WebJson);
        firstRes.EnsureSuccessStatusCode();
        var first = (await firstRes.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;
        await ReportAsync(admin, first.RawToken, InvitationLifecycleState.InstallationStarted, "SAME-HOST");

        var secondRes = await admin.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "SAME-HOST",
            AutoApprove: true), WebJson);
        secondRes.EnsureSuccessStatusCode();
        var second = (await secondRes.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;
        await ReportAsync(admin, second.RawToken, InvitationLifecycleState.Failed, "SAME-HOST");

        var afterFailure = await admin.GetFromJsonAsync<List<InvitationSummaryDto>>("/api/invitations", WebJson);
        var firstAfterFailure = Assert.Single(afterFailure!, i => i.Id == first.Invitation.Id);
        Assert.NotEqual(InvitationLifecycleState.Revoked, firstAfterFailure.LifecycleState);
        Assert.Null(firstAfterFailure.RevokedAt);

        var thirdRes = await admin.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "SAME-HOST",
            AutoApprove: true), WebJson);
        thirdRes.EnsureSuccessStatusCode();
        var third = (await thirdRes.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;
        await ReportAsync(admin, third.RawToken, InvitationLifecycleState.AwaitingHostConsent, "SAME-HOST");

        var afterConsent = await admin.GetFromJsonAsync<List<InvitationSummaryDto>>("/api/invitations", WebJson);
        var firstAfterConsent = Assert.Single(afterConsent!, i => i.Id == first.Invitation.Id);
        Assert.NotEqual(InvitationLifecycleState.Revoked, firstAfterConsent.LifecycleState);

        await ReportAsync(
            admin,
            third.RawToken,
            InvitationLifecycleState.InstallationStarted,
            "SAME-HOST",
            supersededToken: first.RawToken);

        var afterStart = await admin.GetFromJsonAsync<List<InvitationSummaryDto>>("/api/invitations", WebJson);
        var firstAfterStart = Assert.Single(afterStart!, i => i.Id == first.Invitation.Id);
        Assert.True(firstAfterStart.LifecycleState is InvitationLifecycleState.Failed or InvitationLifecycleState.Revoked);
        Assert.NotNull(firstAfterStart.RevokedAt);
    }
}
