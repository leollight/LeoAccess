using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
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
    int CriticalFreePercent);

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
            return new StorageStatus(root, total, free, percent, status, warning, critical);
        }
        catch (Exception)
        {
            return new StorageStatus(root, 0, 0, 0, "unknown", warning, critical);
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
            History: history);
    }

    public Task<long> CleanTemporaryFilesAsync(CancellationToken cancellationToken = default)
    {
        var contentRoot = SafeGetFullPath(_environment.ContentRootPath);
        var candidates = new List<string> { Path.Combine(contentRoot, "App_Data", "Temp") };
        var configured = _configuration.GetSection("Storage:CleanupDirectories").Get<string[]>()
            ?? Array.Empty<string>();
        candidates.AddRange(configured.Select(path => ResolveRelativeToRoot(contentRoot, path)));

        var directories = ResolveDistinctDirectories(candidates);
        var cutoff = DateTime.UtcNow.AddHours(-1);
        long removedBytes = 0;

        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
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
                    }
                    catch (IOException)
                    {
                        // A file may be actively written; leave it for the next cleanup.
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Read-only or locked file; leave it for the next cleanup.
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep cleanup best-effort and never remove active application data.
            }
        }

        lock (_cacheSync)
        {
            _cachedCategories = null;
            _cachedCategoriesAtUtc = DateTimeOffset.MinValue;
        }

        return Task.FromResult(removedBytes);
    }

    private async Task<IReadOnlyList<ServerStorageCategoryDto>> ComputeCategoriesAsync(
        long totalBytes,
        long usedBytes,
        CancellationToken cancellationToken)
    {
        var contentRoot = SafeGetFullPath(_environment.ContentRootPath);
        var backupDirs = ResolveDistinctDirectories(GetBackupCandidatePaths(contentRoot));
        var tempDirs = ResolveDistinctDirectories(GetTemporaryCandidatePaths(contentRoot));
        var appDirs = ResolveDistinctDirectories(GetApplicationCandidatePaths(contentRoot));

        var databaseBytes = await MeasureDatabaseBytesAsync(contentRoot, cancellationToken);
        var backupBytes = MeasureDirectoriesBytes(backupDirs, excludedRoots: null, maxEntries: MaxDirectoryEntriesPerScan);
        var tempBytes = MeasureTemporaryBytes(tempDirs, excludedRoots: backupDirs);

        var excludedFromApp = new HashSet<string>(
            backupDirs.Concat(tempDirs),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var appBytes = MeasureDirectoriesBytes(appDirs, excludedFromApp, maxEntries: MaxDirectoryEntriesPerScan);
        var categorizedBytes = databaseBytes + appBytes + backupBytes + tempBytes;
        var otherBytes = Math.Max(0L, usedBytes - categorizedBytes);

        return new[]
        {
            BuildCategory("database", "Database storage", databaseBytes, totalBytes, usedBytes, "PostgreSQL tables, indexes, audit logs, and metadata"),
            BuildCategory("application", "Application storage", appBytes, totalBytes, usedBytes, "Backend binaries, staged installers, update packages, and app data"),
            BuildCategory("backup", "Backup storage", backupBytes, totalBytes, usedBytes, "Deployment backups, rollback snapshots, and archived packages"),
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
            foreach (var unixBackup in new[] { "/var/backups/leoaccess", "/opt/leoaccess-backups", "/opt/backups/leoaccess" })
            {
                if (Directory.Exists(unixBackup))
                    yield return SafeGetFullPath(unixBackup);
            }
        }
    }

    private IEnumerable<string> GetTemporaryCandidatePaths(string contentRoot)
    {
        yield return Path.Combine(contentRoot, "App_Data", "Temp");
        yield return SafeGetFullPath(Path.GetTempPath());

        var extra = _configuration.GetSection("Storage:TempDirectories").Get<string[]>() ?? Array.Empty<string>();
        foreach (var dir in extra)
        {
            if (!string.IsNullOrWhiteSpace(dir))
                yield return ResolveRelativeToRoot(contentRoot, dir);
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
