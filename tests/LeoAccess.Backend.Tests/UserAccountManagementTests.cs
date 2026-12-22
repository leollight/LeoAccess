using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Credits;
using LeoAccess.Infrastructure.Persistence;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class UserAccountManagementTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    [Trait("Category", "PeopleAccounts")]
    public async Task FundingLimits_Suspension_RestorationAndSafeDeletion_PreserveFinancialRecords()
    {
        await using var factory = new BackendTestFactory(
            turnConfigured: true,
            authRateLimitPermitCount: 200,
            requireEmailVerification: false,
            cooldownSeconds: 0,
            publicBaseUrl: "https://rdp.accounts.example");
        using var anon = factory.CreateClient();
        using var admin = factory.CreateClient();
        var setup = await anon.PostAsJsonAsync("/api/auth/setup", new AdminSetupRequestDto(
            "accounts-admin@example.com", "Accounts Admin", "AdminPass#2026!"), WebJson);
        setup.EnsureSuccessStatusCode();
        var adminAuth = (await setup.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);

        var create = await admin.PostAsJsonAsync("/api/users", new CreateUserRequestDto(
            "managed.user@example.com", "Managed User", AppRoles.User, "ManagedPass#2026!", InitialHostCredits: 3), WebJson);
        create.EnsureSuccessStatusCode();
        var user = (await create.Content.ReadFromJsonAsync<UserDto>(WebJson))!;

        var login = await anon.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(
            "managed.user@example.com", "ManagedPass#2026!"), WebJson);
        login.EnsureSuccessStatusCode();

        // Server-side 5..100 credit limit in increments of five.
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.PostAsJsonAsync($"/api/users/{user.Id}/credits", new IssueHostCreditsRequestDto(0, "zero"), WebJson)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.PostAsJsonAsync($"/api/users/{user.Id}/credits", new IssueHostCreditsRequestDto(31, "not a multiple of five"), WebJson)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.PostAsJsonAsync($"/api/users/{user.Id}/credits", new IssueHostCreditsRequestDto(105, "above maximum"), WebJson)).StatusCode);
        var funded = await admin.PostAsJsonAsync($"/api/users/{user.Id}/credits", new IssueHostCreditsRequestDto(100, "maximum funding"), WebJson);
        Assert.Equal(HttpStatusCode.OK, funded.StatusCode);
        var accountDetail = await admin.GetFromJsonAsync<ControllerAccountDetailDto>($"/api/users/{user.Id}/details", WebJson);
        Assert.NotNull(accountDetail);
        Assert.Contains(accountDetail!.CreditHistory, t =>
            t.TransactionType == HostCreditTransactionType.AdminIssuance
            && string.Equals(t.AdminUsername, adminAuth.Username, StringComparison.OrdinalIgnoreCase));
        var issued = (await funded.Content.ReadFromJsonAsync<IssueHostCreditsResponseDto>(WebJson))!;
        Assert.Equal(100, issued.CreditsIssued);
        Assert.Equal(103, issued.NewBalance);

        // Suspend: access blocked, records preserved, notification email emitted.
        factory.EmailCapture.Clear();
        var suspend = await admin.PatchAsJsonAsync($"/api/users/{user.Id}/status", new UpdateUserStatusDto(true), WebJson);
        Assert.Equal(HttpStatusCode.OK, suspend.StatusCode);
        var blockedLogin = await anon.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(
            "managed.user@example.com", "ManagedPass#2026!"), WebJson);
        Assert.Equal(HttpStatusCode.Forbidden, blockedLogin.StatusCode);
        Assert.Contains(factory.EmailCapture.SentMessages, m => m.Category == "AccountSuspended");

        var restore = await admin.PatchAsJsonAsync($"/api/users/{user.Id}/status", new UpdateUserStatusDto(false), WebJson);
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        var restoredLogin = await anon.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(
            "managed.user@example.com", "ManagedPass#2026!"), WebJson);
        Assert.Equal(HttpStatusCode.OK, restoredLogin.StatusCode);

        // Permanent deletion is allowed only after suspension, and suspension is the final account email.
        factory.EmailCapture.Clear();
        var suspendBeforeDelete = await admin.PatchAsJsonAsync($"/api/users/{user.Id}/status", new UpdateUserStatusDto(true), WebJson);
        Assert.Equal(HttpStatusCode.OK, suspendBeforeDelete.StatusCode);
        Assert.Contains(factory.EmailCapture.SentMessages, m => m.Category == "AccountSuspended");

        var delete = await admin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/users/{user.Id}")
        {
            Content = JsonContent.Create(new DeleteUserAccountRequestDto("Retention test"), options: WebJson)
        });
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        var deleted = (await delete.Content.ReadFromJsonAsync<DeleteUserAccountResponseDto>(WebJson))!;
        Assert.True(deleted.Deleted);
        Assert.DoesNotContain(factory.EmailCapture.SentMessages, m => m.Category == "AccountDeleted");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var row = await db.Users.SingleAsync(u => u.Id == user.Id);
            Assert.True(row.IsDeleted);
            Assert.True(row.IsDisabled);
            // The hidden tombstone keeps the original credentials so both stay permanently reserved.
            Assert.Equal("managed.user@example.com", row.Email);
            Assert.Equal("managed-user", row.Username);
            Assert.Equal(2, await db.HostCreditTransactions.CountAsync(t => t.UserId == user.Id));
            Assert.Contains(await db.AuditEvents.ToListAsync(), a => a.EventType == "UserDeleted");
        }

        var deletedLogin = await anon.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(
            "managed.user@example.com", "ManagedPass#2026!"), WebJson);
        Assert.Equal(HttpStatusCode.Unauthorized, deletedLogin.StatusCode);

        // Deleted accounts vanish from lists and details, and their original email cannot be reused.
        var listed = await admin.GetFromJsonAsync<List<UserDto>>("/api/users", WebJson);
        Assert.DoesNotContain(listed!, u => u.Id == user.Id);
        Assert.Equal(HttpStatusCode.NotFound,
            (await admin.GetAsync($"/api/users/{user.Id}/details")).StatusCode);
        var reuse = await anon.PostAsJsonAsync("/api/auth/register", new RegisterAccountRequestDto(
            "managed.user", "managed.user@example.com", "ReusePass#2026!"), WebJson);
        Assert.True(reuse.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest,
            $"Expected reused deleted email to be rejected, got {(int)reuse.StatusCode}.");
    }
}
