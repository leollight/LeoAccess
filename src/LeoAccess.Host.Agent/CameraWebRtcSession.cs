using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Media;
using LeoAccess.Media.WebRtc;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Dedicated Host-side WebRTC peer for the live camera. The camera is a separate media track
/// from the remote desktop, but uses the same session channel, TURN/ICE credentials and
/// permission checks. Camera frames are encoded as VP8 and sent continuously until stopped.
/// </summary>
public sealed class CameraWebRtcSession : IAsyncDisposable
{
    private readonly Guid _sessionId;
    private readonly RTCPeerConnection _peerConnection;
    private readonly Vp8VideoEncoderAdapter _encoder = new(keyframeIntervalFrames: 30);
    private readonly CameraCapture _camera;
    private readonly Func<AnswerDto, Task> _sendAnswer;
    private readonly Func<IceCandidateDto, Task> _sendIce;
    private readonly Action<string> _logInfo;
    private readonly Action<string> _logWarning;
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private Task? _captureTask;
    private int _started;
    private int _disposed;
    private long _frames;
    private long _lastTimestampMs;

    public CameraWebRtcSession(
        Guid sessionId,
        IceServerConfigDto iceConfig,
        IceTransportPolicy icePolicy,
        CameraCapture camera,
        Func<AnswerDto, Task> sendAnswer,
        Func<IceCandidateDto, Task> sendIce,
        Action<string> logInfo,
        Action<string> logWarning)
    {
        _sessionId = sessionId;
        _camera = camera;
        _sendAnswer = sendAnswer;
        _sendIce = sendIce;
        _logInfo = logInfo;
        _logWarning = logWarning;

        var config = WebRtcHostMediaSession.BuildRtcConfiguration(iceConfig, icePolicy);
        _peerConnection = new RTCPeerConnection(config);
        _peerConnection.addTrack(new MediaStreamTrack(
            [Vp8VideoEncoderAdapter.CanonicalVp8Format],
            MediaStreamStatusEnum.SendOnly));
        _peerConnection.onicecandidate += OnLocalIceCandidate;
        _peerConnection.onconnectionstatechange += state =>
            _logInfo($"Camera peer state: {state}");
    }

    public Guid SessionId => _sessionId;
    public long FramesSent => Interlocked.Read(ref _frames);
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

        var answer = _peerConnection.createAnswer(new RTCAnswerOptions());
        if (answer is null || string.IsNullOrWhiteSpace(answer.sdp))
            throw new InvalidOperationException("Camera peer failed to create an answer.");
        await _peerConnection.setLocalDescription(answer);
        await _sendAnswer(new AnswerDto(_sessionId, answer.sdp));
        _logInfo("Camera answer sent.");
        StartCaptureLoop();
    }

    public async Task AddIceCandidateAsync(IceCandidateDto candidate)
    {
        if (candidate.SessionId != _sessionId)
            return;
        _peerConnection.addIceCandidate(new RTCIceCandidateInit
        {
            candidate = candidate.Candidate,
            sdpMid = candidate.SdpMid,
            sdpMLineIndex = (ushort)Math.Max(0, candidate.SdpMLineIndex)
        });
        await Task.CompletedTask;
    }

    private void StartCaptureLoop()
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
            return;
        _captureTask = Task.Run(() => RunCaptureLoopAsync(_cts.Token));
    }

    private async Task RunCaptureLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                if (_peerConnection.connectionState != RTCPeerConnectionState.connected)
                {
                    await Task.Delay(250, ct);
                    continue;
                }

                var jpeg = await _camera.CaptureJpegBytesAsync();
                if (jpeg is null)
                {
                    await Task.Delay(300, ct);
                    continue;
                }

                var frame = await DecodeJpegAsync(jpeg, ct);
                if (frame is null)
                    continue;

                var encoded = _encoder.EncodeFrame(frame, targetBitrateKbps: 900, maxWidth: 1280, maxHeight: 720);
                if (encoded.Length == 0)
                    continue;

                var timestampMs = _clock.ElapsedMilliseconds;
                var durationUnits = (uint)Math.Clamp(
                    (timestampMs - _lastTimestampMs) * 90.0,
                    1,
                    90_000);
                _lastTimestampMs = timestampMs;
                _peerConnection.SendVideo(durationUnits, encoded);
                Interlocked.Increment(ref _frames);
                await Task.Delay(250, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logWarning($"Camera stream error: {ex.Message}");
                try { await Task.Delay(500, ct); } catch { break; }
            }
        }
    }

    private static async Task<VideoFrame?> DecodeJpegAsync(byte[] jpeg, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(jpeg);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);

        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore);
        var width = bitmap.PixelWidth;
        var height = bitmap.PixelHeight;
        var stride = width * 4;
        var pixels = new byte[stride * height];
        bitmap.CopyToBuffer(pixels.AsBuffer());
        return new VideoFrame(width, height, Environment.TickCount64, pixels, stride);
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
        _encoder.Dispose();
        _cts.Dispose();
    }
}
