namespace LeoAccess.Contracts.EmailNotifications;

public static class EmailSecurityModes
{
    public const string StartTls = "StartTls";
    public const string None = "None";

    public static readonly IReadOnlyList<string> All = [StartTls, None];
}

public sealed record EmailProviderSettingsDto(
    bool IsConfigured,
    bool UsesDatabaseSettings,
    string Host,
    int Port,
    string Username,
    bool HasPassword,
    string SecurityMode,
    string FromAddress,
    string FromName,
    int TimeoutSeconds,
    DateTimeOffset? UpdatedAt,
    string? UpdatedByEmail);

public sealed record UpdateEmailProviderSettingsRequestDto(
    string Host,
    int Port,
    string Username,
    string? Password,
    string SecurityMode,
    string FromAddress,
    string FromName,
    int TimeoutSeconds = 30);

public sealed record TestEmailProviderRequestDto(string RecipientEmail);

public sealed record EmailProviderTestResultDto(
    bool Success,
    string Status,
    string RecipientEmail,
    string? ErrorMessage = null);
