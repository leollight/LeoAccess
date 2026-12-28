using System.IO;
using System.Runtime.InteropServices;
using LeoAccess.Contracts.Input;
using LeoAccess.Media.Audio;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Audio sink for the live camera session. It can play the Host microphone through the local
/// speakers and simultaneously capture the exact decoded PCM into a temporary WAV file that is
/// muxed into the saved camera recording. In loopback testing playback is omitted to avoid feedback,
/// but the PCM is still recorded.
/// </summary>
public sealed class RecordingAudioPlaybackSink : IAudioPlaybackSink
{
    private readonly IAudioPlaybackSink? _playback;
    private readonly object _sync = new();
    private string? _path;
    private FileStream? _stream;
    private int _sampleRate = 48_000;
    private int _channels = 1;
    private long _dataBytes;
    private bool _playbackInitialized;
    private bool _playbackMuted;
    private string _playbackStatus = "Idle";
    private string? _lastPlaybackError;
    private bool _recording;
    private bool _disposed;

    public RecordingAudioPlaybackSink(IAudioPlaybackSink? playback = null) => _playback = playback;

    /// <summary>
    /// The camera recorder can exist without a speaker sink, but the live Controller session
    /// must not report playback as available when the real WASAPI sink is missing.
    /// </summary>
    public bool IsSupported() =>
        !_disposed && _playback is not null && _playback.IsSupported();

    public string PlaybackStatus => _playbackStatus;

    public async Task InitializeAsync(int sampleRate, int channels, CancellationToken cancellationToken)
    {
        _sampleRate = Math.Max(8_000, sampleRate);
        _channels = Math.Clamp(channels, 1, 2);

        if (_playback is null)
        {
            _playbackInitialized = false;
            _playbackStatus = "Unavailable (NoOutputSink)";
            _lastPlaybackError = "No WASAPI playback sink was supplied.";
            throw new InvalidOperationException(_lastPlaybackError);
        }

        if (!_playback.IsSupported())
        {
            _playbackInitialized = false;
            _playbackStatus = "Unavailable (NoOutputDevice)";
            _lastPlaybackError = "No default Windows playback device is available.";
            throw new InvalidOperationException(_lastPlaybackError);
        }

        try
        {
            await _playback.InitializeAsync(_sampleRate, _channels, cancellationToken).ConfigureAwait(false);
            _playbackInitialized = true;
            _playbackStatus = "Ready";
            _lastPlaybackError = null;
        }
        catch (Exception ex)
        {
            _playbackInitialized = false;
            _playbackStatus = $"PlaybackUnavailable ({ex.Message})";
            _lastPlaybackError = ex.Message;
            throw;
        }
    }

    public void SubmitPcm16(ReadOnlySpan<short> pcm16Samples)
    {
        if (_playbackInitialized && _playback is not null && !_playbackMuted)
        {
            try
            {
                _playback.SubmitPcm16(pcm16Samples);
                _playbackStatus = "Playing (Opus 48kHz)";
            }
            catch (Exception ex)
            {
                _playbackStatus = $"PlaybackError ({ex.Message})";
                _lastPlaybackError = ex.Message;
            }
        }

        lock (_sync)
        {
            if (!_recording || _stream is null || pcm16Samples.Length == 0)
                return;

            var bytes = MemoryMarshal.AsBytes(pcm16Samples);
            _stream.Write(bytes);
            _dataBytes += bytes.Length;
        }
    }

    public AudioDiagnostics GetDiagnostics()
    {
        if (_playbackInitialized && _playback is not null)
            return _playback.GetDiagnostics();

        return new AudioDiagnostics(
            IsAvailable: IsSupported(),
            IsActive: _playbackInitialized && !_playbackMuted,
            SourceKind: AudioCaptureSourceKind.SystemPlaybackLoopback,
            CodecName: "Opus",
            SampleRate: _sampleRate,
            Channels: _channels,
            FramesCapturedOrReceived: _dataBytes / Math.Max(1, _channels * 2),
            FramesEncodedOrPlayed: _dataBytes / Math.Max(1, _channels * 2),
            FramesDropped: 0,
            PacketLossCount: 0,
            Status: _playbackStatus,
            LastError: _lastPlaybackError);
    }

    /// <summary>Mutes local speaker output while keeping decode/recording intact.</summary>
    public void SetPlaybackMuted(bool muted)
    {
        _playbackMuted = muted;
        if (_playbackInitialized)
            _playbackStatus = muted ? "Muted" : "Playing (Opus 48kHz)";
    }

    public void StartRecording()
    {
        lock (_sync)
        {
            if (_disposed || _recording)
                return;

            try
            {
                _path = Path.Combine(Path.GetTempPath(), $"leoaccess-camera-audio-{Guid.NewGuid():N}.wav");
                _stream = new FileStream(_path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
                _dataBytes = 0;
                WriteHeader(_stream, _dataBytes, _sampleRate, _channels);
                _recording = true;
            }
            catch
            {
                _path = null;
                _stream?.Dispose();
                _stream = null;
                _recording = false;
            }
        }
    }

    public Task<string?> StopRecordingAsync()
    {
        lock (_sync)
        {
            if (!_recording)
                return Task.FromResult<string?>(null);

            _recording = false;
            var path = _path;
            try
            {
                if (_stream is not null)
                {
                    FinalizeHeader(_stream, _dataBytes, _sampleRate, _channels);
                    _stream.Flush();
                    _stream.Dispose();
                }
            }
            catch
            {
                path = null;
            }
            finally
            {
                _stream = null;
                _path = null;
            }

            if (string.IsNullOrWhiteSpace(path) || _dataBytes <= 0)
            {
                TryDelete(path);
                return Task.FromResult<string?>(null);
            }

            return Task.FromResult<string?>(path);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        await StopRecordingAsync().ConfigureAwait(false);
        if (_playback is not null)
        {
            try { await _playback.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    private static void WriteHeader(Stream stream, long dataBytes, int sampleRate, int channels)
    {
        var blockAlign = (short)(channels * 2);
        var byteRate = sampleRate * blockAlign;
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write("RIFF"u8.ToArray());
        writer.Write((uint)(36 + dataBytes));
        writer.Write("WAVE"u8.ToArray());
        writer.Write("fmt "u8.ToArray());
        writer.Write(16u);
        writer.Write((ushort)1);
        writer.Write((ushort)channels);
        writer.Write((uint)sampleRate);
        writer.Write((uint)byteRate);
        writer.Write((ushort)blockAlign);
        writer.Write((ushort)16);
        writer.Write("data"u8.ToArray());
        writer.Write((uint)dataBytes);
        writer.Flush();
    }

    private static void FinalizeHeader(Stream stream, long dataBytes, int sampleRate, int channels)
    {
        var blockAlign = (short)(channels * 2);
        var byteRate = sampleRate * blockAlign;
        var finalPosition = stream.Position;
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            stream.Position = 4;
            writer.Write((uint)(36 + dataBytes));
            stream.Position = 24;
            writer.Write((uint)sampleRate);
            stream.Position = 28;
            writer.Write((uint)byteRate);
            stream.Position = 40;
            writer.Write((uint)dataBytes);
            writer.Flush();
        }
        stream.Position = finalPosition;
    }

    private static void TryDelete(string? path)
    {
        try { if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) File.Delete(path); } catch { }
    }
}
