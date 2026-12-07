namespace LeoAccess.Contracts.Updates;

public sealed record ReleaseManifestDto(
    string Product,
    string Version,
    string MinimumOsBuild,
    string DownloadUrl,
    string Sha256,
    long ExpectedBytes,
    string ReleaseNotes,
    bool RequireAuthenticodeSignature,
    DateTimeOffset PublishedAtUtc,
    string? ExpectedSignerSubject = null,
    string? ExpectedSignerThumbprint = null,
    bool RequireTimestamp = false,
    string? InstallerDownloadUrl = null,
    string? InstallerSha256 = null,
    long InstallerExpectedBytes = 0);

public sealed record UpdateProgressInfo(
    string Stage,
    int PercentComplete,
    string PlainEnglishMessage);

public sealed record UpdateCheckResult(
    bool UpdateAvailable,
    string CurrentVersion,
    string? LatestVersion,
    ReleaseManifestDto? Manifest,
    string UserMessage);

public sealed record UpdateApplyResult(
    bool Success,
    bool RolledBack,
    bool RestartRequired,
    string UserMessage,
    string? InstalledVersion,
    string? BackupDirectory);
