using System.Globalization;
using System.Windows.Data;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Controller.Services;

namespace LeoAccess.Controller.Converters;

public sealed class FixedUtcPlusOneConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var format = parameter as string ?? DisplayTime.DefaultFormat;
        return value switch
        {
            DateTimeOffset dto => DisplayTime.Format(dto, format),
            DateTime dt => DisplayTime.Format((DateTime?)dt, format),
            _ => string.Empty
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class DisplayEmailConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string email ? AccountIdentity.DisplayEmail(email) : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class DisplayUsernameConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string username ? AccountIdentity.DisplayUsername(username) : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
