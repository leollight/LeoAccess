using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
            new IssueHostCreditsRequestDto(10, "Administrator top-up"),
            WebJson);
        issue.EnsureSuccessStatusCode();

        var history = await admin.GetFromJsonAsync<List<AdminFundingAuditDto>>(
            "/api/users/funding-history", WebJson);
        Assert.NotNull(history);
        var row = Assert.Single(history!);
        Assert.Equal("funded@leoaccess.local", row.Email);
        Assert.Equal(10, row.Amount);
        Assert.Equal("FUNDED", row.UsernameDisplay);
        Assert.Equal("Funded@leoaccess.local", row.EmailDisplay);
        Assert.Equal("10 Leon", row.AmountDisplay);
        Assert.NotEqual(default, row.CreatedAt);

        // A reversed funding row is displayed as a negative amount so copied/spreadsheet
        // values retain the direction of the correction.
        var reversed = row with { IsReversed = true };
        Assert.Equal("-10 Leon", reversed.AmountDisplay);

        var reversedCredit = new HostCreditTransactionDto(
            Guid.NewGuid(), user.Id, 10, 10, HostCreditTransactionType.AdminIssuance,
            "Administrator top-up", "admin@leoaccess.local", null, null, null,
            DateTimeOffset.UtcNow, IsQueried: true);
        Assert.Equal("-10 Leon", reversedCredit.AmountDisplay);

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

    [Fact]
    public async Task AccountIds_AreFiveCharacterPermanentAndUnique()
    {
        await using var factory = new BackendTestFactory();
        using var admin = factory.CreateClient();
        await SetupAdminAsync(admin);

        var first = (await (await admin.PostAsJsonAsync(
            "/api/users",
            new CreateUserRequestDto("account-one@leoaccess.local", "Account One", AppRoles.Controller, "AccountPass#2026"),
            WebJson)).Content.ReadFromJsonAsync<UserDto>(WebJson))!;
        var second = (await (await admin.PostAsJsonAsync(
            "/api/users",
            new CreateUserRequestDto("account-two@leoaccess.local", "Account Two", AppRoles.Controller, "AccountPass#2026"),
            WebJson)).Content.ReadFromJsonAsync<UserDto>(WebJson))!;

        Assert.Matches("^[0-9]{3}[A-Z]{2}$", first.AccountId);
        Assert.Matches("^[0-9]{3}[A-Z]{2}$", second.AccountId);
        Assert.NotEqual(first.AccountId, second.AccountId);
        Assert.NotEqual(first.Id.ToString(), first.AccountId);
    }

    [Fact]
    public async Task NonPrimaryAdministrator_SeesOnlyOwnFundingTransactions()
    {
        await using var factory = new BackendTestFactory();
        using var primary = factory.CreateClient();
        await SetupAdminAsync(primary);

        var secondary = (await (await primary.PostAsJsonAsync(
            "/api/users",
            new CreateUserRequestDto("secondary-admin@leoaccess.local", "Secondary Admin", AppRoles.Controller, "SecondaryPass#2026", Username: "sec-admin"),
            WebJson)).Content.ReadFromJsonAsync<UserDto>(WebJson))!;
        var promoted = await primary.PatchAsJsonAsync(
            $"/api/users/{secondary.Id}/role",
            new UpdateUserRoleDto(AppRoles.Administrator),
            WebJson);
        promoted.EnsureSuccessStatusCode();
        var target = (await (await primary.PostAsJsonAsync(
            "/api/users",
            new CreateUserRequestDto("secondary-target@leoaccess.local", "Secondary Target", AppRoles.Controller, "TargetPass#2026"),
            WebJson)).Content.ReadFromJsonAsync<UserDto>(WebJson))!;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LeoAccess.Infrastructure.Persistence.ApplicationDbContext>();
            var entity = await db.Users.SingleAsync(u => u.Email == "secondary-admin@leoaccess.local");
            entity.EmailVerified = true;
            entity.EmailVerifiedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        using var secondaryClient = factory.CreateClient();
        var login = await secondaryClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequestDto("secondary-admin@leoaccess.local", "SecondaryPass#2026"),
            WebJson);
        login.EnsureSuccessStatusCode();
        var auth = (await login.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        secondaryClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var issue = await secondaryClient.PostAsJsonAsync(
            $"/api/users/{target.Id}/credits",
            new IssueHostCreditsRequestDto(5, "Secondary administrator funding"),
            WebJson);
        issue.EnsureSuccessStatusCode();

        var ownHistory = (await secondaryClient.GetFromJsonAsync<List<AdminFundingAuditDto>>(
            "/api/users/funding-history", WebJson))!;
        var ownRow = Assert.Single(ownHistory);
        Assert.Equal("sec-admin", ownRow.AdminDisplay.ToLowerInvariant());
        Assert.Equal(target.Email, ownRow.Email);

        var primaryHistory = (await primary.GetFromJsonAsync<List<AdminFundingAuditDto>>(
            "/api/users/funding-history", WebJson))!;
        Assert.Contains(primaryHistory, row => row.AdminDisplay.ToLowerInvariant() == "sec-admin");

        var forbidden = await secondaryClient.PostAsync($"/api/users/funding-history/{ownRow.Id}/reverse", null);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        _ = secondary.Id;
    }

    [Fact]
    public async Task PrimaryAdministrator_CanReverseFundingAtomically_AndCannotReverseTwice()
    {
        await using var factory = new BackendTestFactory();
        using var admin = factory.CreateClient();
        await SetupAdminAsync(admin);

        var user = (await (await admin.PostAsJsonAsync(
            "/api/users",
            new CreateUserRequestDto("reverse-target@leoaccess.local", "Reverse Target", AppRoles.Controller, "ReversePass#2026"),
            WebJson)).Content.ReadFromJsonAsync<UserDto>(WebJson))!;

        var issue = await admin.PostAsJsonAsync(
            $"/api/users/{user.Id}/credits",
            new IssueHostCreditsRequestDto(10, "Funding to reverse"),
            WebJson);
        issue.EnsureSuccessStatusCode();

        // Simulate the recipient having already spent the credit; reversal must be allowed to
        // take the balance negative.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LeoAccess.Infrastructure.Persistence.ApplicationDbContext>();
            var entity = await db.Users.SingleAsync(u => u.Id == user.Id);
            entity.HostCreditBalance = 0;
            await db.SaveChangesAsync();
        }

        var history = (await admin.GetFromJsonAsync<List<AdminFundingAuditDto>>(
            "/api/users/funding-history", WebJson))!;
        var original = Assert.Single(history, row => row.Id != Guid.Empty && row.Amount == 10);

        var reverse = await admin.PostAsync($"/api/users/funding-history/{original.Id}/reverse", null);
        reverse.EnsureSuccessStatusCode();
        var reversal = (await reverse.Content.ReadFromJsonAsync<HostCreditTransactionDto>(WebJson))!;
        Assert.Equal(-10, reversal.Delta);
        Assert.Equal(-10, reversal.BalanceAfter);

        var detail = (await admin.GetFromJsonAsync<ControllerAccountDetailDto>($"/api/users/{user.Id}/details", WebJson))!;
        Assert.Equal(-10, detail.HostCreditBalance);

        var after = (await admin.GetFromJsonAsync<List<AdminFundingAuditDto>>(
            "/api/users/funding-history", WebJson))!;
        var reversed = Assert.Single(after, row => row.Id == original.Id);
        Assert.True(reversed.IsReversed);
        Assert.NotNull(reversed.ReversalTransactionId);

        var second = await admin.PostAsync($"/api/users/funding-history/{original.Id}/reverse", null);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }
}
