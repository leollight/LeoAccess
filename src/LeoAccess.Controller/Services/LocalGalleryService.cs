using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace LeoAccess.Controller.Services;

public sealed class GalleryItem
{
    public string FilePath { get; init; } = string.Empty;
    public string FileName => Path.GetFileName(FilePath);
    public string MediaType { get; init; } = "Photo";
    public string HostName { get; init; } = string.Empty;
    public Guid HostId { get; init; }
    public string AccountCode { get; init; } = string.Empty;
    public DateTimeOffset CapturedAt { get; init; }
    public double? DurationSeconds { get; init; }
    public bool HasAudio { get; init; }
    public BitmapSource? Thumbnail { get; init; }
    public string DisplayDate => CapturedAt.ToString("dd/MM/yyyy");
    public string DisplayTime => CapturedAt.ToString("HH:mm:ss");
    public string DurationDisplay => DurationSeconds is double s
        ? TimeSpan.FromSeconds(s).ToString(@"hh\:mm\:ss")
        : "—";
    public string AudioDisplay => MediaType == "Video" ? (HasAudio ? "Audio" : "No audio") : "—";
}

public sealed record GalleryDeleteResult(bool Success, bool FileExisted, string? Error);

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

    public LocalGalleryService(string? accountCode = null, bool isAdministrator = false)
    {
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
    }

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
        var path = Path.Combine(folder, $"{now:yyyyMMdd_HHmmss}_{Sanitize(hostName)}_photo.jpg");
        File.WriteAllBytes(path, jpegBytes);
        var record = new GalleryRecord
        {
            FilePath = path,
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
        var record = new GalleryRecord
        {
            FilePath = path,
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

    public IReadOnlyList<GalleryItem> List(Guid? hostId, string? hostName = null, string? search = null)
    {
        if (string.IsNullOrWhiteSpace(_accountCode))
            return Array.Empty<GalleryItem>();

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
            return query.OrderByDescending(r => r.CapturedAt).Select(ToItem).ToList();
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

            var extension = Path.GetExtension(fullPath);
            var requested = Path.GetFileNameWithoutExtension(requestedName.Trim());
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
                SaveIndex();
            }
            WriteDeletionLog(targetPath, record?.HostName, "Renamed", $"from {Path.GetFileName(fullPath)}");
            return new GalleryDeleteResult(true, true, null);
        }
    }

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

    private static bool IsGalleryFile(string path) =>
        path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
        || IsVideoFile(path);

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
            if (!file.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".avi", StringComparison.OrdinalIgnoreCase)
                && !file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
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
                HostName = inferredHost,
                AccountCode = inferredAccount,
                MediaType = file.EndsWith(".avi", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? "Video" : "Photo",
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

    private static GalleryItem ToItem(GalleryRecord record)
    {
        BitmapSource? thumb = null;
        try
        {
            if (record.MediaType == "Photo" && File.Exists(record.FilePath))
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(record.FilePath);
                image.DecodePixelWidth = 160;
                image.EndInit();
                image.Freeze();
                thumb = image;
            }
        }
        catch
        {
            // Thumbnail failure must not hide the item.
        }

        return new GalleryItem
        {
            FilePath = record.FilePath,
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
        public string HostName { get; set; } = string.Empty;
        public Guid HostId { get; set; }
        public string AccountCode { get; set; } = string.Empty;
        public string MediaType { get; set; } = "Photo";
        public DateTimeOffset CapturedAt { get; set; }
        public double? DurationSeconds { get; set; }
        public bool HasAudio { get; set; }
    }
}
