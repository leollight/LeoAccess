using System.IO;
using Windows.Media.Editing;
using Windows.Storage;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Records a continuous local camera clip from the Controller's live camera frames. JPEG frames
/// are buffered as temporary stills; on Stop the Windows Media Composition pipeline (Media
/// Foundation under the hood) renders a normal H.264 MP4. There is no 10-second limit.
/// </summary>
public sealed class LocalVideoRecorder
{
    private readonly string _hostName;
    private readonly string _tempDir;
    private readonly List<string> _frames = new();
    private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;
    private readonly TimeSpan _frameDuration;
    private bool _finished;

    public LocalVideoRecorder(string hostName, TimeSpan? frameDuration = null)
    {
        _hostName = hostName;
        _frameDuration = frameDuration ?? TimeSpan.FromSeconds(1);
        _tempDir = Path.Combine(Path.GetTempPath(), "leoaccess-camera-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public int FrameCount => _frames.Count;
    public DateTimeOffset StartedAt => _startedAt;

    public void AddFrame(byte[] jpeg)
    {
        if (_finished || jpeg.Length == 0)
            return;
        var path = Path.Combine(_tempDir, $"frame_{_frames.Count:D6}.jpg");
        File.WriteAllBytes(path, jpeg);
        _frames.Add(path);
    }

    public async Task<GalleryItem?> StopAndRenderAsync(LocalGalleryService gallery, CancellationToken ct = default)
    {
        if (_finished)
            return null;
        _finished = true;
        try
        {
            if (_frames.Count == 0)
                return null;

            var composition = new MediaComposition();
            foreach (var framePath in _frames)
            {
                ct.ThrowIfCancellationRequested();
                var file = await StorageFile.GetFileFromPathAsync(framePath);
                var clip = await MediaClip.CreateFromImageFileAsync(file, _frameDuration);
                composition.Clips.Add(clip);
            }

            var outputPath = gallery.CreateVideoPath(_hostName);
            var outputFolder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(outputPath)!);
            var outputFile = await outputFolder.CreateFileAsync(
                Path.GetFileName(outputPath),
                CreationCollisionOption.ReplaceExisting);
            await composition.RenderToFileAsync(outputFile);

            var duration = (DateTimeOffset.Now - _startedAt).TotalSeconds;
            return gallery.AddVideo(_hostName, outputPath, _startedAt, duration);
        }
        finally
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // best effort
            }
        }
    }

    public void Abort()
    {
        _finished = true;
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // best effort
        }
    }

}
