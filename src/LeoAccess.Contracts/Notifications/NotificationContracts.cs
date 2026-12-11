namespace LeoAccess.Contracts.Notifications;

public static class NotificationEventTypes
{
    public const string AccountActivated = "account_activated";
    public const string LeonCredit = "leon_credit";
    public const string LeonDebit = "leon_debit";
    public const string SoftwareUpdate = "software_update";
    public const string HostConnected = "host_connected";
    public const string UsernameChanged = "username_changed";
    public const string PasswordChanged = "password_changed";
    public const string Login = "login";
}

public sealed record UserNotificationDto(
    Guid Id,
    string EventType,
    string Title,
    string Message,
    string? ActionKey,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReadAt)
{
    public bool IsRead => ReadAt is not null;

    /// <summary>Local date bucket used by the notification list.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string DateGroup
    {
        get
        {
            var stamp = CreatedAt.ToOffset(TimeSpan.FromHours(1)).Date;
            var today = DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(1)).Date;
            var days = (today - stamp).Days;
            return days switch
            {
                0 => "Today",
                1 => "Yesterday",
                2 => "2 days ago",
                3 => "3 days ago",
                _ => stamp.ToString("dd/MM/yyyy")
            };
        }
    }

    /// <summary>Compact single-line preview for the notification bell list.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string MessagePreview
    {
        get
        {
            var flat = string.Join(' ', (Message ?? string.Empty)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return flat.Length <= 110 ? flat : flat[..107] + "...";
        }
    }
}

public sealed record UserNotificationListDto(
    IReadOnlyList<UserNotificationDto> Notifications,
    int UnreadCount);

public sealed record MarkNotificationsReadResponseDto(
    int UnreadCount,
    int MarkedCount);

public sealed record CreateSoftwareUpdateNotificationRequestDto(
    string Version,
    string? ReleaseNotes = null);
