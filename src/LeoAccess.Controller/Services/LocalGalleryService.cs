using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace LeoAccess.Controller.Services;

public sealed class GalleryItem
{
    public string FilePath { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public bool IsProtected { get; init; }
    public string ProtectionDisplay => IsProtected ? "Protected" : "Local";
    public string FileName => string.IsNullOrWhiteSpace(DisplayName)
        ? Path.GetFileName(FilePath)
        : DisplayName;
    public string MediaType { get; init; } = "Photo";
    public string HostName { get; init; } = string.Empty;
    public Guid HostId { get; init; }
    public string AccountCode { get; init; } = string.Empty;
    public DateTimeOffset CapturedAt { get; init; }
    public double? DurationSeconds { get; init; }
    public bool HasAudio { get; init; }
    public BitmapSource? Thumbnail { get; set; }

    /// <summary>Returns the same file metadata with the canonical Host name shown in the UI.</summary>
    public GalleryItem WithHostName(string hostName) => new()
    {
        FilePath = FilePath,
        DisplayName = DisplayName,
        IsProtected = IsProtected,
        MediaType = MediaType,
        HostName = hostName,
        HostId = HostId,
        AccountCode = AccountCode,
        CapturedAt = CapturedAt,
        DurationSeconds = DurationSeconds,
        HasAudio = HasAudio,
        Thumbnail = Thumbnail
    };
    public string DisplayDate => Services.DisplayTime.FormatDate(CapturedAt);
    public string DisplayTime => Services.DisplayTime.Format(CapturedAt, "HH:mm:ss");
    public string DurationDisplay => DurationSeconds is double s
        ? TimeSpan.FromSeconds(s).ToString(@"hh\:mm\:ss")
        : "—";
    public string AudioDisplay => MediaType == "Video" ? (HasAudio ? "Audio" : "No audio") : "—";
}

public sealed record GalleryDeleteResult(bool Success, bool FileExisted, string? Error, string? RenamedPath = null);

/// <summary>
/// Persistent local media store. Files live under the user's "Leo Access Files" folder
/// (never under the install or temp directories), partitioned by account and Host identity;
/// metadata is kept under LocalAppData so it survives updates.
/// </summary>
public sealed class LocalGalleryService
{
    private readonly string _root;
    private readonly string _indexPath;
    private readonly object _sync = new();
    private List<GalleryRecord> _records = new();
    private string _accountCode = string.Empty;
    private bool _isAdministrator;
    private LocalFileProtection? _fileProtection;

    private const string VideoThumbnailSuffix = ".thumb.jpg";
    private const int MaxVideoThumbnailCacheEntries = 200;
    private static readonly ConcurrentDictionary<string, CachedVideoThumbnail> VideoThumbnails =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Lazy<Task<BitmapSource?>>> VideoThumbnailInFlight =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed record CachedVideoThumbnail(BitmapSource Image, long LastWriteTicks);

    public LocalGalleryService(
        string? accountCode = null,
        bool isAdministrator = false,
        LocalFileProtection? fileProtection = null)
    {
        _fileProtection = fileProtection;
        var customRoot = Environment.GetEnvironmentVariable("LEOACCESS_CONTROLLER_ROOT");
        if (!string.IsNullOrWhiteSpace(customRoot))
        {
            var normalizedRoot = Path.GetFullPath(customRoot.Trim());
            _root = Path.Combine(normalizedRoot, "Leo Access Files");
            _indexPath = Path.Combine(normalizedRoot, "Gallery", "index.json");
        }
        else
        {
            _root = LocalHostStorage.Root;
            _indexPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LeoAccess",
                "Gallery",
                "index.json");
        }
        LoadIndex();
        SetAccount(accountCode, isAdministrator);
        SweepOrphanedVideoThumbnailTemps(Path.GetTempPath(), TimeSpan.FromHours(1));
    }

    /// <summary>
    /// Attaches the local encrypted file store. From this point, files for a Host whose
    /// protection vault is configured are encrypted transparently when saved and decrypted
    /// transparently for thumbnails, opening and previews.
    /// </summary>
    public void AttachFileProtection(LocalFileProtection protection)
    {
        _fileProtection = protection ?? throw new ArgumentNullException(nameof(protection));
        _fileProtection.SetAccount(_accountCode);
    }

    public LocalFileProtection? FileProtection => _fileProtection;

    /// <summary>
    /// Selects the signed-in account. Gallery files and index rows are partitioned by the
    /// permanent seven-character AccountCode so account switching on one Windows profile never
    /// exposes another account's captures.
    /// </summary>
    public bool SetAccount(string? accountCode, bool isAdministrator = false)
    {
        var normalized = NormalizeAccountCode(accountCode);
        if (string.Equals(_accountCode, normalized, StringComparison.OrdinalIgnoreCase)
            && _isAdministrator == isAdministrator)
        {
            return false;
        }

        _accountCode = normalized;
        _isAdministrator = isAdministrator;
        _fileProtection?.SetAccount(_accountCode);
        MigrateHostFolderLayout();
        MigrateLegacyPicturesGallery();
        return true;
    }

    public string AccountCode => _accountCode;

    /// <summary>The signed-in account's gallery root; unscoped when no account is selected.</summary>
    public string Root => LocalHostStorage.HostsRoot(_accountCode);

    public string FolderForHost(string hostName) => FolderForHost(Guid.Empty, hostName);

    public string FolderForHost(Guid hostId, string hostName)
    {
        EnsureAccountScope();
        var (gallery, _) = LocalHostStorage.EnsureHost(_accountCode, hostId, hostName);
        return gallery;
    }

    public (string Gallery, string Keylogs) EnsureHostFolders(Guid hostId, string hostName)
    {
        EnsureAccountScope();
        return LocalHostStorage.EnsureHost(_accountCode, hostId, hostName);
    }

    public string OpenFolder(string? hostName, Guid hostId = default)
    {
        EnsureAccountScope();
        var folder = string.IsNullOrWhiteSpace(hostName)
            ? Root
            : Directory.GetParent(FolderForHost(hostId, hostName))!.FullName;
        Directory.CreateDirectory(folder);
        return folder;
    }

    public GalleryItem SavePhoto(string hostName, byte[] jpegBytes) =>
        SavePhoto(Guid.Empty, hostName, jpegBytes);

    public GalleryItem SavePhoto(Guid hostId, string hostName, byte[] jpegBytes)
    {
        EnsureAccountScope();
        var folder = FolderForHost(hostId, hostName);
        Directory.CreateDirectory(folder);
        var now = DateTimeOffset.Now;
        var originalName = $"{now:yyyyMMdd_HHmmss}_{Sanitize(hostName)}_photo.jpg";
        var path = Path.Combine(folder, originalName);
        File.WriteAllBytes(path, jpegBytes);
        path = ProtectIfConfigured(hostId, hostName, path);
        var record = new GalleryRecord
        {
            FilePath = path,
            DisplayName = originalName,
            HostName = hostName,
            HostId = hostId,
            AccountCode = _accountCode,
            MediaType = "Photo",
            CapturedAt = now
        };
        AddRecord(record);
        return ToItem(record);
    }

    public string CreateVideoPath(string hostName) => CreateVideoPath(Guid.Empty, hostName);

    public string CreateVideoPath(Guid hostId, string hostName)
    {
        EnsureAccountScope();
        var folder = FolderForHost(hostId, hostName);
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, $"{DateTimeOffset.Now:yyyyMMdd_HHmmss}_{Sanitize(hostName)}_video.mp4");
    }

    public GalleryItem AddVideo(string hostName, string path, DateTimeOffset capturedAt, double durationSeconds, bool hasAudio = false) =>
        AddVideo(Guid.Empty, hostName, path, capturedAt, durationSeconds, hasAudio);

    public GalleryItem AddVideo(Guid hostId, string hostName, string path, DateTimeOffset capturedAt, double durationSeconds, bool hasAudio = false)
    {
        EnsureAccountScope();
        var originalName = Path.GetFileName(path);
        path = ProtectIfConfigured(hostId, hostName, path);
        var record = new GalleryRecord
        {
            FilePath = path,
            DisplayName = originalName,
            HostName = hostName,
            HostId = hostId,
            AccountCode = _accountCode,
            MediaType = "Video",
            CapturedAt = capturedAt,
            DurationSeconds = durationSeconds,
            HasAudio = hasAudio
        };
        AddRecord(record);
        return ToItem(record);
    }

    public IReadOnlyList<GalleryItem> List(string? hostName = null, string? search = null) =>
        List(null, hostName, search);

    /// <summary>
    /// Updates cached gallery metadata when a Host is renamed. Files and identity stay in
    /// place; only the operator-visible HostName changes.
    /// </summary>
    public int RenameHost(Guid hostId, string newHostName)
    {
        if (hostId == Guid.Empty || string.IsNullOrWhiteSpace(newHostName))
            return 0;

        lock (_sync)
        {
            var changed = 0;
            foreach (var record in _records.Where(r => r.HostId == hostId))
            {
                if (string.Equals(record.HostName, newHostName, StringComparison.Ordinal))
                    continue;
                record.HostName = newHostName.Trim();
                changed++;
            }
            if (changed > 0)
                SaveIndex();
            return changed;
        }
    }

    public IReadOnlyList<GalleryItem> List(Guid? hostId, string? hostName = null, string? search = null)
    {
        if (string.IsNullOrWhiteSpace(_accountCode))
            return Array.Empty<GalleryItem>();

        List<GalleryRecord> snapshot;
        lock (_sync)
        {
            var query = _records.Where(MatchesAccountScope);
            if (hostId is Guid requestedHost && requestedHost != Guid.Empty)
            {
                query = query.Where(r => r.HostId == requestedHost
                    || (r.HostId == Guid.Empty
                        && !string.IsNullOrWhiteSpace(hostName)
                        && string.Equals(r.HostName, hostName, StringComparison.OrdinalIgnoreCase)));
            }
            else if (!string.IsNullOrWhiteSpace(hostName))
                query = query.Where(r => string.Equals(r.HostName, hostName, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(search))
                query = query.Where(r => r.FilePath.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || r.HostName.Contains(search, StringComparison.OrdinalIgnoreCase));
            snapshot = query.OrderByDescending(r => r.CapturedAt).ToList();
        }

        // Thumbnail decryption takes the file-protection lock. Build items outside the
        // gallery lock so a concurrent encrypted save cannot deadlock the two locks.
        return snapshot.Select(ToItem).ToList();
    }

    /// <summary>
    /// Lists a canonical Host plus every historical device id and name that belongs to the
    /// same physical machine. This is what makes a renamed or re-enrolled Host show one
    /// combined Gallery and Keylogs view.
    /// </summary>
    public IReadOnlyList<GalleryItem> ListByHosts(
        IEnumerable<Guid>? hostIds,
        IEnumerable<string>? hostNames,
        string? search = null)
    {
        if (string.IsNullOrWhiteSpace(_accountCode))
            return Array.Empty<GalleryItem>();

        var ids = (hostIds ?? []).Where(id => id != Guid.Empty).ToHashSet();
        var names = (hostNames ?? [])
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        List<GalleryRecord> snapshot;
        lock (_sync)
        {
            var query = _records.Where(MatchesAccountScope);
            if (ids.Count > 0 || names.Count > 0)
            {
                query = query.Where(record =>
                    (record.HostId != Guid.Empty && ids.Contains(record.HostId))
                    || (record.HostId == Guid.Empty && names.Contains(record.HostName))
                    || names.Contains(record.HostName));
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                query = query.Where(record =>
                    record.FilePath.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || record.HostName.Contains(search, StringComparison.OrdinalIgnoreCase));
            }

            snapshot = query.OrderByDescending(record => record.CapturedAt).ToList();
        }

        return snapshot.Select(ToItem).ToList();
    }

    public async Task<IReadOnlyList<GalleryItem>> ListByHostsAsync(
        IEnumerable<Guid>? hostIds,
        IEnumerable<string>? hostNames,
        string? search = null,
        CancellationToken cancellationToken = default)
    {
        var items = ListByHosts(hostIds, hostNames, search);
        var pending = items
            .Where(item => item.MediaType == "Video" && item.Thumbnail is null)
            .ToList();
        await Parallel.ForEachAsync(
            pending,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 2,
                CancellationToken = cancellationToken
            },
            async (item, token) =>
            {
                item.Thumbnail = await TryCreateVideoThumbnailAsync(item, token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        return items;
    }

    /// <summary>Distinct Host ids/names present in the local Gallery index.</summary>
    public IReadOnlyList<HostStorageIdentity> ListHostIdentities()
    {
        lock (_sync)
        {
            return _records
                .Where(MatchesAccountScope)
                .Where(record => !string.IsNullOrWhiteSpace(record.HostName))
                .GroupBy(record => (record.HostId, record.HostName), new HostKeyComparer())
                .Select(group => new HostStorageIdentity(
                    group.Key.HostId,
                    group.Key.HostName,
                    group.Max(record => record.CapturedAt)))
                .OrderByDescending(identity => identity.LastSeenAt)
                .ToList();
        }
    }

    /// <summary>
    /// Moves unprotected Gallery/Keylogs files from a retired device id into the canonical
    /// Host folder and rewrites index rows. Protected files whose keys are bound to the old
    /// device id stay in place (they remain visible through the alias-aware listing) unless
    /// the canonical Host has an unlocked vault that can re-protect them.
    /// </summary>
    public int MergeHostStorage(Guid fromHostId, string? fromHostName, Guid toHostId, string toHostName)
    {
        if (string.IsNullOrWhiteSpace(_accountCode)
            || toHostId == Guid.Empty
            || string.IsNullOrWhiteSpace(toHostName)
            || (fromHostId == toHostId
                && string.Equals(fromHostName?.Trim(), toHostName.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return 0;
        }

        var fromHost = LocalHostStorage.HostFolder(_accountCode, fromHostId, fromHostName ?? string.Empty);
        var toHost = LocalHostStorage.HostFolder(_accountCode, toHostId, toHostName);
        if (string.Equals(Path.GetFullPath(fromHost), Path.GetFullPath(toHost), StringComparison.OrdinalIgnoreCase))
            return 0;

        var moved = MoveHostFiles(
            Path.Combine(fromHost, "Gallery"),
            Path.Combine(toHost, "Gallery"),
            fromHostId,
            fromHostName ?? string.Empty,
            toHostId,
            toHostName);
        moved += MoveHostFiles(
            Path.Combine(fromHost, "Keylogs"),
            Path.Combine(toHost, "Keylogs"),
            fromHostId,
            fromHostName ?? string.Empty,
            toHostId,
            toHostName);

        TryDeleteEmptyHostFolder(fromHost);
        if (moved > 0)
            RefreshIndexPaths();
        return moved;
    }

    private int MoveHostFiles(
        string source,
        string target,
        Guid fromHostId,
        string fromHostName,
        Guid toHostId,
        string toHostName)
    {
        if (!Directory.Exists(source))
            return 0;

        Directory.CreateDirectory(target);
        var canReprotect = _fileProtection is not null
            && _fileProtection.GetStatus(toHostId, toHostName) is { Configured: true, Unlocked: true };
        var moved = 0;
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToList())
        {
            var relative = Path.GetRelativePath(source, file);
            var destination = Path.Combine(target, relative);
            try
            {
                if (_fileProtection?.IsProtectedPath(file) == true)
                {
                    if (!canReprotect)
                        continue;

                    var plaintext = _fileProtection.ReadAllBytes(fromHostId, fromHostName, file, auditAccess: false);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    _fileProtection.ProtectBytesToFile(toHostId, toHostName, plaintext, destination);
                    File.Delete(file);
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    if (File.Exists(destination))
                        destination = UniqueDestination(destination);
                    File.Move(file, destination);
                }

                UpdateRecordPath(file, destination, toHostId, toHostName);
                moved++;
            }
            catch
            {
                // A file used by a viewer, or a protected file whose old vault is locked,
                // stays in the alias folder and is still shown by the merged listing.
            }
        }

        return moved;
    }

    private static string UniqueDestination(string destination)
    {
        var directory = Path.GetDirectoryName(destination)!;
        var name = Path.GetFileNameWithoutExtension(destination);
        var extension = Path.GetExtension(destination);
        for (var index = 2; index < 10_000; index++)
        {
            var candidate = Path.Combine(directory, $"{name}_{index}{extension}");
            if (!File.Exists(candidate))
                return candidate;
        }

        return Path.Combine(directory, $"{name}_{Guid.NewGuid():N}{extension}");
    }

    private static void TryDeleteEmptyHostFolder(string hostFolder)
    {
        try
        {
            if (Directory.Exists(hostFolder)
                && !Directory.EnumerateFileSystemEntries(hostFolder, "*", SearchOption.AllDirectories).Any())
            {
                Directory.Delete(hostFolder, recursive: true);
            }
        }
        catch
        {
            // A locked file keeps the folder; the next refresh retries.
        }
    }

    /// <summary>
    /// One-time migration from "&lt;Name&gt;_&lt;id8&gt;" folders to the id-only
    /// "Host_&lt;id8&gt;" layout. Renames previously produced a second folder for the same
    /// device; merging the folders keeps the existing files and vault intact because the
    /// protection associated data is keyed by the device id, not the folder name.
    /// </summary>
    public int MigrateHostFolderLayout()
    {
        if (string.IsNullOrWhiteSpace(_accountCode))
            return 0;

        var moved = LocalHostStorage.MergeNameQualifiedFolders(
            LocalHostStorage.HostsRoot(_accountCode),
            (oldPath, newPath) => UpdateRecordPath(oldPath, newPath, null, null));
        if (moved > 0)
            RefreshIndexPaths();
        return moved;
    }

    private void UpdateRecordPath(string oldPath, string newPath, Guid? hostId, string? hostName)
    {
        lock (_sync)
        {
            foreach (var record in _records.Where(record =>
                         string.Equals(
                             Path.GetFullPath(record.FilePath),
                             Path.GetFullPath(oldPath),
                             StringComparison.OrdinalIgnoreCase)))
            {
                record.FilePath = newPath;
                if (hostId is Guid id)
                    record.HostId = id;
                if (!string.IsNullOrWhiteSpace(hostName))
                    record.HostName = hostName.Trim();
            }
        }
    }

    private void RefreshIndexPaths()
    {
        lock (_sync)
        {
            foreach (var record in _records)
            {
                if (!File.Exists(record.FilePath)
                    && _fileProtection?.DisplayNameForPath(record.FilePath) is { } plain
                    && File.Exists(plain))
                {
                    record.FilePath = plain;
                }
            }

            _records.RemoveAll(record => !File.Exists(record.FilePath)
                && !(_fileProtection?.IsProtectedPath(record.FilePath) == true && File.Exists(record.FilePath)));
            SaveIndex();
        }
    }

    private sealed class HostKeyComparer : IEqualityComparer<(Guid HostId, string HostName)>
    {
        public bool Equals((Guid HostId, string HostName) x, (Guid HostId, string HostName) y) =>
            x.HostId == y.HostId
            && string.Equals(x.HostName, y.HostName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((Guid HostId, string HostName) obj) =>
            HashCode.Combine(obj.HostId, obj.HostName.ToUpperInvariant());
    }

    /// <summary>
    /// Lists items and fills video thumbnails from a small encrypted sidecar
    /// generated once on first view. Repeated Files refreshes only read the
    /// sidecar (or the frozen in-memory bitmap), never the full video.
    /// </summary>
    public async Task<IReadOnlyList<GalleryItem>> ListAsync(
        Guid? hostId,
        string? hostName = null,
        string? search = null,
        CancellationToken cancellationToken = default)
    {
        var items = List(hostId, hostName, search);
        var pending = items
            .Where(i => i.MediaType == "Video" && i.Thumbnail is null)
            .ToList();
        await Parallel.ForEachAsync(
            pending,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 2,
                CancellationToken = cancellationToken
            },
            async (item, token) =>
            {
                item.Thumbnail = await TryCreateVideoThumbnailAsync(item, token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        return items;
    }

    internal static string VideoThumbnailPath(string videoPath, bool isProtected) =>
        videoPath + VideoThumbnailSuffix
        + (isProtected ? LocalFileProtection.ProtectedExtension : string.Empty);

    internal static int CachedVideoThumbnailCount => VideoThumbnails.Count;

    internal static void ClearVideoThumbnailCache() => VideoThumbnails.Clear();

    /// <summary>
    /// Removes decrypted first-view MP4 temp files left behind by a crashed or
    /// cancelled thumbnail generation. The sidecar itself lives beside the video.
    /// </summary>
    internal static int SweepOrphanedVideoThumbnailTemps(string directory, TimeSpan olderThan)
    {
        var removed = 0;
        try
        {
            if (!Directory.Exists(directory))
                return 0;
            var cutoff = DateTime.UtcNow - olderThan;
            foreach (var file in Directory.EnumerateFiles(directory, "leo-video-thumb-*.mp4", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) > cutoff)
                        continue;
                    File.Delete(file);
                    removed++;
                }
                catch
                {
                    // A viewer may still hold the file; the next start retries.
                }
            }
        }
        catch
        {
            // Temp cleanup is best effort.
        }

        return removed;
    }

    private async Task<BitmapSource?> TryCreateVideoThumbnailAsync(
        GalleryItem item,
        CancellationToken cancellationToken)
    {
        var sidecarPath = VideoThumbnailPath(item.FilePath, item.IsProtected);
        if (TryGetCachedThumbnail(sidecarPath, out var cached))
            return cached;

        var lazy = VideoThumbnailInFlight.GetOrAdd(
            sidecarPath,
            _ => new Lazy<Task<BitmapSource?>>(
                () => CreateVideoThumbnailCoreAsync(item, sidecarPath, cancellationToken),
                LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            return await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            VideoThumbnailInFlight.TryRemove(sidecarPath, out _);
        }
    }

    private async Task<BitmapSource?> CreateVideoThumbnailCoreAsync(
        GalleryItem item,
        string sidecarPath,
        CancellationToken cancellationToken)
    {
        string? temporaryPath = null;
        string? temporarySidecar = null;
        try
        {
            if (TryGetCachedThumbnail(sidecarPath, out var cached))
                return cached;

            if (File.Exists(sidecarPath))
            {
                var sidecarBytes = item.IsProtected && _fileProtection is not null
                    ? _fileProtection.ReadAllBytes(
                        item.HostId,
                        item.HostName,
                        sidecarPath,
                        auditAccess: false)
                    : await File.ReadAllBytesAsync(sidecarPath, cancellationToken).ConfigureAwait(false);
                var sidecarImage = DecodeThumbnail(sidecarBytes);
                if (sidecarImage is not null)
                {
                    CacheThumbnail(sidecarPath, sidecarImage);
                    return sidecarImage;
                }
            }

            var path = item.FilePath;
            if (item.IsProtected && _fileProtection is not null)
            {
                var bytes = _fileProtection.ReadAllBytes(
                    item.HostId,
                    item.HostName,
                    item.FilePath,
                    auditAccess: false);
                temporaryPath = Path.Combine(
                    Path.GetTempPath(),
                    $"leo-video-thumb-{Guid.NewGuid():N}.mp4");
                await File.WriteAllBytesAsync(temporaryPath, bytes, cancellationToken).ConfigureAwait(false);
                path = temporaryPath;
            }

            var file = await StorageFile.GetFileFromPathAsync(path);
            using var thumbnail = await file.GetThumbnailAsync(
                ThumbnailMode.VideosView,
                160,
                ThumbnailOptions.UseCurrentScale).AsTask(cancellationToken).ConfigureAwait(false);
            if (thumbnail is null || thumbnail.Size == 0)
                return null;

            using var thumbnailStream = thumbnail.AsStreamForRead();
            using var buffer = new MemoryStream();
            await thumbnailStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            var jpegBytes = buffer.ToArray();
            var image = DecodeThumbnail(jpegBytes);
            if (image is null)
                return null;

            // Persist the tiny JPEG once. Protected videos keep an encrypted sidecar
            // beside the encrypted original, so later refreshes never decrypt the MP4.
            if (item.IsProtected && _fileProtection is not null)
            {
                _fileProtection.ProtectBytesToFile(item.HostId, item.HostName, jpegBytes, sidecarPath);
            }
            else
            {
                temporarySidecar = sidecarPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await File.WriteAllBytesAsync(temporarySidecar, jpegBytes, cancellationToken).ConfigureAwait(false);
                File.Move(temporarySidecar, sidecarPath, overwrite: true);
                temporarySidecar = null;
            }

            CacheThumbnail(sidecarPath, image);
            return image;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); } catch { }
            }
            if (temporarySidecar is not null)
            {
                try { File.Delete(temporarySidecar); } catch { }
            }
        }
    }

    private static BitmapSource? DecodeThumbnail(byte[] bytes)
    {
        if (bytes.Length == 0)
            return null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.DecodePixelWidth = 160;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryGetCachedThumbnail(string sidecarPath, out BitmapSource? image)
    {
        image = null;
        if (!VideoThumbnails.TryGetValue(sidecarPath, out var entry))
            return false;
        try
        {
            var writeTicks = File.Exists(sidecarPath)
                ? File.GetLastWriteTimeUtc(sidecarPath).Ticks
                : 0;
            if (writeTicks != entry.LastWriteTicks)
            {
                VideoThumbnails.TryRemove(sidecarPath, out _);
                return false;
            }
        }
        catch
        {
            return false;
        }

        image = entry.Image;
        return true;
    }

    private static void CacheThumbnail(string sidecarPath, BitmapSource image)
    {
        long writeTicks = 0;
        try
        {
            if (File.Exists(sidecarPath))
                writeTicks = File.GetLastWriteTimeUtc(sidecarPath).Ticks;
        }
        catch
        {
        }

        VideoThumbnails[sidecarPath] = new CachedVideoThumbnail(image, writeTicks);
        if (VideoThumbnails.Count > MaxVideoThumbnailCacheEntries)
        {
            foreach (var key in VideoThumbnails.Keys.Take(VideoThumbnails.Count - MaxVideoThumbnailCacheEntries))
                VideoThumbnails.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// Permanently deletes one gallery file and its index record. The path must resolve inside the
    /// authorised gallery root; a failure to delete the physical file preserves the record.
    /// </summary>
    public GalleryDeleteResult Delete(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return new GalleryDeleteResult(false, false, "No file was selected.");
        if (string.IsNullOrWhiteSpace(_accountCode))
            return new GalleryDeleteResult(false, File.Exists(filePath), "Sign in before deleting a gallery file.");

        lock (_sync)
        {
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(filePath);
            }
            catch (Exception ex)
            {
                return new GalleryDeleteResult(false, false, $"The file path is invalid: {ex.Message}");
            }

            var record = _records.FirstOrDefault(r => string.Equals(Path.GetFullPath(r.FilePath), fullPath, StringComparison.OrdinalIgnoreCase));
            if (record is not null && !MatchesAccountScope(record))
                return new GalleryDeleteResult(false, File.Exists(fullPath), "The selected file belongs to another account.");

            // Unscoped legacy rows are visible only to an Administrator. Everything else must
            // resolve inside this account's own gallery root.
            var rootPrefix = Path.GetFullPath(Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var inAccountRoot = fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase);
            var isLegacyAdministratorFile = record is not null
                && string.IsNullOrWhiteSpace(record.AccountCode)
                && _isAdministrator;
            if (!inAccountRoot && !isLegacyAdministratorFile)
                return new GalleryDeleteResult(false, File.Exists(fullPath), "The selected file is outside the authorised gallery storage.");
            var existed = File.Exists(fullPath);
            if (existed)
            {
                try
                {
                    File.Delete(fullPath);
                }
                catch (Exception ex)
                {
                    WriteDeletionLog(fullPath, record?.HostName, "Failed", ex.Message);
                    return new GalleryDeleteResult(false, true, $"The file could not be deleted from storage: {ex.Message}");
                }

                if (record?.MediaType == "Video")
                {
                    foreach (var protectedSidecar in new[] { true, false })
                    {
                        var sidecar = VideoThumbnailPath(
                            fullPath,
                            protectedSidecar && _fileProtection?.IsProtectedPath(fullPath) == true);
                        try { File.Delete(sidecar); } catch { }
                        VideoThumbnails.TryRemove(sidecar, out _);
                    }
                }
            }

            if (record is not null)
            {
                _records.Remove(record);
                SaveIndex();
            }

            WriteDeletionLog(fullPath, record?.HostName, existed ? "Deleted" : "AlreadyMissing", null);
            return new GalleryDeleteResult(true, existed, existed ? null : "The file was already missing; its gallery record was removed.");
        }
    }

    private void WriteDeletionLog(string filePath, string? hostName, string outcome, string? error)
    {
        try
        {
            var logPath = Path.Combine(Path.GetDirectoryName(_indexPath)!, "deletions.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            var entry = JsonSerializer.Serialize(new
            {
                timestampUtc = DateTimeOffset.UtcNow,
                fileName = Path.GetFileName(filePath),
                hostName,
                outcome,
                error
            });
            File.AppendAllText(logPath, entry + Environment.NewLine);
        }
        catch
        {
            // Deletion audit logging is best-effort and must never restore a deleted file.
        }
    }

    /// <summary>
    /// Renames a gallery file in place while preserving its extension, updating the local
    /// index and avoiding duplicate names. The physical move and index update are performed
    /// under one lock; a failed move leaves the original record untouched.
    /// </summary>
    public GalleryDeleteResult Rename(string filePath, string? requestedName)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return new GalleryDeleteResult(false, false, "No file was selected.");
        if (string.IsNullOrWhiteSpace(requestedName))
            return new GalleryDeleteResult(false, File.Exists(filePath), "Enter a new file name.");

        lock (_sync)
        {
            var fullPath = Path.GetFullPath(filePath);
            var record = _records.FirstOrDefault(r =>
                string.Equals(Path.GetFullPath(r.FilePath), fullPath, StringComparison.OrdinalIgnoreCase));
            if (record is not null && !MatchesAccountScope(record))
                return new GalleryDeleteResult(false, File.Exists(fullPath), "The selected file belongs to another account.");
            if (!File.Exists(fullPath))
                return new GalleryDeleteResult(false, false, "The selected file no longer exists on disk.");

            var displayName = DisplayNameOf(fullPath, record);
            var isProtected = _fileProtection?.IsProtectedPath(fullPath) == true;
            var extension = isProtected
                ? Path.GetExtension(displayName) + LocalFileProtection.ProtectedExtension
                : Path.GetExtension(fullPath);
            var requested = isProtected
                ? Path.GetFileNameWithoutExtension(requestedName.Trim())
                : Path.GetFileNameWithoutExtension(requestedName.Trim());
            if (string.IsNullOrWhiteSpace(requested))
                return new GalleryDeleteResult(false, true, "Enter a valid file name.");
            var invalid = Path.GetInvalidFileNameChars();
            if (requested.Any(invalid.Contains))
                return new GalleryDeleteResult(false, true, "The file name contains invalid characters.");

            var targetName = requested + extension;
            var targetPath = Path.Combine(Path.GetDirectoryName(fullPath)!, targetName);
            var counter = 2;
            while (File.Exists(targetPath) || _records.Any(r =>
                       !ReferenceEquals(r, record) &&
                       string.Equals(Path.GetFullPath(r.FilePath), Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase)))
            {
                targetName = $"{requested} ({counter++}){extension}";
                targetPath = Path.Combine(Path.GetDirectoryName(fullPath)!, targetName);
            }

            try
            {
                File.Move(fullPath, targetPath);
            }
            catch (Exception ex)
            {
                return new GalleryDeleteResult(false, true, $"The file could not be renamed: {ex.Message}");
            }

            if (record is not null)
            {
                record.FilePath = targetPath;
                record.DisplayName = isProtected
                    ? requested + Path.GetExtension(displayName)
                    : targetName;
                SaveIndex();
            }
            WriteDeletionLog(targetPath, record?.HostName, "Renamed", $"from {Path.GetFileName(fullPath)}");
            return new GalleryDeleteResult(true, true, null, targetPath);
        }
    }

    /// <summary>
    /// Encrypts every existing plaintext gallery file for one Host. The index switches to the
    /// protected path atomically per file; failures leave the original file and record intact.
    /// </summary>
    public ProtectExistingFilesResult UnlockAllFiles(string pin)
    {
        EnsureAccountScope();
        if (_fileProtection is null)
            return new ProtectExistingFilesResult(0, 0, 0, "File encryption is not available.");
        var unlocked = _fileProtection.UnlockGlobal(pin);
        if (!unlocked.Success)
            return new ProtectExistingFilesResult(0, 0, 0, unlocked.Error ?? "Could not unlock files.");
        return DecryptAllFiles();
    }

    public ProtectExistingFilesResult ProtectAllExistingFiles()
    {
        EnsureAccountScope();
        if (_fileProtection is null)
            return new ProtectExistingFilesResult(0, 0, 0, "File encryption is not available.");
        if (!_fileProtection.IsGlobalEnabled)
            return new ProtectExistingFilesResult(0, 0, 0, "Enable File Encryption before protecting existing files.");

        List<GalleryRecord> targets;
        lock (_sync)
        {
            targets = _records
                .Where(r => string.Equals(r.AccountCode, _accountCode, StringComparison.OrdinalIgnoreCase)
                            && !_fileProtection.IsProtectedPath(r.FilePath)
                            && File.Exists(r.FilePath))
                .ToList();
        }

        var protectedCount = 0;
        var failed = 0;
        foreach (var record in targets)
        {
            try
            {
                var protectedPath = _fileProtection.ProtectFileGlobal(record.FilePath);
                lock (_sync)
                {
                    record.DisplayName = DisplayNameOf(protectedPath, record);
                    record.FilePath = protectedPath;
                }
                protectedCount++;
            }
            catch
            {
                failed++;
            }
        }

        if (protectedCount > 0)
        {
            lock (_sync)
                SaveIndex();
        }
        return new ProtectExistingFilesResult(
            protectedCount,
            0,
            failed,
            failed == 0
                ? $"{protectedCount} file(s) encrypted."
                : $"{protectedCount} file(s) encrypted; {failed} could not be encrypted.");
    }

    public ProtectExistingFilesResult DecryptAllFiles()
    {
        EnsureAccountScope();
        if (_fileProtection is null)
            return new ProtectExistingFilesResult(0, 0, 0, "File encryption is not available.");
        if (!_fileProtection.IsGlobalUnlocked)
            return new ProtectExistingFilesResult(0, 0, 0, "Enter the four-digit PIN before unlocking files.");

        List<GalleryRecord> targets;
        lock (_sync)
        {
            targets = _records
                .Where(r => string.Equals(r.AccountCode, _accountCode, StringComparison.OrdinalIgnoreCase)
                            && _fileProtection.IsProtectedPath(r.FilePath)
                            && File.Exists(r.FilePath))
                .ToList();
        }

        var opened = 0;
        var failed = 0;
        foreach (var record in targets)
        {
            try
            {
                var plaintext = _fileProtection.ReadAllBytes(record.HostId, record.HostName, record.FilePath);
                var original = record.FilePath[..^LocalFileProtection.ProtectedExtension.Length];
                File.WriteAllBytes(original, plaintext);
                File.Delete(record.FilePath);
                lock (_sync)
                    record.FilePath = original;
                opened++;
            }
            catch
            {
                failed++;
            }
        }

        if (opened > 0)
        {
            lock (_sync)
                SaveIndex();
        }
        return new ProtectExistingFilesResult(
            opened,
            0,
            failed,
            failed == 0
                ? $"{opened} encrypted file(s) unlocked for external folder access."
                : $"{opened} file(s) unlocked; {failed} failed.");
    }

    public ProtectExistingFilesResult ProtectExistingFiles(Guid hostId, string hostName)
    {
        EnsureAccountScope();
        if (_fileProtection is null)
            return new ProtectExistingFilesResult(0, 0, 0, "File protection is not available.");

        var status = _fileProtection.GetStatus(hostId, hostName);
        if (!status.Configured)
            return new ProtectExistingFilesResult(0, 0, 0, "Set a PIN for this Host before protecting existing files.");
        if (!status.Unlocked)
            return new ProtectExistingFilesResult(0, 0, 0, "Unlock file protection for this Host before protecting existing files.");

        List<GalleryRecord> targets;
        lock (_sync)
        {
            targets = _records.Where(r =>
                    string.Equals(r.AccountCode, _accountCode, StringComparison.OrdinalIgnoreCase)
                    && ((hostId != Guid.Empty && r.HostId == hostId)
                        || (r.HostId == Guid.Empty
                            && string.Equals(r.HostName, hostName, StringComparison.OrdinalIgnoreCase)))
                    && File.Exists(r.FilePath))
                .ToList();
        }

        var protectedCount = 0;
        var already = 0;
        var failed = 0;
        foreach (var record in targets)
        {
            if (_fileProtection.IsProtectedPath(record.FilePath))
            {
                already++;
                continue;
            }

            var originalName = DisplayNameOf(record.FilePath, record);
            try
            {
                // Do not hold the gallery lock while a large file is encrypted; CameraWindow
                // may be saving a capture on a background worker at the same time.
                var protectedPath = _fileProtection.ProtectFile(hostId, hostName, record.FilePath);
                lock (_sync)
                {
                    record.FilePath = protectedPath;
                    record.DisplayName = originalName;
                    // Legacy rows matched by display name inherit the identity-qualified Host
                    // now, so the vault's associated data matches every future read.
                    if (hostId != Guid.Empty)
                        record.HostId = hostId;
                    record.HostName = hostName;
                }
                protectedCount++;
            }
            catch
            {
                failed++;
            }
        }

        if (protectedCount > 0)
        {
            lock (_sync)
                SaveIndex();
        }
        var message = protectedCount == 0 && failed == 0
            ? $"{already} file(s) are already protected."
            : $"{protectedCount} file(s) protected, {already} already protected, {failed} failed.";
        return new ProtectExistingFilesResult(protectedCount, already, failed, message);
    }

    /// <summary>
    /// Returns a path the Windows shell can open. Plain files are returned directly; protected
    /// files are decrypted to the short-lived viewer temp folder and the access is audited.
    /// </summary>
    public string PrepareForOpen(GalleryItem item)
    {
        if (!File.Exists(item.FilePath))
            throw new FileNotFoundException("The gallery file no longer exists.", item.FilePath);
        if (_fileProtection?.IsProtectedPath(item.FilePath) != true)
            return item.FilePath;
        return _fileProtection.DecryptToOpenTemp(item.HostId, item.HostName, item.FilePath);
    }

    private string ProtectIfConfigured(Guid hostId, string hostName, string path)
    {
        if (_fileProtection is null)
            return path;
        if (_fileProtection.IsGlobalEnabled)
            return _fileProtection.ProtectFileGlobal(path);
        return _fileProtection.GetStatus(hostId, hostName).Configured
            ? _fileProtection.ProtectFile(hostId, hostName, path)
            : path;
    }

    private string DisplayNameOf(string path, GalleryRecord? record)
    {
        if (!string.IsNullOrWhiteSpace(record?.DisplayName))
            return record!.DisplayName;
        return _fileProtection?.DisplayNameForPath(path) ?? Path.GetFileName(path);
    }

    private string DisplayNameOf(string path) => DisplayNameOf(path, null);

    /// <summary>
    /// Moves captures from the pre-1.1.9.4 layout (<c>Pictures\LEO Access\&lt;account&gt;\&lt;host&gt;</c>)
    /// into the identity-qualified <c>Leo Access Files</c> tree. The move is best-effort: a locked
    /// file stays in place and remains visible through the old index row.
    /// </summary>
    private void MigrateLegacyPicturesGallery()
    {
        if (string.IsNullOrWhiteSpace(_accountCode))
            return;

        Directory.CreateDirectory(Root);
        var marker = Path.Combine(Root, ".legacy-pictures-migrated");
        if (File.Exists(marker))
            return;

        string pictures;
        try
        {
            pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        }
        catch
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(pictures))
            return;

        var oldRoot = Path.Combine(pictures, "LEO Access", _accountCode);
        if (!Directory.Exists(oldRoot))
        {
            try { File.WriteAllText(marker, DateTimeOffset.UtcNow.ToString("O")); } catch { }
            return;
        }

        foreach (var hostDirectory in Directory.EnumerateDirectories(oldRoot))
        {
            var hostName = Path.GetFileName(hostDirectory);
            if (string.IsNullOrWhiteSpace(hostName))
                continue;
            var targetGallery = FolderForHost(Guid.Empty, hostName);
            Directory.CreateDirectory(targetGallery);

            foreach (var source in Directory.EnumerateFiles(hostDirectory, "*", SearchOption.AllDirectories))
            {
                if (!IsGalleryFile(source))
                    continue;
                var target = UniqueMigrationTarget(targetGallery, Path.GetFileName(source));
                var sourceFull = Path.GetFullPath(source);
                try
                {
                    File.Move(source, target);
                }
                catch
                {
                    continue;
                }

                var record = _records.FirstOrDefault(r =>
                    string.Equals(Path.GetFullPath(r.FilePath), sourceFull, StringComparison.OrdinalIgnoreCase));
                if (record is not null)
                {
                    record.FilePath = target;
                    record.AccountCode = _accountCode;
                    continue;
                }

                var info = new FileInfo(target);
                _records.Add(new GalleryRecord
                {
                    FilePath = target,
                    HostName = hostName,
                    AccountCode = _accountCode,
                    MediaType = IsVideoFile(target) ? "Video" : "Photo",
                    CapturedAt = info.CreationTime
                });
            }
        }

        SaveIndex();
        try { File.WriteAllText(marker, DateTimeOffset.UtcNow.ToString("O")); } catch { }
    }

    private static string UniqueMigrationTarget(string folder, string fileName)
    {
        var target = Path.Combine(folder, fileName);
        if (!File.Exists(target))
            return target;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        var counter = 2;
        do
        {
            target = Path.Combine(folder, $"{stem} ({counter++}){extension}");
        }
        while (File.Exists(target));
        return target;
    }

    private static bool IsVideoFile(string path) =>
        path.EndsWith(".avi", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);

    private static bool IsGalleryFile(string path)
    {
        var plain = path.EndsWith(LocalFileProtection.ProtectedExtension, StringComparison.OrdinalIgnoreCase)
            ? path[..^LocalFileProtection.ProtectedExtension.Length]
            : path;
        return plain.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
            || plain.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
            || IsVideoFile(plain);
    }

    private void AddRecord(GalleryRecord record)
    {
        lock (_sync)
        {
            _records.RemoveAll(r => string.Equals(r.FilePath, record.FilePath, StringComparison.OrdinalIgnoreCase));
            _records.Add(record);
            SaveIndex();
        }
    }

    private void LoadIndex()
    {
        try
        {
            if (File.Exists(_indexPath))
                _records = JsonSerializer.Deserialize<List<GalleryRecord>>(File.ReadAllText(_indexPath)) ?? new();
        }
        catch
        {
            _records = new();
        }

        // Rebuild/merge from disk so files copied or recovered after a reinstall remain visible.
        if (!Directory.Exists(_root))
            return;
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            var plainName = _fileProtection?.DisplayNameForPath(file) ?? file;
            if (!IsGalleryFile(plainName) || file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;

            var relative = Path.GetRelativePath(_root, file);
            var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var inferredAccount = string.Empty;
            var inferredHost = segments.Length >= 2 ? segments[^2] : "Unknown Host";
            if (segments.Length >= 3 && IsAccountCodeSegment(segments[0]))
                inferredAccount = NormalizeAccountCode(segments[0]);

            // New layout: <account>/Hosts/<Name>_<id8>/Gallery/<file>.
            // Strip the ID suffix for display; the index keeps the canonical HostId once
            // the Host has been refreshed by the Controller.
            var gallerySegment = Array.FindLastIndex(segments, x =>
                string.Equals(x, "Gallery", StringComparison.OrdinalIgnoreCase));
            if (gallerySegment > 0)
            {
                inferredHost = segments[gallerySegment - 1];
                var suffix = inferredHost.LastIndexOf('_');
                if (suffix > 0 && inferredHost.Length - suffix - 1 == 8
                    && inferredHost[(suffix + 1)..].All(char.IsAsciiHexDigit))
                    inferredHost = inferredHost[..suffix];
            }

            var existing = _records.FirstOrDefault(r =>
                string.Equals(Path.GetFullPath(r.FilePath), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                // Older builds wrote a shared index without an account. Files already arranged
                // under an account folder are adopted into that account; flat files stay legacy.
                if (string.IsNullOrWhiteSpace(existing.AccountCode) && inferredAccount.Length > 0)
                    existing.AccountCode = inferredAccount;
                continue;
            }

            var info = new FileInfo(file);
            _records.Add(new GalleryRecord
            {
                FilePath = file,
                DisplayName = _fileProtection?.DisplayNameForPath(file) ?? Path.GetFileName(file),
                HostName = inferredHost,
                AccountCode = inferredAccount,
                MediaType = IsVideoFile(plainName) ? "Video" : "Photo",
                CapturedAt = info.CreationTime
            });
        }
    }

    private bool MatchesAccountScope(GalleryRecord record)
    {
        if (string.Equals(record.AccountCode, _accountCode, StringComparison.OrdinalIgnoreCase))
            return true;

        // Unscoped rows predate account partitioning. Only an Administrator may still see them,
        // so an ordinary account can never inherit another account's historical captures.
        return _isAdministrator && string.IsNullOrWhiteSpace(record.AccountCode);
    }

    private void EnsureAccountScope()
    {
        if (string.IsNullOrWhiteSpace(_accountCode))
            throw new InvalidOperationException("Sign in before saving to the local camera gallery.");
    }

    private static string NormalizeAccountCode(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim().ToUpperInvariant();

    private static bool IsAccountCodeSegment(string value)
    {
        if (value.Length != 7)
            return false;
        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c))
                return false;
        }
        return true;
    }

    private void SaveIndex()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_indexPath)!);
            File.WriteAllText(_indexPath, JsonSerializer.Serialize(_records, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Gallery metadata is best-effort; files remain on disk.
        }
    }

    private GalleryItem ToItem(GalleryRecord record)
    {
        BitmapSource? thumb = null;
        var isProtected = _fileProtection?.IsProtectedPath(record.FilePath) == true;
        try
        {
            if (record.MediaType == "Photo" && File.Exists(record.FilePath))
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                if (isProtected)
                {
                    var bytes = _fileProtection!.ReadAllBytes(
                        record.HostId, record.HostName, record.FilePath, auditAccess: false);
                    image.StreamSource = new MemoryStream(bytes, writable: false);
                }
                else
                {
                    image.UriSource = new Uri(record.FilePath);
                }
                image.DecodePixelWidth = 160;
                image.EndInit();
                image.Freeze();
                thumb = image;
            }
        }
        catch
        {
            // Thumbnail failure must not hide the item (for example while a vault is locked).
        }

        return new GalleryItem
        {
            FilePath = record.FilePath,
            DisplayName = DisplayNameOf(record.FilePath, record),
            IsProtected = isProtected,
            MediaType = record.MediaType,
            HostName = record.HostName,
            HostId = record.HostId,
            AccountCode = record.AccountCode,
            CapturedAt = record.CapturedAt,
            DurationSeconds = record.DurationSeconds,
            HasAudio = record.HasAudio,
            Thumbnail = thumb
        };
    }

    private static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(value.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(clean) ? "Host" : clean;
    }

    private sealed class GalleryRecord
    {
        public string FilePath { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string HostName { get; set; } = string.Empty;
        public Guid HostId { get; set; }
        public string AccountCode { get; set; } = string.Empty;
        public string MediaType { get; set; } = "Photo";
        public DateTimeOffset CapturedAt { get; set; }
        public double? DurationSeconds { get; set; }
        public bool HasAudio { get; set; }
    }
}
