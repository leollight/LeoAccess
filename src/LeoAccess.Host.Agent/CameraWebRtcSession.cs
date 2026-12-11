using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using Windows.Graphics.Imaging;
using Windows.Media;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;
using WinVideoFrame = Windows.Media.VideoFrame;
using LeoFrame = LeoAccess.Media.VideoFrame;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Media;
using LeoAccess.Media.Audio;
using LeoAccess.Media.WebRtc;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Dedicated Host-side WebRTC peer for the live camera and Host microphone. The camera is a
/// separate media track from the remote desktop, but uses the same session channel, TURN/ICE
/// credentials and permission checks. Camera frames are encoded as VP8 and the microphone as
/// Opus; both start and stop together with the combined Camera &amp; Audio permission.
/// </summary>
public sealed class CameraWebRtcSession : IAsyncDisposable
{
    private readonly object _candidateSync = new();
    private readonly List<IceCandidateDto> _pendingCandidates = [];
    private bool _remoteDescriptionApplied;
    private readonly Guid _sessionId;
    private readonly RTCPeerConnection _peerConnection;
    private readonly Vp8VideoEncoderAdapter _encoder = new(keyframeIntervalFrames: 60);
    private readonly Func<AnswerDto, Task> _sendAnswer;
    private readonly Func<IceCandidateDto, Task> _sendIce;
    private readonly Action<string> _logInfo;
    private readonly Action<string> _logWarning;
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DevicePermission _grantedPermissions;
    private readonly IAudioCaptureSource? _microphone;
    private readonly OpusAudioCodecAdapter? _audioCodec;
    private Task? _captureTask;
    private Task? _audioTask;
    private MediaCapture? _previewCapture;
    private MediaFrameReader? _frameReader;
    private bool _previewStarted;
    private bool _previewUnavailable;
    private DateTimeOffset _previewRetryAtUtc = DateTimeOffset.MinValue;
    private int _previewNullFrames;
    private int _started;
    private int _disposed;
    private long _frames;
    private long _audioFrames;
    private long _lastTimestampMs;
    private string _audioStatus = "Idle";

    public CameraWebRtcSession(
        Guid sessionId,
        IceServerConfigDto iceConfig,
        IceTransportPolicy icePolicy,
        Func<AnswerDto, Task> sendAnswer,
        Func<IceCandidateDto, Task> sendIce,
        Action<string> logInfo,
        Action<string> logWarning,
        IAudioCaptureSource? microphone = null,
        DevicePermission grantedPermissions = DevicePermissionGroups.CameraAudio)
    {
        _sessionId = sessionId;
        _sendAnswer = sendAnswer;
        _sendIce = sendIce;
        _logInfo = logInfo;
        _logWarning = logWarning;
        _grantedPermissions = DevicePermissionGroups.Normalize(grantedPermissions);
        _microphone = microphone;

        var config = WebRtcHostMediaSession.BuildRtcConfiguration(iceConfig, icePolicy);
        _peerConnection = new RTCPeerConnection(config);
        _peerConnection.addTrack(new MediaStreamTrack(
            [Vp8VideoEncoderAdapter.CanonicalVp8Format],
            MediaStreamStatusEnum.SendOnly));

        if (_microphone is not null && DevicePermissionGroups.AllowsCameraAudio(_grantedPermissions))
        {
            _audioCodec = new OpusAudioCodecAdapter();
            var formats = _audioCodec.SupportedFormats.ToList();
            if (formats.Count == 0)
                formats.Add(OpusAudioCodecAdapter.CanonicalOpusFormat);
            _peerConnection.addTrack(new MediaStreamTrack(formats, MediaStreamStatusEnum.SendOnly));
            _audioStatus = "Ready (Opus 48kHz)";
        }

        _peerConnection.onicecandidate += OnLocalIceCandidate;
        _peerConnection.onconnectionstatechange += state =>
            _logInfo($"Camera peer state: {state}");
    }

    public Guid SessionId => _sessionId;
    public long FramesSent => Interlocked.Read(ref _frames);
    public long AudioFramesSent => Interlocked.Read(ref _audioFrames);
    public string AudioStatus => Volatile.Read(ref _audioStatus);
    public RTCPeerConnectionState State => _peerConnection.connectionState;

    public async Task HandleOfferAsync(OfferDto offer, CancellationToken ct)
    {
        if (offer.SessionId != _sessionId)
            return;

        var set = _peerConnection.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.offer,
            sdp = offer.Sdp
        });
        if (set != SetDescriptionResultEnum.OK)
            throw new InvalidOperationException($"Camera offer rejected: {set}.");

        // Replay candidate trickle that arrived before the remote description existed (the Controller
        // gathers and sends immediately after its camera offer; without this the camera ICE never
        // completed and the window stayed on "Connecting" forever).
        List<IceCandidateDto> buffered;
        lock (_candidateSync)
        {
            _remoteDescriptionApplied = true;
            buffered = [.. _pendingCandidates];
            _pendingCandidates.Clear();
        }
        foreach (var candidate in buffered)
        {
            try { ApplyCandidate(candidate); } catch (Exception ex) { _logWarning($"Camera buffered ICE failed: {ex.Message}"); }
        }

        var answer = _peerConnection.createAnswer(new RTCAnswerOptions());
        if (answer is null || string.IsNullOrWhiteSpace(answer.sdp))
            throw new InvalidOperationException("Camera peer failed to create an answer.");
        await _peerConnection.setLocalDescription(answer);
        await _sendAnswer(new AnswerDto(_sessionId, answer.sdp));
        _logInfo("Camera answer sent.");
        StartCaptureLoop();
        StartAudioLoop();
    }

    public Task AddIceCandidateAsync(IceCandidateDto candidate)
    {
        if (candidate.SessionId != _sessionId)
            return Task.CompletedTask;

        lock (_candidateSync)
        {
            if (!_remoteDescriptionApplied)
            {
                _pendingCandidates.Add(candidate);
                return Task.CompletedTask;
            }
        }

        try
        {
            ApplyCandidate(candidate);
        }
        catch (Exception ex)
        {
            _logWarning($"Camera ICE candidate failed: {ex.Message}");
        }
        return Task.CompletedTask;
    }

    private void ApplyCandidate(IceCandidateDto candidate)
    {
        _peerConnection.addIceCandidate(new RTCIceCandidateInit
        {
            candidate = candidate.Candidate,
            sdpMid = candidate.SdpMid,
            sdpMLineIndex = (ushort)Math.Max(0, candidate.SdpMLineIndex)
        });
    }

    private void StartCaptureLoop()
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
            return;
        _captureTask = Task.Run(() => RunCaptureLoopAsync(_cts.Token));
    }

    private void StartAudioLoop()
    {
        if (_microphone is null || _audioCodec is null)
            return;
        _audioTask = Task.Run(() => RunAudioLoopAsync(_cts.Token));
    }

    private async Task RunAudioLoopAsync(CancellationToken ct)
    {
        if (_microphone is null || _audioCodec is null)
            return;

        while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                AudioCapturePolicyGuard.ValidateCaptureRequest(
                    _microphone.SourceKind,
                    _grantedPermissions);
                if (!_microphone.IsSupported())
                {
                    Volatile.Write(ref _audioStatus, "Microphone unavailable");
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    continue;
                }

                Volatile.Write(ref _audioStatus, "Capturing microphone");
                await _microphone.StartAsync(
                    onFrame: (pcmFrame, token) =>
                    {
                        if (token.IsCancellationRequested
                            || Volatile.Read(ref _disposed) != 0
                            || _peerConnection.connectionState != RTCPeerConnectionState.connected
                            || _peerConnection.IsClosed)
                        {
                            return Task.CompletedTask;
                        }

                        var opus = _audioCodec.EncodePcm16(pcmFrame.Pcm16Samples);
                        if (opus.Length > 0)
                        {
                            _peerConnection.SendAudio(AudioFormatSpec.RtpDurationUnitsPerFrame, opus);
                            Interlocked.Increment(ref _audioFrames);
                            Volatile.Write(ref _audioStatus, "Streaming microphone (Opus 48kHz)");
                        }
                        return Task.CompletedTask;
                    },
                    onDiagnostics: diag => Volatile.Write(ref _audioStatus, diag.Status),
                    ct).ConfigureAwait(false);

                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _audioStatus, $"Microphone unavailable: {ex.Message}");
                _logWarning($"Camera microphone stream error: {ex.Message}");
                try { await Task.Delay(1000, ct); } catch { break; }
            }
        }
    }

    private async Task RunCaptureLoopAsync(CancellationToken ct)
    {
        var nextDueMs = _clock.Elapsed.TotalMilliseconds;
        while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                if (_peerConnection.connectionState != RTCPeerConnectionState.connected)
                {
                    await Task.Delay(200, ct);
                    continue;
                }

                LeoFrame? frame = null;
                if (!_previewUnavailable || DateTimeOffset.UtcNow >= _previewRetryAtUtc)
                {
                    frame = await TryCapturePreviewFrameAsync(ct);
                    if (frame is not null)
                        _previewRetryAtUtc = DateTimeOffset.MinValue;
                }

                if (frame is not null)
                    await EncodeAndSendAsync(frame, ct);

                // Pace against a monotonic deadline instead of adding a fixed delay to the encode
                // time, which otherwise produced an uneven ~10-15 fps stream on slower cameras.
                const double framePeriodMs = 1000.0 / 25.0;
                var nowMs = _clock.Elapsed.TotalMilliseconds;
                nextDueMs = Math.Max(nowMs - framePeriodMs, nextDueMs + framePeriodMs);
                var delayMs = nextDueMs - nowMs;
                if (delayMs > 1)
                    await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct);
                else
                    await Task.Yield();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logWarning($"Camera stream error: {ex.Message}");
                _previewNullFrames = 0;
                _previewUnavailable = true;
                _previewRetryAtUtc = DateTimeOffset.UtcNow.AddSeconds(1);
                await DisposePreviewCaptureAsync();
                try { await Task.Delay(500, ct); } catch { break; }
            }
        }
    }

    private async Task EncodeAndSendAsync(LeoFrame frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var encoded = _encoder.EncodeFrame(frame, targetBitrateKbps: 2000, maxWidth: 1280, maxHeight: 720);
        if (encoded.Length == 0)
            return;

        var timestampMs = _clock.ElapsedMilliseconds;
        var durationUnits = (uint)Math.Clamp(
            (timestampMs - _lastTimestampMs) * 90.0,
            1,
            90_000);
        _lastTimestampMs = timestampMs;
        _peerConnection.SendVideo(durationUnits, encoded);
        Interlocked.Increment(ref _frames);
    }

    private async Task<LeoFrame?> TryCapturePreviewFrameAsync(CancellationToken ct)
    {
        if (_previewCapture is null)
        {
            var capture = new MediaCapture();
            MediaFrameReader? reader = null;
            try
            {
                await capture.InitializeAsync(new MediaCaptureInitializationSettings
                {
                    StreamingCaptureMode = StreamingCaptureMode.Video,
                    PhotoCaptureSource = PhotoCaptureSource.VideoPreview,
                    SharingMode = MediaCaptureSharingMode.ExclusiveControl,
                    MemoryPreference = MediaCaptureMemoryPreference.Cpu
                });

                var source = capture.FrameSources.Values
                    .FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
                if (source is null)
                    throw new InvalidOperationException("No colour camera frame source is available.");

                reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8);
                var startStatus = await reader.StartAsync();
                if (startStatus != MediaFrameReaderStartStatus.Success)
                    throw new InvalidOperationException($"MediaFrameReader failed to start: {startStatus}.");

                _frameReader = reader;
                _previewCapture = capture;
                _previewStarted = true;
                _previewUnavailable = false;
                _previewNullFrames = 0;
                _logInfo("Continuous camera frame reader started (BGRA8).");
            }
            catch (Exception ex)
            {
                _logWarning($"Continuous camera frame reader unavailable; will retry without closing the camera: {ex.Message}");
                _previewUnavailable = true;
                _previewRetryAtUtc = DateTimeOffset.UtcNow.AddSeconds(1);
                if (reader is not null)
                {
                    try { await reader.StopAsync(); } catch { }
                    reader.Dispose();
                }
                capture.Dispose();
                return null;
            }
        }

        try
        {
            using var frame = _frameReader?.TryAcquireLatestFrame();
            var bitmap = frame?.VideoMediaFrame?.SoftwareBitmap;
            if (bitmap is null || bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
            {
                if (Interlocked.Increment(ref _previewNullFrames) > 300)
                {
                    _previewNullFrames = 0;
                    _previewUnavailable = true;
                    _previewRetryAtUtc = DateTimeOffset.UtcNow.AddSeconds(1);
                    await DisposePreviewCaptureAsync();
                }
                return null;
            }

            Interlocked.Exchange(ref _previewNullFrames, 0);

            SoftwareBitmap? converted = null;
            var source = bitmap;
            if (bitmap.BitmapPixelFormat != BitmapPixelFormat.Bgra8)
            {
                converted = SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
                source = converted;
            }

            var width = source.PixelWidth;
            var height = source.PixelHeight;
            var stride = width * 4;
            var pixels = new byte[stride * height];
            source.CopyToBuffer(pixels.AsBuffer());
            converted?.Dispose();
            return new LeoFrame(width, height, _clock.ElapsedMilliseconds, pixels, stride);
        }
        catch (Exception ex)
        {
            _logWarning($"Camera frame reader failed; will recreate without opening a second camera: {ex.Message}");
            _previewUnavailable = true;
            _previewRetryAtUtc = DateTimeOffset.UtcNow.AddSeconds(1);
            await DisposePreviewCaptureAsync();
            return null;
        }
    }

    /// <summary>
    /// Captures a full-resolution still from the same MediaCapture instance that owns the live
    /// frame reader. Reusing it keeps the physical camera LED on and prevents the live stream
    /// from stalling when the Controller takes a photo.
    /// </summary>
    public async Task<byte[]?> TryCapturePhotoJpegAsync()
    {
        var capture = _previewCapture;
        if (capture is null)
            return null;

        await CameraCapture.CameraLock.WaitAsync();
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await capture.CapturePhotoToStreamAsync(ImageEncodingProperties.CreateJpeg(), stream);
            stream.Seek(0);
            var bytes = new byte[stream.Size];
            using var reader = new DataReader(stream);
            await reader.LoadAsync((uint)stream.Size);
            reader.ReadBytes(bytes);
            return bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 ? bytes : null;
        }
        catch (Exception ex)
        {
            _logWarning($"Live camera photo capture failed: {ex.Message}");
            return null;
        }
        finally
        {
            CameraCapture.CameraLock.Release();
        }
    }

    private async Task DisposePreviewCaptureAsync()
    {
        var reader = _frameReader;
        var capture = _previewCapture;
        _frameReader = null;
        _previewCapture = null;
        if (reader is not null)
        {
            try { if (_previewStarted) await reader.StopAsync(); } catch { }
            try { reader.Dispose(); } catch { }
        }
        _previewStarted = false;
        capture?.Dispose();
    }

    private void OnLocalIceCandidate(RTCIceCandidate candidate)
    {
        if (Volatile.Read(ref _disposed) != 0 || _cts.IsCancellationRequested)
            return;
        var line = !string.IsNullOrWhiteSpace(candidate.candidate) ? candidate.candidate : candidate.ToString();
        _ = Task.Run(async () =>
        {
            try
            {
                await _sendIce(new IceCandidateDto(
                    _sessionId,
                    line,
                    string.IsNullOrWhiteSpace(candidate.sdpMid) ? "0" : candidate.sdpMid,
                    candidate.sdpMLineIndex,
                    candidate.type.ToString().ToLowerInvariant()));
            }
            catch (Exception ex)
            {
                _logWarning($"Camera ICE send failed: {ex.Message}");
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _cts.Cancel();
        try
        {
            if (_captureTask is not null)
                await _captureTask.ConfigureAwait(false);
            if (_audioTask is not null)
                await _audioTask.ConfigureAwait(false);
        }
        catch
        {
            // best effort
        }
        await DisposePreviewCaptureAsync();
        try
        {
            if (_microphone is not null)
                await _microphone.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // best effort
        }
        try
        {
            _peerConnection.close();
            _peerConnection.Dispose();
        }
        catch
        {
            // best effort
        }
        _audioCodec?.Dispose();
        _encoder.Dispose();
        _cts.Dispose();
    }
}
