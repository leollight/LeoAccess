namespace LeoAccess.Contracts.Devices;

/// <summary>
/// Public identity of the currently staged Host agent payload. Used by the built-in test host
/// to refresh its cached payload when the backend agent package changes, without re-downloading
/// the 70 MB package on every Connect.
/// </summary>
public sealed record HostAgentManifestDto(
    string FileName,
    long SizeBytes,
    string Sha256,
    string? GeneratedAtUtc);
