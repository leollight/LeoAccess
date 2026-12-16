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
/// Persistent local media store. Files live under the user's Pictures folder (never under the
/// install or temp directories); metadata is kept under LocalAppData so it survives updates.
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
            _root = Path.Combine(normalizedRoot, "Pictures");
            _indexPath = Path.Combine(normalizedRoot, "Gallery", "index.json");
        }
        else
        {
            _root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                "LEO Access");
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
        return true;
    }

    public string AccountCode => _accountCode;

    /// <summary>The signed-in account's gallery root; unscoped when no account is selected.</summary>
    public string Root => string.IsNullOrWhiteSpace(_accountCode)
        ? _root
        : Path.Combine(_root, _accountCode);

    public string FolderForHost(string hostName)
    {
        EnsureAccountScope();
        var safe = Sanitize(hostName);
        return Path.Combine(Root, safe);
    }

    public string OpenFolder(string? hostName)
    {
        EnsureAccountScope();
        var folder = string.IsNullOrWhiteSpace(hostName) ? Root : FolderForHost(hostName);
        Directory.CreateDirectory(folder);
        return folder;
    }

    public GalleryItem SavePhoto(string hostName, byte[] jpegBytes)
    {
        EnsureAccountScope();
        var folder = FolderForHost(hostName);
        Directory.CreateDirectory(folder);
        var now = DateTimeOffset.Now;
        var path = Path.Combine(folder, $"{now:yyyyMMdd_HHmmss}_{Sanitize(hostName)}_photo.jpg");
        File.WriteAllBytes(path, jpegBytes);
        var record = new GalleryRecord
        {
            FilePath = path,
            HostName = hostName,
            AccountCode = _accountCode,
            MediaType = "Photo",
            CapturedAt = now
        };
        AddRecord(record);
        return ToItem(record);
    }

    public string CreateVideoPath(string hostName)
    {
        EnsureAccountScope();
        var folder = FolderForHost(hostName);
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, $"{DateTimeOffset.Now:yyyyMMdd_HHmmss}_{Sanitize(hostName)}_video.mp4");
    }

    public GalleryItem AddVideo(string hostName, string path, DateTimeOffset capturedAt, double durationSeconds, bool hasAudio = false)
    {
        EnsureAccountScope();
        var record = new GalleryRecord
        {
            FilePath = path,
            HostName = hostName,
            AccountCode = _accountCode,
            MediaType = "Video",
            CapturedAt = capturedAt,
            DurationSeconds = durationSeconds,
            HasAudio = hasAudio
        };
        AddRecord(record);
        return ToItem(record);
    }

    public IReadOnlyList<GalleryItem> List(string? hostName = null, string? search = null)
    {
        if (string.IsNullOrWhiteSpace(_accountCode))
            return Array.Empty<GalleryItem>();

        lock (_sync)
        {
            var query = _records.Where(MatchesAccountScope);
            if (!string.IsNullOrWhiteSpace(hostName))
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
            var inferredHost = segments.Length >= 2
                ? segments[^2]
                : "Unknown Host";
            if (segments.Length >= 3 && IsAccountCodeSegment(segments[0]))
            {
                inferredAccount = NormalizeAccountCode(segments[0]);
                inferredHost = segments[^2];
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
        public string AccountCode { get; set; } = string.Empty;
        public string MediaType { get; set; } = "Photo";
        public DateTimeOffset CapturedAt { get; set; }
        public double? DurationSeconds { get; set; }
        public bool HasAudio { get; set; }
    }
}
