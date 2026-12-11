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
using LeoAccess.Contracts.Credits;
using LeoAccess.Contracts.EmailNotifications;
using LeoAccess.Infrastructure.Persistence;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class EmailNotificationSystemTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static async Task<(HttpClient Client, LoginResponseDto Login)> SetupAdminAsync(
        BackendTestFactory factory,
        string email = "email-admin@example.com",
        string password = "EmailAdmin#2026!")
    {
        using var anon = factory.CreateClient();
        var setup = await anon.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto(email, "Email Admin", password),
            WebJson);
        setup.EnsureSuccessStatusCode();
        var login = (await setup.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        return (client, login);
    }

    private static async Task<ActivationKeyCreatedDto> CreateActivationKeyAsync(
        HttpClient admin,
        string email,
        int credits = 3)
    {
        var response = await admin.PostAsJsonAsync(
            "/api/activation-keys",
            new CreateActivationKeyRequestDto(
                TargetRole: AppRoles.Controller,
                ExpiresInMinutes: 60,
                MaxUses: 1,
                MaxHostQuota: 10,
                AssignedEmail: email,
                Note: "Email test activation",
                InitialHostCredits: credits),
            WebJson);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ActivationKeyCreatedDto>(WebJson))!;
    }

    private static async Task<LoginResponseDto> ActivateControllerAsync(
        HttpClient anon,
        ActivationKeyCreatedDto key,
        string email,
        string userName = "Email Controller",
        string password = "EmailCtrl#2026!")
    {
        var response = await anon.PostAsJsonAsync(
            "/api/auth/activate-controller",
            new ActivateControllerAccountRequestDto(
                key.RawActivationKey,
                email,
                userName,
                password,
                AppRoles.Controller,
                Username: userName.ToLowerInvariant().Replace(' ', '-')),
            WebJson);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Activation failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
    }

    private static string ExtractToken(EmailMessage message, string pathSegment)
    {
        var match = Regex.Match(
            message.PlainTextBody,
            $@"https://[^\s""<>]+/{Regex.Escape(pathSegment)}\?token=([A-Za-z0-9_%\-]+)",
            RegexOptions.CultureInvariant);
        Assert.True(match.Success, $"Expected {pathSegment} token in:\n{message.PlainTextBody}");
        return Uri.UnescapeDataString(match.Groups[1].Value);
    }

    private static async Task SetEmailVerifiedAsync(BackendTestFactory factory, string email)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var user = await db.Users.SingleAsync(u => u.Email == email);
        user.EmailVerified = true;
        user.EmailVerifiedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
    }

    [Fact]
    [Trait("Category", "EmailNotifications")]
    public async Task Registration_EmitsWelcomeAccountCreatedFunding_WithRenderedTemplates()
    {
        await using var factory = new BackendTestFactory(
            authRateLimitPermitCount: 200,
            requireEmailVerification: false,
            cooldownSeconds: 0,
            publicBaseUrl: "https://rdp.email.example");
        var (admin, _) = await SetupAdminAsync(factory);
        using var anon = factory.CreateClient();
        var key = await CreateActivationKeyAsync(admin, "new.controller@example.com", credits: 3);
        factory.EmailCapture.Clear();

        var login = await ActivateControllerAsync(anon, key, "new.controller@example.com", "New Controller");

        var messages = factory.EmailCapture.SentMessages;
        Assert.Contains(messages, m => m.Category == "EmailVerification" && m.ToAddress == login.Email);
        var welcome = Assert.Single(messages, m => m.Category == "Welcome" && m.ToAddress == login.Email);
        var created = Assert.Single(messages, m => m.Category == "AccountCreated" && m.ToAddress == login.Email);
        var funded = Assert.Single(messages, m => m.Category == "AccountFunded" && m.ToAddress == login.Email);

        Assert.Contains("NEW-CONTROLLER", welcome.PlainTextBody, StringComparison.Ordinal);
        Assert.Contains("new-controller", created.PlainTextBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("1", funded.PlainTextBody, StringComparison.Ordinal);
        Assert.Contains("Leon", funded.PlainTextBody, StringComparison.Ordinal);
        Assert.DoesNotContain("[[", welcome.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", welcome.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("[[", funded.HtmlBody, StringComparison.Ordinal);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var logs = await db.EmailDeliveryLogs
                .Where(l => l.RecipientEmail == login.Email && !l.IsTest)
                .ToListAsync();
            Assert.Contains(logs, l => l.TemplateKey == "Welcome" && l.Status == "AcceptedBySmtp");
            Assert.Contains(logs, l => l.TemplateKey == "AccountFunded" && l.Status == "AcceptedBySmtp");
            Assert.DoesNotContain(logs, l => l.ErrorMessage?.Contains("smtp", StringComparison.OrdinalIgnoreCase) == true);
        }
    }

    [Fact]
    [Trait("Category", "EmailNotifications")]
    public async Task AdminTemplateManagement_MandatoryLockPreviewTestAndRestore_Work()
    {
        await using var factory = new BackendTestFactory(
            authRateLimitPermitCount: 200,
            requireEmailVerification: false,
            cooldownSeconds: 0,
            publicBaseUrl: "https://rdp.email.example");
        var (admin, _) = await SetupAdminAsync(factory);

        var list = await admin.GetFromJsonAsync<IReadOnlyList<EmailTemplateSummaryDto>>(
            "/api/email-notifications/templates", WebJson);
        Assert.NotNull(list);
        Assert.Equal(11, list!.Count);
        Assert.Contains(list, t => t.Key == EmailTemplateKeys.PasswordReset && t.IsMandatory);
        Assert.DoesNotContain(list, t => t.Key == EmailTemplateKeys.AccountDeleted);
        foreach (var summary in list)
        {
            var template = await admin.GetFromJsonAsync<EmailTemplateDto>(
                $"/api/email-notifications/templates/{summary.Key}", WebJson);
            Assert.NotNull(template);
            Assert.Contains("Need help? Contact admin:", template!.HtmlBody, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("CONNECT", template.HtmlBody, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("STEALTH", template.HtmlBody, StringComparison.OrdinalIgnoreCase);
        }

        var reset = await admin.GetFromJsonAsync<EmailTemplateDto>(
            "/api/email-notifications/templates/PasswordReset", WebJson);
        Assert.NotNull(reset);
        Assert.True(reset!.IsMandatory);
        Assert.Contains(reset.Variables, v => v.Name == "reset_link" && v.Required);

        var disableAttempt = await admin.PutAsJsonAsync(
            "/api/email-notifications/templates/PasswordReset",
            new UpdateEmailTemplateRequestDto(reset.Subject, reset.HtmlBody, IsEnabled: false),
            WebJson);
        disableAttempt.EnsureSuccessStatusCode();
        var stillEnabled = (await disableAttempt.Content.ReadFromJsonAsync<EmailTemplateDto>(WebJson))!;
        Assert.True(stillEnabled.IsEnabled);

        var missingLink = await admin.PutAsJsonAsync(
            "/api/email-notifications/templates/PasswordReset",
            new UpdateEmailTemplateRequestDto("Reset password", "<p>No link here</p>", IsEnabled: true),
            WebJson);
        Assert.Equal(HttpStatusCode.BadRequest, missingLink.StatusCode);

        var customBody = "<p>Hello {{user_name}}, your secure link is <a href=\"{{reset_link}}\">here</a>.</p>";
        var update = await admin.PutAsJsonAsync(
            "/api/email-notifications/templates/PasswordReset",
            new UpdateEmailTemplateRequestDto("Custom reset for {{user_name}}", customBody, IsEnabled: true),
            WebJson);
        update.EnsureSuccessStatusCode();
        var updated = (await update.Content.ReadFromJsonAsync<EmailTemplateDto>(WebJson))!;
        Assert.Equal("Custom reset for {{user_name}}", updated.Subject);
        Assert.True(updated.UpdatedAt > DateTimeOffset.UtcNow.AddMinutes(-2));

        var previewRes = await admin.PostAsJsonAsync(
            "/api/email-notifications/templates/PasswordReset/preview",
            new PreviewEmailTemplateRequestDto(),
            WebJson);
        previewRes.EnsureSuccessStatusCode();
        var preview = (await previewRes.Content.ReadFromJsonAsync<RenderedEmailPreviewDto>(WebJson))!;
        Assert.Contains("Alex Morgan", preview.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("reset-password?token=RST_SAMPLE", preview.PlainTextBody, StringComparison.Ordinal);
        Assert.DoesNotContain("[[", preview.HtmlBody, StringComparison.Ordinal);

        factory.EmailCapture.Clear();
        var testRes = await admin.PostAsJsonAsync(
            "/api/email-notifications/templates/PasswordReset/test",
            new SendTemplateTestEmailRequestDto("qa.template@example.com"),
            WebJson);
        testRes.EnsureSuccessStatusCode();
        var test = (await testRes.Content.ReadFromJsonAsync<SendTemplateTestEmailResponseDto>(WebJson))!;
        Assert.True(test.Accepted);
        var testEmail = Assert.Single(factory.EmailCapture.SentMessages);
        Assert.Equal("EmailTemplateTest", testEmail.Category);
        Assert.StartsWith("[TEST]", testEmail.Subject, StringComparison.Ordinal);

        var restore = await admin.PostAsync(
            "/api/email-notifications/templates/PasswordReset/restore-default",
            content: null);
        restore.EnsureSuccessStatusCode();
        var restored = (await restore.Content.ReadFromJsonAsync<EmailTemplateDto>(WebJson))!;
        Assert.Equal("Reset your LEO ACCESS password", restored.Subject);

        var deliveries = await admin.GetFromJsonAsync<IReadOnlyList<EmailDeliveryLogDto>>(
            "/api/email-notifications/deliveries?take=20", WebJson);
        Assert.NotNull(deliveries);
        Assert.Contains(deliveries!, d => d.TemplateKey == "PasswordReset" && d.IsTest);
    }

    [Fact]
    [Trait("Category", "EmailNotifications")]
    public async Task PasswordResetAndChanged_PreserveSingleUseLink_AndEmitSecurityNotification()
    {
        await using var factory = new BackendTestFactory(
            authRateLimitPermitCount: 200,
            requireEmailVerification: false,
            cooldownSeconds: 0,
            publicBaseUrl: "https://rdp.email.example");
        var (_, adminLogin) = await SetupAdminAsync(factory, "reset-owner@example.com");

        using var anon = factory.CreateClient();
        factory.EmailCapture.Clear();
        var forgot = await anon.PostAsJsonAsync(
            "/api/auth/forgot-password",
            new ForgotPasswordRequestDto("reset-owner@example.com"),
            WebJson);
        forgot.EnsureSuccessStatusCode();
        var resetEmail = Assert.Single(factory.EmailCapture.SentMessages, m => m.Category == "PasswordReset");
        Assert.Contains("https://rdp.email.example/reset-password?token=RST_", resetEmail.PlainTextBody, StringComparison.Ordinal);
        var token = ExtractToken(resetEmail, "reset-password");

        var reset = await anon.PostAsJsonAsync(
            "/api/auth/reset-password",
            new ResetPasswordRequestDto(token, "ResetOwner#2027!", "ResetOwner#2027!"),
            WebJson);
        reset.EnsureSuccessStatusCode();
        Assert.Single(factory.EmailCapture.SentMessages, m => m.Category == "PasswordChanged");

        var reuse = await anon.PostAsJsonAsync(
            "/api/auth/reset-password",
            new ResetPasswordRequestDto(token, "ResetOwner#2028!", "ResetOwner#2028!"),
            WebJson);
        Assert.Equal(HttpStatusCode.Conflict, reuse.StatusCode);
        Assert.Equal(1, factory.EmailCapture.SentMessages.Count(m => m.Category == "PasswordChanged"));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var audits = await db.AuditEvents.ToListAsync();
            Assert.DoesNotContain(audits, a => a.Summary.Contains(token, StringComparison.Ordinal));
            var logs = await db.EmailDeliveryLogs.ToListAsync();
            Assert.DoesNotContain(logs, l => (l.ErrorMessage ?? string.Empty).Contains(token, StringComparison.Ordinal));
        }
    }

    [Fact]
    [Trait("Category", "EmailNotifications")]
    public async Task UsernameChange_EmitsMandatoryNotification_AndAuditEntry()
    {
        await using var factory = new BackendTestFactory(
            authRateLimitPermitCount: 200,
            requireEmailVerification: false,
            cooldownSeconds: 0,
            publicBaseUrl: "https://rdp.email.example");
        var (admin, _) = await SetupAdminAsync(factory);
        var create = await admin.PostAsJsonAsync(
            "/api/users",
            new CreateUserRequestDto("rename.me@example.com", "Rename Me", AppRoles.Controller, "RenameMe#2026!", InitialHostCredits: 0),
            WebJson);
        create.EnsureSuccessStatusCode();

        using var anon = factory.CreateClient();
        var login = (await (await anon.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequestDto("rename.me@example.com", "RenameMe#2026!"),
            WebJson)).Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        using var ctrl = factory.CreateClient();
        ctrl.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        factory.EmailCapture.Clear();

        var patch = await ctrl.PatchAsJsonAsync(
            "/api/auth/profile",
            new UpdateProfileRequestDto("Renamed Person", "renamed-person"),
            WebJson);
        patch.EnsureSuccessStatusCode();
        var updated = (await patch.Content.ReadFromJsonAsync<UserDto>(WebJson))!;
        Assert.Equal("renamed-person", updated.Username);

        var email = Assert.Single(factory.EmailCapture.SentMessages, m => m.Category == "UsernameChanged");
        Assert.Contains("renamed-person", email.PlainTextBody, StringComparison.Ordinal);
        Assert.Contains("rename.me", email.PlainTextBody, StringComparison.OrdinalIgnoreCase);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Contains(
            await db.AuditEvents.ToListAsync(),
            a => a.EventType == "UsernameChanged" && a.Summary.Contains("renamed-person", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "EmailNotifications")]
    public async Task AccountFunding_IsSentOncePerTransaction_AndDuplicateKeysAreSuppressed()
    {
        await using var factory = new BackendTestFactory(
            authRateLimitPermitCount: 200,
            requireEmailVerification: false,
            cooldownSeconds: 0,
            publicBaseUrl: "https://rdp.email.example");
        var (admin, _) = await SetupAdminAsync(factory);
        using var anon = factory.CreateClient();
        var key = await CreateActivationKeyAsync(admin, "funded.ctrl@example.com", credits: 2);
        var controller = await ActivateControllerAsync(anon, key, "funded.ctrl@example.com", "Funded Controller");

        factory.EmailCapture.Clear();
        var issue = await admin.PostAsJsonAsync(
            $"/api/users/{controller.UserId}/credits",
            new IssueHostCreditsRequestDto(5, "Duplicate prevention test"),
            WebJson);
        issue.EnsureSuccessStatusCode();
        var issued = (await issue.Content.ReadFromJsonAsync<IssueHostCreditsResponseDto>(WebJson))!;
        Assert.True(issued.EmailNotificationSent);
        var funded = Assert.Single(factory.EmailCapture.SentMessages, m => m.Category == "AccountFunded");
        Assert.Contains(issued.CreditsIssued.ToString(), funded.PlainTextBody, StringComparison.Ordinal);
        Assert.Contains(issued.NewBalance.ToString(), funded.PlainTextBody, StringComparison.Ordinal);

        using var scope = factory.Services.CreateScope();
        var notifications = scope.ServiceProvider.GetRequiredService<EmailNotificationService>();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var user = await db.Users.SingleAsync(u => u.Id == controller.UserId);
        var variables = EmailTemplateCatalog.BuildUserVariables(
            user.DisplayName,
            user.Username,
            user.Email,
            user.Id,
            "https://rdp.email.example",
            "support@leoaccess.online",
            DateTimeOffset.UtcNow);
        variables["amount"] = "5";
        variables["currency"] = "Host credits";
        variables["balance"] = "7";
        variables["previous_balance"] = "2";
        variables["transaction_reference"] = issued.Transaction.Id.ToString();
        variables["reason"] = "Duplicate prevention test";

        var duplicate = await notifications.SendAsync(new EmailNotificationEvent(
            EmailTemplateKeys.AccountFunded,
            $"account-funded:{issued.Transaction.Id:N}",
            user.Email,
            user.Id,
            variables));
        Assert.False(duplicate.Sent);
        Assert.Equal("DuplicateSuppressed", duplicate.Status);
        Assert.Single(factory.EmailCapture.SentMessages, m => m.Category == "AccountFunded");
    }

    [Fact]
    [Trait("Category", "EmailNotifications")]
    public async Task AdministratorTransfer_IsAtomic_NotifiesAndAudits()
    {
        await using var factory = new BackendTestFactory(
            authRateLimitPermitCount: 200,
            requireEmailVerification: false,
            cooldownSeconds: 0,
            publicBaseUrl: "https://rdp.email.example");
        var (primary, primaryLogin) = await SetupAdminAsync(factory);

        // A secondary Administrator is created through the primary Administrator's role action.
        var createSecondary = await primary.PostAsJsonAsync(
            "/api/users",
            new CreateUserRequestDto("secondary.admin@example.com", "Secondary Admin", AppRoles.Controller, "SecondaryAdmin#2026!", InitialHostCredits: 0),
            WebJson);
        createSecondary.EnsureSuccessStatusCode();
        var secondary = (await createSecondary.Content.ReadFromJsonAsync<UserDto>(WebJson))!;
        await SetEmailVerifiedAsync(factory, "secondary.admin@example.com");
        var promote = await primary.PatchAsJsonAsync(
            $"/api/users/{secondary.Id}/role",
            new UpdateUserRoleDto(AppRoles.Administrator),
            WebJson);
        promote.EnsureSuccessStatusCode();

        using var secondaryClient = factory.CreateClient();
        var secondaryLogin = await secondaryClient.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequestDto("secondary.admin@example.com", "SecondaryAdmin#2026!", ExpectedRole: AppRoles.Administrator),
            WebJson);
        secondaryLogin.EnsureSuccessStatusCode();
        var secondaryLoginDto = (await secondaryLogin.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        secondaryClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secondaryLoginDto.AccessToken);

        var create = await primary.PostAsJsonAsync(
            "/api/users",
            new CreateUserRequestDto("next.admin@example.com", "Next Admin", AppRoles.Controller, "NextAdmin#2026!", InitialHostCredits: 0),
            WebJson);
        create.EnsureSuccessStatusCode();
        var target = (await create.Content.ReadFromJsonAsync<UserDto>(WebJson))!;
        await SetEmailVerifiedAsync(factory, "next.admin@example.com");
        factory.EmailCapture.Clear();

        // The protected PRIMARY ADMINISTRATOR cannot transfer the designation away.
        var primaryTransfer = await primary.PostAsync($"/api/users/{target.Id}/transfer-administrator", content: null);
        Assert.Equal(HttpStatusCode.Conflict, primaryTransfer.StatusCode);

        // A secondary Administrator may still transfer Administrator access to a verified Controller.
        var transfer = await secondaryClient.PostAsync($"/api/users/{target.Id}/transfer-administrator", content: null);
        transfer.EnsureSuccessStatusCode();
        var result = (await transfer.Content.ReadFromJsonAsync<TransferAdministratorResponseDto>(WebJson))!;
        Assert.Equal(target.Id, result.PromotedUserId);
        Assert.Equal(secondary.Id, result.PreviousAdministratorUserId);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var admins = await db.Users.Where(u => u.Role == AppRoles.Administrator).ToListAsync();
            Assert.Equal(2, admins.Count);
            Assert.Contains(admins, a => a.Id == primaryLogin.UserId);
            Assert.Contains(admins, a => a.Id == target.Id);
            Assert.Equal(
                AppRoles.Controller,
                (await db.Users.SingleAsync(u => u.Id == secondary.Id)).Role);
            var audits = await db.AuditEvents.ToListAsync();
            Assert.Contains(audits, a => a.EventType == "AdministratorPrivilegesGranted");
            Assert.Contains(audits, a => a.EventType == "AdministratorPrivilegesTransferred");
        }

        var granted = Assert.Single(factory.EmailCapture.SentMessages, m => m.Category == "AdministratorGranted");
        Assert.Contains("next.admin@example.com", granted.PlainTextBody, StringComparison.OrdinalIgnoreCase);

        using (var stale = factory.CreateClient())
        {
            stale.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secondaryLoginDto.AccessToken);
            Assert.Equal(HttpStatusCode.Unauthorized, (await stale.GetAsync("/api/auth/me")).StatusCode);
        }

        using var newAdmin = factory.CreateClient();
        var newLogin = await newAdmin.PostAsJsonAsync(
            "/api/auth/login",
            new LoginRequestDto("next.admin@example.com", "NextAdmin#2026!"),
            WebJson);
        newLogin.EnsureSuccessStatusCode();
        var newLoginDto = (await newLogin.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        Assert.Equal(AppRoles.Administrator, newLoginDto.Role);

        newAdmin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", newLoginDto.AccessToken);
        var transferBack = await newAdmin.PostAsync($"/api/users/{secondary.Id}/transfer-administrator", content: null);
        transferBack.EnsureSuccessStatusCode();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var admins = await db.Users.Where(u => u.Role == AppRoles.Administrator).ToListAsync();
            Assert.Equal(2, admins.Count);
            Assert.Contains(admins, a => a.Id == primaryLogin.UserId);
            Assert.Contains(admins, a => a.Id == secondary.Id);
        }
    }

    [Fact]
    [Trait("Category", "EmailNotifications")]
    public async Task AdminEmailProviderSettings_EncryptPasswordAndHideItFromFrontend()
    {
        await using var factory = new BackendTestFactory(
            authRateLimitPermitCount: 200,
            requireEmailVerification: false,
            cooldownSeconds: 0);
        var (admin, _) = await SetupAdminAsync(factory);

        var initial = await admin.GetFromJsonAsync<EmailProviderSettingsDto>("/api/email-settings", WebJson);
        Assert.NotNull(initial);

        var update = await admin.PutAsJsonAsync("/api/email-settings", new UpdateEmailProviderSettingsRequestDto(
            "smtp.example.test",
            587,
            "smtp-user@example.test",
            "ProviderSecret#2026!",
            EmailSecurityModes.StartTls,
            "notifications@example.test",
            "LEO ACCESS Test",
            30), WebJson);
        update.EnsureSuccessStatusCode();
        var settings = (await update.Content.ReadFromJsonAsync<EmailProviderSettingsDto>(WebJson))!;
        Assert.True(settings.HasPassword);
        Assert.Equal("smtp.example.test", settings.Host);
        Assert.DoesNotContain("ProviderSecret", JsonSerializer.Serialize(settings));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var row = await db.EmailProviderSettings.SingleAsync();
            Assert.False(string.IsNullOrWhiteSpace(row.EncryptedPassword));
            Assert.DoesNotContain("ProviderSecret#2026!", row.EncryptedPassword, StringComparison.Ordinal);
            Assert.Equal("notifications@example.test", row.FromAddress);
        }

        // A blank password preserves the encrypted credential.
        var updateWithoutPassword = await admin.PutAsJsonAsync("/api/email-settings", new UpdateEmailProviderSettingsRequestDto(
            "smtp2.example.test",
            587,
            "smtp-user@example.test",
            null,
            EmailSecurityModes.StartTls,
            "notifications@example.test",
            "LEO ACCESS Test",
            30), WebJson);
        updateWithoutPassword.EnsureSuccessStatusCode();
        var second = (await updateWithoutPassword.Content.ReadFromJsonAsync<EmailProviderSettingsDto>(WebJson))!;
        Assert.True(second.HasPassword);
        Assert.Equal("smtp2.example.test", second.Host);
    }

    [Fact]
    [Trait("Category", "EmailNotifications")]
    public void AllDefaultTemplates_RenderWithoutLeftoverPlaceholders_AndEscapeUserValues()
    {
        var service = new EmailTemplateService(
            db: null!,
            configuration: new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            relayOptions: new LeoAccess.Backend.Configuration.RelayOptions(),
            environment: new TestHostEnvironment());

        foreach (var definition in EmailTemplateCatalog.All)
        {
            var vars = EmailTemplateCatalog.BuildSampleVariables(
                definition.Key, "https://rdp.email.example", "support@leoaccess.online");
            var rendered = service.Render(definition, definition.DefaultSubject, definition.DefaultHtmlBody, vars);
            Assert.False(string.IsNullOrWhiteSpace(rendered.Subject));
            Assert.False(string.IsNullOrWhiteSpace(rendered.HtmlBody));
            Assert.False(string.IsNullOrWhiteSpace(rendered.PlainTextBody));
            Assert.DoesNotContain("[[", rendered.HtmlBody, StringComparison.Ordinal);
            Assert.DoesNotContain("{{", rendered.HtmlBody, StringComparison.Ordinal);
            Assert.DoesNotContain("<script", rendered.HtmlBody, StringComparison.OrdinalIgnoreCase);

            var escapedVars = new Dictionary<string, string>(vars, StringComparer.OrdinalIgnoreCase)
            {
                ["user_name"] = "<b>Alice & Co</b>"
            };
            var escaped = service.Render(definition, definition.DefaultSubject, definition.DefaultHtmlBody, escapedVars);
            Assert.Contains("&lt;b&gt;Alice &amp; Co&lt;/b&gt;", escaped.HtmlBody, StringComparison.Ordinal);
            Assert.DoesNotContain("<b>Alice & Co</b>", escaped.HtmlBody, StringComparison.Ordinal);
        }
    }

    private sealed class TestHostEnvironment : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "LeoAccess.Backend.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
