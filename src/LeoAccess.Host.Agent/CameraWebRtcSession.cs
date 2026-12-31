using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using Windows.Devices.Enumeration;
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
    private sealed record EncodedAudioPacket(ushort RtpSequence, byte[] Payload);

    private readonly object _candidateSync = new();
    private readonly List<IceCandidateDto> _pendingCandidates = [];
    private bool _remoteDescriptionApplied;
    private readonly Guid _sessionId;
    private readonly IceTransportPolicy _icePolicy;
    private readonly RTCPeerConnection _peerConnection;
    private readonly Vp8VideoEncoderAdapter _encoder = new(keyframeIntervalFrames: 60);
    private readonly Func<AnswerDto, Task> _sendAnswer;
    private readonly Func<IceCandidateDto, Task> _sendIce;
    private readonly Action<string> _logInfo;
    private readonly Action<string> _logWarning;
    private readonly Action<string, string?>? _onStatusChanged;
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DevicePermission _grantedPermissions;
    private readonly IAudioCaptureSource? _microphone;
    private readonly OpusAudioCodecAdapter? _audioCodec;
    private readonly IAudioPlaybackSink? _remoteAudioSink;
    private readonly OpusAudioCodecAdapter? _remoteAudioCodec;
    private readonly Channel<EncodedAudioPacket>? _remoteAudioChannel;
    private Task? _remoteAudioTask;
    private long _remoteAudioFrames;
    private Task? _captureTask;
    private Task? _audioTask;
    private MediaCapture? _previewCapture;
    private MediaFrameReader? _frameReader;
    private bool _previewStarted;
    private bool _previewUnavailable;
    private bool _cameraDeviceMissing;
    private DateTimeOffset _previewRetryAtUtc = DateTimeOffset.MinValue;
    private int _previewNullFrames;
    private readonly byte[]?[] _frameBuffers = new byte[]?[2];
    private int _frameBufferIndex;
    private int _started;
    private int _audioStarted;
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
        DevicePermission grantedPermissions = DevicePermissionGroups.CameraAudio,
        Action<string, string?>? onStatusChanged = null,
        IAudioPlaybackSink? remoteAudioPlaybackSink = null)
    {
        _sessionId = sessionId;
        _icePolicy = icePolicy;
        _sendAnswer = sendAnswer;
        _sendIce = sendIce;
        _logInfo = logInfo;
        _logWarning = logWarning;
        _onStatusChanged = onStatusChanged;
        _grantedPermissions = DevicePermissionGroups.Normalize(grantedPermissions);
        _microphone = microphone;

        if (DevicePermissionGroups.AllowsCameraAudio(_grantedPermissions) && remoteAudioPlaybackSink is { } playbackSink)
        {
            _remoteAudioSink = playbackSink;
            _remoteAudioCodec = new OpusAudioCodecAdapter();
            _remoteAudioChannel = Channel.CreateBounded<EncodedAudioPacket>(
                new BoundedChannelOptions(16)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = false
                });
        }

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

        if (_remoteAudioCodec is not null)
        {
            var receiveFormats = _remoteAudioCodec.SupportedFormats.ToList();
            if (receiveFormats.Count == 0)
                receiveFormats.Add(OpusAudioCodecAdapter.CanonicalOpusFormat);
            _peerConnection.addTrack(new MediaStreamTrack(receiveFormats, MediaStreamStatusEnum.RecvOnly));
            _peerConnection.OnRtpPacketReceived += OnRemoteAudioPacket;
        }

        _peerConnection.onicecandidate += OnLocalIceCandidate;
        _peerConnection.onconnectionstatechange += state =>
        {
            _logInfo($"Camera peer state: {state}");
            if (Volatile.Read(ref _disposed) == 0 && state == RTCPeerConnectionState.failed)
                _onStatusChanged?.Invoke("Failed", "Live camera WebRTC connection failed (ICE/DTLS handshake).");
        };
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
        StartRemoteAudioLoop();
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
        if (Interlocked.CompareExchange(ref _audioStarted, 1, 0) != 0)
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

                // Privacy Mode hides the Host desktop but must not stop the camera:
                // the camera is an explicit Host-consented capability and remains live
                // for the Controller while the screen overlay is active.
                LeoFrame? frame = null;
                if (!_cameraDeviceMissing && (!_previewUnavailable || DateTimeOffset.UtcNow >= _previewRetryAtUtc))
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
        if (Interlocked.Increment(ref _frames) == 1)
            _onStatusChanged?.Invoke("Live", "Camera stream active.");
    }

    private async Task<LeoFrame?> TryCapturePreviewFrameAsync(CancellationToken ct)
    {
        if (_previewCapture is null)
        {
            if (!await CameraCapture.CameraLock.WaitAsync(TimeSpan.FromSeconds(5), ct))
            {
                _logWarning("Timed out waiting for previous camera session hardware release.");
                _previewUnavailable = true;
                _previewRetryAtUtc = DateTimeOffset.UtcNow.AddSeconds(1);
                _onStatusChanged?.Invoke("Busy", "Host camera is releasing the previous session. Retrying…");
                return null;
            }

            var capture = new MediaCapture();
            MediaFrameReader? reader = null;
            try
            {
                var videoDevices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
                if (videoDevices.Count == 0)
                {
                    _cameraDeviceMissing = true;
                    _previewUnavailable = true;
                    _logWarning("No video capture device detected on the Host PC.");
                    _onStatusChanged?.Invoke("Unavailable", "No camera device was found on the Host PC.");
                    capture.Dispose();
                    return null;
                }

                await capture.InitializeAsync(new MediaCaptureInitializationSettings
                {
                    VideoDeviceId = videoDevices[0].Id,
                    StreamingCaptureMode = StreamingCaptureMode.Video,
                    PhotoCaptureSource = PhotoCaptureSource.VideoPreview,
                    SharingMode = MediaCaptureSharingMode.ExclusiveControl,
                    MemoryPreference = MediaCaptureMemoryPreference.Cpu
                });

                var source = capture.FrameSources.Values
                    .FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
                if (source is null)
                    throw new InvalidOperationException("No colour camera frame source is available.");

                var (createdReader, selectedSubtype) = await CreateFrameReaderWithFormatFallbackAsync(capture, source);
                reader = createdReader;
                var startStatus = await reader.StartAsync();
                if (startStatus != MediaFrameReaderStartStatus.Success)
                    throw new InvalidOperationException($"MediaFrameReader failed to start: {startStatus}.");

                _frameReader = reader;
                _previewCapture = capture;
                _previewStarted = true;
                _previewUnavailable = false;
                _cameraDeviceMissing = false;
                _previewNullFrames = 0;
                _logInfo($"Continuous camera frame reader started ({selectedSubtype}).");
                _onStatusChanged?.Invoke("Capturing", $"Host camera active ({selectedSubtype}).");
            }
            catch (Exception ex)
            {
                var friendly = DescribeCameraError(ex);
                _logWarning($"Continuous camera frame reader unavailable; will retry without closing the camera: {friendly}");
                _previewUnavailable = true;
                _previewRetryAtUtc = DateTimeOffset.UtcNow.AddSeconds(1.5);
                if (ex is UnauthorizedAccessException)
                    _cameraDeviceMissing = true;
                _onStatusChanged?.Invoke(ex is UnauthorizedAccessException ? "PermissionDenied" : "Unavailable", friendly);
                if (reader is not null)
                {
                    try { await reader.StopAsync(); } catch { }
                    reader.Dispose();
                }
                capture.Dispose();
                return null;
            }
            finally
            {
                CameraCapture.CameraLock.Release();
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

            using var converted = bitmap.BitmapPixelFormat != BitmapPixelFormat.Bgra8
                ? SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore)
                : null;
            var source = converted ?? bitmap;

            var width = source.PixelWidth;
            var height = source.PixelHeight;
            var stride = width * 4;
            var requiredBytes = stride * height;
            var bufferIndex = _frameBufferIndex ^ 1;
            _frameBufferIndex = bufferIndex;
            var pixels = _frameBuffers[bufferIndex];
            if (pixels is null || pixels.Length != requiredBytes)
            {
                pixels = new byte[requiredBytes];
                _frameBuffers[bufferIndex] = pixels;
            }

            source.CopyToBuffer(pixels.AsBuffer());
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
        await CameraCapture.CameraLock.WaitAsync();
        try
        {
            var capture = _previewCapture;
            if (capture is null)
                return null;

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
        var lockAcquired = false;
        try
        {
            lockAcquired = await CameraCapture.CameraLock.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch
        {
            // Still ensure best-effort disposal if lock wait fails.
        }

        try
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
            try { capture?.Dispose(); } catch { }
        }
        finally
        {
            if (lockAcquired)
                CameraCapture.CameraLock.Release();
        }
    }

    private static async Task<(MediaFrameReader Reader, string Subtype)> CreateFrameReaderWithFormatFallbackAsync(
        MediaCapture capture,
        MediaFrameSource source)
    {
        var candidates = new List<string>();
        string[] preferredOrder =
        [
            MediaEncodingSubtypes.Bgra8,
            MediaEncodingSubtypes.Nv12,
            MediaEncodingSubtypes.Yuy2,
            MediaEncodingSubtypes.Rgb32,
            MediaEncodingSubtypes.Rgb24
        ];

        var supportedSubtypes = source.SupportedFormats
            .Select(f => f.Subtype)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var subtype in preferredOrder)
        {
            if (supportedSubtypes.Contains(subtype, StringComparer.OrdinalIgnoreCase))
                candidates.Add(subtype);
        }

        // Include any other uncompressed format advertised by the camera before compressed formats (e.g. MJPG).
        foreach (var subtype in supportedSubtypes)
        {
            if (!candidates.Contains(subtype, StringComparer.OrdinalIgnoreCase)
                && !subtype.Equals(MediaEncodingSubtypes.Mjpg, StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(subtype);
            }
        }

        foreach (var subtype in candidates)
        {
            try
            {
                var reader = await capture.CreateFrameReaderAsync(source, subtype);
                return (reader, subtype);
            }
            catch
            {
                // Try the next supported camera pixel subtype.
            }
        }

        // Fall back to source default format if explicit subtype selection rejected all candidates.
        return (await capture.CreateFrameReaderAsync(source), source.CurrentFormat?.Subtype ?? "Default");
    }

    private static string DescribeCameraError(Exception ex)
    {
        if (ex is UnauthorizedAccessException)
            return "Host Windows privacy settings denied camera access.";

        if (ex is COMException com && unchecked((uint)com.HResult) == 0xC00D36B3)
            return "No camera device was found on the Host PC.";

        return ex.Message;
    }

    private void StartRemoteAudioLoop()
    {
        if (_remoteAudioSink is null || _remoteAudioCodec is null || _remoteAudioChannel is null)
            return;
        _remoteAudioTask ??= Task.Run(() => RunRemoteAudioLoopAsync(_cts.Token), CancellationToken.None);
    }

    private void OnRemoteAudioPacket(IPEndPoint remoteEndPoint, SDPMediaTypesEnum mediaType, RTPPacket packet)
    {
        if (mediaType != SDPMediaTypesEnum.audio || _remoteAudioChannel is null
            || packet.Payload is not { Length: > 0 } || Volatile.Read(ref _disposed) != 0)
            return;
        _remoteAudioChannel.Writer.TryWrite(new EncodedAudioPacket(packet.Header.SequenceNumber, packet.Payload));
    }

    private async Task RunRemoteAudioLoopAsync(CancellationToken ct)
    {
        if (_remoteAudioSink is null || _remoteAudioCodec is null || _remoteAudioChannel is null)
            return;

        var initialized = false;
        try
        {
            if (_remoteAudioSink.IsSupported())
            {
                await _remoteAudioSink.InitializeAsync(AudioFormatSpec.SampleRate, AudioFormatSpec.Channels, ct);
                initialized = true;
            }
        }
        catch
        {
            initialized = false;
        }

        try
        {
            await foreach (var packet in _remoteAudioChannel.Reader.ReadAllAsync(ct))
            {
                if (!initialized || _remoteAudioSink is null)
                    continue;
                try
                {
                    var pcm = _remoteAudioCodec.DecodeOpus(packet.Payload);
                    if (pcm.Length > 0)
                    {
                        _remoteAudioSink.SubmitPcm16(pcm);
                        Interlocked.Increment(ref _remoteAudioFrames);
                    }
                }
                catch
                {
                    // Ignore a malformed RTP audio packet and keep the stream alive.
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void OnLocalIceCandidate(RTCIceCandidate candidate)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        try
        {
            if (_cts.IsCancellationRequested)
                return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        // SIPSorcery can surface candidate.candidate without the "candidate:" prefix (and
        // emits an empty end-of-candidates event). The screen path normalises this; the
        // camera path did not, so the backend rejected every camera relay/srflx candidate as
        // malformed and camera ICE could never complete. Normalise and skip empty events.
        var line = WebRtcIceDiagnostics.NormaliseCandidateLine(
            !string.IsNullOrWhiteSpace(candidate.candidate) ? candidate.candidate : candidate.ToString());
        var candidatePrefixLength = "candidate:".Length;
        if (line.Length <= candidatePrefixLength
            || !line.Contains(" typ ", StringComparison.OrdinalIgnoreCase)
            || !TurnRelayConfiguration.IsCandidateAllowed(line, _icePolicy))
            return;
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
                await _captureTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            if (_audioTask is not null)
                await _audioTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
        catch
        {
            // best effort
        }

        _remoteAudioChannel?.Writer.TryComplete();
        try
        {
            if (_remoteAudioTask is not null)
                await _remoteAudioTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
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
            _peerConnection.onicecandidate -= OnLocalIceCandidate;
            _peerConnection.OnRtpPacketReceived -= OnRemoteAudioPacket;
            _peerConnection.close();
            _peerConnection.Dispose();
        }
        catch
        {
            // best effort
        }
        if (_remoteAudioSink is not null)
        {
            try { await _remoteAudioSink.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _remoteAudioCodec?.Dispose();
        _audioCodec?.Dispose();
        _encoder.Dispose();
        _cts.Dispose();
    }
}
