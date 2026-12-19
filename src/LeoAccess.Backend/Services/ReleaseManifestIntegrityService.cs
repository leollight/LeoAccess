using System.Security.Cryptography;
using System.Text.Json;
using LeoAccess.Contracts.Updates;

namespace LeoAccess.Backend.Services;

/// <summary>
/// Loads release manifests only when their advertised SHA-256 and byte counts match the
/// actual files being served. This closes the window where a client could receive a
/// manifest for one build and a download for another (for example during an update).
/// Package hashes are cached by path, length and last-write time so 80-150 MB ZIPs are
/// not re-hashed for every request.
/// </summary>
public sealed class ReleaseManifestIntegrityService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly object _hashSync = new();
    private string? _cachedPath;
    private long _cachedLength;
    private DateTime _cachedWriteUtc;
    private string? _cachedSha256;

    public bool TryLoadValidated(
        string manifestPath,
        string? updatePackagePath,
        string? installerPackagePath,
        out ReleaseManifestDto? manifest,
        out string error)
    {
        manifest = null;
        error = string.Empty;

        if (!File.Exists(manifestPath))
        {
            error = "The release manifest is not staged.";
            return false;
        }

        try
        {
            manifest = JsonSerializer.Deserialize<ReleaseManifestDto>(
                File.ReadAllText(manifestPath), JsonOptions);
        }
        catch (Exception ex)
        {
            error = "The release manifest is malformed: " + ex.Message;
            return false;
        }

        if (manifest is null || string.IsNullOrWhiteSpace(manifest.Version))
        {
            error = "The release manifest is empty or has no version.";
            return false;
        }

        if (updatePackagePath is not null
            && !Validate(manifest, updatePackagePath, installer: false, out error))
        {
            return false;
        }

        if (installerPackagePath is not null
            && !Validate(manifest, installerPackagePath, installer: true, out error))
        {
            return false;
        }

        return true;
    }

    public bool Validate(ReleaseManifestDto manifest, string packagePath, bool installer, out string error)
    {
        error = string.Empty;
        if (!File.Exists(packagePath))
        {
            error = installer
                ? "The staged Controller setup package is missing."
                : "The staged Controller update package is missing.";
            return false;
        }

        var info = new FileInfo(packagePath);
        var expectedBytes = installer ? manifest.InstallerExpectedBytes : manifest.ExpectedBytes;
        var expectedHash = installer ? manifest.InstallerSha256 : manifest.Sha256;

        if (expectedBytes <= 0)
        {
            error = $"Release manifest is missing the required byte count for {Path.GetFileName(packagePath)}.";
            return false;
        }

        if (info.Length != expectedBytes)
        {
            error = $"Release manifest declares {expectedBytes} bytes for {Path.GetFileName(packagePath)} but the staged file is {info.Length} bytes.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(expectedHash)
            || expectedHash.Trim().Length != 64
            || !expectedHash.Trim().All(Uri.IsHexDigit))
        {
            error = $"Release manifest is missing a valid SHA-256 for {Path.GetFileName(packagePath)}.";
            return false;
        }

        var actualHash = GetSha256Cached(packagePath);
        if (!string.Equals(actualHash, expectedHash.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            error = $"Release manifest SHA-256 does not match {Path.GetFileName(packagePath)}.";
            return false;
        }

        return true;
    }

    public string GetSha256Cached(string path)
    {
        var info = new FileInfo(path);
        lock (_hashSync)
        {
            if (string.Equals(_cachedPath, info.FullName, StringComparison.OrdinalIgnoreCase)
                && _cachedLength == info.Length
                && _cachedWriteUtc == info.LastWriteTimeUtc
                && _cachedSha256 is not null)
            {
                return _cachedSha256;
            }

            using var stream = new FileStream(
                info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                bufferSize: 1 << 20, FileOptions.SequentialScan);
            _cachedSha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            _cachedPath = info.FullName;
            _cachedLength = info.Length;
            _cachedWriteUtc = info.LastWriteTimeUtc;
            return _cachedSha256;
        }
    }
}
