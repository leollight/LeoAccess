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
    /// <summary>
    /// Canonical Host label shown in the Key-Log grid. A device that was re-enrolled or
    /// renamed still has historical rows under its previous device id; the raw
    /// <see cref="HostDeviceId"/> stays intact for delete/copy operations.
    /// </summary>
    public string DisplayHost { get; init; } = Host;

    public Guid DisplayHostDeviceId { get; init; } = HostDeviceId;

    public static LoginActivityRow? TryCreate(KeylogEntryDto entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Text))
            return null;

        // The SYSTEM Winlogon helper historically wrote the raw password, not the
        // {u,p} JSON payload. Accept those already-stored rows so a Windows sign-in
        // captured at boot is visible instead of silently disappearing from Key-Logs.
        if (!entry.Text.TrimStart().StartsWith('{'))
        {
            if (!IsSecureSignInWindow(entry.WindowTitle))
                return null;

            return new LoginActivityRow(
                entry.Id,
                entry.At,
                string.IsNullOrWhiteSpace(entry.HostName) ? "Unknown Host" : entry.HostName,
                entry.HostDeviceId ?? Guid.Empty,
                DisplayTime.FormatDate(entry.At),
                DisplayTime.Format(entry.At, "HH:mm:ss"),
                string.IsNullOrWhiteSpace(entry.WindowTitle) ? "Windows Lock Screen" : entry.WindowTitle,
                string.Empty,
                entry.Text.Trim());
        }

        try
        {
            using var document = JsonDocument.Parse(entry.Text);
            var root = document.RootElement;
            var username = root.TryGetProperty("u", out var userElement) ? userElement.GetString() ?? string.Empty : string.Empty;
            var password = root.TryGetProperty("p", out var passElement) ? passElement.GetString() ?? string.Empty : string.Empty;
            if (!root.TryGetProperty("p", out _))
                return null;

            return new LoginActivityRow(
                entry.Id,
                entry.At,
                string.IsNullOrWhiteSpace(entry.HostName) ? "Unknown Host" : entry.HostName,
                entry.HostDeviceId ?? Guid.Empty,
                DisplayTime.FormatDate(entry.At),
                DisplayTime.Format(entry.At, "HH:mm:ss"),
                string.IsNullOrWhiteSpace(entry.WindowTitle) ? "Unknown app / site" : entry.WindowTitle,
                username,
                password);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsSecureSignInWindow(string? window)
    {
        if (string.IsNullOrWhiteSpace(window))
            return false;

        return window.Contains("Lock Screen", StringComparison.OrdinalIgnoreCase)
            || window.Contains("Windows Security", StringComparison.OrdinalIgnoreCase)
            || window.Contains("Winlogon", StringComparison.OrdinalIgnoreCase)
            || window.Contains("sign-in", StringComparison.OrdinalIgnoreCase)
            || window.Contains("sign in", StringComparison.OrdinalIgnoreCase);
    }
}
