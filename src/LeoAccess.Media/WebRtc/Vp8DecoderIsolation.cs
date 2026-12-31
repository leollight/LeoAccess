using System.Diagnostics;
using System.IO;
using LeoAccess.Media.Diagnostics;
using SIPSorceryMedia.Abstractions;
using Vpx.Net;

namespace LeoAccess.Media.WebRtc;

/// <summary>
/// Vpx.Net's managed/unsafe VP8 decoder can raise an AccessViolationException on some
/// malformed or resolution-changing frames. That exception is fatal and cannot be caught
/// portably in-process, so the Controller runs the decoder in a tiny child process and
/// restarts it if it dies. The main application therefore never exits because of video.
/// </summary>
internal sealed class Vp8DecoderCore : IDisposable
{
    private readonly object _sync = new();
    private VP8Codec _codec = new();
    private int _disposed;
    private bool _hasReference;
    private int _lastWidth;
    private int _lastHeight;
    private int _resetCount;

    internal int ResetCount => Volatile.Read(ref _resetCount);

    public IReadOnlyList<DecodedVideoFrame> Decode(
        byte[] encodedVp8Frame,
        VideoPixelFormatsEnum outputFormat,
        bool reset)
    {
        ArgumentNullException.ThrowIfNull(encodedVp8Frame);
        if (encodedVp8Frame.Length == 0)
            return Array.Empty<DecodedVideoFrame>();

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var decoded = new List<DecodedVideoFrame>();
            IEnumerable<VideoSample> samples;
            lock (Vp8VideoEncoderAdapter.CodecStaticSync)
            {
                // A VP8 keyframe is self-contained. Recreating the codec on every
                // periodic keyframe threw away all reference buffers and caused a
                // decode spike every ~2 seconds. Reset only when the stream starts,
                // the resolution changes, or the previous decode failed.
                var dimensionsKnown = Vp8FrameInspector.TryReadKeyFrameDimensions(
                    encodedVp8Frame, out var keyWidth, out var keyHeight);
                var shouldReset = reset
                    && (MediaFeatureFlags.Vp8ResetOnEveryKeyFrame
                        || !_hasReference
                        || !dimensionsKnown
                        || keyWidth != _lastWidth
                        || keyHeight != _lastHeight);

                if (shouldReset)
                {
                    _codec.Dispose();
                    _codec = new VP8Codec();
                    _hasReference = false;
                    Interlocked.Increment(ref _resetCount);
                }

                try
                {
                    samples = _codec
                        .DecodeVideo(encodedVp8Frame, outputFormat, VideoCodecsEnum.VP8)
                        .ToList();
                }
                catch
                {
                    _hasReference = false;
                    throw;
                }
            }

            foreach (var sample in samples)
            {
                if (sample.Sample is { Length: > 0 } && sample.Width > 0 && sample.Height > 0)
                {
                    var width = checked((int)sample.Width);
                    var height = checked((int)sample.Height);
                    var reportedFormat = sample.Sample.Length == width * height * 3
                        ? VideoPixelFormatsEnum.Bgr
                        : sample.PixelFormat;

                    _lastWidth = width;
                    _lastHeight = height;
                    _hasReference = true;
                    decoded.Add(new DecodedVideoFrame(
                        width,
                        height,
                        sample.Sample,
                        reportedFormat));
                }
            }

            return decoded;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        lock (_sync)
        {
            lock (Vp8VideoEncoderAdapter.CodecStaticSync)
            {
                _codec.Dispose();
            }
        }
    }
}

/// <summary>Child-process entry point: <c>LeoAccess.Controller.exe --vp8-decoder-host</c>.</summary>
public static class Vp8DecoderHost
{
    public static int Run()
    {
        try
        {
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            using var reader = new BinaryReader(input, System.Text.Encoding.UTF8, leaveOpen: true);
            using var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
            using var decoder = new Vp8DecoderCore();

            while (true)
            {
                int length;
                try
                {
                    length = reader.ReadInt32();
                }
                catch (EndOfStreamException)
                {
                    break;
                }

                if (length <= 0 || length > 64 * 1024 * 1024)
                    break;

                var reset = reader.ReadBoolean();
                var payload = reader.ReadBytes(length);
                if (payload.Length != length)
                    break;

                IReadOnlyList<DecodedVideoFrame> frames;
                try
                {
                    frames = decoder.Decode(payload, VideoPixelFormatsEnum.Bgr, reset);
                }
                catch
                {
                    frames = Array.Empty<DecodedVideoFrame>();
                }

                writer.Write(true);
                writer.Write(frames.Count);
                foreach (var frame in frames)
                {
                    writer.Write(frame.Width);
                    writer.Write(frame.Height);
                    writer.Write(frame.PixelData.Length);
                    writer.Write(frame.PixelData);
                }
                writer.Flush();
            }
            return 0;
        }
        catch
        {
            return 1;
        }
    }
}

internal sealed class IsolatedVp8VideoDecoder : IDisposable
{
    private readonly object _sync = new();
    private Process? _process;
    private BinaryReader? _reader;
    private BinaryWriter? _writer;
    private int _disposed;

    public IReadOnlyList<DecodedVideoFrame> Decode(
        byte[] encodedVp8Frame,
        VideoPixelFormatsEnum outputFormat,
        bool reset)
    {
        ArgumentNullException.ThrowIfNull(encodedVp8Frame);
        if (encodedVp8Frame.Length == 0)
            return Array.Empty<DecodedVideoFrame>();

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return Array.Empty<DecodedVideoFrame>();
            if (!EnsureStartedUnlocked())
                return Array.Empty<DecodedVideoFrame>();

            var decodeStarted = Stopwatch.GetTimestamp();
            try
            {
                _writer!.Write(encodedVp8Frame.Length);
                _writer.Write(reset);
                _writer.Write(encodedVp8Frame);
                _writer.Flush();

                // A hung child must not freeze the Controller's video loop forever.
                var reader = _reader!;
                var responseTask = Task.Run(() => ReadResponseUnlocked(reader, outputFormat));
                if (!responseTask.Wait(TimeSpan.FromSeconds(5)))
                {
                    _ = responseTask.ContinueWith(
                        static task => _ = task.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted,
                        TaskScheduler.Default);
                    StopUnlocked();
                    throw new TimeoutException("VP8 decoder child did not respond within 5 seconds.");
                }

                var decodedFrames = responseTask.GetAwaiter().GetResult();
                if (reset)
                    MediaMetrics.DecoderResets.Add(1);
                if (MediaMetrics.DecoderMilliseconds.Enabled)
                {
                    MediaMetrics.DecoderMilliseconds.Record(
                        Stopwatch.GetElapsedTime(decodeStarted).TotalMilliseconds);
                }
                return decodedFrames;
            }
            catch (AggregateException ex) when (ex.InnerException is not null)
            {
                StopUnlocked();
                throw new InvalidOperationException(
                    "VP8 decoder child stopped; restarting from the next keyframe.",
                    ex.InnerException);
            }
            catch (TimeoutException ex)
            {
                throw new InvalidOperationException(
                    "VP8 decoder child timed out; restarting from the next keyframe.",
                    ex);
            }
            catch
            {
                // The child crashed on this frame. Kill it and report failure so the media
                // loop gates inter frames until the next keyframe starts a fresh decoder.
                StopUnlocked();
                throw new InvalidOperationException(
                    "VP8 decoder child stopped; restarting from the next keyframe.");
            }
        }
    }

    private static IReadOnlyList<DecodedVideoFrame> ReadResponseUnlocked(
        BinaryReader reader,
        VideoPixelFormatsEnum outputFormat)
    {
        if (!reader.ReadBoolean())
            throw new EndOfStreamException();

        var count = reader.ReadInt32();
        if (count is < 0 or > 8)
            throw new InvalidDataException("Invalid decoder frame count.");

        var frames = new List<DecodedVideoFrame>(count);
        for (var i = 0; i < count; i++)
        {
            var width = reader.ReadInt32();
            var height = reader.ReadInt32();
            var length = reader.ReadInt32();
            if (width <= 0 || height <= 0 || length <= 0 || length > 64 * 1024 * 1024)
                throw new InvalidDataException("Invalid decoded frame dimensions.");
            var pixels = reader.ReadBytes(length);
            if (pixels.Length != length)
                throw new EndOfStreamException();
            frames.Add(new DecodedVideoFrame(width, height, pixels, outputFormat));
        }
        return frames;
    }

    private bool EnsureStartedUnlocked()
    {
        if (_process is { HasExited: false } && _writer is not null && _reader is not null)
            return true;

        StopUnlocked();
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
            return false;

        try
        {
            var startInfo = new ProcessStartInfo(exe, "--vp8-decoder-host")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = false
            };
            var process = Process.Start(startInfo);
            if (process is null)
                return false;

            _process = process;
            _reader = new BinaryReader(process.StandardOutput.BaseStream, System.Text.Encoding.UTF8, leaveOpen: true);
            _writer = new BinaryWriter(process.StandardInput.BaseStream, System.Text.Encoding.UTF8, leaveOpen: true);
            return true;
        }
        catch
        {
            StopUnlocked();
            return false;
        }
    }

    private void StopUnlocked()
    {
        try { _writer?.Dispose(); } catch { }
        try { _reader?.Dispose(); } catch { }
        _writer = null;
        _reader = null;
        if (_process is { } process)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { }
            try { process.Dispose(); } catch { }
        }
        _process = null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        lock (_sync)
            StopUnlocked();
    }
}
