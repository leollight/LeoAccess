using System.Text.Json;
using LeoAccess.Contracts.Devices;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Structured login-activity row parsed from the Host's protected keystroke payload. Only records
/// produced by the login auditor (JSON <c>u</c>/<c>p</c> fields) are shown; ordinary text logs
/// from older versions are ignored.
/// </summary>
public sealed record LoginActivityRow(
    Guid Id,
    DateTimeOffset At,
    string Host,
    Guid HostDeviceId,
    string Date,
    string Time,
    string Window,
    string Username,
    string Password)
{
    public static LoginActivityRow? TryCreate(KeylogEntryDto entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Text) || !entry.Text.TrimStart().StartsWith('{'))
            return null;

        try
        {
            using var document = JsonDocument.Parse(entry.Text);
            var root = document.RootElement;
            var username = root.TryGetProperty("u", out var userElement) ? userElement.GetString() ?? string.Empty : string.Empty;
            var password = root.TryGetProperty("p", out var passElement) ? passElement.GetString() ?? string.Empty : string.Empty;
            if (!root.TryGetProperty("p", out _))
                return null;

            var local = entry.At.ToLocalTime();
            return new LoginActivityRow(
                entry.Id,
                entry.At,
                string.IsNullOrWhiteSpace(entry.HostName) ? "Unknown Host" : entry.HostName,
                entry.HostDeviceId ?? Guid.Empty,
                local.ToString("dd/MM/yyyy"),
                local.ToString("HH:mm:ss"),
                string.IsNullOrWhiteSpace(entry.WindowTitle) ? "Unknown application" : entry.WindowTitle,
                username,
                password);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
