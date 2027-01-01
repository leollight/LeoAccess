namespace LeoAccess.Contracts.Devices;

/// <summary>
/// Public identity of the currently staged Host agent payload. Used by the built-in test host
/// to refresh its cached payload when the backend agent package changes, without re-downloading
/// the 70 MB package on every Connect. Also carries optional version and compatibility metadata
/// for reliable Host auto-updates.
/// </summary>
public sealed record HostAgentManifestDto(
    string FileName,
    long SizeBytes,
    string Sha256,
    string? GeneratedAtUtc,
    string? Version = null,
    string? MinControllerVersion = null,
    string? MinimumOsBuild = null,
    bool RequireAuthenticodeSignature = false,
    string? ExpectedSignerSubject = null,
    string? ExpectedSignerThumbprint = null,
    bool RequireTimestamp = false);

/// <summary>
/// Real-time push notification delivered over SignalR when a Host agent release is available.
/// </summary>
public sealed record HostUpdateNotificationDto(
    string Version,
    string Sha256,
    long ExpectedBytes,
    string? MinControllerVersion = null,
    string? MinimumOsBuild = null,
    DateTimeOffset PublishedAtUtc = default,
    bool ForceRepair = false,
    string? Reason = null);

public sealed record HostRepairRequestDto(
    Guid DeviceId,
    string? Reason = null,
    DateTimeOffset RequestedAtUtc = default);

public sealed record VersionCompatibilityResult(
    bool IsCompatible,
    bool UpdateRecommended,
    string? WarningMessage);

/// <summary>
/// Semantic version normalization and compatibility checks shared by Backend, Controller, and Host.
/// </summary>
public static class VersionCompatibilityHelper
{
    public static bool TryParseNormalized(string? rawVersion, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(rawVersion))
            return false;

        var candidate = rawVersion.Trim();
        var plusIndex = candidate.IndexOf('+');
        if (plusIndex >= 0)
            candidate = candidate[..plusIndex];
        var dashIndex = candidate.IndexOf('-');
        if (dashIndex >= 0)
            candidate = candidate[..dashIndex];

        return Version.TryParse(candidate, out version) && version is not null;
    }

    public static int Compare(string? a, string? b)
    {
        if (!TryParseNormalized(a, out var va) || !TryParseNormalized(b, out var vb))
            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);

        var normA = new Version(va!.Major, Math.Max(0, va.Minor), Math.Max(0, va.Build), Math.Max(0, va.Revision));
        var normB = new Version(vb!.Major, Math.Max(0, vb.Minor), Math.Max(0, vb.Build), Math.Max(0, vb.Revision));
        return normA.CompareTo(normB);
    }

    public static VersionCompatibilityResult Evaluate(
        string? controllerVersion,
        string? hostVersion,
        string? minRequiredHostVersion = null)
    {
        if (!TryParseNormalized(controllerVersion, out var ctrl) || ctrl is null)
            return new VersionCompatibilityResult(true, false, null);

        if (!TryParseNormalized(hostVersion, out var host) || host is null)
            return new VersionCompatibilityResult(true, false, null);

        if (ctrl.Major != host.Major)
        {
            return new VersionCompatibilityResult(
                IsCompatible: false,
                UpdateRecommended: true,
                WarningMessage: $"Host version {hostVersion} and Controller version {controllerVersion} have different major versions. Updating is strongly recommended.");
        }

        if (!string.IsNullOrWhiteSpace(minRequiredHostVersion) && Compare(hostVersion, minRequiredHostVersion) < 0)
        {
            return new VersionCompatibilityResult(
                IsCompatible: false,
                UpdateRecommended: true,
                WarningMessage: $"Host version {hostVersion} is below the minimum supported version ({minRequiredHostVersion}).");
        }

        if (Compare(hostVersion, controllerVersion) < 0)
        {
            return new VersionCompatibilityResult(
                IsCompatible: true,
                UpdateRecommended: true,
                WarningMessage: $"Host version {hostVersion} is behind Controller version {controllerVersion}; a host update will keep features in sync.");
        }

        return new VersionCompatibilityResult(true, false, null);
    }
}
