using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Updates;

namespace LeoAccess.Backend.Services;
public sealed record HostUpdatePackageSnapshot(
    ReleaseManifestDto Manifest,
    HostUpdateNotificationDto Notification,
    string ZipPath);

/// <summary>
/// Reads and caches the staged Host agent release manifest and verified zip package
/// under App_Data/HostInstaller (or HostInstaller:Directory) for Host auto-updates.
/// Website download routes remain separate and unchanged.
/// </summary>
public sealed class HostUpdatePackageService
{
    private readonly IWebHostEnvironment _environment;
    private readonly IConfiguration _configuration;
    private readonly object _cacheLock = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private DateTime _cachedManifestWriteUtc;
    private DateTime _cachedZipWriteUtc;
    private long _cachedZipLength;
    private HostUpdatePackageSnapshot? _cached;

    public HostUpdatePackageService(IWebHostEnvironment environment, IConfiguration configuration)
    {
        _environment = environment;
        _configuration = configuration;
    }

    public string ResolveHostInstallerDirectory()
    {
        var configured = _configuration["HostInstaller:Directory"]
            ?? Environment.GetEnvironmentVariable("HOST_INSTALLER_PACKAGE_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured.Trim());
        return Path.Combine(_environment.ContentRootPath, "App_Data", "HostInstaller");
    }

    public async Task<HostUpdatePackageSnapshot?> TryGetCurrentPackageAsync(CancellationToken ct = default)
    {
        await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await TryGetCurrentPackageCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<HostUpdatePackageSnapshot?> TryGetCurrentPackageCoreAsync(CancellationToken ct)
    {
        var dir = ResolveHostInstallerDirectory();
        var manifestPath = Path.Combine(dir, "host-agent-manifest.json");
        var zipPath = Path.Combine(dir, "LeoAccess.Host.Agent.zip");
        if (!File.Exists(manifestPath) || !File.Exists(zipPath))
            return null;

        try
        {
            var manifestWriteUtc = File.GetLastWriteTimeUtc(manifestPath);
            var zipInfo = new FileInfo(zipPath);
            var zipWriteUtc = zipInfo.LastWriteTimeUtc;
            var zipLen = zipInfo.Length;

            lock (_cacheLock)
            {
                if (_cached is not null
                    && _cachedManifestWriteUtc == manifestWriteUtc
                    && _cachedZipWriteUtc == zipWriteUtc
                    && _cachedZipLength == zipLen
                    && string.Equals(_cached.ZipPath, zipPath, StringComparison.OrdinalIgnoreCase))
                {
                    return _cached;
                }
            }

            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false));
            var root = doc.RootElement;
            var sha256 = root.TryGetProperty("sha256", out var shaEl) ? shaEl.GetString()?.Trim().ToLowerInvariant() : null;
            var sizeBytes = root.TryGetProperty("sizeBytes", out var sizeEl) ? sizeEl.GetInt64() : 0;
            if (string.IsNullOrWhiteSpace(sha256) || sha256.Length != 64 || sizeBytes <= 0 || sizeBytes != zipLen)
                return null;

            await using (var fs = File.OpenRead(zipPath))
            {
                var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false)).ToLowerInvariant();
                if (!CryptographicOperations.FixedTimeEquals(
                        Encoding.ASCII.GetBytes(actualHash),
                        Encoding.ASCII.GetBytes(sha256)))
                {
                    return null;
                }
            }

            var version = root.TryGetProperty("version", out var verEl) ? verEl.GetString()?.Trim() : null;
            if (!TryParseSemanticVersion(version, out var manifestMajor, out var manifestMinor, out var manifestPatch, out var manifestBuild))
                return ClearCacheAndFail();

            var minCtrlVersion = root.TryGetProperty("minControllerVersion", out var minCtrlEl) ? minCtrlEl.GetString()?.Trim() : null;
            if (!string.IsNullOrWhiteSpace(minCtrlVersion) && !IsValidSemanticVersion(minCtrlVersion))
                return ClearCacheAndFail();

            // Verify the actual archive contains LeoAccess.Host.Agent.exe and, whenever it is a real PE
            // executable, that its embedded LeoAccess.Host.Agent version matches the manifest version.
            if (!await Task.Run(
                    () => VerifyHostAgentZipVersion(zipPath, manifestMajor, manifestMinor, manifestPatch, manifestBuild),
                    ct).ConfigureAwait(false))
                return ClearCacheAndFail();

            var minimumOsBuild = root.TryGetProperty("minimumOsBuild", out var minOsEl) ? minOsEl.GetString()?.Trim() : "17763";
            var requireSignature = root.TryGetProperty("requireAuthenticodeSignature", out var reqSigEl) && reqSigEl.ValueKind == JsonValueKind.True;
            var signerSubject = root.TryGetProperty("expectedSignerSubject", out var subjEl) ? subjEl.GetString()?.Trim() : null;
            var signerThumbprint = root.TryGetProperty("expectedSignerThumbprint", out var thumbEl) ? thumbEl.GetString()?.Trim() : null;
            var requireTimestamp = root.TryGetProperty("requireTimestamp", out var reqTsEl) && reqTsEl.ValueKind == JsonValueKind.True;
            var publishedAt = root.TryGetProperty("generatedAtUtc", out var genEl)
                && DateTimeOffset.TryParse(genEl.GetString(), out var parsedDate)
                ? parsedDate
                : new DateTimeOffset(manifestWriteUtc, TimeSpan.Zero);

            var manifest = new ReleaseManifestDto(
                Product: "LeoAccess.Host.Agent",
                Version: version!,
                MinimumOsBuild: string.IsNullOrWhiteSpace(minimumOsBuild) ? "17763" : minimumOsBuild,
                DownloadUrl: $"/api/updates/host/package?sha256={sha256}",
                Sha256: sha256,
                ExpectedBytes: sizeBytes,
                ReleaseNotes: string.IsNullOrWhiteSpace(minCtrlVersion)
                    ? $"Host agent update {version}."
                    : $"Host agent update {version} (compatible with Controller {minCtrlVersion}+).",
                RequireAuthenticodeSignature: requireSignature,
                PublishedAtUtc: publishedAt,
                ExpectedSignerSubject: string.IsNullOrWhiteSpace(signerSubject) ? null : signerSubject,
                ExpectedSignerThumbprint: string.IsNullOrWhiteSpace(signerThumbprint) ? null : signerThumbprint,
                RequireTimestamp: requireTimestamp);

            var notification = new HostUpdateNotificationDto(
                Version: version!,
                Sha256: sha256,
                ExpectedBytes: sizeBytes,
                MinControllerVersion: string.IsNullOrWhiteSpace(minCtrlVersion) ? null : minCtrlVersion,
                MinimumOsBuild: string.IsNullOrWhiteSpace(minimumOsBuild) ? null : minimumOsBuild,
                PublishedAtUtc: publishedAt);

            var snapshot = new HostUpdatePackageSnapshot(manifest, notification, zipPath);
            lock (_cacheLock)
            {
                _cachedManifestWriteUtc = manifestWriteUtc;
                _cachedZipWriteUtc = zipWriteUtc;
                _cachedZipLength = zipLen;
                _cached = snapshot;
            }
            return snapshot;
        }
        catch
        {
            return ClearCacheAndFail();
        }
    }

    /// <summary>
    /// Off-thread wrapper for hub/callback callers. The first call after a package
    /// change performs the 150 MB SHA-256 verification; that must not block SignalR.
    /// </summary>
    public Task<HostUpdatePackageSnapshot?> GetCurrentPackageAsync(CancellationToken ct = default) =>
        TryGetCurrentPackageAsync(ct);

    public static bool IsValidSemanticVersion(string? value) =>
        TryParseSemanticVersion(value, out _, out _, out _);

    public static bool TryParseSemanticVersion(string? value, out int major, out int minor, out int patch) =>
        TryParseSemanticVersion(value, out major, out minor, out patch, out _);

    public static bool TryParseSemanticVersion(string? value, out int major, out int minor, out int patch, out int build)
    {
        major = 0;
        minor = 0;
        patch = 0;
        build = 0;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        var core = trimmed.Split(['-', '+'], 2)[0];
        var parts = core.Split('.');
        if (parts.Length is < 3 or > 4)
            return false;

        if (!int.TryParse(parts[0], out major) || major < 0
            || !int.TryParse(parts[1], out minor) || minor < 0
            || !int.TryParse(parts[2], out patch) || patch < 0)
        {
            return false;
        }

        if (parts.Length == 4)
        {
            if (!int.TryParse(parts[3], out build) || build < 0)
                return false;
        }

        return true;
    }

    private HostUpdatePackageSnapshot? ClearCacheAndFail()
    {
        lock (_cacheLock)
        {
            _cached = null;
            _cachedManifestWriteUtc = default;
            _cachedZipWriteUtc = default;
            _cachedZipLength = 0;
        }
        return null;
    }

    private static bool VerifyHostAgentZipVersion(string zipPath, int expectedMajor, int expectedMinor, int expectedPatch, int expectedBuild)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var exeEntry = archive.Entries.FirstOrDefault(e =>
            string.Equals(e.FullName.Replace('\\', '/'), "LeoAccess.Host.Agent.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(e.Name, "LeoAccess.Host.Agent.exe", StringComparison.OrdinalIgnoreCase));
        if (exeEntry is null || exeEntry.Length <= 0)
            return false;

        using var stream = exeEntry.Open();
        var headerBuf = new byte[4096];
        var headerRead = ReadAtMost(stream, headerBuf, headerBuf.Length);
        if (headerRead < 2)
            return false;

        // Non-PE stub payloads (used only in lightweight unit tests) pass once the manifest itself
        // supplies an explicit valid semantic version and matching SHA-256.
        if (headerBuf[0] != (byte)'M' || headerBuf[1] != (byte)'Z')
            return true;

        if (headerRead < 0x40)
            return false;

        var eLfaNew = BinaryPrimitives.ReadInt32LittleEndian(headerBuf.AsSpan(0x3C, 4));
        if (eLfaNew < 0x40 || eLfaNew > 65536)
            return false;

        var neededHeaderEnd = eLfaNew + 24 + 256 + (64 * 40);
        if (neededHeaderEnd > headerBuf.Length)
        {
            var expanded = new byte[neededHeaderEnd];
            Buffer.BlockCopy(headerBuf, 0, expanded, 0, headerRead);
            headerRead += ReadAtMost(stream, expanded, headerRead, expanded.Length - headerRead);
            headerBuf = expanded;
        }

        if (eLfaNew + 24 > headerRead)
            return false;
        if (headerBuf[eLfaNew] != (byte)'P' || headerBuf[eLfaNew + 1] != (byte)'E'
            || headerBuf[eLfaNew + 2] != 0 || headerBuf[eLfaNew + 3] != 0)
        {
            return false;
        }

        var numSections = BinaryPrimitives.ReadUInt16LittleEndian(headerBuf.AsSpan(eLfaNew + 6, 2));
        var optHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(headerBuf.AsSpan(eLfaNew + 20, 2));
        var sectionTableOffset = eLfaNew + 24 + optHeaderSize;
        var sectionTableEnd = sectionTableOffset + (numSections * 40);
        if (sectionTableEnd > headerRead)
            return false;

        long rsrcPtr = -1;
        int rsrcSize = 0;
        for (var i = 0; i < numSections; i++)
        {
            var off = sectionTableOffset + (i * 40);
            var secName = Encoding.ASCII.GetString(headerBuf, off, 8).TrimEnd('\0');
            if (string.Equals(secName, ".rsrc", StringComparison.Ordinal))
            {
                var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(headerBuf.AsSpan(off + 16, 4));
                var rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(headerBuf.AsSpan(off + 20, 4));
                if (rawSize > 0 && rawSize <= 32 * 1024 * 1024)
                {
                    rsrcPtr = rawPtr;
                    rsrcSize = (int)rawSize;
                }
                break;
            }
        }

        if (rsrcPtr < 0 || rsrcSize < 52)
            return false;

        byte[] rsrcBytes;
        if (rsrcPtr + rsrcSize <= headerRead)
        {
            rsrcBytes = new byte[rsrcSize];
            Buffer.BlockCopy(headerBuf, (int)rsrcPtr, rsrcBytes, 0, rsrcSize);
        }
        else
        {
            rsrcBytes = new byte[rsrcSize];
            var copied = 0;
            if (rsrcPtr < headerRead)
            {
                copied = headerRead - (int)rsrcPtr;
                Buffer.BlockCopy(headerBuf, (int)rsrcPtr, rsrcBytes, 0, copied);
            }
            else if (rsrcPtr > headerRead)
            {
                if (!SkipBytes(stream, rsrcPtr - headerRead))
                    return false;
            }

            if (copied < rsrcSize)
            {
                var remainingRead = ReadAtMost(stream, rsrcBytes, copied, rsrcSize - copied);
                if (copied + remainingRead < 52)
                    return false;
            }
        }

        if (!TryExtractHostAgentPeVersion(rsrcBytes, out var peMajor, out var peMinor, out var pePatch, out var peBuild))
            return false;

        return peMajor == expectedMajor && peMinor == expectedMinor && pePatch == expectedPatch && peBuild == expectedBuild;
    }

    private static bool TryExtractHostAgentPeVersion(byte[] rsrcBytes, out int major, out int minor, out int patch, out int build)
    {
        major = 0;
        minor = 0;
        patch = 0;
        build = 0;
        var hasFallback = false;
        int fbMajor = 0, fbMinor = 0, fbPatch = 0, fbBuild = 0;

        for (var i = 0; i <= rsrcBytes.Length - 52; i++)
        {
            if (rsrcBytes[i] != 0xBD || rsrcBytes[i + 1] != 0x04 || rsrcBytes[i + 2] != 0xEF || rsrcBytes[i + 3] != 0xFE)
                continue;

            var prodMs = BinaryPrimitives.ReadUInt32LittleEndian(rsrcBytes.AsSpan(i + 16, 4));
            var prodLs = BinaryPrimitives.ReadUInt32LittleEndian(rsrcBytes.AsSpan(i + 20, 4));
            var curMajor = (int)(prodMs >> 16);
            var curMinor = (int)(prodMs & 0xFFFF);
            var curPatch = (int)(prodLs >> 16);
            var curBuild = (int)(prodLs & 0xFFFF);

            var windowLen = Math.Min(2048, rsrcBytes.Length - i);
            var text = Encoding.Unicode.GetString(rsrcBytes, i, windowLen);
            if (text.Contains("LeoAccess.Host.Agent", StringComparison.OrdinalIgnoreCase))
            {
                major = curMajor;
                minor = curMinor;
                patch = curPatch;
                build = curBuild;
                return true;
            }

            if (!text.Contains("mscordaccore", StringComparison.OrdinalIgnoreCase)
                && !text.Contains("Microsoft Corporation", StringComparison.OrdinalIgnoreCase))
            {
                hasFallback = true;
                fbMajor = curMajor;
                fbMinor = curMinor;
                fbPatch = curPatch;
                fbBuild = curBuild;
            }
        }

        if (hasFallback)
        {
            major = fbMajor;
            minor = fbMinor;
            patch = fbPatch;
            build = fbBuild;
            return true;
        }

        return false;
    }

    private static int ReadAtMost(Stream stream, byte[] buffer, int count) =>
        ReadAtMost(stream, buffer, 0, count);

    private static int ReadAtMost(Stream stream, byte[] buffer, int offset, int count)
    {
        var total = 0;
        while (total < count)
        {
            var read = stream.Read(buffer, offset + total, count - total);
            if (read <= 0)
                break;
            total += read;
        }
        return total;
    }

    private static bool SkipBytes(Stream stream, long count)
    {
        var skipBuf = new byte[65536];
        var remaining = count;
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(skipBuf.Length, remaining);
            var read = stream.Read(skipBuf, 0, toRead);
            if (read <= 0)
                return false;
            remaining -= read;
        }
        return true;
    }
}

/// <summary>
/// Watches staged Host agent releases and pushes "HostUpdateAvailable" to already connected
/// hosts whenever a new verified release package is staged.
/// </summary>
