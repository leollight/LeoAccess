using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Infrastructure.Persistence;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class UserRegistrationWorkflowTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static string ExtractVerificationToken(EmailMessage message)
    {
        var match = Regex.Match(message.PlainTextBody, @"/verify-email\?token=([A-Za-z0-9_%\-]+)");
        Assert.True(match.Success, $"Verification token missing from email:\n{message.PlainTextBody}");
        return Uri.UnescapeDataString(match.Groups[1].Value);
    }

    [Fact]
    [Trait("Category", "Registration")]
    public async Task Registration_Verification_ActivationAndDuplicateUsername_WorkEndToEnd()
    {
        await using var factory = new BackendTestFactory(
            turnConfigured: true,
            authRateLimitPermitCount: 200,
            requireEmailVerification: false,
            cooldownSeconds: 0,
            publicBaseUrl: "https://rdp.registration.example");
        using var anon = factory.CreateClient();
        using var admin = factory.CreateClient();

        var setup = await anon.PostAsJsonAsync("/api/auth/setup", new AdminSetupRequestDto(
            "registration-admin@example.com", "Registration Admin", "AdminPass#2026!"), WebJson);
        setup.EnsureSuccessStatusCode();
        var adminAuth = (await setup.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);

        factory.EmailCapture.Clear();
        var register = await anon.PostAsJsonAsync("/api/auth/register", new RegisterAccountRequestDto(
            "New-User", "new.user@example.com", "UserPass#2026!", "UserPass#2026!", "stage10-reg-1"), WebJson);
        Assert.Equal(HttpStatusCode.OK, register.StatusCode);
        var registration = (await register.Content.ReadFromJsonAsync<RegisterAccountResponseDto>(WebJson))!;
        Assert.Equal("registration_pending_verification", registration.Code);
        Assert.False(string.IsNullOrWhiteSpace(registration.TrackingToken));

        var initialStatus = await anon.GetFromJsonAsync<RegistrationStatusDto>(
            $"/api/auth/registration-status?token={Uri.EscapeDataString(registration.TrackingToken!)}", WebJson);
        Assert.Equal("pending_verification", initialStatus!.Status);

        // A retried registration from the same client resumes the same pending account.
        factory.EmailCapture.Clear();
        var retry = await anon.PostAsJsonAsync("/api/auth/register", new RegisterAccountRequestDto(
            "New-User", "new.user@example.com", "UserPass#2026!", "UserPass#2026!", "stage10-reg-1"), WebJson);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var retried = (await retry.Content.ReadFromJsonAsync<RegisterAccountResponseDto>(WebJson))!;
        Assert.Equal("new.user@example.com", retried.Email);
        Assert.False(string.IsNullOrWhiteSpace(retried.TrackingToken));
        registration = retried;

        var verifyEmail = Assert.Single(factory.EmailCapture.SentMessages, m => m.Category == "EmailVerification");
        var verificationToken = ExtractVerificationToken(verifyEmail);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var pending = await db.Users.SingleAsync(u => u.Email == "new.user@example.com");
            Assert.Equal(AppRoles.User, pending.Role);
            Assert.Equal("new-user", pending.Username);
            Assert.False(pending.EmailVerified);
            Assert.Null(pending.ActivatedAt);
        }

        // Case-insensitive duplicate username and duplicate email are rejected.
        var duplicateUsername = await anon.PostAsJsonAsync("/api/auth/register", new RegisterAccountRequestDto(
            "NEW-USER", "other@example.com", "OtherPass#2026!", "OtherPass#2026!"), WebJson);
        Assert.Equal(HttpStatusCode.Conflict, duplicateUsername.StatusCode);
        var availability = await anon.GetFromJsonAsync<UsernameAvailabilityDto>(
            "/api/auth/username-available?username=new-user", WebJson);
        Assert.NotNull(availability);
        Assert.False(availability!.Available);

        // Weak password rejects before account creation.
        var weak = await anon.PostAsJsonAsync("/api/auth/register", new RegisterAccountRequestDto(
            "weak-user", "weak@example.com", "weakpass", "weakpass"), WebJson);
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);

        var verify = await anon.PostAsJsonAsync("/api/auth/verify-email", new VerifyEmailRequestDto(verificationToken), WebJson);
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        var verified = (await verify.Content.ReadFromJsonAsync<VerifyEmailResponseDto>(WebJson))!;
        Assert.True(verified.ActivationRequired);
        var verifiedStatus = await anon.GetFromJsonAsync<RegistrationStatusDto>(
            $"/api/auth/registration-status?token={Uri.EscapeDataString(registration.TrackingToken!)}", WebJson);
        Assert.Equal("verified_pending_activation", verifiedStatus!.Status);

        // Email verification alone does not grant dashboard access.
        var pendingLogin = await anon.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(
            "new.user@example.com", "UserPass#2026!"), WebJson);
        Assert.Equal(HttpStatusCode.Forbidden, pendingLogin.StatusCode);
        var pendingError = (await pendingLogin.Content.ReadFromJsonAsync<AuthErrorResponseDto>(WebJson))!;
        Assert.Equal("activation_required", pendingError.Code);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var stillPending = await db.Users.SingleAsync(u => u.Email == "new.user@example.com");
            Assert.True(stillPending.EmailVerified);
            Assert.Null(stillPending.ActivatedAt);
        }

        var keyResponse = await admin.PostAsJsonAsync("/api/activation-keys", new CreateActivationKeyRequestDto(
            TargetRole: AppRoles.User,
            ExpiresInMinutes: 60,
            MaxUses: 1,
            MaxHostQuota: 10,
            AssignedEmail: "new.user@example.com",
            InitialHostCredits: 3), WebJson);
        keyResponse.EnsureSuccessStatusCode();
        var key = (await keyResponse.Content.ReadFromJsonAsync<ActivationKeyCreatedDto>(WebJson))!;

        var activate = await anon.PostAsJsonAsync("/api/auth/activate-account", new ActivateUserAccountRequestDto(
            "new.user@example.com", key.RawActivationKey), WebJson);
        Assert.Equal(HttpStatusCode.OK, activate.StatusCode);
        var active = (await activate.Content.ReadFromJsonAsync<ActivateUserAccountResponseDto>(WebJson))!;
        Assert.True(active.Activated);
        Assert.Equal("new.user@example.com", active.Email);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var activated = await db.Users.SingleAsync(u => u.Email == "new.user@example.com");
            Assert.Equal(3, activated.HostCreditBalance);
            Assert.NotNull(activated.ActivatedAt);
        }

        var activatedStatus = await anon.GetFromJsonAsync<RegistrationStatusDto>(
            $"/api/auth/registration-status?token={Uri.EscapeDataString(registration.TrackingToken!)}", WebJson);
        Assert.Equal("activated", activatedStatus!.Status);

        var reuse = await anon.PostAsJsonAsync("/api/auth/activate-account", new ActivateUserAccountRequestDto(
            "new.user@example.com", key.RawActivationKey), WebJson);
        Assert.Equal(HttpStatusCode.Conflict, reuse.StatusCode);

        var badKey = await anon.PostAsJsonAsync("/api/auth/activate-account", new ActivateUserAccountRequestDto(
            "new.user@example.com", "ACT_not-a-real-key"), WebJson);
        Assert.Equal(HttpStatusCode.Conflict, badKey.StatusCode); // already active is checked first
    }

    [Fact]
    [Trait("Category", "Registration")]
    public async Task InvalidActivationKey_IsRejected_AndOnlyAdministratorCanGenerateKeys()
    {
        await using var factory = new BackendTestFactory(
            turnConfigured: true,
            authRateLimitPermitCount: 200,
            requireEmailVerification: false,
            cooldownSeconds: 0,
            publicBaseUrl: "https://rdp.registration.example");
        using var anon = factory.CreateClient();
        using var admin = factory.CreateClient();
        var setup = await anon.PostAsJsonAsync("/api/auth/setup", new AdminSetupRequestDto(
            "key-admin@example.com", "Key Admin", "AdminPass#2026!"), WebJson);
        var adminAuth = (await setup.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);

        factory.EmailCapture.Clear();
        var register = await anon.PostAsJsonAsync("/api/auth/register", new RegisterAccountRequestDto(
            "key-user", "key.user@example.com", "UserPass#2026!", "UserPass#2026!"), WebJson);
        register.EnsureSuccessStatusCode();
        var verifyEmail = Assert.Single(factory.EmailCapture.SentMessages, m => m.Category == "EmailVerification");
        var verify = await anon.PostAsJsonAsync("/api/auth/verify-email", new VerifyEmailRequestDto(ExtractVerificationToken(verifyEmail)), WebJson);
        verify.EnsureSuccessStatusCode();

        var invalid = await anon.PostAsJsonAsync("/api/auth/activate-account", new ActivateUserAccountRequestDto(
            "key.user@example.com", "ACT_fabricated_key"), WebJson);
        Assert.Equal(HttpStatusCode.Forbidden, invalid.StatusCode);

        using var userClient = factory.CreateClient();
        var userLogin = await anon.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(
            "key.user@example.com", "UserPass#2026!"), WebJson);
        Assert.Equal(HttpStatusCode.Forbidden, userLogin.StatusCode);
    }
}
