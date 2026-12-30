using System.Data;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using LeoAccess.Contracts.Diagnostics;
using LeoAccess.Infrastructure.Persistence;

namespace LeoAccess.Backend.Services;

public sealed record StorageStatus(
    string Root,
    long TotalBytes,
    long FreeBytes,
    double FreePercent,
    string Status,
    int WarningFreePercent,
    int CriticalFreePercent,
    int WarningUsedPercent = 50,
    int CriticalUsedPercent = 90);

/// <summary>
/// Reports volume capacity, category breakdown (database, application, backup, temporary files),
/// and rolling usage history in a server-portable manner across Linux and Windows deployments.
/// </summary>
public sealed class StorageStatusService
{
    private const int MaxHistoryPoints = 60;
    private const int MaxDirectoryEntriesPerScan = 25000;
    private static readonly TimeSpan CategoryCacheDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HistorySampleInterval = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions HistoryJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly IHostEnvironment _environment;
    private readonly IConfiguration _configuration;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly object _cacheSync = new();
    private readonly object _historySync = new();

    private DateTimeOffset _cachedCategoriesAtUtc = DateTimeOffset.MinValue;
    private IReadOnlyList<ServerStorageCategoryDto>? _cachedCategories;
    private long _cachedTotalBytes;
    private long _cachedUsedBytes;
    private List<ServerStorageHistoryPointDto>? _historyCache;

    public StorageStatusService(
        IHostEnvironment environment,
        IConfiguration configuration,
        IServiceScopeFactory? scopeFactory = null)
    {
        _environment = environment;
        _configuration = configuration;
        _scopeFactory = scopeFactory;
    }

    public StorageStatus GetStatus()
    {
        var root = Path.GetPathRoot(Path.GetFullPath(_environment.ContentRootPath))
            ?? Path.DirectorySeparatorChar.ToString();
        var warning = Math.Clamp(_configuration.GetValue("Storage:WarningFreePercent", 15), 2, 99);
        var critical = Math.Clamp(_configuration.GetValue("Storage:CriticalFreePercent", 5), 1, warning - 1);
        var warningUsed = Math.Clamp(_configuration.GetValue("Storage:WarningUsedPercent", 50), 1, 99);
        var criticalUsed = Math.Clamp(_configuration.GetValue("Storage:CriticalUsedPercent", 90), warningUsed + 1, 100);

        try
        {
            var drive = new DriveInfo(root);
            var total = Math.Max(1L, drive.TotalSize);
            var free = Math.Max(0L, drive.AvailableFreeSpace);
            var percent = free * 100.0 / total;
            var usedPercent = Math.Max(0.0, 100.0 - percent);
            var status = EvaluateStatus(usedPercent, warningUsed, criticalUsed);
            return new StorageStatus(root, total, free, percent, status, warning, critical, warningUsed, criticalUsed);
        }
        catch (Exception)
        {
            return new StorageStatus(root, 0, 0, 0, "unknown", warning, critical, warningUsed, criticalUsed);
        }
    }

    public static string EvaluateStatus(double usedPercent, int warningUsedPercent, int criticalUsedPercent) =>
        usedPercent >= criticalUsedPercent
            ? "critical"
            : usedPercent >= warningUsedPercent
                ? "warning"
                : "ok";

    public void RecordHistorySnapshot()
    {
        var status = GetStatus();
        if (status.TotalBytes <= 0)
            return;

        var now = DateTimeOffset.UtcNow;
        var used = Math.Max(0L, status.TotalBytes - status.FreeBytes);
        var usedPct = Math.Round(Math.Clamp(used * 100.0 / status.TotalBytes, 0.0, 100.0), 2);
        EnsureHistoryPointRecorded(now, status.TotalBytes, used, status.FreeBytes, usedPct);
    }

    public async Task<ServerStorageDashboardDto> GetDashboardAsync(
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var status = GetStatus();
        var now = DateTimeOffset.UtcNow;
        var total = Math.Max(0L, status.TotalBytes);
        var available = Math.Max(0L, status.FreeBytes);
        var used = Math.Max(0L, total - available);
        var usedPercent = total > 0 ? Math.Round(Math.Clamp(used * 100.0 / total, 0.0, 100.0), 2) : 0.0;
        var freePercent = total > 0 ? Math.Round(Math.Clamp(status.FreePercent, 0.0, 100.0), 2) : 0.0;

        IReadOnlyList<ServerStorageCategoryDto>? categories = null;
        if (!forceRefresh)
        {
            lock (_cacheSync)
            {
                if (_cachedCategories is not null
                    && now - _cachedCategoriesAtUtc <= CategoryCacheDuration
                    && _cachedTotalBytes == total
                    && Math.Abs(_cachedUsedBytes - used) < 64L * 1024 * 1024)
                {
                    categories = _cachedCategories;
                }
            }
        }

        if (categories is null)
        {
            categories = await ComputeCategoriesAsync(total, used, cancellationToken);
            lock (_cacheSync)
            {
                _cachedCategories = categories;
                _cachedCategoriesAtUtc = now;
                _cachedTotalBytes = total;
                _cachedUsedBytes = used;
            }
        }

        var history = total > 0
            ? EnsureHistoryPointRecorded(now, total, used, available, usedPercent)
            : Array.Empty<ServerStorageHistoryPointDto>();

        return new ServerStorageDashboardDto(
            VolumeRoot: status.Root,
            Status: status.Status,
            TotalBytes: total,
            UsedBytes: used,
            AvailableBytes: available,
            UsedPercent: usedPercent,
            FreePercent: freePercent,
            WarningFreePercent: status.WarningFreePercent,
            CriticalFreePercent: status.CriticalFreePercent,
            CapturedAtUtc: now,
            Categories: categories,
            History: history,
            WarningUsedPercent: status.WarningUsedPercent,
            CriticalUsedPercent: status.CriticalUsedPercent,
            SystemCacheCleanupAvailable: IsSystemCacheCleanupAvailable(),
            SystemCacheCleanupDescription: OperatingSystem.IsWindows()
                ? "Linux-only: journald logs, apt/package caches, and disabled snap revisions."
                : IsSystemCacheCleanupAvailable()
                    ? "Linux helper available: journald logs, apt/package caches, and disabled snap revisions. Live app, database, config, and current packages are preserved."
                    : "The privileged Linux cleanup helper is not installed on this server.");
    }

    public Task<long> CleanTemporaryFilesAsync(CancellationToken cancellationToken = default)
    {
        var result = ClearTemporaryFiles(cancellationToken);
        InvalidateCategoryCache();
        return Task.FromResult(result.Bytes);
    }

    public sealed record StorageClearResult(
        long RemovedBytes,
        int RemovedFiles,
        int RemovedDirectories,
        IReadOnlyList<string> Details);

    /// <summary>
    /// Explicit, primary-administrator cleanup of app-owned storage. Never removes the
    /// running application, the live database, configuration, or the current release feed.
    /// </summary>
    public async Task<StorageClearResult> ClearStorageAsync(
        bool includeTemporaryFiles,
        bool includeOldPackages,
        bool includePreviousBackups,
        bool includeSystemCaches = false,
        CancellationToken cancellationToken = default)
    {
        var contentRoot = SafeGetFullPath(_environment.ContentRootPath);
        long bytes = 0;
        var files = 0;
        var directories = 0;
        var details = new List<string>();
        var incompleteCleanup = 0;
        var (activeAgentHashes, activeHashCheckSucceeded) =
            await TryGetActiveInvitationAgentHashesAsync(cancellationToken);

        if (includeTemporaryFiles)
        {
            var temp = ClearTemporaryFiles(cancellationToken);
            bytes += temp.Bytes;
            files += temp.Files;
            details.Add(temp.Bytes > 0
                ? $"Removed {temp.Files} temporary file(s) ({FormatBytes(temp.Bytes)})."
                : "No stale temporary files were found.");
        }

        if (includeOldPackages)
        {
            foreach (var root in new[]
                     {
                         Path.Combine(contentRoot, "App_Data", "HostInstaller"),
                         Path.Combine(contentRoot, "App_Data", "ControllerPackage"),
                         Path.Combine(contentRoot, "App_Data", "Releases")
                     })
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Directory.Exists(root))
                    continue;

                foreach (var dir in Directory.EnumerateDirectories(root, "*.bak-*", SearchOption.TopDirectoryOnly)
                             .Concat(Directory.EnumerateDirectories(root, "*bak*", SearchOption.TopDirectoryOnly))
                             .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
                {
                    var result = await DeleteDirectoryWithPrivilegedFallbackAsync(dir, cancellationToken)
                        .ConfigureAwait(false);
                    bytes += result.Bytes;
                    files += result.Files;
                    directories += result.Directories;
                    if (!result.Complete)
                        incompleteCleanup++;
                }
            }

            // Deployment swaps keep previous HostInstaller/ControllerPackage/Releases trees
            // as siblings under App_Data (HostInstaller.bak-<version>-<timestamp>).
            var appDataRoot = Path.Combine(contentRoot, "App_Data");
            if (Directory.Exists(appDataRoot))
            {
                foreach (var prefix in new[] { "HostInstaller.bak-", "ControllerPackage.bak-", "Releases.bak-" })
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var dir in Directory.EnumerateDirectories(appDataRoot, prefix + "*", SearchOption.TopDirectoryOnly))
                    {
                        var result = await DeleteDirectoryWithPrivilegedFallbackAsync(dir, cancellationToken)
                            .ConfigureAwait(false);
                        bytes += result.Bytes;
                        files += result.Files;
                        directories += result.Directories;
                        if (!result.Complete)
                            incompleteCleanup++;
                    }
                }
            }

            var archives = Path.Combine(contentRoot, "App_Data", "HostInstaller", "agent-archives");
            if (Directory.Exists(archives))
            {
                var currentHash = TryReadCurrentAgentHash(contentRoot);
                // When the database is configured but could not be queried, preserve every
                // archive rather than risk breaking a still-active invitation document.
                var preserveAllArchives = _scopeFactory is not null && !activeHashCheckSucceeded;
                if (!preserveAllArchives)
                {
                    foreach (var file in Directory.EnumerateFiles(archives, "*.zip", SearchOption.TopDirectoryOnly))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var fileName = Path.GetFileName(file);
                        if (!string.IsNullOrWhiteSpace(currentHash)
                            && fileName.Contains(currentHash, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (activeAgentHashes.Any(hash =>
                                fileName.Contains(hash, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        try
                        {
                            var length = new FileInfo(file).Length;
                            File.Delete(file);
                            bytes += length;
                            files++;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // Best effort; another process may be serving the archive.
                        }
                    }
                }
                else
                {
                    details.Add("Agent archives were preserved because active invitation hashes could not be checked.");
                }
            }

            if (files > 0)
                details.Add($"Removed obsolete package and agent archives ({files} file(s)).");
        }

        if (includePreviousBackups)
        {            // Previous app trees are siblings of the live content root, e.g.
            // /opt/leoaccess/app-pre-<timestamp> or app-bak-<timestamp>.
            var parent = Directory.GetParent(contentRoot)?.FullName;
            if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
            {
                foreach (var dir in Directory.EnumerateDirectories(parent, "app-pre-*", SearchOption.TopDirectoryOnly)
                             .Concat(Directory.EnumerateDirectories(parent, "app-bak-*", SearchOption.TopDirectoryOnly))
                             .Concat(Directory.EnumerateDirectories(parent, "app-*-bak-*", SearchOption.TopDirectoryOnly)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!SafeToDeleteDirectory(dir, contentRoot))
                        continue;
                    if (DateTime.UtcNow - (BackupTimestamp(Path.GetFileName(dir))
                            ?? Directory.GetLastWriteTimeUtc(dir)) < TimeSpan.FromMinutes(30))
                    {
                        continue; // Deployment may still be finishing.
                    }

                    var result = await DeleteDirectoryWithPrivilegedFallbackAsync(dir, cancellationToken)
                        .ConfigureAwait(false);
                    bytes += result.Bytes;
                    files += result.Files;
                    directories += result.Directories;
                    if (!result.Complete)
                        incompleteCleanup++;
                }
            }

            foreach (var backupRoot in GetBackupCandidatePaths(contentRoot)
                         .Select(SafeGetFullPath)
                         .Where(Directory.Exists)
                         .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (b, f, d, incomplete) = await ClearHistoricalBackupFilesAsync(
                    backupRoot,
                    contentRoot,
                    cancellationToken).ConfigureAwait(false);
                bytes += b;
                files += f;
                directories += d;
                incompleteCleanup += incomplete;
            }

            if (files > 0 || directories > 0)
                details.Add($"Removed previous backups and rollback snapshots ({files} file(s), {directories} folder(s)).");
            if (incompleteCleanup > 0)
            {
                details.Add(
                    $"Some previous-version folders require privileged cleanup ({incompleteCleanup} folder(s) remain). "
                    + "Install or repair the leoaccess-system-clean helper, then retry.");
            }
        }

        if (includeSystemCaches)
        {
            var system = await CleanSystemCachesAsync(cancellationToken);
            bytes += system.Bytes;
            details.Add(system.Detail);
        }

        InvalidateCategoryCache();
        if (details.Count == 0)
            details.Add("Nothing needed cleaning.");
        return new StorageClearResult(bytes, files, directories, details);
    }

    private async Task<(long Bytes, string Detail)> CleanSystemCachesAsync(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
            return (0, "OS cache cleanup is only available on Linux.");

        var socketPath = _configuration.GetValue(
            "Storage:SystemCleanSocket", "/run/leoaccess-system-clean.sock")!;
        if (!Path.Exists(socketPath))
            return (0, "OS cache cleanup helper is not installed on this server.");

        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(180));

            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), timeout.Token)
                .ConfigureAwait(false);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            await stream.WriteAsync("\n"u8.ToArray(), timeout.Token).ConfigureAwait(false);

            using var output = new MemoryStream();
            await stream.CopyToAsync(output, timeout.Token).ConfigureAwait(false);
            var stdout = System.Text.Encoding.UTF8.GetString(output.ToArray());

            long bytes = 0;
            foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (line.StartsWith("removedBytes=", StringComparison.Ordinal)
                    && long.TryParse(line["removedBytes=".Length..], out var parsed))
                {
                    bytes = Math.Max(0, parsed);
                }
            }

            if (bytes == 0 && !stdout.Contains("removedBytes=", StringComparison.Ordinal))
                return (0, "OS cache cleanup helper returned no result.");

            return (bytes, bytes > 0
                ? $"Cleaned OS caches (journald, apt, package caches); about {FormatBytes(bytes)} recovered."
                : "OS caches were already clean.");
        }
        catch (OperationCanceledException)
        {
            return cancellationToken.IsCancellationRequested
                ? (0, "OS cache cleanup was cancelled.")
                : (0, "OS cache cleanup timed out.");
        }
        catch (SocketException)
        {
            return (0, "OS cache cleanup helper is not accepting requests.");
        }
        catch (Exception ex)
        {
            return (0, $"OS cache cleanup failed: {ex.Message}");
        }
    }

    private async Task<(HashSet<string> Hashes, bool CheckSucceeded)> TryGetActiveInvitationAgentHashesAsync(
        CancellationToken cancellationToken)
    {
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_scopeFactory is null)
            return (hashes, false);

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = DateTimeOffset.UtcNow;
            var storedHashes = await db.EnrolmentTokens.AsNoTracking()
                .Where(t => t.RevokedAt == null
                    && t.ExpiresAt > now
                    && t.AgentPackageSha256 != null
                    && t.AgentPackageSha256 != "")
                .Select(t => t.AgentPackageSha256!)
                .Distinct()
                .ToListAsync(cancellationToken);

            foreach (var hash in storedHashes)
                hashes.Add(hash);

            return (hashes, true);
        }
        catch
        {
            return (hashes, false);
        }
    }

    private (long Bytes, int Files) ClearTemporaryFiles(CancellationToken cancellationToken)
    {
        var contentRoot = SafeGetFullPath(_environment.ContentRootPath);
        var cutoff = DateTime.UtcNow.AddHours(-1);
        var directories = ResolveDistinctDirectories(GetTemporaryCleanupPaths(contentRoot));
        long removedBytes = 0;
        var removedFiles = 0;

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var info = new FileInfo(file);
                        if (info.LastWriteTimeUtc > cutoff)
                            continue;

                        var length = info.Length;
                        info.Delete();
                        removedBytes += length;
                        removedFiles++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // A file may be actively written; leave it for the next cleanup.
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep cleanup best-effort and never remove active application data.
            }
        }

        return (removedBytes, removedFiles);
    }

    private void InvalidateCategoryCache()
    {
        lock (_cacheSync)
        {
            _cachedCategories = null;
            _cachedCategoriesAtUtc = DateTimeOffset.MinValue;
        }
    }

    private IEnumerable<string> GetTemporaryCleanupPaths(string contentRoot)
    {
        yield return Path.Combine(contentRoot, "App_Data", "Temp");
        foreach (var dir in GetAppTempDirectories(contentRoot))
            yield return dir;

        foreach (var section in new[] { "Storage:TempDirectories", "Storage:CleanupDirectories" })
        {
            var configured = _configuration.GetSection(section).Get<string[]>() ?? Array.Empty<string>();
            foreach (var dir in configured)
            {
                if (string.IsNullOrWhiteSpace(dir))
                    continue;
                var resolved = ResolveRelativeToRoot(contentRoot, dir);
                if (IsSafeTempDirectory(resolved, contentRoot))
                    yield return resolved;
            }
        }
    }

    private static IEnumerable<string> GetAppTempDirectories(string contentRoot)
    {
        var tempRoot = SafeGetFullPath(Path.GetTempPath());
        if (!Directory.Exists(tempRoot))
            yield break;

        foreach (var pattern in new[] { "LeoAccess*", "leoaccess-*", "Zaccess*", "zaccess-*" })
        {
            IEnumerable<string> matches;
            try
            {
                matches = Directory.EnumerateDirectories(tempRoot, pattern, SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var match in matches)
            {
                var full = SafeGetFullPath(match);
                var root = TrimTrailingSeparator(SafeGetFullPath(contentRoot));
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (string.Equals(full, root, comparison)
                    || root.StartsWith(full + Path.DirectorySeparatorChar, comparison))
                {
                    continue;
                }
                yield return match;
            }
        }
    }

    private static bool IsSafeTempDirectory(string path, string contentRoot)
    {
        var full = SafeGetFullPath(path);
        if (full.StartsWith(SafeGetFullPath(contentRoot) + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return true;
        }

        var tempRoot = SafeGetFullPath(Path.GetTempPath());
        return full.StartsWith(tempRoot + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static bool SafeToDeleteDirectory(string directory, string contentRoot)
    {
        var full = TrimTrailingSeparator(SafeGetFullPath(directory));
        var root = TrimTrailingSeparator(SafeGetFullPath(contentRoot));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(full, root, comparison))
            return false;
        if (root.StartsWith(full + Path.DirectorySeparatorChar, comparison))
            return false; // ancestor of the live app
        if (full.StartsWith(Path.Combine(root, "App_Data") + Path.DirectorySeparatorChar, comparison))
            return false; // handled separately with exact .bak folders
        return true;
    }

    private sealed record DirectoryDeleteResult(long Bytes, int Files, int Directories, bool Complete);

    /// <summary>
    /// Deletes a tree while counting only bytes whose files were actually removed.
    /// A permission failure leaves the rest of the tree in place and reports
    /// <see cref="DirectoryDeleteResult.Complete"/> = false so callers can either
    /// surface it or route the exact allow-listed path to the privileged helper.
    /// </summary>
    private static DirectoryDeleteResult DeleteDirectoryMeasuredCore(string directory)
    {
        long bytes = 0;
        var files = 0;
        var directories = 0;
        var complete = true;
        var root = TrimTrailingSeparator(SafeGetFullPath(directory));
        try
        {
            if (!Directory.Exists(root))
                return new DirectoryDeleteResult(0, 0, 0, true);
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                return new DirectoryDeleteResult(0, 0, 0, false);

            var pending = new Stack<string>();
            var directoriesToDelete = new List<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                try
                {
                    var info = new DirectoryInfo(current);
                    if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;

                    foreach (var file in info.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
                    {
                        try
                        {
                            var length = file.Length;
                            file.Delete();
                            bytes += Math.Max(0L, length);
                            files++;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            complete = false;
                        }
                    }

                    foreach (var child in info.EnumerateDirectories("*", SearchOption.TopDirectoryOnly))
                    {
                        if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            complete = false;
                            continue;
                        }

                        pending.Push(child.FullName);
                    }

                    directoriesToDelete.Add(current);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    complete = false;
                }
            }

            foreach (var dir in directoriesToDelete.OrderByDescending(path => path.Length))
            {
                try
                {
                    Directory.Delete(dir, recursive: false);
                    directories++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    complete = false;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            complete = false;
        }

        return new DirectoryDeleteResult(bytes, files, directories, complete);
    }

    private async Task<(long Bytes, int Files, int Directories, int Incomplete)> ClearHistoricalBackupFilesAsync(
        string backupRoot,
        string contentRoot,
        CancellationToken cancellationToken)
    {
        long bytes = 0;
        var files = 0;
        var directories = 0;
        var incomplete = 0;
        var root = TrimTrailingSeparator(SafeGetFullPath(backupRoot));
        if (!SafeToDeleteDirectory(root, contentRoot))
            return (0, 0, 0, 0);

        // Keep the newest database dump and its checksum; remove older retained dumps.
        var dumps = Directory.EnumerateFiles(root, "*.dump", SearchOption.TopDirectoryOnly)
            .Select(path => new FileInfo(path))
            .OrderByDescending(info => info.LastWriteTimeUtc)
            .ToList();
        for (var i = 1; i < dumps.Count; i++)
        {
            try
            {
                var length = dumps[i].Length;
                dumps[i].Delete();
                var shaPath = dumps[i].FullName + ".sha256";
                if (File.Exists(shaPath))
                    File.Delete(shaPath);
                bytes += length;
                files += 2;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        // Remove old deployment rollback tarballs and their checksums.
        foreach (var archive in Directory.EnumerateFiles(root, "*.tar.gz", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var info = new FileInfo(archive);
                if (DateTime.UtcNow - info.LastWriteTimeUtc < TimeSpan.FromHours(1))
                    continue;
                var length = info.Length;
                info.Delete();
                var shaPath = archive + ".sha256";
                if (File.Exists(shaPath))
                    File.Delete(shaPath);
                bytes += length;
                files++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        // The backup automation keeps daily encrypted dumps in a postgres subfolder.
        // Retain the newest and remove older retained dumps and checksums.
        var postgresBackups = Path.Combine(root, "postgres");
        if (Directory.Exists(postgresBackups))
        {
            var encryptedDumps = Directory.EnumerateFiles(postgresBackups, "*.dump.enc", SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .ToList();
            for (var i = 1; i < encryptedDumps.Count; i++)
            {
                try
                {
                    var length = encryptedDumps[i].Length;
                    encryptedDumps[i].Delete();
                    var shaPath = encryptedDumps[i].FullName + ".sha256";
                    if (File.Exists(shaPath))
                        File.Delete(shaPath);
                    bytes += length;
                    files++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        // Remove .bak-* snapshots and archived deployment folders, but keep the live files.
        foreach (var dir in Directory.EnumerateDirectories(root, "*bak*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!SafeToDeleteDirectory(dir, contentRoot))
                continue;
            if (DateTime.UtcNow - (BackupTimestamp(Path.GetFileName(dir))
                    ?? Directory.GetLastWriteTimeUtc(dir)) < TimeSpan.FromMinutes(30))
            {
                continue;
            }
            var result = await DeleteDirectoryWithPrivilegedFallbackAsync(dir, cancellationToken)
                .ConfigureAwait(false);
            bytes += result.Bytes;
            files += result.Files;
            directories += result.Directories;
            if (!result.Complete)
                incomplete++;
        }

        // Deployment package backups (packages-<version>-<timestamp>) are siblings of
        // the live packages. Always keep the newest one; delete older inactive trees
        // only after the 30-minute deployment guard.
        var packageDirectories = Directory.EnumerateDirectories(root, "packages-*", SearchOption.TopDirectoryOnly)
            .Select(path => new DirectoryInfo(path))
            .OrderByDescending(info => BackupTimestamp(info.Name) ?? info.LastWriteTimeUtc)
            .ToList();
        for (var i = 1; i < packageDirectories.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = packageDirectories[i];
            if (DateTime.UtcNow - (BackupTimestamp(info.Name) ?? info.LastWriteTimeUtc)
                < TimeSpan.FromMinutes(30))
            {
                continue;
            }
            if (!SafeToDeleteDirectory(info.FullName, contentRoot))
                continue;
            var result = await DeleteDirectoryWithPrivilegedFallbackAsync(info.FullName, cancellationToken)
                .ConfigureAwait(false);
            bytes += result.Bytes;
            files += result.Files;
            directories += result.Directories;
            if (!result.Complete)
                incomplete++;
        }

        return (bytes, files, directories, incomplete);
    }

    private async Task<DirectoryDeleteResult> DeleteDirectoryWithPrivilegedFallbackAsync(
        string directory,
        CancellationToken cancellationToken)
    {
        // On Linux, never mutate an allow-listed tree locally first. Deleting a child
        // updates the parent directory mtime and can make the 30-minute helper guard
        // reject a half-deleted rollback folder.
        if (!OperatingSystem.IsWindows() && IsPrivilegedCleanupPath(directory))
        {
            var privilegedFirst = await TryPrivilegedDeleteAsync(directory, cancellationToken).ConfigureAwait(false);
            if (privilegedFirst is not null)
            {
                return new DirectoryDeleteResult(
                    privilegedFirst.Value.Bytes,
                    privilegedFirst.Value.Files,
                    privilegedFirst.Value.Directories,
                    privilegedFirst.Value.Complete);
            }
        }

        var local = DeleteDirectoryMeasuredCore(directory);
        if (local.Complete || OperatingSystem.IsWindows() || !IsPrivilegedCleanupPath(directory))
            return local;

        var privileged = await TryPrivilegedDeleteAsync(directory, cancellationToken).ConfigureAwait(false);
        if (privileged is null)
            return local;

        return new DirectoryDeleteResult(
            local.Bytes + privileged.Value.Bytes,
            local.Files + privileged.Value.Files,
            local.Directories + privileged.Value.Directories,
            privileged.Value.Complete);
    }

    private static bool IsPrivilegedCleanupPath(string path)
    {
        if (OperatingSystem.IsWindows())
            return false;

        var full = TrimTrailingSeparator(SafeGetFullPath(path));
        static bool SingleSegment(string candidate, string root, string prefix)
        {
            if (!candidate.StartsWith(root + Path.DirectorySeparatorChar + prefix, StringComparison.Ordinal))
                return false;
            var remainder = candidate[(root.Length + 1 + prefix.Length)..];
            return remainder.Length > 0 && !remainder.Contains(Path.DirectorySeparatorChar);
        }

        if (SingleSegment(full, "/opt/leoaccess", "app-pre-")
            || SingleSegment(full, "/opt/leoaccess", "app-bak-")
            || SingleSegment(full, "/opt/leoaccess/backups", "packages-"))
        {
            return true;
        }

        // app-<name>-bak-<timestamp> is a deployment swap sibling.
        var name = Path.GetFileName(full);
        var parent = Path.GetDirectoryName(full);
        return string.Equals(parent, "/opt/leoaccess", StringComparison.Ordinal)
            && name.StartsWith("app-", StringComparison.Ordinal)
            && name.Contains("-bak-", StringComparison.Ordinal)
            && name.Length > 5
            && !name.Contains(Path.DirectorySeparatorChar);
    }

    /// <summary>
    /// Root-owned previous versions can only be removed by the narrowly scoped
    /// Linux helper. The helper re-validates the hardcoded allow-list, refuses
    /// symlinks, keeps the newest package backup, and reports actual bytes freed.
    /// </summary>
    private async Task<(long Bytes, int Files, int Directories, bool Complete)?> TryPrivilegedDeleteAsync(
        string directory,
        CancellationToken cancellationToken)
    {
        var socketPath = _configuration.GetValue(
            "Storage:SystemCleanSocket", "/run/leoaccess-system-clean.sock")!;
        if (!Path.Exists(socketPath))
            return null;

        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(180));
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), timeout.Token)
                .ConfigureAwait(false);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            var request = "delete-app-backup "
                + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(directory))
                + "\n";
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(request), timeout.Token)
                .ConfigureAwait(false);

            using var output = new MemoryStream();
            await stream.CopyToAsync(output, timeout.Token).ConfigureAwait(false);
            var response = System.Text.Encoding.UTF8.GetString(output.ToArray());
            if (!response.StartsWith("OK", StringComparison.Ordinal))
                return null;

            long bytes = 0;
            var files = 0;
            var directories = 0;
            foreach (var line in response.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (line.StartsWith("removedBytes=", StringComparison.Ordinal)
                    && long.TryParse(line["removedBytes=".Length..], out var parsedBytes))
                    bytes = Math.Max(0, parsedBytes);
                else if (line.StartsWith("removedFiles=", StringComparison.Ordinal)
                    && int.TryParse(line["removedFiles=".Length..], out var parsedFiles))
                    files = Math.Max(0, parsedFiles);
                else if (line.StartsWith("removedDirs=", StringComparison.Ordinal)
                    && int.TryParse(line["removedDirs=".Length..], out var parsedDirs))
                    directories = Math.Max(0, parsedDirs);
            }

            return (bytes, files, directories, true);
        }
        catch
        {
            return null;
        }
    }

    private static DateTimeOffset? BackupTimestamp(string name)
    {
        var separator = name.LastIndexOf('-');
        if (separator < 0 || separator + 1 >= name.Length)
            return null;
        var value = name[(separator + 1)..];
        return DateTimeOffset.TryParseExact(
            value,
            "yyyyMMdd'T'HHmmss'Z'",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private static string? TryReadCurrentAgentHash(string contentRoot)
    {
        try
        {
            var manifest = Path.Combine(contentRoot, "App_Data", "HostInstaller", "host-agent-manifest.json");
            if (!File.Exists(manifest))
                return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
            return doc.RootElement.TryGetProperty("sha256", out var sha) ? sha.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.0} {units[unit]}";
    }

    private async Task<IReadOnlyList<ServerStorageCategoryDto>> ComputeCategoriesAsync(
        long totalBytes,
        long usedBytes,
        CancellationToken cancellationToken)
    {
        var contentRoot = SafeGetFullPath(_environment.ContentRootPath);
        var backupDirs = ResolveDistinctDirectories(GetBackupCandidatePaths(contentRoot));
        var tempDirs = ResolveDistinctDirectories(GetTemporaryCandidatePaths(contentRoot));
        var previousDirs = ResolveDistinctDirectories(GetPreviousVersionDirectories(contentRoot));
        var appDirs = ResolveDistinctDirectories(GetApplicationCandidatePaths(contentRoot));

        var databaseBytes = await MeasureDatabaseBytesAsync(contentRoot, cancellationToken);
        var backupBytes = MeasureDirectoriesBytes(backupDirs, excludedRoots: null, maxEntries: MaxDirectoryEntriesPerScan);
        var tempBytes = MeasureTemporaryBytes(tempDirs, excludedRoots: backupDirs);
        var previousBytes = MeasureDirectoriesBytes(previousDirs, excludedRoots: null, maxEntries: MaxDirectoryEntriesPerScan);

        var excludedFromApp = new HashSet<string>(
            backupDirs.Concat(tempDirs).Concat(previousDirs),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var appBytes = MeasureDirectoriesBytes(appDirs, excludedFromApp, maxEntries: MaxDirectoryEntriesPerScan);
        var categorizedBytes = databaseBytes + appBytes + backupBytes + tempBytes + previousBytes;
        var otherBytes = Math.Max(0L, usedBytes - categorizedBytes);

        return new[]
        {
            BuildCategory("database", "Database storage", databaseBytes, totalBytes, usedBytes, "PostgreSQL tables, indexes, audit logs, and metadata"),
            BuildCategory("application", "Application storage", appBytes, totalBytes, usedBytes, "Backend binaries, staged installers, update packages, and app data"),
            BuildCategory("backup", "Backup storage", backupBytes, totalBytes, usedBytes, "Deployment backups and database snapshots"),
            BuildCategory("previous", "Previous versions", previousBytes, totalBytes, usedBytes, "Superseded builds, old installers, and archived release packages"),
            BuildCategory("temporary", "Temporary files", tempBytes, totalBytes, usedBytes, "Transient uploads, conversion scratch files, and app temp cache"),
            BuildCategory("system", "Operating system and other", otherBytes, totalBytes, usedBytes, "OS, logs, databases outside the app volume, and other non-application data")
        };
    }

    private static ServerStorageCategoryDto BuildCategory(
        string key,
        string label,
        long sizeBytes,
        long totalBytes,
        long usedBytes,
        string description)
    {
        var clamped = Math.Max(0L, sizeBytes);
        var pctTotal = totalBytes > 0
            ? Math.Round(Math.Clamp(clamped * 100.0 / totalBytes, 0.0, 100.0), 2)
            : 0.0;
        var pctUsed = usedBytes > 0
            ? Math.Round(Math.Clamp(clamped * 100.0 / usedBytes, 0.0, 100.0), 2)
            : 0.0;
        return new ServerStorageCategoryDto(key, label, clamped, pctTotal, pctUsed, description);
    }

    private async Task<long> MeasureDatabaseBytesAsync(string contentRoot, CancellationToken cancellationToken)
    {
        long dbBytes = 0;
        if (_scopeFactory is not null)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetService<ApplicationDbContext>();
                if (db is not null)
                {
                    if (db.Database.IsRelational())
                    {
                        var conn = db.Database.GetDbConnection();
                        var shouldClose = conn.State != ConnectionState.Open;
                        if (shouldClose)
                            await conn.OpenAsync(cancellationToken);
                        try
                        {
                            await using var cmd = conn.CreateCommand();
                            cmd.CommandTimeout = 3;
                            cmd.CommandText = "SELECT pg_database_size(current_database());";
                            var scalar = await cmd.ExecuteScalarAsync(cancellationToken);
                            if (scalar is not null && scalar != DBNull.Value)
                                dbBytes = Convert.ToInt64(scalar);
                        }
                        finally
                        {
                            if (shouldClose)
                                await conn.CloseAsync();
                        }
                    }
                    else
                    {
                        // Non-relational / in-memory fallback: approximate logical record storage.
                        var users = await db.Users.AsNoTracking().CountAsync(cancellationToken);
                        var devices = await db.Devices.AsNoTracking().CountAsync(cancellationToken);
                        var tokens = await db.EnrolmentTokens.AsNoTracking().CountAsync(cancellationToken);
                        var audits = await db.AuditEvents.AsNoTracking().CountAsync(cancellationToken);
                        var sessions = await db.Sessions.AsNoTracking().CountAsync(cancellationToken);
                        dbBytes = (users + devices + tokens + audits + sessions) * 2048L;
                    }
                }
            }
            catch
            {
                // Keep dashboard resilient if database size function is unavailable on a custom provider.
            }
        }

        var configuredDbDirs = _configuration.GetSection("Storage:DatabaseDirectories").Get<string[]>() ?? Array.Empty<string>();
        if (configuredDbDirs.Length > 0)
        {
            var resolved = ResolveDistinctDirectories(configuredDbDirs.Select(p => ResolveRelativeToRoot(contentRoot, p)));
            dbBytes = Math.Max(dbBytes, MeasureDirectoriesBytes(resolved, excludedRoots: null, maxEntries: MaxDirectoryEntriesPerScan));
        }

        return Math.Max(0L, dbBytes);
    }

    private IEnumerable<string> GetApplicationCandidatePaths(string contentRoot)
    {
        yield return contentRoot;
        yield return SafeGetFullPath(AppContext.BaseDirectory);

        var hostPkg = _configuration["HostPackage:Directory"];
        if (!string.IsNullOrWhiteSpace(hostPkg))
            yield return ResolveRelativeToRoot(contentRoot, hostPkg);

        var ctrlPkg = _configuration["ControllerPackage:Directory"];
        if (!string.IsNullOrWhiteSpace(ctrlPkg))
            yield return ResolveRelativeToRoot(contentRoot, ctrlPkg);

        var extra = _configuration.GetSection("Storage:ApplicationDirectories").Get<string[]>() ?? Array.Empty<string>();
        foreach (var dir in extra)
        {
            if (!string.IsNullOrWhiteSpace(dir))
                yield return ResolveRelativeToRoot(contentRoot, dir);
        }

        if (!OperatingSystem.IsWindows())
        {
            foreach (var unixCandidate in new[] { "/opt/leoaccess", "/var/www/connect.leoaccess.online", "/var/www/leoaccess" })
            {
                if (Directory.Exists(unixCandidate))
                    yield return SafeGetFullPath(unixCandidate);
            }
        }
    }

    private IEnumerable<string> GetPreviousVersionDirectories(string contentRoot)
    {
        var appData = Path.Combine(contentRoot, "App_Data");
        if (Directory.Exists(appData))
        {
            foreach (var pattern in new[] { "*.bak-*", "HostInstaller.bak-*", "ControllerPackage.bak-*", "Releases.bak-*" })
            {
                foreach (var dir in Directory.EnumerateDirectories(appData, pattern, SearchOption.TopDirectoryOnly))
                    yield return SafeGetFullPath(dir);
            }
        }

        var parent = Directory.GetParent(contentRoot)?.FullName;
        if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
        {
            foreach (var pattern in new[] { "app-pre-*", "app-bak-*", "app-*-bak-*" })
            {
                foreach (var dir in Directory.EnumerateDirectories(parent, pattern, SearchOption.TopDirectoryOnly))
                    yield return SafeGetFullPath(dir);
            }
        }
    }

    private bool IsSystemCacheCleanupAvailable()
    {
        if (OperatingSystem.IsWindows())
            return false;
        var socketPath = _configuration.GetValue(
            "Storage:SystemCleanSocket", "/run/leoaccess-system-clean.sock")!;
        return Path.Exists(socketPath);
    }

    private IEnumerable<string> GetBackupCandidatePaths(string contentRoot)
    {
        yield return Path.Combine(contentRoot, "Backups");
        yield return Path.Combine(contentRoot, "App_Data", "Backups");
        yield return Path.Combine(contentRoot, "App_Data", "HostInstaller", "agent-archives");

        var extra = _configuration.GetSection("Storage:BackupDirectories").Get<string[]>() ?? Array.Empty<string>();
        foreach (var dir in extra)
        {
            if (!string.IsNullOrWhiteSpace(dir))
                yield return ResolveRelativeToRoot(contentRoot, dir);
        }

        if (!OperatingSystem.IsWindows())
        {
            foreach (var unixBackup in new[]
                     {
                         "/var/backups/leoaccess",
                         "/opt/leoaccess-backups",
                         "/opt/backups/leoaccess",
                         "/opt/leoaccess/backups"
                     })
            {
                if (Directory.Exists(unixBackup))
                    yield return SafeGetFullPath(unixBackup);
            }
        }
    }

    private IEnumerable<string> GetTemporaryCandidatePaths(string contentRoot)
    {
        yield return Path.Combine(contentRoot, "App_Data", "Temp");
        foreach (var dir in GetAppTempDirectories(contentRoot))
            yield return dir;

        foreach (var section in new[] { "Storage:TempDirectories", "Storage:CleanupDirectories" })
        {
            var extra = _configuration.GetSection(section).Get<string[]>() ?? Array.Empty<string>();
            foreach (var dir in extra)
            {
                if (!string.IsNullOrWhiteSpace(dir))
                    yield return ResolveRelativeToRoot(contentRoot, dir);
            }
        }
    }

    private static List<string> ResolveDistinctDirectories(IEnumerable<string> candidates)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var existing = candidates
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(SafeGetFullPath)
            .Where(Directory.Exists)
            .Distinct(comparer)
            .OrderBy(p => p.Length)
            .ToList();

        var roots = new List<string>();
        foreach (var dir in existing)
        {
            var normalized = TrimTrailingSeparator(dir);
            var covered = roots.Any(r =>
                string.Equals(r, normalized, comparison)
                || normalized.StartsWith(r + Path.DirectorySeparatorChar, comparison));
            if (!covered)
                roots.Add(normalized);
        }

        return roots;
    }

    private static long MeasureTemporaryBytes(IReadOnlyList<string> tempRoots, IReadOnlyList<string> excludedRoots)
    {
        var excludedSet = new HashSet<string>(
            excludedRoots,
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        return MeasureDirectoriesBytes(tempRoots, excludedSet, maxEntries: 10000);
    }

    private static long MeasureDirectoriesBytes(
        IReadOnlyList<string> roots,
        HashSet<string>? excludedRoots,
        int maxEntries)
    {
        if (roots.Count == 0)
            return 0L;

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        long total = 0;
        var visitedEntries = 0;
        var pending = new Stack<string>();
        foreach (var root in roots)
            pending.Push(root);

        var enumOptions = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        while (pending.Count > 0 && visitedEntries < maxEntries)
        {
            var current = TrimTrailingSeparator(pending.Pop());
            if (excludedRoots is not null && excludedRoots.Any(ex =>
                string.Equals(current, ex, comparison)
                || current.StartsWith(ex + Path.DirectorySeparatorChar, comparison)))
            {
                continue;
            }

            try
            {
                var info = new DirectoryInfo(current);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                foreach (var file in info.EnumerateFiles("*", enumOptions))
                {
                    visitedEntries++;
                    total += Math.Max(0L, file.Length);
                    if (visitedEntries >= maxEntries)
                        break;
                }

                if (visitedEntries >= maxEntries)
                    break;

                foreach (var sub in info.EnumerateDirectories("*", enumOptions))
                {
                    pending.Push(sub.FullName);
                }
            }
            catch
            {
                // Ignore inaccessible directories cleanly across multi-tenant or locked paths.
            }
        }

        return total;
    }

    private IReadOnlyList<ServerStorageHistoryPointDto> EnsureHistoryPointRecorded(
        DateTimeOffset nowUtc,
        long totalBytes,
        long usedBytes,
        long freeBytes,
        double usedPercent)
    {
        lock (_historySync)
        {
            var history = LoadHistoryUnsafe();
            var currentPoint = new ServerStorageHistoryPointDto(nowUtc, totalBytes, usedBytes, freeBytes, usedPercent);

            if (history.Count == 0)
            {
                history.Add(currentPoint);
                SaveHistoryUnsafe(history);
                return history.ToArray();
            }

            var last = history[^1];
            var elapsed = nowUtc - last.CapturedAtUtc;
            var pctDelta = Math.Abs(usedPercent - last.UsedPercent);
            if (elapsed >= HistorySampleInterval || pctDelta >= 1.0)
            {
                history.Add(currentPoint);
                if (history.Count > MaxHistoryPoints)
                    history.RemoveRange(0, history.Count - MaxHistoryPoints);
                SaveHistoryUnsafe(history);
                return history.ToArray();
            }

            var result = new List<ServerStorageHistoryPointDto>(history.Count)
            {
            };
            for (var i = 0; i < history.Count - 1; i++)
                result.Add(history[i]);
            result.Add(currentPoint);
            return result;
        }
    }

    private List<ServerStorageHistoryPointDto> LoadHistoryUnsafe()
    {
        if (_historyCache is not null)
            return _historyCache;

        var path = ResolveHistoryFilePath();
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<List<ServerStorageHistoryPointDto>>(json, HistoryJsonOptions);
                if (loaded is { Count: > 0 })
                {
                    _historyCache = loaded
                        .Where(p => p.TotalBytes > 0)
                        .OrderBy(p => p.CapturedAtUtc)
                        .TakeLast(MaxHistoryPoints)
                        .ToList();
                    return _historyCache;
                }
            }
        }
        catch
        {
            // Corrupt or locked history file: start fresh in memory without failing health requests.
        }

        _historyCache = new List<ServerStorageHistoryPointDto>();
        return _historyCache;
    }

    private void SaveHistoryUnsafe(List<ServerStorageHistoryPointDto> points)
    {
        var path = ResolveHistoryFilePath();
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(points, HistoryJsonOptions));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Read-only test or container volume: keep in-memory history intact.
        }
    }

    private string ResolveHistoryFilePath()
    {
        var configured = _configuration["Storage:HistoryFilePath"];
        if (!string.IsNullOrWhiteSpace(configured))
            return ResolveRelativeToRoot(SafeGetFullPath(_environment.ContentRootPath), configured);

        return Path.Combine(SafeGetFullPath(_environment.ContentRootPath), "App_Data", "storage-history.json");
    }

    private static string ResolveRelativeToRoot(string contentRoot, string path)
        => Path.IsPathRooted(path) ? SafeGetFullPath(path) : SafeGetFullPath(Path.Combine(contentRoot, path));

    private static string SafeGetFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    private static string TrimTrailingSeparator(string path)
    {
        var root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root) && string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            return path;
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}

/// <summary>
/// Periodic disk-pressure logger and storage history sampler. Emits a warning at the configured
/// threshold and an error at the critical threshold so log/alert pipelines see capacity pressure.
/// </summary>
public sealed class StorageMonitorService : BackgroundService
{
    private readonly StorageStatusService _storage;
    private readonly IConfiguration _configuration;
    private readonly ILogger<StorageMonitorService> _logger;

    public StorageMonitorService(
        StorageStatusService storage,
        IConfiguration configuration,
        ILogger<StorageMonitorService> logger)
    {
        _storage = storage;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(
            Math.Clamp(_configuration.GetValue("Storage:MonitorIntervalMinutes", 15), 1, 1440));
        while (!stoppingToken.IsCancellationRequested)
        {
            var status = _storage.GetStatus();
            _storage.RecordHistorySnapshot();
            var message =
                $"Storage {status.Root}: {status.FreeBytes / (1024.0 * 1024 * 1024):F1} GB free ({status.FreePercent:F1}%), status={status.Status}, thresholds={status.WarningFreePercent}%/{status.CriticalFreePercent}%.";
            if (status.Status == "critical")
                _logger.LogError("{Message}", message);
            else if (status.Status == "warning")
                _logger.LogWarning("{Message}", message);
            else
                _logger.LogInformation("{Message}", message);

            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
