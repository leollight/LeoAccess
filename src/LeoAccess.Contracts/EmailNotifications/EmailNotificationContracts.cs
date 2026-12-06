namespace LeoAccess.Contracts.EmailNotifications;

/// <summary>
/// Canonical keys for administrator-managed transactional email templates.
/// These keys are stable API/UI identifiers; display names and wording live in the backend catalog.
/// </summary>
public static class EmailTemplateKeys
{
    public const string Welcome = "Welcome";
    public const string EmailVerification = "EmailVerification";
    public const string EmailChangeVerification = "EmailChangeVerification";
    public const string AccountCreated = "AccountCreated";
    public const string PasswordReset = "PasswordReset";
    public const string AccountFunded = "AccountFunded";
    public const string UsernameChanged = "UsernameChanged";
    public const string AdministratorGranted = "AdministratorGranted";
    public const string AdministratorRevoked = "AdministratorRevoked";
    public const string PasswordChanged = "PasswordChanged";
    public const string AccountSuspended = "AccountSuspended";
    public const string AccountDeleted = "AccountDeleted";

    public static readonly IReadOnlyList<string> All =
    [
        Welcome,
        EmailVerification,
        EmailChangeVerification,
        AccountCreated,
        PasswordReset,
        AccountFunded,
        UsernameChanged,
        AdministratorGranted,
        AdministratorRevoked,
        PasswordChanged,
        AccountSuspended,
        AccountDeleted
    ];
}

public sealed record EmailTemplateVariableDto(
    string Name,
    string Description,
    bool Required,
    string SampleValue);

public sealed record EmailTemplateSummaryDto(
    string Key,
    string Name,
    string Description,
    bool IsMandatory,
    bool IsEnabled,
    string Subject,
    DateTimeOffset UpdatedAt,
    string UpdatedByEmail);

public sealed record EmailTemplateDto(
    string Key,
    string Name,
    string Description,
    bool IsMandatory,
    bool IsEnabled,
    string Subject,
    string HtmlBody,
    DateTimeOffset UpdatedAt,
    string UpdatedByEmail,
    IReadOnlyList<EmailTemplateVariableDto> Variables,
    string? DesignJson = null);

public sealed record UpdateEmailTemplateRequestDto(
    string Subject,
    string HtmlBody,
    bool IsEnabled,
    string? DesignJson = null);

public sealed record PreviewEmailTemplateRequestDto(
    string? Subject = null,
    string? HtmlBody = null);

public sealed record RenderedEmailPreviewDto(
    string Subject,
    string HtmlBody,
    string PlainTextBody);

public sealed record SendTemplateTestEmailRequestDto(
    string RecipientEmail,
    string? Subject = null,
    string? HtmlBody = null);

public sealed record SendTemplateTestEmailResponseDto(
    bool Accepted,
    string Status,
    string RecipientEmail,
    string? ErrorMessage = null);

public sealed record EmailAssetUploadResponseDto(
    string Url,
    string FileName,
    long SizeBytes);

public sealed record EmailDeliveryLogDto(
    Guid Id,
    string TemplateKey,
    string TemplateName,
    string RecipientEmail,
    string Status,
    int AttemptCount,
    string? ErrorMessage,
    bool IsTest,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SentAt);

public sealed record TransferAdministratorResponseDto(
    Guid PromotedUserId,
    string PromotedUserEmail,
    Guid PreviousAdministratorUserId,
    string PreviousAdministratorEmail,
    DateTimeOffset ChangedAt);
