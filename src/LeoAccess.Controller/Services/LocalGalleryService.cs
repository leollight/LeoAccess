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
    public DateTimeOffset CapturedAt { get; init; }
    public double? DurationSeconds { get; init; }
    public BitmapSource? Thumbnail { get; init; }
    public string DisplayDate => CapturedAt.ToString("dd/MM/yyyy");
    public string DisplayTime => CapturedAt.ToString("HH:mm:ss");
    public string DurationDisplay => DurationSeconds is double s
        ? TimeSpan.FromSeconds(s).ToString(@"hh\:mm\:ss")
        : "—";
}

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

    public LocalGalleryService()
    {
        _root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "LEO Access");
        _indexPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LeoAccess",
            "Gallery",
            "index.json");
        LoadIndex();
    }

    public string Root => _root;
    public string FolderForHost(string hostName)
    {
        var safe = Sanitize(hostName);
        return Path.Combine(_root, safe);
    }

    public string OpenFolder(string? hostName)
    {
        var folder = string.IsNullOrWhiteSpace(hostName) ? _root : FolderForHost(hostName);
        Directory.CreateDirectory(folder);
        return folder;
    }

    public GalleryItem SavePhoto(string hostName, byte[] jpegBytes)
    {
        var folder = FolderForHost(hostName);
        Directory.CreateDirectory(folder);
        var now = DateTimeOffset.Now;
        var path = Path.Combine(folder, $"{now:yyyyMMdd_HHmmss}_{Sanitize(hostName)}_photo.jpg");
        File.WriteAllBytes(path, jpegBytes);
        var record = new GalleryRecord
        {
            FilePath = path,
            HostName = hostName,
            MediaType = "Photo",
            CapturedAt = now
        };
        AddRecord(record);
        return ToItem(record);
    }

    public string CreateVideoPath(string hostName)
    {
        var folder = FolderForHost(hostName);
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, $"{DateTimeOffset.Now:yyyyMMdd_HHmmss}_{Sanitize(hostName)}_video.mp4");
    }

    public GalleryItem AddVideo(string hostName, string path, DateTimeOffset capturedAt, double durationSeconds)
    {
        var record = new GalleryRecord
        {
            FilePath = path,
            HostName = hostName,
            MediaType = "Video",
            CapturedAt = capturedAt,
            DurationSeconds = durationSeconds
        };
        AddRecord(record);
        return ToItem(record);
    }

    public IReadOnlyList<GalleryItem> List(string? hostName = null, string? search = null)
    {
        lock (_sync)
        {
            var query = _records.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(hostName))
                query = query.Where(r => string.Equals(r.HostName, hostName, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(search))
                query = query.Where(r => r.FilePath.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || r.HostName.Contains(search, StringComparison.OrdinalIgnoreCase));
            return query.OrderByDescending(r => r.CapturedAt).Select(ToItem).ToList();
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
            if (_records.Any(r => string.Equals(r.FilePath, file, StringComparison.OrdinalIgnoreCase)))
                continue;
            var info = new FileInfo(file);
            _records.Add(new GalleryRecord
            {
                FilePath = file,
                HostName = info.Directory?.Name ?? "Unknown Host",
                MediaType = file.EndsWith(".avi", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? "Video" : "Photo",
                CapturedAt = info.CreationTime
            });
        }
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
            CapturedAt = record.CapturedAt,
            DurationSeconds = record.DurationSeconds,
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
        public string MediaType { get; set; } = "Photo";
        public DateTimeOffset CapturedAt { get; set; }
        public double? DurationSeconds { get; set; }
    }
}

/// <summary>
/// Small dependency-free MJPEG AVI writer used for local camera recordings. The recording
/// continues until the user stops it; there is no 10-second limit.
/// </summary>
public sealed class MjpegAviWriter : IDisposable
{
    private readonly FileStream _stream;
    private readonly BinaryWriter _writer;
    private readonly List<(long Offset, int Size)> _index = new();
    private long _riffSizePos;
    private long _moviSizePos;
    private long _moviStart;
    private long _totalFramesPos;
    private long _streamLengthPos;
    private int _frames;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private bool _finished;

    public MjpegAviWriter(string path, byte[] firstJpeg, int fps = 2)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
        _writer = new BinaryWriter(_stream);
        _fps = Math.Clamp(fps, 1, 30);
        var frame = BitmapFrame.Create(new MemoryStream(firstJpeg), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        _width = Math.Max(2, frame.PixelWidth);
        _height = Math.Max(2, frame.PixelHeight);
        WriteHeaders();
        AddFrame(firstJpeg);
    }

    public void AddFrame(byte[] jpeg)
    {
        if (_finished || jpeg.Length == 0)
            return;
        var offset = _stream.Position - _moviStart;
        _writer.Write(System.Text.Encoding.ASCII.GetBytes("00dc"));
        _writer.Write(jpeg.Length);
        _writer.Write(jpeg);
        if ((jpeg.Length & 1) != 0)
            _writer.Write((byte)0);
        _index.Add((offset, jpeg.Length));
        _frames++;
    }

    private void WriteHeaders()
    {
        _writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        _riffSizePos = _stream.Position;
        _writer.Write(0);
        _writer.Write(System.Text.Encoding.ASCII.GetBytes("AVI "));

        _writer.Write(System.Text.Encoding.ASCII.GetBytes("LIST"));
        var hdrlSizePos = _stream.Position;
        _writer.Write(0);
        _writer.Write(System.Text.Encoding.ASCII.GetBytes("hdrl"));

        _writer.Write(System.Text.Encoding.ASCII.GetBytes("avih"));
        _writer.Write(56);
        _writer.Write(1_000_000 / _fps);
        _writer.Write(0);
        _writer.Write(0);
        _writer.Write(0x10);
        _totalFramesPos = _stream.Position;
        _writer.Write(0);
        _writer.Write(0);
        _writer.Write(1);
        _writer.Write(_width * _height * 3);
        _writer.Write(_width);
        _writer.Write(_height);
        for (var i = 0; i < 4; i++) _writer.Write(0);

        _writer.Write(System.Text.Encoding.ASCII.GetBytes("LIST"));
        var strlSizePos = _stream.Position;
        _writer.Write(0);
        _writer.Write(System.Text.Encoding.ASCII.GetBytes("strl"));

        _writer.Write(System.Text.Encoding.ASCII.GetBytes("strh"));
        _writer.Write(56);
        _writer.Write(System.Text.Encoding.ASCII.GetBytes("vids"));
        _writer.Write(System.Text.Encoding.ASCII.GetBytes("MJPG"));
        _writer.Write(0);
        _writer.Write((short)0);
        _writer.Write((short)0);
        _writer.Write(0);
        _writer.Write(1);
        _writer.Write(_fps);
        _writer.Write(0);
        _streamLengthPos = _stream.Position;
        _writer.Write(0);
        _writer.Write(_width * _height * 3);
        _writer.Write(0xFFFFFFFF);
        _writer.Write(0);
        _writer.Write((short)0);
        _writer.Write((short)0);
        _writer.Write((short)_width);
        _writer.Write((short)_height);

        _writer.Write(System.Text.Encoding.ASCII.GetBytes("strf"));
        _writer.Write(40);
        _writer.Write(40);
        _writer.Write(_width);
        _writer.Write(_height);
        _writer.Write((short)1);
        _writer.Write((short)24);
        _writer.Write(System.Text.Encoding.ASCII.GetBytes("MJPG"));
        _writer.Write(_width * _height * 3);
        _writer.Write(0);
        _writer.Write(0);
        _writer.Write(0);
        _writer.Write(0);
        PatchSize(strlSizePos, _stream.Position - strlSizePos - 4);
        PatchSize(hdrlSizePos, _stream.Position - hdrlSizePos - 4);

        _writer.Write(System.Text.Encoding.ASCII.GetBytes("LIST"));
        _moviSizePos = _stream.Position;
        _writer.Write(0);
        _writer.Write(System.Text.Encoding.ASCII.GetBytes("movi"));
        _moviStart = _stream.Position;
    }

    private void PatchSize(long position, long value)
    {
        var current = _stream.Position;
        _stream.Position = position;
        _writer.Write((int)value);
        _stream.Position = current;
    }

    public void Dispose()
    {
        if (_finished)
        {
            _writer.Dispose();
            return;
        }
        _finished = true;
        var moviSize = _stream.Position - _moviSizePos - 4;
        PatchSize(_moviSizePos, moviSize);
        _writer.Write(System.Text.Encoding.ASCII.GetBytes("idx1"));
        _writer.Write(_index.Count * 16);
        foreach (var (offset, size) in _index)
        {
            _writer.Write(System.Text.Encoding.ASCII.GetBytes("00dc"));
            _writer.Write(0x10);
            _writer.Write((int)offset);
            _writer.Write(size);
        }
        PatchSize(_riffSizePos, _stream.Position - _riffSizePos - 4);
        PatchSize(_totalFramesPos, _frames);
        PatchSize(_streamLengthPos, _frames);
        _writer.Flush();
        _stream.Dispose();
    }
}
