using System.Runtime.InteropServices;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Permissions;
using SIPSorcery.Media;
using SIPSorceryMedia.Abstractions;

namespace LeoAccess.Media.Audio;

public static class AudioFormatSpec
{
    public const int SampleRate = 48_000;
    public const int Channels = 1;
    public const int BitsPerSample = 16;
    public const int FrameDurationMs = 20;
    public const int SamplesPerFrame = (SampleRate / 1000) * FrameDurationMs * Channels; // 960 samples @ 48 kHz mono 20 ms
    public const uint RtpClockRate = 48_000;
    public const uint RtpDurationUnitsPerFrame = 960;
}

public sealed record PcmAudioFrame(
    long SequenceNumber,
    long TimestampMs,
    int SampleRate,
    int Channels,
    short[] Pcm16Samples);

public sealed record AudioDiagnostics(
    bool IsAvailable,
    bool IsActive,
    AudioCaptureSourceKind SourceKind,
    string CodecName,
    int SampleRate,
    int Channels,
    long FramesCapturedOrReceived,
    long FramesEncodedOrPlayed,
    long FramesDropped,
    long PacketLossCount,
    string Status,
    string? LastError,
    long NonSilentFrames = 0,
    long SilentFrames = 0);

public interface IAudioCaptureSource : IAsyncDisposable
{
    AudioCaptureSourceKind SourceKind { get; }
    bool IsSupported();
    Task StartAsync(
        Func<PcmAudioFrame, CancellationToken, Task> onFrame,
        Action<AudioDiagnostics>? onDiagnostics,
        CancellationToken cancellationToken);
    AudioDiagnostics GetDiagnostics();
}

public interface IAudioPlaybackSink : IAsyncDisposable
{
    bool IsSupported();
    Task InitializeAsync(int sampleRate, int channels, CancellationToken cancellationToken);
    void SubmitPcm16(ReadOnlySpan<short> pcm16Samples);
    AudioDiagnostics GetDiagnostics();
}

/// <summary>
/// Enforces explicit audio-source privacy policy: playback loopback requires AudioAccess,
/// while microphone capture is blocked unless a separate explicit permission & consent workflow exists.
/// </summary>
public static class AudioCapturePolicyGuard
{
    public static void ValidateCaptureRequest(AudioCaptureSourceKind sourceKind, DevicePermission grantedPermissions)
    {
        if (sourceKind == AudioCaptureSourceKind.Microphone)
        {
            // Camera and microphone are one capability: both bits must be present.
            if (!DevicePermissionGroups.AllowsCameraAudio(grantedPermissions))
            {
                throw new UnauthorizedAccessException(
                    "Microphone capture denied: the combined Camera & Audio permission is not granted for this session.");
            }
            return;
        }

        if (!grantedPermissions.HasFlag(DevicePermission.AudioAccess))
        {
            throw new UnauthorizedAccessException(
                "System playback audio capture denied: AudioAccess permission is not granted for this session.");
        }
    }
}

/// <summary>
/// Thread-safe bounded jitter/drift buffer for decoded 20 ms mono PCM16 frames.
/// Prevents unbounded memory/latency growth on clock drift by dropping oldest frames on overrun,
/// tracks RTP sequence loss gaps, and produces silence on underrun. Strictly in-memory only.
/// </summary>
public sealed class BoundedAudioJitterBuffer
{
    private readonly object _sync = new();
    private readonly Queue<short[]> _frames = new();
    private readonly int _maxFrames;
    private readonly int _prebufferFrames;
    private bool _prebufferSatisfied;
    private ushort? _lastRtpSequence;
    private long _droppedOverrun;
    private long _packetLossCount;
    private long _underrunCount;

    public BoundedAudioJitterBuffer(int maxFrames = 12, int prebufferFrames = 2)
    {
        _maxFrames = Math.Clamp(maxFrames, 2, 100);
        _prebufferFrames = Math.Clamp(prebufferFrames, 0, _maxFrames - 1);
    }

    public int QueuedFrameCount
    {
        get { lock (_sync) return _frames.Count; }
    }

    public long DroppedOverrunCount => Interlocked.Read(ref _droppedOverrun);
    public long PacketLossCount => Interlocked.Read(ref _packetLossCount);
    public long UnderrunCount => Interlocked.Read(ref _underrunCount);

    public void EnqueueDecodedFrame(short[] pcm16Samples, ushort? rtpSequence = null)
    {
        ArgumentNullException.ThrowIfNull(pcm16Samples);
        if (pcm16Samples.Length == 0)
            return;

        lock (_sync)
        {
            if (rtpSequence is ushort seq)
            {
                if (_lastRtpSequence is ushort prev)
                {
                    var delta = unchecked((ushort)(seq - prev));
                    if (delta == 0 || delta > 32768)
                    {
                        // Duplicate or late out-of-order RTP packet ignored cleanly.
                        return;
                    }

                    if (delta > 1)
                    {
                        var lost = delta - 1;
                        Interlocked.Add(ref _packetLossCount, lost);
                        var concealCount = Math.Min(lost, 4);
                        for (var i = 0; i < concealCount; i++)
                        {
                            PushFrameLocked(new short[pcm16Samples.Length]);
                        }
                    }
                }

                _lastRtpSequence = seq;
            }

            PushFrameLocked(pcm16Samples);
        }
    }

    public bool TryDequeueFrame(int expectedSampleCount, out short[] samples)
    {
        lock (_sync)
        {
            if (!_prebufferSatisfied)
            {
                if (_frames.Count < _prebufferFrames)
                {
                    Interlocked.Increment(ref _underrunCount);
                    samples = new short[Math.Max(1, expectedSampleCount)];
                    return false;
                }
                _prebufferSatisfied = true;
            }

            if (_frames.Count > 0)
            {
                samples = _frames.Dequeue();
                return true;
            }

            _prebufferSatisfied = false;
            Interlocked.Increment(ref _underrunCount);
            samples = new short[Math.Max(1, expectedSampleCount)];
            return false;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _frames.Clear();
            _prebufferSatisfied = false;
            _lastRtpSequence = null;
        }
    }

    private void PushFrameLocked(short[] samples)
    {
        if (_frames.Count >= _maxFrames)
        {
            _frames.Dequeue();
            Interlocked.Increment(ref _droppedOverrun);
        }

        _frames.Enqueue(samples);
    }
}

/// <summary>
/// Thread-safe Opus audio encoder/decoder backed by SIPSorcery's managed Concentus encoder (BSD-3-Clause).
/// </summary>
public sealed class OpusAudioCodecAdapter : IDisposable
{
    public static readonly AudioFormat CanonicalOpusFormat = new(
        111,
        "opus",
        48_000,
        1,
        "minptime=10;useinbandfec=1");

    private readonly object _sync = new();
    private readonly AudioEncoder _encoder = new(false, true);
    private readonly AudioFormat _opusFormat;
    private int _disposed;

    public OpusAudioCodecAdapter()
    {
        _opusFormat = _encoder.SupportedFormats.FirstOrDefault(
            f => string.Equals(f.FormatName, "opus", StringComparison.OrdinalIgnoreCase)
                 || f.Codec.ToString().Equals("OPUS", StringComparison.OrdinalIgnoreCase));

        if (string.IsNullOrWhiteSpace(_opusFormat.FormatName))
            _opusFormat = CanonicalOpusFormat;
    }

    public AudioFormat OpusFormat => _opusFormat;

    public IReadOnlyList<AudioFormat> SupportedFormats
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
                return Array.Empty<AudioFormat>();

            return [_opusFormat];
        }
    }

    public byte[] EncodePcm16(short[] pcm16Samples)
    {
        ArgumentNullException.ThrowIfNull(pcm16Samples);
        if (pcm16Samples.Length == 0)
            return Array.Empty<byte>();

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _encoder.EncodeAudio(pcm16Samples, _opusFormat);
        }
    }

    public short[] DecodeOpus(byte[] encodedPayload)
    {
        ArgumentNullException.ThrowIfNull(encodedPayload);
        if (encodedPayload.Length == 0)
            return Array.Empty<short>();

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _encoder.DecodeAudio(encodedPayload, _opusFormat);
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
    }

    /// <summary>
    /// Converts interleaved float32 PCM (at arbitrary input rate and channel count) into
    /// mono 16-bit PCM resampled cleanly to AudioFormatSpec.SampleRate (48 kHz).
    /// </summary>
    public static short[] DownmixAndResampleFloatToMonoPcm16(
        ReadOnlySpan<byte> rawBytes,
        int inputSampleRate,
        int inputChannels,
        bool isIeeeFloat) =>
        DownmixAndResampleToMonoPcm16(
            rawBytes,
            inputSampleRate,
            inputChannels,
            isIeeeFloat ? 32 : 16,
            isIeeeFloat);

    public static short[] DownmixAndResampleToMonoPcm16(
        ReadOnlySpan<byte> rawBytes,
        int inputSampleRate,
        int inputChannels,
        int inputBitsPerSample,
        bool isIeeeFloat)
    {
        if (!TryGetPcm16FrameCounts(
                rawBytes,
                inputSampleRate,
                inputChannels,
                inputBitsPerSample,
                isIeeeFloat,
                out _,
                out _,
                out _,
                out var outputFrames))
        {
            return Array.Empty<short>();
        }

        var resampled = new short[outputFrames];
        DownmixAndResampleToMonoPcm16(
            rawBytes,
            inputSampleRate,
            inputChannels,
            inputBitsPerSample,
            isIeeeFloat,
            resampled);
        return resampled;
    }

    /// <summary>
    /// Span-based variant used by the live capture loop so packet buffers and the
    /// resampled output can be reused instead of allocating on every WASAPI packet.
    /// Returns the number of PCM16 samples written.
    /// </summary>
    public static int DownmixAndResampleToMonoPcm16(
        ReadOnlySpan<byte> rawBytes,
        int inputSampleRate,
        int inputChannels,
        int inputBitsPerSample,
        bool isIeeeFloat,
        Span<short> destination)
    {
        if (!TryGetPcm16FrameCounts(
                rawBytes,
                inputSampleRate,
                inputChannels,
                inputBitsPerSample,
                isIeeeFloat,
                out var bytesPerSample,
                out var frameStride,
                out var inputFrames,
                out var outputFrames))
        {
            return 0;
        }

        if (destination.Length < outputFrames)
            throw new ArgumentException("Destination is too small for the resampled PCM16 output.", nameof(destination));

        Span<float> mono = inputFrames <= 4096 ? stackalloc float[inputFrames] : new float[inputFrames];
        if (isIeeeFloat)
        {
            var floatSpan = MemoryMarshal.Cast<byte, float>(rawBytes[..(inputFrames * frameStride)]);
            for (var i = 0; i < inputFrames; i++)
            {
                double sum = 0;
                var baseIdx = i * inputChannels;
                for (var ch = 0; ch < inputChannels; ch++)
                    sum += floatSpan[baseIdx + ch];
                mono[i] = (float)(sum / inputChannels);
            }
        }
        else if (inputBitsPerSample == 16)
        {
            var shortSpan = MemoryMarshal.Cast<byte, short>(rawBytes[..(inputFrames * frameStride)]);
            for (var i = 0; i < inputFrames; i++)
            {
                double sum = 0;
                var baseIdx = i * inputChannels;
                for (var ch = 0; ch < inputChannels; ch++)
                    sum += shortSpan[baseIdx + ch] / 32768.0;
                mono[i] = (float)(sum / inputChannels);
            }
        }
        else if (inputBitsPerSample == 24)
        {
            for (var i = 0; i < inputFrames; i++)
            {
                double sum = 0;
                for (var ch = 0; ch < inputChannels; ch++)
                {
                    var offset = ((i * inputChannels) + ch) * 3;
                    var sample = rawBytes[offset]
                        | (rawBytes[offset + 1] << 8)
                        | (rawBytes[offset + 2] << 16);
                    if ((sample & 0x00800000) != 0)
                        sample |= unchecked((int)0xFF000000);
                    sum += sample / 8388608.0;
                }
                mono[i] = (float)(sum / inputChannels);
            }
        }
        else
        {
            var intSpan = MemoryMarshal.Cast<byte, int>(rawBytes[..(inputFrames * frameStride)]);
            for (var i = 0; i < inputFrames; i++)
            {
                double sum = 0;
                var baseIdx = i * inputChannels;
                for (var ch = 0; ch < inputChannels; ch++)
                    sum += intSpan[baseIdx + ch] / 2147483648.0;
                mono[i] = (float)(sum / inputChannels);
            }
        }

        if (inputSampleRate == AudioFormatSpec.SampleRate)
        {
            for (var i = 0; i < inputFrames; i++)
                destination[i] = FloatToPcm16(mono[i]);
            return outputFrames;
        }

        var ratio = (double)(inputFrames - 1) / Math.Max(1, outputFrames - 1);
        for (var i = 0; i < outputFrames; i++)
        {
            var srcPos = i * ratio;
            var idx0 = Math.Clamp((int)srcPos, 0, inputFrames - 1);
            var idx1 = Math.Clamp(idx0 + 1, 0, inputFrames - 1);
            var frac = srcPos - idx0;
            var interpolated = mono[idx0] + ((mono[idx1] - mono[idx0]) * (float)frac);
            destination[i] = FloatToPcm16(interpolated);
        }

        return outputFrames;
    }

    private static bool TryGetPcm16FrameCounts(
        ReadOnlySpan<byte> rawBytes,
        int inputSampleRate,
        int inputChannels,
        int inputBitsPerSample,
        bool isIeeeFloat,
        out int bytesPerSample,
        out int frameStride,
        out int inputFrames,
        out int outputFrames)
    {
        bytesPerSample = inputBitsPerSample / 8;
        frameStride = bytesPerSample * Math.Max(0, inputChannels);
        inputFrames = frameStride > 0 ? rawBytes.Length / frameStride : 0;
        outputFrames = 0;

        if (rawBytes.IsEmpty || inputSampleRate <= 0 || inputChannels <= 0)
            return false;
        if (bytesPerSample <= 0 || (isIeeeFloat && inputBitsPerSample != 32)
            || (!isIeeeFloat && inputBitsPerSample is not (16 or 24 or 32)))
        {
            return false;
        }
        if (inputFrames <= 0)
            return false;

        outputFrames = inputSampleRate == AudioFormatSpec.SampleRate
            ? inputFrames
            : Math.Max(1, (int)Math.Round(inputFrames * ((double)AudioFormatSpec.SampleRate / inputSampleRate)));
        return true;
    }

    private static short FloatToPcm16(float sample)
    {
        var clamped = Math.Clamp(sample, -1.0f, 1.0f);
        return (short)Math.Round(clamped * 32767.0f);
    }
}
