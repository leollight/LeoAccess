using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.EmailNotifications;

namespace LeoAccess.Backend.Services;

public sealed record EmailTemplateVariableDefinition(
    string Name,
    string Description,
    bool Required);

public sealed record EmailTemplateDefinition(
    string Key,
    string Name,
    string Description,
    bool IsMandatory,
    string DefaultSubject,
    string DefaultHtmlBody,
    IReadOnlyList<EmailTemplateVariableDefinition> Variables);

/// <summary>
/// Server-owned catalog of the seven administrator-managed notification templates.
/// Template rows are seeded from these defaults; wording can then be edited in the dashboard.
/// </summary>
public static class EmailTemplateCatalog
{
    private const string EmailLogoUrl = "https://connect.leoaccess.online/brand/leo-access-logo-white.png";
    private const string EmailEmblemUrl = "https://connect.leoaccess.online/brand/leo-access-emblem-white.png";

    private static readonly Regex PlaceholderPattern = new(
        @"\{\{\s*([A-Za-z0-9_]+)\s*\}\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly IReadOnlyDictionary<string, string> VariableDescriptions =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["user_name"] = "Recipient username, capitalised for presentation.",
            ["username"] = "Recipient account username.",
            ["email"] = "Recipient email address.",
            ["account_id"] = "LEO ACCESS account identifier.",
            ["amount"] = "Number of Leon added.",
            ["currency"] = "Unit label for the credited amount.",
            ["balance"] = "Resulting Leon balance.",
            ["previous_balance"] = "Leon balance before the transaction.",
            ["transaction_reference"] = "Unique credit transaction reference.",
            ["reason"] = "Administrator-supplied credit reason.",
            ["new_username"] = "Newly assigned username.",
            ["previous_username"] = "Previous username.",
            ["date"] = "Event date (UTC+1).",
            ["time"] = "Event time (UTC+1).",
            ["reset_link"] = "Single-use, expiring password reset URL.",
            ["verify_link"] = "Single-use email verification URL.",
            ["confirm_link"] = "Single-use email-change confirmation URL.",
            ["expires_at"] = "Expiry date and time for the secure action.",
            ["login_link"] = "Trusted LEO ACCESS sign-in/download URL.",
            ["support_email"] = "Configured support email address."
        };

    private static readonly EmailTemplateVariableDefinition[] WelcomeVariables =
    [
        Var("user_name", true), Var("username"), Var("email"), Var("account_id"),
        Var("login_link", true), Var("support_email"), Var("date"), Var("time")
    ];

    private static readonly EmailTemplateVariableDefinition[] EmailVerificationVariables =
    [
        Var("user_name", true), Var("username"), Var("email"), Var("account_id"),
        Var("verify_link", true), Var("expires_at"), Var("support_email")
    ];

    private static readonly EmailTemplateVariableDefinition[] EmailChangeVerificationVariables =
    [
        Var("user_name", true), Var("username"), Var("email"), Var("account_id"),
        Var("confirm_link", true), Var("expires_at"), Var("support_email")
    ];

    private static readonly EmailTemplateVariableDefinition[] AccountCreatedVariables =
    [
        Var("user_name", true), Var("username"), Var("email"), Var("account_id"),
        Var("login_link", true), Var("support_email"), Var("date"), Var("time")
    ];

    private static readonly EmailTemplateVariableDefinition[] PasswordResetVariables =
    [
        Var("user_name", true), Var("username"), Var("email"), Var("account_id"),
        Var("reset_link", true), Var("support_email"), Var("date"), Var("time")
    ];

    private static readonly EmailTemplateVariableDefinition[] AccountFundedVariables =
    [
        Var("user_name", true), Var("username"), Var("email"), Var("account_id"),
        Var("amount", true), Var("currency", true), Var("transaction_reference", true),
        Var("balance", true), Var("previous_balance"), Var("reason"),
        Var("login_link"), Var("support_email"), Var("date"), Var("time")
    ];

    private static readonly EmailTemplateVariableDefinition[] UsernameChangedVariables =
    [
        Var("user_name", true), Var("username"), Var("email"), Var("account_id"),
        Var("new_username", true), Var("previous_username", true),
        Var("login_link"), Var("support_email"), Var("date"), Var("time")
    ];

    private static readonly EmailTemplateVariableDefinition[] AdministratorGrantedVariables =
    [
        Var("user_name", true), Var("username"), Var("email"), Var("account_id"),
        Var("login_link", true), Var("support_email"), Var("date"), Var("time")
    ];

    private static readonly EmailTemplateVariableDefinition[] AdministratorRevokedVariables =
    [
        Var("user_name", true), Var("username"), Var("email"), Var("account_id"),
        Var("support_email"), Var("date"), Var("time")
    ];

    private static readonly EmailTemplateVariableDefinition[] AccountSuspendedVariables =
    [
        Var("user_name", true), Var("username"), Var("email"), Var("account_id"),
        Var("reason"), Var("support_email"), Var("date"), Var("time")
    ];

    private static readonly EmailTemplateVariableDefinition[] AccountDeletedVariables =
    [
        Var("user_name", true), Var("username"), Var("email"), Var("account_id"),
        Var("support_email"), Var("date"), Var("time")
    ];

    private static readonly EmailTemplateVariableDefinition[] PasswordChangedVariables =
    [
        Var("user_name", true), Var("username"), Var("email"), Var("account_id"),
        Var("login_link"), Var("support_email"), Var("date"), Var("time")
    ];

    public static IReadOnlyList<EmailTemplateDefinition> All { get; } =
    [
        new(
            EmailTemplateKeys.Welcome,
            "Welcome Email",
            "Sent immediately after a User completes registration and activation.",
            IsMandatory: false,
            DefaultSubject: "Welcome to LEO ACCESS, {{user_name}}",
            DefaultHtmlBody: BuildWelcomeBody(),
            Variables: WelcomeVariables),
        new(
            EmailTemplateKeys.EmailVerification,
            "Email Verification",
            "Single-use link that verifies ownership of a new or changed email address.",
            IsMandatory: true,
            DefaultSubject: "Verify your LEO ACCESS email address",
            DefaultHtmlBody: BuildEmailVerificationBody(),
            Variables: EmailVerificationVariables),
        new(
            EmailTemplateKeys.EmailChangeVerification,
            "Email Change Verification",
            "Single-use link that confirms a requested email-address change.",
            IsMandatory: true,
            DefaultSubject: "Confirm your new LEO ACCESS email address",
            DefaultHtmlBody: BuildEmailChangeVerificationBody(),
            Variables: EmailChangeVerificationVariables),
        new(
            EmailTemplateKeys.AccountCreated,
            "Account Created Confirmation",
            "Confirms that registration and account activation succeeded.",
            IsMandatory: false,
            DefaultSubject: "Your LEO ACCESS account is ready",
            DefaultHtmlBody: BuildAccountCreatedBody(),
            Variables: AccountCreatedVariables),
        new(
            EmailTemplateKeys.PasswordReset,
            "Password Reset",
            "Secure single-use, expiring password recovery link.",
            IsMandatory: true,
            DefaultSubject: "Reset your LEO ACCESS password",
            DefaultHtmlBody: BuildPasswordResetBody(),
            Variables: PasswordResetVariables),
        new(
            EmailTemplateKeys.AccountFunded,
            "Account Funded",
            "Sent after a Leon transaction has committed and the balance is updated.",
            IsMandatory: true,
            DefaultSubject: "LEO ACCESS account funded: +{{amount}} {{currency}}",
            DefaultHtmlBody: BuildAccountFundedBody(),
            Variables: AccountFundedVariables),
        new(
            EmailTemplateKeys.UsernameChanged,
            "Username Changed",
            "Security notification after a successful username change.",
            IsMandatory: true,
            DefaultSubject: "Your LEO ACCESS username was changed",
            DefaultHtmlBody: BuildUsernameChangedBody(),
            Variables: UsernameChangedVariables),
        new(
            EmailTemplateKeys.AdministratorGranted,
            "Administrator Access Granted",
            "Sent when a User is promoted to Administrator.",
            IsMandatory: true,
            DefaultSubject: "You now have Administrator access to LEO ACCESS",
            DefaultHtmlBody: BuildAdministratorGrantedBody(),
            Variables: AdministratorGrantedVariables),
        new(
            EmailTemplateKeys.AdministratorRevoked,
            "Administrator Access Removed",
            "Sent when an Administrator is demoted to User.",
            IsMandatory: true,
            DefaultSubject: "Your LEO ACCESS Administrator access was removed",
            DefaultHtmlBody: BuildAdministratorRevokedBody(),
            Variables: AdministratorRevokedVariables),
        new(
            EmailTemplateKeys.PasswordChanged,
            "Password Changed",
            "Security notification after a password reset or self-service password change.",
            IsMandatory: true,
            DefaultSubject: "Your LEO ACCESS password was changed",
            DefaultHtmlBody: BuildPasswordChangedBody(),
            Variables: PasswordChangedVariables),
        new(
            EmailTemplateKeys.AccountSuspended,
            "Account Suspended",
            "Sent when an account is suspended; this is the final account-related email.",
            IsMandatory: true,
            DefaultSubject: "Your LEO ACCESS account has been suspended",
            DefaultHtmlBody: BuildAccountSuspendedBody(),
            Variables: AccountSuspendedVariables),
    ];

    private static EmailTemplateVariableDefinition Var(string name, bool required = false) =>
        new(name, VariableDescriptions.TryGetValue(name, out var description) ? description : name, required);

    public static EmailTemplateDefinition? Find(string? key) =>
        string.IsNullOrWhiteSpace(key)
            ? null
            : All.FirstOrDefault(d => string.Equals(d.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<EmailTemplateVariableDto> BuildVariableDtos(
        string key,
        string trustedBaseUrl,
        string supportEmail)
    {
        var definition = Find(key);
        if (definition is null)
            return [];

        var samples = BuildSampleVariables(key, trustedBaseUrl, supportEmail);
        return definition.Variables
            .Select(v => new EmailTemplateVariableDto(
                v.Name,
                v.Description,
                v.Required,
                samples.TryGetValue(v.Name, out var sample) ? sample : string.Empty))
            .ToList();
    }

    public static IReadOnlyDictionary<string, string> BuildSampleVariables(
        string key,
        string trustedBaseUrl,
        string supportEmail)
    {
        var baseUrl = string.IsNullOrWhiteSpace(trustedBaseUrl)
            ? "https://connect.leoaccess.online"
            : trustedBaseUrl.TrimEnd('/');
        var now = DateTimeOffset.UtcNow;

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["user_name"] = "Alex Morgan",
            ["username"] = "ALEX.MORGAN",
            ["email"] = "alex.morgan@example.com",
            ["account_id"] = "LEO4X7A",
            ["amount"] = "5",
            ["currency"] = "Leon",
            ["balance"] = "15",
            ["previous_balance"] = "10",
            ["transaction_reference"] = "HCT-2026-000123",
            ["reason"] = "Administrator allocation",
            ["new_username"] = "ALEX.MORGAN",
            ["previous_username"] = "ALEX",
            ["date"] = ToDisplayFixed(now).ToString("dd/MM/yyyy"),
            ["time"] = ToDisplayFixed(now).ToString("HH:mm"),
            ["reset_link"] = $"{baseUrl}/reset-password?token=RST_SAMPLE_TOKEN_ONLY",
            ["verify_link"] = $"{baseUrl}/verify-email?token=VER_SAMPLE_TOKEN_ONLY",
            ["confirm_link"] = $"{baseUrl}/verify-email-change?token=EMC_SAMPLE_TOKEN_ONLY",
            ["expires_at"] = ToDisplayFixed(now.AddHours(24)).ToString("dd/MM/yyyy HH:mm"),
            ["login_link"] = $"{baseUrl}/open/account?target=account",
            ["support_email"] = string.IsNullOrWhiteSpace(supportEmail) ? "Leoaccess.online@gmail.com" : supportEmail.Trim(),
            ["EmailLogoUrl"] = EmailLogoUrl,
            ["EmailEmblemUrl"] = EmailEmblemUrl
        };
    }

    public static Dictionary<string, string> BuildUserVariables(
        string? displayName,
        string? username,
        string email,
        Guid accountId,
        string? trustedBaseUrl,
        string supportEmail,
        DateTimeOffset now,
        string? accountCode = null)
    {
        var baseUrl = string.IsNullOrWhiteSpace(trustedBaseUrl)
            ? string.Empty
            : trustedBaseUrl.TrimEnd('/');

        var canonicalUsername = string.IsNullOrWhiteSpace(username) ? ResolveUsername(email) : username.Trim();
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["user_name"] = AccountIdentity.DisplayUsername(canonicalUsername),
            ["username"] = AccountIdentity.DisplayUsername(canonicalUsername),
            ["email"] = AccountIdentity.DisplayEmail(email),
            ["account_id"] = string.IsNullOrWhiteSpace(accountCode)
                ? accountId.ToString()
                : accountCode.Trim().ToUpperInvariant(),
            ["date"] = ToDisplayFixed(now).ToString("dd/MM/yyyy"),
            ["time"] = ToDisplayFixed(now).ToString("HH:mm"),
            ["login_link"] = string.IsNullOrWhiteSpace(baseUrl) ? string.Empty : $"{baseUrl}/open/account?target=account",
            ["support_email"] = string.IsNullOrWhiteSpace(supportEmail) ? "Leoaccess.online@gmail.com" : supportEmail.Trim(),
            ["EmailLogoUrl"] = EmailLogoUrl,
            ["EmailEmblemUrl"] = EmailEmblemUrl
        };
    }

    private static DateTimeOffset ToDisplayFixed(DateTimeOffset value)
        => value.ToUniversalTime().ToOffset(TimeSpan.FromHours(1));

    public static string ResolveUsername(string email)
    {
        var at = email.IndexOf('@');
        return at > 0 ? email[..at] : email;
    }


    public static EmailTemplateValidationResult Validate(
        EmailTemplateDefinition definition,
        string subject,
        string htmlBody)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(subject))
            errors.Add("Subject is required.");
        else if (subject.Trim().Length > 300)
            errors.Add("Subject must be 300 characters or fewer.");

        if (string.IsNullOrWhiteSpace(htmlBody))
            errors.Add("Email body is required.");
        else if (htmlBody.Length > 200_000)
            errors.Add("Email body must be 200,000 characters or fewer.");

        if (errors.Count > 0)
            return new EmailTemplateValidationResult(false, errors);

        var allowed = definition.Variables
            .Select(v => v.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var used = PlaceholderPattern.Matches(subject + "\n" + htmlBody)
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var name in used.Where(name => !allowed.Contains(name)))
            errors.Add("Unknown template variable '{{" + name + "}}'.");

        var bodyAndSubject = subject + "\n" + htmlBody;
        foreach (var required in definition.Variables.Where(v => v.Required))
        {
            var requiredPattern = @"\{\{\s*" + Regex.Escape(required.Name) + @"\s*\}\}";
            if (!Regex.IsMatch(
                    bodyAndSubject,
                    requiredPattern,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                errors.Add("Required template variable '{{" + required.Name + "}}' is missing.");
            }
        }

        if (Regex.IsMatch(htmlBody, @"<\s*script\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            errors.Add("Script tags are not permitted in email templates.");
        if (Regex.IsMatch(htmlBody, @"\son[a-z]+\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            errors.Add("Inline event-handler attributes (for example onclick=) are not permitted.");
        if (Regex.IsMatch(htmlBody, @"javascript\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            errors.Add("javascript: URLs are not permitted.");

        return new EmailTemplateValidationResult(errors.Count == 0, errors);
    }

    private static string BuildShell(
        string accentA,
        string accentB,
        string eyebrow,
        string headline,
        string contentHtml,
        string footerNote)
    {
        // Every template shares the approved logo/navigation structure while using its own
        // professional accent treatment for the header band.
        var html = $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width,initial-scale=1"/>
<title>LEO ACCESS</title>
</head>
<body style="margin:0;padding:0;background:#eaf1fb;font-family:'Segoe UI',Arial,sans-serif;color:#0f172a;">
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="background:#eaf1fb;padding:26px 12px;">
<tr><td align="center">
<table role="presentation" width="640" cellpadding="0" cellspacing="0" border="0" style="max-width:640px;width:100%;background:#ffffff;border-radius:20px;overflow:hidden;border:1px solid #cfdff2;box-shadow:0 22px 65px rgba(6,27,73,0.16);">
<tr><td style="height:5px;background:#20C997;font-size:0;line-height:0;">&nbsp;</td></tr>
<tr><td style="background:{{accentA}};background-image:linear-gradient(120deg,{{accentA}} 0%,{{accentB}} 100%);padding:26px 32px;">
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0"><tr>
<td><img src="{{EmailLogoUrl}}" width="250" alt="LEO ACCESS" style="display:block;width:250px;max-width:78%;height:auto;border:0;"/></td>
<td align="right" style="font-size:10px;font-weight:700;letter-spacing:1.8px;color:#FFFFFF;text-transform:uppercase;">CONNECT • ACCESS • STEALTH</td>
</tr></table>
</td></tr>
<tr><td style="height:4px;background:#20C997;font-size:0;line-height:0;">&nbsp;</td></tr>
<tr><td style="padding:34px 34px 8px;">
<div style="font-size:10.5px;font-weight:800;letter-spacing:2px;text-transform:uppercase;color:#1769FF;margin-bottom:10px;">{{eyebrow}}</div>
<h1 style="margin:0 0 18px;font-size:27px;line-height:1.25;font-weight:800;color:#061B49;">{{headline}}</h1>
{{contentHtml}}
</td></tr>
<tr><td style="padding:8px 34px 30px;">
<div style="border-top:1px solid #e2ebf7;padding-top:18px;font-size:11.5px;line-height:1.7;color:#5b6f88;">
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0"><tr>
<td style="vertical-align:middle;"><img src="{{EmailEmblemUrl}}" width="34" height="34" alt="LEO ACCESS emblem" style="display:block;width:34px;height:34px;border:0;"/></td>
<td style="padding-left:10px;vertical-align:middle;"><div style="font-weight:800;color:#123BCE;letter-spacing:1.4px;">LEO ACCESS</div><div style="font-size:11px;color:#6b7f98;">by DAVINCII</div></td>
</tr></table>
<div style="margin-top:12px;">{{footerNote}}</div>
@@STANDARD_HELP@@
</div>
</td></tr>
</table>
<div style="max-width:640px;margin:14px auto 0;font-size:10.5px;line-height:1.6;color:#7d8fa6;text-align:center;">This is an automated notification from the LEO ACCESS control plane. Do not reply with passwords or secret keys.</div>
</td></tr>
</table>
</body>
</html>
""";

        html = html.Replace("{{accentA}}", accentA).Replace("{{accentB}}", accentB);
        html = html.Replace(
            "@@STANDARD_HELP@@",
            "<div style=\"margin-top:10px;\">Need help? Contact admin: <a href=\"mailto:[[support_email]]\" style=\"color:#1769ff;text-decoration:none;font-weight:700;\">[[support_email]]</a></div>");
        return html.Replace("[[", "{{").Replace("]]", "}}");
    }

    private static string DetailRow(string label, string valuePlaceholder) =>
        $"""
<tr>
<td style="padding:9px 0;border-bottom:1px solid #edf2f9;font-size:12.5px;color:#64748b;width:42%;">{label}</td>
<td style="padding:9px 0;border-bottom:1px solid #edf2f9;font-size:13px;font-weight:700;color:#0f172a;">{valuePlaceholder}</td>
</tr>
""";

    private static string Button(string urlPlaceholder, string label, string accentA, string accentB) =>
        $"""
<table role="presentation" cellpadding="0" cellspacing="0" border="0" style="margin:24px 0 18px;"><tr>
<td style="border-radius:10px;background:{accentA};background-image:linear-gradient(90deg,{accentA},{accentB});">
<a href="{urlPlaceholder}" style="display:inline-block;padding:14px 26px;font-size:14px;font-weight:800;color:#ffffff;text-decoration:none;border-radius:10px;">{label}</a>
</td></tr></table>
""";

    private static string BuildEmailVerificationBody() => BuildShell(
        "#123BCE", "#1769FF", "Verify your email", "Confirm your LEO ACCESS email address.",
        """
<p style="margin:0 0 16px;font-size:14.5px;line-height:1.75;color:#334155;">Hello <strong>[[user_name]]</strong>,</p>
<p style="margin:0 0 18px;font-size:14px;line-height:1.75;color:#334155;">An account was created for <strong>[[email]]</strong>. Confirm this address to continue with activation.</p>
<table role="presentation" cellpadding="0" cellspacing="0" border="0" style="margin:26px 0 18px;"><tr>
<td style="border-radius:10px;background:#1769FF;background-image:linear-gradient(90deg,#123BCE,#00AFFF);">
<a href="[[verify_link]]" style="display:inline-block;padding:15px 28px;font-size:14px;font-weight:800;color:#ffffff;text-decoration:none;border-radius:10px;letter-spacing:0.4px;">VERIFY EMAIL ADDRESS</a>
</td></tr></table>
<p style="margin:0;font-size:12px;line-height:1.7;color:#64748b;">This single-use link expires at <strong>[[expires_at]]</strong>. If you did not create this account, you can ignore this email.</p>
""",
        """Keep your account secure. This verification link is single-use and expires automatically.""");

    private static string BuildEmailChangeVerificationBody() => BuildShell(
        "#123BCE", "#1769FF", "Confirm your new email", "Approve your LEO ACCESS email change.",
        """
<p style="margin:0 0 16px;font-size:14.5px;line-height:1.75;color:#334155;">Hello <strong>[[user_name]]</strong>,</p>
<p style="margin:0 0 18px;font-size:14px;line-height:1.75;color:#334155;">Confirm the new email address for your LEO ACCESS account: <strong>[[email]]</strong>.</p>
<table role="presentation" cellpadding="0" cellspacing="0" border="0" style="margin:26px 0 18px;"><tr>
<td style="border-radius:10px;background:#1769FF;background-image:linear-gradient(90deg,#123BCE,#00AFFF);">
<a href="[[confirm_link]]" style="display:inline-block;padding:15px 28px;font-size:14px;font-weight:800;color:#ffffff;text-decoration:none;border-radius:10px;letter-spacing:0.4px;">CONFIRM EMAIL CHANGE</a>
</td></tr></table>
<p style="margin:0;font-size:12px;line-height:1.7;color:#64748b;">This single-use link expires at <strong>[[expires_at]]</strong>. All active sessions are signed out after confirmation.</p>
""",
        """If you did not request this change, ignore this email and consider changing your password.""");

    private static string BuildWelcomeBody() => BuildShell(
        "#1769ff", "#00c8ff", "Welcome aboard", "Your LEO ACCESS journey starts here.",
        $"""
<p style="margin:0 0 16px;font-size:14.5px;line-height:1.75;color:#334155;">Hello <strong>[[user_name]]</strong>,</p>
<p style="margin:0 0 18px;font-size:14px;line-height:1.75;color:#334155;">Welcome to LEO ACCESS. Your User account has been created successfully and your luminous command centre is ready.</p>
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="background:#f7faff;border:1px solid #e2ecfa;border-radius:12px;padding:8px 16px;margin:0 0 8px;">
{DetailRow("Username", "[[username]]")}
{DetailRow("Email", "[[email]]")}
{DetailRow("Account ID", "[[account_id]]")}
{DetailRow("Registered", "[[date]] at [[time]]")}
</table>
{Button("[[login_link]]", "Open LEO ACCESS", "#1769ff", "#00c8ff")}
<p style="margin:0;font-size:12px;line-height:1.7;color:#64748b;">Need help? Contact <a href="mailto:[[support_email]]" style="color:#1769ff;text-decoration:none;font-weight:600;">[[support_email]]</a>.</p>
""",
        """Keep your User workstation trusted and never share activation keys or Host invitations.""");

    private static string BuildAccountCreatedBody() => BuildShell(
        "#1769ff", "#00c8ff", "Account confirmed", "Your LEO ACCESS account is ready.",
        $"""
<p style="margin:0 0 16px;font-size:14.5px;line-height:1.75;color:#334155;">Hello <strong>[[user_name]]</strong>,</p>
<p style="margin:0 0 18px;font-size:14px;line-height:1.75;color:#334155;">Registration completed successfully. Your User account is active and ready for secure remote access.</p>
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="background:#f7faff;border:1px solid #e2ecfa;border-radius:12px;padding:8px 16px;margin:0 0 8px;">
{DetailRow("Account", "[[email]]")}
{DetailRow("Username", "[[username]]")}
{DetailRow("Account ID", "[[account_id]]")}
{DetailRow("Created", "[[date]] at [[time]]")}
</table>
{Button("[[login_link]]", "Sign in to LEO ACCESS", "#1769ff", "#00c8ff")}
<p style="margin:0;font-size:12px;line-height:1.7;color:#64748b;">If you did not create this account, contact <a href="mailto:[[support_email]]" style="color:#1769ff;text-decoration:none;font-weight:600;">[[support_email]]</a> immediately.</p>
""",
        """Your account was created successfully. Email verification may still be required before first sign-in.""");

    private static string BuildPasswordResetBody() => BuildShell(
        "#1769ff", "#00c8ff", "Secure recovery", "Reset your LEO ACCESS password.",
        $"""
<p style="margin:0 0 16px;font-size:14.5px;line-height:1.75;color:#334155;">Hello <strong>[[user_name]]</strong>,</p>
<p style="margin:0 0 18px;font-size:14px;line-height:1.75;color:#334155;">We received a request to reset the password for your LEO ACCESS account. Use the secure single-use link below to choose a new password.</p>
{Button("[[reset_link]]", "Reset Password", "#1769ff", "#00c8ff")}
<p style="margin:0 0 14px;font-size:12px;line-height:1.7;color:#64748b;">Or copy and open this link:<br/><span style="word-break:break-all;font-family:Consolas,monospace;color:#1769ff;">[[reset_link]]</span></p>
<div style="background:#fff8e8;border:1px solid #f5dfae;border-radius:10px;padding:12px 14px;font-size:12px;line-height:1.7;color:#7a5410;">
<strong>Security notice:</strong> This link is single-use and expires shortly. All existing sessions are revoked after the password changes. If you did not request this reset, ignore this email — your password has not changed.
</div>
<p style="margin:16px 0 0;font-size:12px;line-height:1.7;color:#64748b;">Requested [[date]] at [[time]]. Support: <a href="mailto:[[support_email]]" style="color:#1769ff;text-decoration:none;font-weight:600;">[[support_email]]</a></p>
""",
        """This recovery link is expiring and single-use. Never forward it to anyone.""");

    private static string BuildAccountFundedBody() => BuildShell(
        "#0f8f6f", "#22d3a7", "Balance updated", "Leon added to your account.",
        $"""
<p style="margin:0 0 16px;font-size:14.5px;line-height:1.75;color:#334155;">Hello <strong>[[user_name]]</strong>,</p>
<p style="margin:0 0 18px;font-size:14px;line-height:1.75;color:#334155;">Your LEO ACCESS account has been funded successfully. The transaction is confirmed and your balance is already updated.</p>
<div style="background:linear-gradient(135deg,#0f8f6f,#22d3a7);border-radius:14px;padding:20px 22px;color:#ffffff;margin:0 0 18px;">
<div style="font-size:10.5px;font-weight:800;letter-spacing:1.6px;text-transform:uppercase;opacity:0.85;">Leon amount</div>
<div style="font-size:32px;font-weight:800;line-height:1.2;margin-top:4px;">+[[amount]] <span style="font-size:15px;font-weight:700;">[[currency]]</span></div>
<div style="font-size:12px;margin-top:8px;opacity:0.9;">New balance: <strong>[[balance]] [[currency]]</strong></div>
</div>
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="background:#f7fbf9;border:1px solid #d9f0e8;border-radius:12px;padding:8px 16px;margin:0 0 8px;">
{DetailRow("Transaction reference", "[[transaction_reference]]")}
{DetailRow("Previous balance", "[[previous_balance]] [[currency]]")}
{DetailRow("New balance", "[[balance]] [[currency]]")}
{DetailRow("Reason", "[[reason]]")}
{DetailRow("Confirmed", "[[date]] at [[time]]")}
</table>
{Button("[[login_link]]", "View your Leon balance", "#0f8f6f", "#22d3a7")}
<p style="margin:0;font-size:12px;line-height:1.7;color:#64748b;">Questions about this transaction? Contact <a href="mailto:[[support_email]]" style="color:#0f8f6f;text-decoration:none;font-weight:600;">[[support_email]]</a>.</p>
""",
        """This confirmation is sent only after the credit transaction has committed successfully.""");

    private static string BuildUsernameChangedBody() => BuildShell(
        "#7c3aed", "#22d3ee", "Account security", "Your username has been changed.",
        $"""
<p style="margin:0 0 16px;font-size:14.5px;line-height:1.75;color:#334155;">Hello <strong>[[user_name]]</strong>,</p>
<p style="margin:0 0 18px;font-size:14px;line-height:1.75;color:#334155;">The username on your LEO ACCESS account was changed successfully.</p>
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="background:#faf8ff;border:1px solid #e9e1ff;border-radius:12px;padding:8px 16px;margin:0 0 18px;">
{DetailRow("Previous username", "[[previous_username]]")}
{DetailRow("New username", "[[new_username]]")}
{DetailRow("Account", "[[email]]")}
{DetailRow("Changed", "[[date]] at [[time]]")}
</table>
<div style="background:#f5f3ff;border:1px solid #ddd4ff;border-radius:10px;padding:12px 14px;font-size:12px;line-height:1.7;color:#4c3a86;">
<strong>Did not make this change?</strong> Reset your password immediately and contact <a href="mailto:[[support_email]]" style="color:#6d28d9;text-decoration:none;font-weight:700;">[[support_email]]</a>.
</div>
""",
        """Your sign-in username is part of your account identity. Keep it private if you use it as a login hint.""");

    private static string BuildAdministratorGrantedBody() => BuildShell(
        "#b45309", "#fbbf24", "Privilege elevation", "Administrator access has been granted.",
        $"""
<p style="margin:0 0 16px;font-size:14.5px;line-height:1.75;color:#334155;">Hello <strong>[[user_name]]</strong>,</p>
<p style="margin:0 0 18px;font-size:14px;line-height:1.75;color:#334155;">Your LEO ACCESS account has been upgraded to the <strong>Administrator</strong> role. You now control platform-wide users, Host approvals, security policy, and audit records.</p>
<div style="background:linear-gradient(135deg,#7c2d12,#f59e0b);border-radius:14px;padding:16px 20px;color:#ffffff;margin:0 0 18px;">
<div style="font-size:10.5px;font-weight:800;letter-spacing:1.6px;text-transform:uppercase;opacity:0.85;">New role</div>
<div style="font-size:24px;font-weight:800;margin-top:3px;">Administrator</div>
</div>
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="background:#fffaf0;border:1px solid #f5e4bd;border-radius:12px;padding:8px 16px;margin:0 0 8px;">
{DetailRow("Account", "[[email]]")}
{DetailRow("Username", "[[username]]")}
{DetailRow("Account ID", "[[account_id]]")}
{DetailRow("Granted", "[[date]] at [[time]]")}
</table>
{Button("[[login_link]]", "Open Administrator Console", "#b45309", "#fbbf24")}
<p style="margin:0;font-size:12px;line-height:1.7;color:#64748b;">Existing sessions were rotated for security. Sign in again to use Administrator privileges.</p>
""",
        """LEO ACCESS enforces exactly one Administrator account. This change was recorded in the audit log.""");

    private static string BuildAdministratorRevokedBody() => BuildShell(
        "#b91c1c", "#f97316", "Privilege change", "Administrator access has been removed.",
        """
<p style="margin:0 0 16px;font-size:14.5px;line-height:1.75;color:#334155;">Hello <strong>[[user_name]]</strong>,</p>
<p style="margin:0 0 18px;font-size:14px;line-height:1.75;color:#334155;">Your LEO ACCESS account has been changed from <strong>Administrator</strong> to the standard <strong>User</strong> role.</p>
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="background:#fff7ed;border:1px solid #fed7aa;border-radius:12px;padding:8px 16px;margin:0 0 18px;">
<tr><td style="padding:9px 0;border-bottom:1px solid #ffedd5;font-size:12.5px;color:#9a3412;width:42%;">Account</td><td style="padding:9px 0;border-bottom:1px solid #ffedd5;font-size:13px;font-weight:700;color:#7c2d12;">[[email]]</td></tr>
<tr><td style="padding:9px 0;border-bottom:1px solid #ffedd5;font-size:12.5px;color:#9a3412;">Username</td><td style="padding:9px 0;border-bottom:1px solid #ffedd5;font-size:13px;font-weight:700;color:#7c2d12;">[[username]]</td></tr>
<tr><td style="padding:9px 0;font-size:12.5px;color:#9a3412;">Changed</td><td style="padding:9px 0;font-size:13px;font-weight:700;color:#7c2d12;">[[date]] at [[time]]</td></tr>
</table>
<div style="background:#fef2f2;border:1px solid #fecaca;border-radius:10px;padding:12px 14px;font-size:12px;line-height:1.7;color:#991b1b;">
<strong>Security notice:</strong> Existing sessions were rotated. Sign in again to use your standard User account. Contact <a href="mailto:[[support_email]]" style="color:#b91c1c;text-decoration:none;font-weight:700;">[[support_email]]</a> if you believe this change is incorrect.
</div>
""",
        """Administrator privilege changes are recorded in the LEO ACCESS audit log.""");

    private static string BuildAccountSuspendedBody() => BuildShell(
        "#b45309", "#f59e0b", "Account status", "Your LEO ACCESS account has been suspended.",
        """
<p style="margin:0 0 16px;font-size:14.5px;line-height:1.75;color:#334155;">Hello <strong>[[user_name]]</strong>,</p>
<p style="margin:0 0 18px;font-size:14px;line-height:1.75;color:#334155;">Access to your LEO ACCESS account has been suspended by an Administrator. Your account records, Leon history, and audit trail are preserved.</p>
<div style="background:#fffbeb;border:1px solid #fde68a;border-radius:10px;padding:12px 14px;font-size:12px;line-height:1.7;color:#92400e;">
<strong>Reason:</strong> [[reason]]<br/>
<strong>Suspended:</strong> [[date]] at [[time]]
</div>
<p style="margin:16px 0 0;font-size:12px;line-height:1.7;color:#64748b;">Contact <a href="mailto:[[support_email]]" style="color:#b45309;text-decoration:none;font-weight:700;">[[support_email]]</a> if you need assistance restoring access.</p>
""",
        """Suspension preserves the account and its financial/audit records.""");

    private static string BuildAccountDeletedBody() => BuildShell(
        "#991b1b", "#ef4444", "Final notification", "Your LEO ACCESS account has been deleted.",
        """
<p style="margin:0 0 16px;font-size:14.5px;line-height:1.75;color:#334155;">Hello <strong>[[user_name]]</strong>,</p>
<p style="margin:0 0 18px;font-size:14px;line-height:1.75;color:#334155;">Your LEO ACCESS account has been permanently removed and can no longer sign in. Required financial and audit records have been retained securely.</p>
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="background:#fef2f2;border:1px solid #fecaca;border-radius:12px;padding:8px 16px;margin:0 0 18px;">
<tr><td style="padding:9px 0;border-bottom:1px solid #fee2e2;font-size:12.5px;color:#991b1b;width:42%;">Account</td><td style="padding:9px 0;border-bottom:1px solid #fee2e2;font-size:13px;font-weight:700;color:#7f1d1d;">[[email]]</td></tr>
<tr><td style="padding:9px 0;font-size:12.5px;color:#991b1b;">Deleted</td><td style="padding:9px 0;font-size:13px;font-weight:700;color:#7f1d1d;">[[date]] at [[time]]</td></tr>
</table>
<p style="margin:0;font-size:12px;line-height:1.7;color:#64748b;">Questions? Contact <a href="mailto:[[support_email]]" style="color:#991b1b;text-decoration:none;font-weight:700;">[[support_email]]</a>.</p>
""",
        """This is the final account notification. Required transaction and audit records remain retained.""");

    private static string BuildPasswordChangedBody() => BuildShell(
        "#1d4ed8", "#38bdf8", "Security confirmation", "Your password has been changed.",
        $"""
<p style="margin:0 0 16px;font-size:14.5px;line-height:1.75;color:#334155;">Hello <strong>[[user_name]]</strong>,</p>
<p style="margin:0 0 18px;font-size:14px;line-height:1.75;color:#334155;">The password for your LEO ACCESS account was changed successfully. All other active sessions were revoked automatically.</p>
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="background:#f6f9ff;border:1px solid #dfe9fb;border-radius:12px;padding:8px 16px;margin:0 0 18px;">
{DetailRow("Account", "[[email]]")}
{DetailRow("Username", "[[username]]")}
{DetailRow("Changed", "[[date]] at [[time]]")}
</table>
<div style="background:#fff1f2;border:1px solid #fecdd3;border-radius:10px;padding:12px 14px;font-size:12px;line-height:1.7;color:#9f1239;">
<strong>Did not change your password?</strong> Request a password reset immediately and contact <a href="mailto:[[support_email]]" style="color:#be123c;text-decoration:none;font-weight:700;">[[support_email]]</a>.
</div>
""",
        """This is a security notification. Password reset and password changed emails cannot be disabled.""");

    private static readonly Regex ScriptBlockPattern = new(
        @"<\s*script\b[^>]*>.*?<\s*/\s*script\s*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex DangerousBlockPattern = new(
        @"<\s*(iframe|object|embed|form)\b[^>]*>.*?<\s*/\s*\1\s*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex EventHandlerPattern = new(
        @"\son[a-z]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string SanitizeHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        var sanitized = ScriptBlockPattern.Replace(html, string.Empty);
        sanitized = DangerousBlockPattern.Replace(sanitized, string.Empty);
        sanitized = EventHandlerPattern.Replace(sanitized, string.Empty);
        sanitized = Regex.Replace(
            sanitized,
            @"(href|src)\s*=\s*(['""])\s*javascript:[^'""]*\2",
            "$1=$2#$2",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return sanitized;
    }

    public static string RenderHtml(string template, IReadOnlyDictionary<string, string> variables)
    {
        var rendered = PlaceholderPattern.Replace(template, match =>
        {
            var name = match.Groups[1].Value;
            return WebUtility.HtmlEncode(variables.TryGetValue(name, out var value) ? value : string.Empty);
        });

        // Keep existing administrator-edited templates aligned with the approved brand.
        rendered = Regex.Replace(rendered, @"SECURE\s+CONTROL\s+PLANE", "CONNECT \u2022 ACCESS \u2022 STEALTH", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        rendered = Regex.Replace(rendered, @"Need help\?\s+Contact\s+admin\s*:?\s*", "Need help? Contact admin: ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        rendered = Regex.Replace(rendered, @"Need help\?\s+Contact\s*(?!:)", "Need help? Contact admin: ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        rendered = rendered.Replace("Need help? Contact admin: admin:", "Need help? Contact admin:", StringComparison.OrdinalIgnoreCase);
        rendered = Regex.Replace(rendered, @"Controller(?:'s)?\s+Account", "account", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        rendered = Regex.Replace(rendered, @"Controller\s+account", "account", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return rendered;
    }

    public static string RenderPlain(string template, IReadOnlyDictionary<string, string> variables)
    {
        return PlaceholderPattern.Replace(template, match =>
        {
            var name = match.Groups[1].Value;
            return variables.TryGetValue(name, out var value) ? value : string.Empty;
        });
    }

    public static string RenderSubject(string template, IReadOnlyDictionary<string, string> variables, int maxLength = 300)
    {
        var rendered = RenderPlain(template, variables)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
        return rendered.Length <= maxLength ? rendered : rendered[..maxLength];
    }

    public static string RenderPlainTextFromHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        var text = Regex.Replace(html, @"<\s*br\s*/?\s*>", "\n", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        text = Regex.Replace(text, @"<\s*/\s*(p|div|tr|table|h[1-6])\s*>", "\n\n", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        text = Regex.Replace(text, @"<\s*li\b[^>]*>", "\n• ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        text = Regex.Replace(text, @"<\s*a\b[^>]*href\s*=\s*(['""])(.*?)\1[^>]*>(.*?)<\s*/\s*a\s*>",
            m => $"{Regex.Replace(m.Groups[3].Value, "<[^>]+>", string.Empty)} ({m.Groups[2].Value})",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
        text = Regex.Replace(text, @"<[^>]+>", string.Empty, RegexOptions.CultureInvariant);
        text = WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"[ \t]+\n", "\n", RegexOptions.CultureInvariant);
        text = Regex.Replace(text, @"\n{3,}", "\n\n", RegexOptions.CultureInvariant);
        return text.Trim();
    }
}

public sealed record EmailTemplateValidationResult(bool IsValid, IReadOnlyList<string> Errors)
{
    public string ErrorText => string.Join(" ", Errors);
}
