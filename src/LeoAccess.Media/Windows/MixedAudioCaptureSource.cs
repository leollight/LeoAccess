using System.Diagnostics;
using System.Runtime.Versioning;
using LeoAccess.Contracts.Input;
using LeoAccess.Media.Audio;

namespace LeoAccess.Media.Windows;

/// <summary>
/// Mixes Host system playback and the Host microphone into the single mono Opus
/// track used by the Controller. Either source may be absent; the remaining source
/// is passed through unchanged.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MixedAudioCaptureSource : IAudioCaptureSource
{
    private const int FrameSamples = AudioFormatSpec.SamplesPerFrame;
    private const int MaxQueuedSamples = FrameSamples * 40;
    private readonly IAudioCaptureSource _primary;
    private readonly IAudioCaptureSource? _secondary;
    private readonly object _sync = new();
    private readonly Queue<short> _primarySamples = new();
    private readonly Queue<short> _secondarySamples = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _sequence;
    private volatile bool _active;
    private string _status = "Idle";
    private string? _lastError;

    public MixedAudioCaptureSource(IAudioCaptureSource primary, IAudioCaptureSource? secondary)
    {
        _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        _secondary = secondary;
    }

    public AudioCaptureSourceKind SourceKind => AudioCaptureSourceKind.SystemPlaybackLoopback;

    public bool IsSupported() =>
        _primary.IsSupported() && (_secondary is null || _secondary.IsSupported());

    public async Task StartAsync(
        Func<PcmAudioFrame, CancellationToken, Task> onFrame,
        Action<AudioDiagnostics>? onDiagnostics,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onFrame);
        _active = true;
        _status = _secondary is null ? "Capturing (WASAPI Loopback)" : "Capturing (WASAPI Loopback+Mic)";

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var primaryTask = _primary.StartAsync(
            (frame, _) =>
            {
                Enqueue(_primarySamples, frame.Pcm16Samples);
                return Task.CompletedTask;
            },
            diagnostics =>
            {
                _status = diagnostics.Status;
                _lastError = diagnostics.LastError;
                onDiagnostics?.Invoke(GetDiagnostics());
            },
            linked.Token);

        Task? secondaryTask = null;
        if (_secondary is not null)
        {
            secondaryTask = _secondary.StartAsync(
                (frame, _) =>
                {
                    Enqueue(_secondarySamples, frame.Pcm16Samples);
                    return Task.CompletedTask;
                },
                _ => { },
                linked.Token);
        }

        var mixTask = RunMixLoopAsync(onFrame, linked.Token);
        try
        {
            // A microphone disappearing must not tear down system-audio playback;
            // only the primary loopback or the mixer ending stops the session.
            await Task.WhenAny(primaryTask, mixTask).ConfigureAwait(false);
        }
        finally
        {
            _active = false;
            linked.Cancel();
            try { await Task.WhenAll(new[] { primaryTask, mixTask, secondaryTask ?? Task.CompletedTask }); }
            catch { }
        }
    }

    public AudioDiagnostics GetDiagnostics()
    {
        var primary = _primary.GetDiagnostics();
        var secondary = _secondary?.GetDiagnostics();
        return new AudioDiagnostics(
            IsAvailable: IsSupported(),
            IsActive: _active,
            SourceKind: AudioCaptureSourceKind.SystemPlaybackLoopback,
            CodecName: "Opus",
            SampleRate: AudioFormatSpec.SampleRate,
            Channels: AudioFormatSpec.Channels,
            FramesCapturedOrReceived: primary.FramesCapturedOrReceived + (secondary?.FramesCapturedOrReceived ?? 0),
            FramesEncodedOrPlayed: primary.FramesEncodedOrPlayed + (secondary?.FramesEncodedOrPlayed ?? 0),
            FramesDropped: primary.FramesDropped + (secondary?.FramesDropped ?? 0),
            PacketLossCount: 0,
            Status: _status,
            LastError: _lastError ?? primary.LastError ?? secondary?.LastError,
            NonSilentFrames: primary.NonSilentFrames + (secondary?.NonSilentFrames ?? 0),
            SilentFrames: primary.SilentFrames + (secondary?.SilentFrames ?? 0));
    }

    public async ValueTask DisposeAsync()
    {
        try { await _primary.DisposeAsync().ConfigureAwait(false); } catch { }
        if (_secondary is not null)
        {
            try { await _secondary.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    private async Task RunMixLoopAsync(
        Func<PcmAudioFrame, CancellationToken, Task> onFrame,
        CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(AudioFormatSpec.FrameDurationMs));
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            short[]? frame;
            lock (_sync)
            {
                if (_primarySamples.Count < FrameSamples && _secondarySamples.Count < FrameSamples)
                    continue;

                frame = new short[FrameSamples];
                for (var i = 0; i < FrameSamples; i++)
                {
                    var primary = _primarySamples.Count > 0 ? _primarySamples.Dequeue() : 0;
                    var secondary = _secondarySamples.Count > 0 ? _secondarySamples.Dequeue() : 0;
                    frame[i] = (short)Math.Clamp(primary + secondary, short.MinValue, short.MaxValue);
                }
            }

            await onFrame(
                new PcmAudioFrame(
                    Interlocked.Increment(ref _sequence),
                    _clock.ElapsedMilliseconds,
                    AudioFormatSpec.SampleRate,
                    AudioFormatSpec.Channels,
                    frame),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private void Enqueue(Queue<short> queue, short[] samples)
    {
        lock (_sync)
        {
            foreach (var sample in samples)
                queue.Enqueue(sample);
            while (queue.Count > MaxQueuedSamples)
                queue.Dequeue();
        }
    }
}
