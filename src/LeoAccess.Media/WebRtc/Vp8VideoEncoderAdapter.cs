using SIPSorceryMedia.Abstractions;
using Vpx.Net;

namespace LeoAccess.Media.WebRtc;

public sealed record DecodedVideoFrame(
    int Width,
    int Height,
    byte[] PixelData,
    VideoPixelFormatsEnum PixelFormat);

/// <summary>
/// Minimal VP8 frame inspection. SIPSorcery's RTP framer strips the VP8 payload descriptor,
/// so byte 0 is the VP8 frame tag: bit 0 is 0 for a key frame and 1 for an inter frame.
/// </summary>
public static class Vp8FrameInspector
{
    public static bool IsKeyFrame(ReadOnlySpan<byte> encodedFrame) =>
        encodedFrame.Length > 0 && (encodedFrame[0] & 0x01) == 0;
}

/// <summary>
/// Thread-safe adapter around managed <see cref="VP8Codec"/> implementing <see cref="LeoAccess.Media.IVideoEncoder"/>.
/// </summary>
public sealed class Vp8VideoEncoderAdapter : LeoAccess.Media.IVideoEncoder
{
    // SIPSorcery.VP8 (Vpx.Net 10.0.11) reuses shared mutable encode/decode scratch buffers across instances.
    // Serialise VP8Codec native/managed codec calls across threads to prevent AccessViolationException in parallel pipelines.
    internal static readonly object CodecStaticSync = new();

    private readonly object _sync = new();
    private VP8Codec _codec = new();
    private readonly int _keyframeIntervalFrames;
    private int _codecWidth;
    private int _codecHeight;
    private byte[] _i420Scratch = Array.Empty<byte>();
    private int _currentQuantizerIndex = 36;
    private int _disposed;

    public Vp8VideoEncoderAdapter(int keyframeIntervalFrames = 60)
    {
        _keyframeIntervalFrames = keyframeIntervalFrames;
        lock (CodecStaticSync)
        {
            if (keyframeIntervalFrames > 0)
                _codec.KeyframeIntervalFrames = keyframeIntervalFrames;
        }
    }

    public static VideoFormat CanonicalVp8Format { get; } =
        new(VideoCodecsEnum.VP8, 96, VideoFormat.DEFAULT_CLOCK_RATE, string.Empty);

    public string CodecName => "VP8";

    public bool IsHardwareAccelerated => false;

    public IReadOnlyList<VideoFormat> SupportedFormats
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
                return Array.Empty<VideoFormat>();

            // Return canonical VP8 RTP format directly (VP8Codec.SupportedFormats reports H263 in upstream metadata).
            return [CanonicalVp8Format];
        }
    }

    public int CurrentQuantizerIndex => Volatile.Read(ref _currentQuantizerIndex);

    public bool IsAvailable() =>
        Volatile.Read(ref _disposed) == 0;

    public void ForceKeyFrame()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            lock (CodecStaticSync)
            {
                _codec.ForceKeyFrame();
            }
        }
    }

    public byte[] EncodeI420(int width, int height, byte[] i420Buffer, int targetBitrateKbps = 2500)
    {
        ArgumentNullException.ThrowIfNull(i420Buffer);
        var expected = VideoFrameConverter.GetI420BufferSize(width, height);
        if (i420Buffer.Length < expected)
            throw new ArgumentException($"I420 buffer length {i420Buffer.Length} is less than required {expected}.", nameof(i420Buffer));

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            lock (CodecStaticSync)
            {
                EnsureCodecSize(width, height);
                ApplyQualityTuning(targetBitrateKbps);
                return _codec.EncodeVideo(width, height, i420Buffer, VideoPixelFormatsEnum.I420, VideoCodecsEnum.VP8);
            }
        }
    }

    public ReadOnlyMemory<byte> EncodeFrame(VideoFrame frame, int targetBitrateKbps) =>
        EncodeFrame(frame, targetBitrateKbps, maxWidth: 0, maxHeight: 0);

    public byte[] EncodeFrame(VideoFrame frame, int targetBitrateKbps, int maxWidth, int maxHeight) =>
        EncodeFrame(frame, targetBitrateKbps, maxWidth, maxHeight, quantizerIndex: null);

    public byte[] EncodeFrame(VideoFrame frame, int targetBitrateKbps, int maxWidth, int maxHeight, int? quantizerIndex)
    {
        ArgumentNullException.ThrowIfNull(frame);

        var (targetW, targetH) = VideoFrameConverter.ComputeScaledDimensions(
            frame.Width,
            frame.Height,
            maxWidth,
            maxHeight,
            alignment: 16);
        var requiredBytes = VideoFrameConverter.GetI420BufferSize(targetW, targetH);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_i420Scratch.Length < requiredBytes)
                _i420Scratch = new byte[requiredBytes];

            VideoFrameConverter.ConvertBgraToI420(frame, targetW, targetH, _i420Scratch.AsSpan(0, requiredBytes));

            // VP8Codec.EncodeVideo reads exactly width*height*3/2 bytes for I420; pass exact-sized array if larger scratch exists.
            var encodeInput = _i420Scratch.Length == requiredBytes
                ? _i420Scratch
                : _i420Scratch.AsSpan(0, requiredBytes).ToArray();

            lock (CodecStaticSync)
            {
                EnsureCodecSize(targetW, targetH);
                ApplyQualityTuning(targetBitrateKbps, quantizerIndex);
                return _codec.EncodeVideo(targetW, targetH, encodeInput, VideoPixelFormatsEnum.I420, VideoCodecsEnum.VP8);
            }
        }
    }

    /// <summary>
    /// Vpx.Net caches Y/U/V plane arrays and only grows them. When adaptive quality lowers the
    /// encoding resolution the cached planes stay larger, so the frame encoder throws
    /// "srcY size mismatch" and Host video dies until the session is restarted. Recreate the codec
    /// whenever the target dimensions change; the new codec also starts with a keyframe.
    /// </summary>
    private void EnsureCodecSize(int width, int height)
    {
        if (_codecWidth == width && _codecHeight == height)
            return;

        _codec.Dispose();
        _codec = new VP8Codec();
        if (_keyframeIntervalFrames > 0)
            _codec.KeyframeIntervalFrames = _keyframeIntervalFrames;

        _codecWidth = width;
        _codecHeight = height;
    }

    private void ApplyQualityTuning(int targetBitrateKbps, int? quantizerOverride = null)
    {
        // Map target bitrate onto VP8 BaseQIndex (lower index = higher visual quality).
        var q = quantizerOverride is int explicitQ
            ? Math.Clamp(explicitQ, 4, 63)
            : AdaptiveQualityController.ComputeQuantizerIndex(targetBitrateKbps, 500, 15000);

        _codec.BaseQIndex = q;
        Volatile.Write(ref _currentQuantizerIndex, q);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        lock (_sync)
        {
            lock (CodecStaticSync)
            {
                _codec.Dispose();
            }
            _i420Scratch = Array.Empty<byte>();
        }
    }
}

/// <summary>
/// Thread-safe VP8 decoder wrapper. Vpx.Net.VP8Codec outputs packed 24-bit BGR ([B,G,R], stride = width * 3).
/// </summary>
public sealed class Vp8VideoDecoderAdapter : IDisposable
{
    private readonly object _sync = new();
    private readonly VP8Codec _codec = new();
    private int _disposed;

    public IReadOnlyList<DecodedVideoFrame> DecodeFrame(
        byte[] encodedVp8Frame,
        VideoPixelFormatsEnum outputFormat = VideoPixelFormatsEnum.Bgr)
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
                samples = _codec.DecodeVideo(encodedVp8Frame, outputFormat, VideoCodecsEnum.VP8).ToList();
            }
            foreach (var sample in samples)
            {
                if (sample.Sample is { Length: > 0 } && sample.Width > 0 && sample.Height > 0)
                {
                    var width = checked((int)sample.Width);
                    var height = checked((int)sample.Height);
                    // Verified against Vpx.Net.VP8Codec 10.0.11: decoded 24-bit output uses BGR byte order ([B,G,R]) even though VideoSample tags it as Rgb.
                    var reportedFormat = sample.Sample.Length == width * height * 3
                        ? VideoPixelFormatsEnum.Bgr
                        : sample.PixelFormat;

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
