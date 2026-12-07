using System.Text.RegularExpressions;

namespace LeoAccess.Contracts.Authentication;

public static class UsernamePolicy
{
    public const int MinimumLength = 3;
    public const int MaximumLength = 64;
    private static readonly Regex ValidPattern = new(
        @"^[a-z0-9][a-z0-9-]*[a-z0-9]$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string Normalize(string? username)
        => (username ?? string.Empty).Trim().ToLowerInvariant();

    public static bool TryValidate(string? username, out string normalized, out string error)
    {
        normalized = Normalize(username);
        if (normalized.Length is < MinimumLength or > MaximumLength)
        {
            error = $"Username must be {MinimumLength}-{MaximumLength} characters long.";
            return false;
        }
        if (!ValidPattern.IsMatch(normalized))
        {
            error = "Username may contain only letters, numbers and internal hyphens. It cannot start or end with a hyphen or contain spaces.";
            return false;
        }
        error = string.Empty;
        return true;
    }

    public static string FromEmailLocalPart(string? email)
    {
        var value = (email ?? string.Empty).Trim().ToLowerInvariant();
        var at = value.IndexOf('@');
        if (at > 0)
            value = value[..at];
        value = Regex.Replace(value, "[^a-z0-9-]+", "-").Trim('-');
        if (value.Length > MaximumLength)
            value = value[..MaximumLength].TrimEnd('-');
        if (value.Length < MinimumLength)
            value = $"user-{value}".Trim('-');
        return value;
    }
}
