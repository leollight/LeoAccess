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

    public static string Format(DateTime? value, string format = DefaultFormat)
        => value is DateTime dt
            ? Format(new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)), format)
            : string.Empty;

    public static string FormatDate(DateTimeOffset value) => Format(value, DateFormat);
}
