using System.Globalization;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Central display-time policy: all timestamps are stored in UTC and shown at a fixed
/// UTC+1 offset with day-month-year formatting, independent of Windows timezone/DST.
/// </summary>
public static class DisplayTime
{
    public static readonly TimeSpan FixedOffset = TimeSpan.FromHours(1);
    public const string DefaultFormat = "dd/MM/yyyy HH:mm";
    public const string DateFormat = "dd/MM/yyyy";

    public static DateTimeOffset ToDisplay(DateTimeOffset value)
        => value.ToUniversalTime().ToOffset(FixedOffset);

    public static string Format(DateTimeOffset value, string format = DefaultFormat)
        => ToDisplay(value).ToString(format, CultureInfo.InvariantCulture);

    public static string Format(DateTimeOffset? value, string format = DefaultFormat)
        => value is DateTimeOffset dto ? Format(dto, format) : string.Empty;

    public static string FormatOr(DateTimeOffset? value, string fallback = "Never", string format = DefaultFormat)
        => value is DateTimeOffset dto ? Format(dto, format) : fallback;

    public static string Format(DateTime? value, string format = DefaultFormat)
        => value is DateTime dt
            ? Format(new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)), format)
            : string.Empty;

    public static string FormatDate(DateTimeOffset value) => Format(value, DateFormat);

    /// <summary>
    /// Formats the last confirmed presence using the fixed UTC+1 display convention.
    /// The relative day is calculated against the same fixed-offset clock.
    /// </summary>
    public static string FormatPresence(DateTimeOffset? lastSeenUtc, DateTimeOffset? nowUtc = null)
    {
        if (lastSeenUtc is not DateTimeOffset lastSeen)
            return "Last seen unknown";

        var seen = ToDisplay(lastSeen);
        var now = ToDisplay(nowUtc ?? DateTimeOffset.UtcNow);
        var days = (now.Date - seen.Date).Days;
        var clock = seen.ToString("HH:mm", CultureInfo.InvariantCulture);

        return days switch
        {
            0 => $"Last seen {clock}",
            1 => $"Last seen Yesterday {clock}",
            > 1 and < 7 => $"Last seen {days} days ago {clock}",
            _ => $"Last seen {seen.ToString(DefaultFormat, CultureInfo.InvariantCulture)}"
        };
    }
}
