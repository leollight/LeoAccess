using System.IO;
using Windows.Media.Editing;
using Windows.Storage;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Records a continuous local camera clip from the Controller's live camera frames. Each still is
/// timed with the real wall-clock capture timestamp, so the rendered MP4 duration matches the time
/// the user actually recorded (a fixed per-frame duration made 25s recordings collapse to 3s when
/// the camera delivered fewer frames). An optional WAV of the decoded Host microphone is muxed as
/// the background audio track. Rendering is fully awaited before the gallery item is published.
/// </summary>
public sealed class LocalVideoRecorder
{
    private sealed record CapturedFrame(string Path, DateTimeOffset Timestamp);

    private readonly string _hostName;
    private readonly Guid _hostId;
    private readonly string _tempDir;
    private readonly List<CapturedFrame> _frames = new();
    private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;
    private bool _finished;

    public LocalVideoRecorder(string hostName, Guid hostId = default)
    {
        _hostName = hostName;
        _hostId = hostId;
        _tempDir = Path.Combine(Path.GetTempPath(), "leoaccess-camera-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public int FrameCount => _frames.Count;
    public DateTimeOffset StartedAt => _startedAt;

    /// <summary>
    /// Returns the display duration of each captured still: from its capture timestamp to the next
    /// frame (or the stop time for the final frame). Summing these durations always equals the real
    /// recording wall-clock time, independent of camera frame rate.
    /// </summary>
    public static IReadOnlyList<TimeSpan> ComputeFrameDurations(
        IReadOnlyList<DateTimeOffset> captureTimestamps,
        DateTimeOffset endedAt)
    {
        var durations = new TimeSpan[captureTimestamps.Count];
        for (var i = 0; i < captureTimestamps.Count; i++)
        {
            var next = i + 1 < captureTimestamps.Count ? captureTimestamps[i + 1] : endedAt;
            var duration = next - captureTimestamps[i];
            durations[i] = duration < TimeSpan.FromMilliseconds(33)
                ? TimeSpan.FromMilliseconds(33)
                : duration;
        }
        return durations;
    }

    public void AddFrame(byte[] jpeg, DateTimeOffset? capturedAt = null)
    {
        if (_finished || jpeg.Length == 0)
            return;

        var timestamp = capturedAt ?? DateTimeOffset.Now;
        if (timestamp < _startedAt)
            timestamp = _startedAt;

        var path = Path.Combine(_tempDir, $"frame_{_frames.Count:D6}.jpg");
        File.WriteAllBytes(path, jpeg);
        _frames.Add(new CapturedFrame(path, timestamp));
    }

    public async Task<GalleryItem?> StopAndRenderAsync(
        LocalGalleryService gallery,
        string? audioWavPath = null,
        CancellationToken ct = default)
    {
        if (_finished)
            return null;
        _finished = true;

        try
        {
            if (_frames.Count == 0)
                return null;

            var endedAt = DateTimeOffset.Now;
            var composition = new MediaComposition();
            var durations = ComputeFrameDurations(
                _frames.Select(f => f.Timestamp).ToList(),
                endedAt);

            // Each still is visible from its own capture time until the next frame. The last frame
            // covers the remainder up to the moment Stop was pressed. Sum == real recording time.
            for (var i = 0; i < _frames.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var frame = _frames[i];
                var duration = durations[i];

                var file = await StorageFile.GetFileFromPathAsync(frame.Path);
                var clip = await MediaClip.CreateFromImageFileAsync(file, duration);
                composition.Clips.Add(clip);
            }

            var hasAudio = false;
            if (!string.IsNullOrWhiteSpace(audioWavPath) && File.Exists(audioWavPath))
            {
                try
                {
                    var audioFile = await StorageFile.GetFileFromPathAsync(audioWavPath);
                    var audioTrack = await BackgroundAudioTrack.CreateFromFileAsync(audioFile);
                    composition.BackgroundAudioTracks.Add(audioTrack);
                    hasAudio = true;
                }
                catch
                {
                    // Video is still valuable if the audio track cannot be muxed.
                }
            }

            var outputPath = gallery.CreateVideoPath(_hostId, _hostName);
            var outputFolder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(outputPath)!);
            var outputFile = await outputFolder.CreateFileAsync(
                Path.GetFileName(outputPath),
                CreationCollisionOption.ReplaceExisting);
            await composition.RenderToFileAsync(outputFile);

            var durationSeconds = (endedAt - _startedAt).TotalSeconds;
            if (durationSeconds <= 0)
                durationSeconds = 1.0 / 30.0;

            return gallery.AddVideo(_hostId, _hostName, outputPath, _startedAt, durationSeconds, hasAudio);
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

            try
            {
                if (!string.IsNullOrWhiteSpace(audioWavPath) && File.Exists(audioWavPath))
                    File.Delete(audioWavPath);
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
