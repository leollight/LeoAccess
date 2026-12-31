using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Media.Audio;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace LeoAccess.Media.WebRtc;

public static class RtpTimestampCalculator
{
    public const int VideoClockRateHz = 90_000;

    public static uint ComputeRtpDurationUnits(long? previousTimestampMs, long currentTimestampMs, int fallbackFps = 30)
    {
        var safeFps = Math.Clamp(fallbackFps, 1, 120);
        var defaultUnits = (uint)(VideoClockRateHz / safeFps);

        if (previousTimestampMs is not long prevMs)
            return defaultUnits;

        var deltaMs = currentTimestampMs - prevMs;
        if (deltaMs <= 0)
            return defaultUnits;

        var clampedMs = Math.Min(deltaMs, 1000L);
        var units = (uint)Math.Clamp((clampedMs * VideoClockRateHz) / 1000L, 1L, VideoClockRateHz);
        return units;
    }
}

/// <summary>
/// Manages one Host-side WebRTC peer connection and bounded real-time VP8 capture-to-RTP transmission pipeline
/// for a single authorised session.
/// </summary>
public sealed class WebRtcHostMediaSession : IAsyncDisposable
{
    private sealed record EncodedAudioPacket(ushort RtpSequence, byte[] Payload);

    private readonly Guid _sessionId;
    private readonly IceTransportPolicy _icePolicy;
    private readonly MediaQualityConfigDto _qualityConfig;
    private readonly CaptureOptions _captureOptions;
    private readonly CaptureManager _captureManager;
    private readonly Func<AnswerDto, CancellationToken, Task> _sendAnswerAsync;
    private readonly Func<IceCandidateDto, CancellationToken, Task> _sendIceCandidateAsync;
    private readonly Func<WebRtcNegotiationStateDto, CancellationToken, Task> _reportStateAsync;
    private readonly Func<AdaptiveQualityStatusDto, CancellationToken, Task>? _reportAdaptiveQualityAsync;
    private readonly Action<string>? _logInfo;
    private readonly Action<string>? _logWarning;

    private readonly AdaptiveQualityController _adaptiveController;
    private readonly Vp8VideoEncoderAdapter _encoder;

    /// <summary>
    /// A keyframe every 30 frames (about one second at 30 fps) lets VP8 use normal
    /// inter-frame prediction for crisp desktop text without a long recovery tail. The
    /// previous intra-only profile encoded every frame at BaseQIndex 58, which was both
    /// blurry and expensive; a lost intra frame also produced the partly-broken picture
    /// the Controller showed. Quantizer quality now follows the adaptive bitrate.
    /// </summary>
    private const int KeyFrameIntervalFrames = 30;

    /// <summary>
    /// Even when adaptive quality drops to the 720p/2.5 Mbps floor, keep the VP8
    /// quantizer at or below this index so desktop text remains legible instead of
    /// becoming the faded blocks produced by the old fixed BaseQIndex 58.
    /// </summary>
    private const int MaxDesktopQuantizerIndex = 34;
    private readonly OpusAudioCodecAdapter? _audioCodec;
    private readonly IAudioCaptureSource? _audioCaptureSource;
    private readonly IAudioPlaybackSink? _remoteAudioSink;
    private readonly OpusAudioCodecAdapter? _remoteAudioCodec;
    private readonly Channel<EncodedAudioPacket>? _remoteAudioChannel;
    private Task? _remoteAudioTask;
    private long _remoteAudioFrames;
    private readonly bool _audioTrackActive;
    private readonly DevicePermission _grantedPermissions;
    private readonly RTCPeerConnection _peerConnection;
    private readonly Channel<VideoFrame> _latestFrameChannel;
    private readonly CancellationTokenSource _sessionCts = new();
    private readonly object _lifecycleSync = new();
    private readonly object _restartSync = new();
    private readonly object _telemetrySync = new();
    private readonly object _candidateSync = new();
    private readonly List<IceCandidateDto> _pendingRemoteCandidates = [];
    private bool _remoteDescriptionApplied;
    private string? _remoteFingerprint;

    private Task? _captureTask;
    private Task? _encodeSendTask;
    private Task? _audioTask;
    private int _pipelineStarted;
    private int _audioEnabled = 1;
    private int _hostTransmittingEmitted;
    private int _controllerMediaVerified;
    private int _disposed;
    private long _capturedFrames;
    private long _droppedFrames;
    private long _encodedFramesSent;
    private long _audioFramesSent;
    private string _audioStatus = "Disabled";
    private DateTimeOffset _lastAudioDiagnosticsReportUtc = DateTimeOffset.MinValue;
    private long _rejectedRemoteCandidates;
    private long _droppedLocalCandidates;
    private int _keyFramesRequested;
    private int _iceRestartCount;
    private string? _lastRestartCorrelationId;
    private long _lastAckDroppedCount;
    private long _lastHostDroppedCount;
    private string? _lastCaptureStatus;
    private DateTimeOffset _lastCaptureReportUtc = DateTimeOffset.MinValue;
    private double? _latestRtcpRttMs;
    private double? _latestRtcpLossPercent;
    private double? _latestEncodeMs;
    private DateTimeOffset _lastAdaptiveStatusSentUtc = DateTimeOffset.MinValue;
    private ObservedIceCandidatePair? _lastObservedPair;
    private ControllerMediaAcknowledgementDto? _lastControllerAck;

    public WebRtcHostMediaSession(
        Guid sessionId,
        IceServerConfigDto iceConfig,
        IceTransportPolicy icePolicy,
        MediaQualityConfigDto qualityConfig,
        CaptureOptions captureOptions,
        CaptureManager captureManager,
        Func<AnswerDto, CancellationToken, Task> sendAnswerAsync,
        Func<IceCandidateDto, CancellationToken, Task> sendIceCandidateAsync,
        Func<WebRtcNegotiationStateDto, CancellationToken, Task> reportStateAsync,
        Action<string>? logInfo = null,
        Action<string>? logWarning = null,
        Func<AdaptiveQualityStatusDto, CancellationToken, Task>? reportAdaptiveQualityAsync = null,
        IAudioCaptureSource? audioCaptureSource = null,
        bool enableAudioTrack = false,
        DevicePermission grantedPermissions = DevicePermissionBundles.FullStealth,
        IAudioPlaybackSink? remoteAudioPlaybackSink = null)
    {
        if (sessionId == Guid.Empty)
            throw new ArgumentException("SessionId cannot be empty.", nameof(sessionId));

        ArgumentNullException.ThrowIfNull(iceConfig);
        ArgumentNullException.ThrowIfNull(qualityConfig);
        ArgumentNullException.ThrowIfNull(captureOptions);
        ArgumentNullException.ThrowIfNull(captureManager);
        ArgumentNullException.ThrowIfNull(sendAnswerAsync);
        ArgumentNullException.ThrowIfNull(sendIceCandidateAsync);
        ArgumentNullException.ThrowIfNull(reportStateAsync);

        _sessionId = sessionId;
        _icePolicy = icePolicy;
        _qualityConfig = qualityConfig;
        _captureOptions = captureOptions;
        _captureManager = captureManager;
        _sendAnswerAsync = sendAnswerAsync;
        _sendIceCandidateAsync = sendIceCandidateAsync;
        _reportStateAsync = reportStateAsync;
        _reportAdaptiveQualityAsync = reportAdaptiveQualityAsync;
        _audioCaptureSource = audioCaptureSource;
        _grantedPermissions = grantedPermissions;
        if (grantedPermissions.HasFlag(DevicePermission.AudioAccess) && remoteAudioPlaybackSink is { } playbackSink)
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
        _logInfo = logInfo;
        _logWarning = logWarning;

        if (enableAudioTrack && audioCaptureSource is not null)
        {
            AudioCapturePolicyGuard.ValidateCaptureRequest(audioCaptureSource.SourceKind, grantedPermissions);
            _audioCodec = new OpusAudioCodecAdapter();
            _audioTrackActive = true;
            _audioStatus = "Ready (Opus 48kHz)";
        }
        else if (enableAudioTrack)
        {
            _audioCodec = new OpusAudioCodecAdapter();
            _audioTrackActive = true;
            _audioStatus = "TrackReady (NoCaptureSource)";
        }

        _adaptiveController = new AdaptiveQualityController(qualityConfig);
        // Periodic keyframes plus normal inter-frame prediction. See KeyFrameIntervalFrames.
        _encoder = new Vp8VideoEncoderAdapter(keyframeIntervalFrames: KeyFrameIntervalFrames);
        _latestFrameChannel = Channel.CreateBounded<VideoFrame>(
            new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            },
            itemDropped: _ => Interlocked.Increment(ref _droppedFrames));

        var rtcConfig = BuildRtcConfiguration(iceConfig, icePolicy);
        _logInfo?.Invoke(
            $"Host ICE config for session {_sessionId}: policy={icePolicy}, " +
            $"stun=[{string.Join(" | ", iceConfig.StunUrls)}], " +
            $"turn=[{string.Join(" | ", iceConfig.TurnUrls)}], " +
            $"servers=[{string.Join(" | ", rtcConfig.iceServers.Select(s => s.urls))}]");
        _peerConnection = new RTCPeerConnection(rtcConfig);

        var videoFormats = _encoder.SupportedFormats
            .Where(f => f.Codec == VideoCodecsEnum.VP8)
            .ToList();
        if (videoFormats.Count == 0)
            videoFormats.Add(new VideoFormat(VideoCodecsEnum.VP8, 96, VideoFormat.DEFAULT_CLOCK_RATE, string.Empty));

        var videoTrack = new MediaStreamTrack(videoFormats, MediaStreamStatusEnum.SendOnly);
        _peerConnection.addTrack(videoTrack);

        // One bidirectional Opus m-line carries Host system audio to the Controller and the
        // Controller microphone back to the Host. Separate send/receive tracks produced a
        // second audio m-line that broke video negotiation on the deployed Agent.
        if (_audioTrackActive || _remoteAudioCodec is not null)
        {
            var codec = _audioCodec ?? _remoteAudioCodec!;
            var audioFormats = codec.SupportedFormats.ToList();
            if (audioFormats.Count == 0)
                audioFormats.Add(OpusAudioCodecAdapter.CanonicalOpusFormat);
            var direction = _audioTrackActive && _remoteAudioCodec is not null
                ? MediaStreamStatusEnum.SendRecv
                : _audioTrackActive
                    ? MediaStreamStatusEnum.SendOnly
                    : MediaStreamStatusEnum.RecvOnly;
            _peerConnection.addTrack(new MediaStreamTrack(audioFormats, direction));
            if (_remoteAudioCodec is not null)
                _peerConnection.OnRtpPacketReceived += OnRemoteAudioPacket;
        }

        _peerConnection.onicecandidate += OnLocalIceCandidate;
        _peerConnection.onicecandidateerror += OnIceCandidateError;
        _peerConnection.onicegatheringstatechange += OnIceGatheringStateChanged;
        _peerConnection.oniceconnectionstatechange += OnIceConnectionStateChanged;
        _peerConnection.onconnectionstatechange += OnConnectionStateChanged;
        _peerConnection.OnReceiveReport += OnRtcpReceiveReport;
    }

    public Guid SessionId => _sessionId;
    public IceTransportPolicy IcePolicy => _icePolicy;
    public long CapturedFrames => Interlocked.Read(ref _capturedFrames);
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);
    public long EncodedFramesSent => Interlocked.Read(ref _encodedFramesSent);
    public long AudioFramesSent => Interlocked.Read(ref _audioFramesSent);
    public string AudioStatus => Volatile.Read(ref _audioStatus);

    private void SetAudioStatus(string status)
    {
        var previous = Volatile.Read(ref _audioStatus);
        if (string.Equals(previous, status, StringComparison.Ordinal))
            return;
        Volatile.Write(ref _audioStatus, status);
        _logInfo?.Invoke($"Host audio: {status}");
    }
    public long RejectedRemoteCandidates => Interlocked.Read(ref _rejectedRemoteCandidates);
    public long DroppedLocalCandidates => Interlocked.Read(ref _droppedLocalCandidates);
    public int KeyFramesRequested => Volatile.Read(ref _keyFramesRequested);
    public int IceRestartCount => Volatile.Read(ref _iceRestartCount);
    public AdaptiveQualityDecision CurrentQualityDecision => _adaptiveController.CurrentDecision;
    public bool ControllerMediaVerified => Volatile.Read(ref _controllerMediaVerified) != 0;
    public ControllerMediaAcknowledgementDto? LastControllerAcknowledgement => Volatile.Read(ref _lastControllerAck);
    public ObservedIceCandidatePair? ObservedCandidatePair
    {
        get
        {
            ObserveSelectedCandidateType();
            return Volatile.Read(ref _lastObservedPair);
        }
    }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    public string? RemoteFingerprint => Volatile.Read(ref _remoteFingerprint);
    public RTCPeerConnectionState ConnectionState => _peerConnection.connectionState;

    public bool RecordControllerAcknowledgement(ControllerMediaAcknowledgementDto ack)
    {
        ArgumentNullException.ThrowIfNull(ack);
        if (IsDisposed || ack.SessionId != _sessionId)
            return false;

        Volatile.Write(ref _lastControllerAck, ack);

        if (ack.RttMs is double rttMs && double.IsFinite(rttMs) && rttMs >= 0)
        {
            lock (_telemetrySync)
            {
                _latestRtcpRttMs = rttMs;
            }
        }

        if (ack.PacketLossPercent is double lossPct && double.IsFinite(lossPct) && lossPct >= 0)
        {
            lock (_telemetrySync)
            {
                _latestRtcpLossPercent = lossPct;
            }
        }

        if (ack.EndToEndMediaVerified && ack.FramesDecoded > 0 && ack.FramesRendered > 0)
        {
            Interlocked.Exchange(ref _controllerMediaVerified, 1);
            return true;
        }

        if (ack.FramesReceived > 0 && ack.FramesDecoded == 0)
            RequestRecoveryKeyFrame("ControllerDecodeStalled");

        return false;
    }

    public static RTCConfiguration BuildRtcConfiguration(IceServerConfigDto iceConfig, IceTransportPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(iceConfig);

        var servers = new List<RTCIceServer>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (policy == IceTransportPolicy.All)
        {
            foreach (var stunUrl in iceConfig.StunUrls)
            {
                var normalized = stunUrl?.Trim();
                if (!string.IsNullOrWhiteSpace(normalized) && seen.Add(normalized))
                    servers.Add(new RTCIceServer { urls = normalized });
            }
        }

        foreach (var turnUrl in iceConfig.TurnUrls)
        {
            // SIPSorcery's TURN client represents one UDP transport; it does not parse
            // the ?transport=tcp/tls query used by WebRTC ICE server lists. Leaving the
            // query on the URL made SIPSorcery discard the whole server list on the
            // Host (only a host candidate was gathered), so normalise to turn:host:port.
            var normalized = NormalizeIceUrl(turnUrl);
            if (string.IsNullOrWhiteSpace(normalized) || !seen.Add(normalized))
                continue;

            servers.Add(new RTCIceServer
            {
                urls = normalized,
                username = iceConfig.TurnUsername ?? string.Empty,
                credential = iceConfig.TurnCredential ?? string.Empty,
                credentialType = RTCIceCredentialType.password
            });
        }

        return new RTCConfiguration
        {
            iceServers = servers,
            iceTransportPolicy = policy == IceTransportPolicy.RelayOnly
                ? RTCIceTransportPolicy.relay
                : RTCIceTransportPolicy.all
        };
    }

    private static string NormalizeIceUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return string.Empty;

        var value = url.Trim();

        // SIPSorcery's TURN client only speaks UDP TURN. Advertising turns: or
        // ?transport=tcp makes it send plaintext UDP Allocate packets to a TLS/TCP-only
        // port, which produces ICE gathering delays and false fallback. Skip those URLs
        // entirely until the media stack supports TURN over TCP/TLS.
        if (value.StartsWith("turns:", StringComparison.OrdinalIgnoreCase)
            || value.Contains("transport=tcp", StringComparison.OrdinalIgnoreCase)
            || value.Contains("transport=tls", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        var query = value.IndexOf('?', StringComparison.Ordinal);
        if (query >= 0)
            value = value[..query];

        return value.TrimEnd('/');
    }

    public async Task<string> ApplyRemoteOfferAndCreateAnswerAsync(string remoteOfferSdp, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (string.IsNullOrWhiteSpace(remoteOfferSdp) || !remoteOfferSdp.Contains("v=0", StringComparison.Ordinal))
        {
            await TryReportStateAsync("Failed", selectedCandidateType: null, mediaVerified: false, "Rejected malformed WebRTC SDP offer.");
            throw new ArgumentException("Remote SDP offer is empty or missing RFC 4566 v=0 header.", nameof(remoteOfferSdp));
        }

        var setResult = _peerConnection.setRemoteDescription(new RTCSessionDescriptionInit
        {
            type = RTCSdpType.offer,
            sdp = remoteOfferSdp
        });

        if (setResult != SetDescriptionResultEnum.OK)
        {
            var reason = $"Failed to apply remote WebRTC SDP offer: {setResult}.";
            await TryReportStateAsync("Failed", selectedCandidateType: null, mediaVerified: false, reason);
            throw new InvalidOperationException(reason);
        }

        // Candidates may have trickled in while the ICE configuration was being fetched and the offer
        // applied; replay them now that the remote description exists.
        List<IceCandidateDto> bufferedCandidates;
        lock (_candidateSync)
        {
            _remoteDescriptionApplied = true;
            bufferedCandidates = [.. _pendingRemoteCandidates];
            _pendingRemoteCandidates.Clear();
        }
        foreach (var bufferedCandidate in bufferedCandidates)
            ApplyRemoteIceCandidateCore(bufferedCandidate);

        _remoteFingerprint = WebRtcSdpFingerprint.ExtractSha256(remoteOfferSdp);
        var answer = _peerConnection.createAnswer(new RTCAnswerOptions());
        if (answer is null || string.IsNullOrWhiteSpace(answer.sdp))
        {
            const string reason = "WebRTC peer connection failed to produce an SDP answer.";
            await TryReportStateAsync("Failed", selectedCandidateType: null, mediaVerified: false, reason);
            throw new InvalidOperationException(reason);
        }

        await _peerConnection.setLocalDescription(answer);
        await _sendAnswerAsync(new AnswerDto(_sessionId, answer.sdp), ct);
        await TryReportStateAsync("AnswerSent", selectedCandidateType: null, mediaVerified: false, "Host SDP answer created and transmitted.");
        EnsureMediaPipelineStarted();

        return answer.sdp;
    }

    public Task<bool> AddRemoteIceCandidateAsync(IceCandidateDto candidate, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (IsDisposed || ct.IsCancellationRequested)
            return Task.FromResult(false);

        var normalisedCandidate = WebRtcIceDiagnostics.NormaliseCandidateLine(candidate.Candidate);
        if (!TurnRelayConfiguration.IsCandidateAllowed(normalisedCandidate, _icePolicy))
        {
            Interlocked.Increment(ref _rejectedRemoteCandidates);
            _logWarning?.Invoke($"Rejected remote ICE candidate under {_icePolicy} policy for session {_sessionId}.");
            return Task.FromResult(false);
        }

        var safeCandidate = candidate with { Candidate = normalisedCandidate };
        lock (_candidateSync)
        {
            if (!_remoteDescriptionApplied)
            {
                _pendingRemoteCandidates.Add(safeCandidate);
                return Task.FromResult(true);
            }
        }

        ApplyRemoteIceCandidateCore(safeCandidate);
        return Task.FromResult(true);
    }

    private void ApplyRemoteIceCandidateCore(IceCandidateDto candidate)
    {
        try
        {
            _logInfo?.Invoke($"Host remote ICE candidate for session {_sessionId}: {candidate.Candidate}");
            _peerConnection.addIceCandidate(new RTCIceCandidateInit
            {
                candidate = candidate.Candidate,
                sdpMid = string.IsNullOrWhiteSpace(candidate.SdpMid) ? "0" : candidate.SdpMid,
                sdpMLineIndex = (ushort)Math.Max(0, candidate.SdpMLineIndex)
            });
        }
        catch (Exception ex)
        {
            _logWarning?.Invoke($"Failed to apply remote ICE candidate for session {_sessionId}: {ex.Message}");
        }
    }

    public async Task HandleIceRestartAsync(IceRestartRequestDto restart, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(restart);
        if (IsDisposed || ct.IsCancellationRequested)
            return;

        lock (_restartSync)
        {
            if (!string.IsNullOrWhiteSpace(restart.CorrelationId)
                && string.Equals(_lastRestartCorrelationId, restart.CorrelationId, StringComparison.Ordinal))
            {
                return;
            }

            _lastRestartCorrelationId = restart.CorrelationId;
        }

        Interlocked.Increment(ref _iceRestartCount);
        _peerConnection.restartIce();
        _adaptiveController.RequestKeyFrameOnRecovery($"IceRestart:{restart.Reason}");
        if (!IsDisposed)
        {
            _encoder.ForceKeyFrame();
            Interlocked.Increment(ref _keyFramesRequested);
        }

        await TryReportStateAsync(
            "IceRestarting",
            ObserveSelectedCandidateType(),
            ControllerMediaVerified,
            $"ICE restart initiated: {restart.Reason}");

        await TryReportAdaptiveStatusAsync(_adaptiveController.CurrentDecision).ConfigureAwait(false);
    }

    public void RequestRecoveryKeyFrame(string reason = "NetworkOrSignallingRecovery")
    {
        if (IsDisposed)
            return;

        _adaptiveController.RequestKeyFrameOnRecovery(reason);
        _encoder.ForceKeyFrame();
        Interlocked.Increment(ref _keyFramesRequested);
    }

    public void SetAudioEnabled(bool enabled)
    {
        Volatile.Write(ref _audioEnabled, enabled ? 1 : 0);
        if (_audioTrackActive)
        {
            SetAudioStatus(enabled ? "Streaming (Opus)" : "MutedByController");
        }
    }

    private void EnsureMediaPipelineStarted()
    {
        if (IsDisposed || Interlocked.CompareExchange(ref _pipelineStarted, 1, 0) != 0)
            return;

        lock (_lifecycleSync)
        {
            if (IsDisposed)
                return;

            _captureTask = Task.Run(() => RunCaptureProducerLoopAsync(_sessionCts.Token), CancellationToken.None);
            _encodeSendTask = Task.Run(() => RunEncodeAndSendLoopAsync(_sessionCts.Token), CancellationToken.None);
            if (_audioTrackActive && _audioCaptureSource is not null && _audioCodec is not null)
            {
                _audioTask = Task.Run(() => RunAudioCaptureAndSendLoopAsync(_sessionCts.Token), CancellationToken.None);
            }
            if (_remoteAudioSink is not null && _remoteAudioCodec is not null && _remoteAudioChannel is not null)
            {
                _remoteAudioTask = Task.Run(() => RunRemoteAudioLoopAsync(_sessionCts.Token), CancellationToken.None);
            }
        }
    }

    private async Task RunAudioCaptureAndSendLoopAsync(CancellationToken ct)
    {
        if (_audioCaptureSource is null || _audioCodec is null)
            return;

        while (!ct.IsCancellationRequested && !IsDisposed)
        {
            try
            {
                AudioCapturePolicyGuard.ValidateCaptureRequest(_audioCaptureSource.SourceKind, _grantedPermissions);
                if (!_audioCaptureSource.IsSupported())
                {
                    SetAudioStatus("Unavailable (NoPlaybackAudioDevice)");
                    await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                    continue;
                }

                if (Volatile.Read(ref _audioEnabled) != 0)
                    SetAudioStatus("Capturing (WASAPI Loopback)");
                await _audioCaptureSource.StartAsync(
                    onFrame: (pcmFrame, token) =>
                    {
                        if (token.IsCancellationRequested || IsDisposed)
                            return Task.CompletedTask;

                        if (Volatile.Read(ref _audioEnabled) == 0)
                        {
                            SetAudioStatus("MutedByController");
                            return Task.CompletedTask;
                        }

                        if (_peerConnection.connectionState != RTCPeerConnectionState.connected
                            || _peerConnection.IsClosed)
                        {
                            return Task.CompletedTask;
                        }

                        var opus = _audioCodec.EncodePcm16(pcmFrame.Pcm16Samples);
                        if (opus.Length > 0
                            && !token.IsCancellationRequested
                            && !_peerConnection.IsClosed
                            && Volatile.Read(ref _audioEnabled) != 0)
                        {
                            _peerConnection.SendAudio(AudioFormatSpec.RtpDurationUnitsPerFrame, opus);
                            Interlocked.Increment(ref _audioFramesSent);
                            if (Volatile.Read(ref _audioEnabled) != 0)
                            {
                                var now = DateTimeOffset.UtcNow;
                                if (now - _lastAudioDiagnosticsReportUtc >= TimeSpan.FromSeconds(2))
                                {
                                    _lastAudioDiagnosticsReportUtc = now;
                                    var diag = _audioCaptureSource.GetDiagnostics();
                                    SetAudioStatus($"Streaming (Opus 48kHz, nonSilent={diag.NonSilentFrames})");
                                }
                            }
                        }

                        return Task.CompletedTask;
                    },
                    onDiagnostics: diag =>
                    {
                        if (!IsDisposed && Volatile.Read(ref _audioEnabled) != 0)
                            SetAudioStatus(diag.Status);
                    },
                    ct).ConfigureAwait(false);

                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (UnauthorizedAccessException ex)
            {
                SetAudioStatus($"Blocked: {ex.Message}");
                break;
            }
            catch (Exception ex)
            {
                SetAudioStatus($"AudioInterrupted ({ex.Message})");
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private string? _lastCaptureSignature;

    private async Task RunCaptureProducerLoopAsync(CancellationToken ct)
    {
        var effectiveOptions = _captureOptions with
        {
            TargetFps = Math.Clamp(
                _captureOptions.TargetFps > 0 ? _captureOptions.TargetFps : _qualityConfig.TargetFps,
                Math.Max(1, _qualityConfig.MinFps),
                Math.Max(_qualityConfig.MinFps, _qualityConfig.TargetFps))
        };

        try
        {
            await _captureManager.RunCaptureLoopAsync(
                effectiveOptions,
                onFrame: (frame, _, token) =>
                {
                    if (token.IsCancellationRequested || IsDisposed)
                        return Task.CompletedTask;

                    Interlocked.Increment(ref _capturedFrames);
                    _latestFrameChannel.Writer.TryWrite(frame);
                    return Task.CompletedTask;
                },
                onDiagnostics: diag =>
                {
                    // Surface capture-provider failures to the Controller and the control-plane log;
                    // a silently stalled capture previously looked like "connected but black screen".
                    var status = diag.Status ?? string.Empty;
                    var signature = $"{diag.ProviderName}|{diag.Width}x{diag.Height}|{status}";
                    if (!string.Equals(signature, _lastCaptureSignature, StringComparison.Ordinal))
                    {
                        _lastCaptureSignature = signature;
                        _logInfo?.Invoke($"Capture provider for session {_sessionId}: {diag.ProviderName} {diag.Width}x{diag.Height} ({status}).");
                    }
                    if (string.Equals(status, _lastCaptureStatus, StringComparison.Ordinal))
                        return;
                    _lastCaptureStatus = status;
                    if (status is "SessionUnavailable" or "Reinitializing"
                        && DateTimeOffset.UtcNow - _lastCaptureReportUtc > TimeSpan.FromSeconds(5))
                    {
                        _lastCaptureReportUtc = DateTimeOffset.UtcNow;
                        _ = TryReportStateAsync(
                            "CaptureError",
                            ObserveSelectedCandidateType(),
                            ControllerMediaVerified,
                            diag.LastError ?? status);
                    }
                },
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal teardown.
        }
        catch (Exception ex)
        {
            _logWarning?.Invoke($"Capture producer loop stopped with error for session {_sessionId}: {ex.Message}");
            await TryReportStateAsync("CaptureError", ObserveSelectedCandidateType(), ControllerMediaVerified, ex.Message);
        }
        finally
        {
            _latestFrameChannel.Writer.TryComplete();
        }
    }

    private async Task RunEncodeAndSendLoopAsync(CancellationToken ct)
    {
        long? previousTimestampMs = null;
        var forcedInitialKeyframe = false;
        var encodeClock = Stopwatch.StartNew();
        double nextFrameDueMs = 0;

        try
        {
            await foreach (var frame in _latestFrameChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (ct.IsCancellationRequested || IsDisposed)
                    break;

                if (_peerConnection.connectionState != RTCPeerConnectionState.connected || _peerConnection.IsClosed)
                    continue;

                _adaptiveController.UpdateSourceDimensions(frame.Width, frame.Height);
                var currentDecision = _adaptiveController.CurrentDecision;

                var nowMs = encodeClock.Elapsed.TotalMilliseconds;
                var framePeriodMs = 1000.0 / Math.Max(1, currentDecision.TargetFps);
                if (forcedInitialKeyframe && !currentDecision.ForceKeyFrame && nowMs + 5.0 < nextFrameDueMs)
                {
                    continue;
                }

                nextFrameDueMs = Math.Max(nowMs - framePeriodMs, nextFrameDueMs + framePeriodMs);

                if (!forcedInitialKeyframe || currentDecision.ForceKeyFrame)
                {
                    _encoder.ForceKeyFrame();
                    Interlocked.Increment(ref _keyFramesRequested);
                    forcedInitialKeyframe = true;
                }

                var encodeStart = Stopwatch.GetTimestamp();
                var desktopQuantizer = Math.Min(
                    currentDecision.QuantizerIndex,
                    MaxDesktopQuantizerIndex);
                var encoded = _encoder.EncodeFrame(
                    frame,
                    currentDecision.TargetBitrateKbps,
                    currentDecision.TargetWidth,
                    currentDecision.TargetHeight,
                    desktopQuantizer);
                var encodeMs = Stopwatch.GetElapsedTime(encodeStart).TotalMilliseconds;

                if (encoded.Length == 0 || ct.IsCancellationRequested || IsDisposed || _peerConnection.IsClosed)
                    continue;

                var durationUnits = RtpTimestampCalculator.ComputeRtpDurationUnits(
                    previousTimestampMs,
                    frame.TimestampMs,
                    currentDecision.TargetFps);
                previousTimestampMs = frame.TimestampMs;

                _peerConnection.SendVideo(durationUnits, encoded);
                var totalSent = Interlocked.Increment(ref _encodedFramesSent);

                var decision = EvaluateAdaptiveTelemetry(encodeMs);
                if (decision.ForceKeyFrame)
                {
                    _encoder.ForceKeyFrame();
                    Interlocked.Increment(ref _keyFramesRequested);
                }

                if (decision.Changed || decision.ForceKeyFrame || (DateTimeOffset.UtcNow - _lastAdaptiveStatusSentUtc) >= TimeSpan.FromSeconds(1))
                {
                    _lastAdaptiveStatusSentUtc = DateTimeOffset.UtcNow;
                    _ = Task.Run(() => TryReportAdaptiveStatusAsync(decision));
                }

                if (totalSent == 1 && Interlocked.Exchange(ref _hostTransmittingEmitted, 1) == 0)
                {
                    // Host-only submission does NOT confirm end-to-end delivery; Controller ack marks MediaFramesVerified = true.
                    await TryReportStateAsync(
                        "HostTransmitting",
                        ObserveSelectedCandidateType(),
                        mediaVerified: false,
                        $"Host submitted encoded VP8 frame ({encoded.Length} bytes); awaiting Controller decode/render verification.");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal teardown.
        }
        catch (ObjectDisposedException) when (IsDisposed || ct.IsCancellationRequested)
        {
            // Normal teardown race.
        }
        catch (Exception ex)
        {
            _logWarning?.Invoke($"VP8 encode/send loop failed for session {_sessionId}: {ex.Message}");
            await TryReportStateAsync("Failed", ObserveSelectedCandidateType(), ControllerMediaVerified, ex.Message);
        }
    }

    private AdaptiveQualityDecision EvaluateAdaptiveTelemetry(double encodeDurationMs)
    {
        var ack = Volatile.Read(ref _lastControllerAck);
        double? rttMs;
        double? lossPct;
        lock (_telemetrySync)
        {
            _latestEncodeMs = encodeDurationMs;
            rttMs = _latestRtcpRttMs;
            lossPct = _latestRtcpLossPercent;
        }

        var hostDroppedNow = Interlocked.Read(ref _droppedFrames);
        var hostDroppedDelta = Math.Max(0, hostDroppedNow - Interlocked.Exchange(ref _lastHostDroppedCount, hostDroppedNow));
        long ackDroppedDelta = 0;
        if (ack is not null)
        {
            var prevAckDropped = Interlocked.Exchange(ref _lastAckDroppedCount, ack.FramesDropped);
            ackDroppedDelta = Math.Max(0, ack.FramesDropped - prevAckDropped);
        }

        var snapshot = new AdaptiveTelemetrySnapshot(
            EncodeDurationMs: encodeDurationMs,
            DecodeDurationMs: ack?.DecodeProcessingMs,
            RttMs: ack?.RttMs ?? rttMs,
            PacketLossPercent: ack?.PacketLossPercent ?? lossPct,
            RenderedFps: ack is { EndToEndMediaVerified: true } ? ack.RenderedFps : null,
            DroppedFramesDelta: hostDroppedDelta + ackDroppedDelta,
            QueueDepth: _latestFrameChannel.Reader.CanCount ? _latestFrameChannel.Reader.Count : 0,
            IsConnected: _peerConnection.connectionState == RTCPeerConnectionState.connected,
            SelectedCandidateType: ObserveSelectedCandidateType());

        return _adaptiveController.Evaluate(snapshot);
    }

    private void OnRemoteAudioPacket(IPEndPoint remoteEndPoint, SDPMediaTypesEnum mediaType, RTPPacket packet)
    {
        if (mediaType != SDPMediaTypesEnum.audio || _remoteAudioChannel is null
            || packet.Payload is not { Length: > 0 } || IsDisposed)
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
                await _remoteAudioSink.InitializeAsync(AudioFormatSpec.SampleRate, AudioFormatSpec.Channels, ct).ConfigureAwait(false);
                initialized = true;
            }
        }
        catch
        {
            initialized = false;
        }

        try
        {
            await foreach (var packet in _remoteAudioChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (!initialized || _remoteAudioSink is null || IsDisposed)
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
                    // Ignore a malformed RTP audio packet.
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void OnLocalIceCandidate(RTCIceCandidate candidate)
    {
        if (IsDisposed || _sessionCts.IsCancellationRequested)
            return;

        var candidateLine = WebRtcIceDiagnostics.NormaliseCandidateLine(
            !string.IsNullOrWhiteSpace(candidate.candidate) ? candidate.candidate : candidate.ToString());

        if (!TurnRelayConfiguration.IsCandidateAllowed(candidateLine, _icePolicy))
        {
            Interlocked.Increment(ref _droppedLocalCandidates);
            _logInfo?.Invoke($"Host local ICE candidate rejected for session {_sessionId}: {candidateLine}");
            return;
        }

        _logInfo?.Invoke($"Host local ICE candidate for session {_sessionId}: {candidateLine}");

        var dto = new IceCandidateDto(
            _sessionId,
            candidateLine,
            string.IsNullOrWhiteSpace(candidate.sdpMid) ? "0" : candidate.sdpMid,
            candidate.sdpMLineIndex,
            candidate.type.ToString().ToLowerInvariant());

        _ = Task.Run(async () =>
        {
            try
            {
                if (!IsDisposed && !_sessionCts.IsCancellationRequested)
                    await _sendIceCandidateAsync(dto, _sessionCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Ignore cancellation during session teardown.
            }
            catch (Exception ex)
            {
                _logWarning?.Invoke($"Failed forwarding local ICE candidate for session {_sessionId}: {ex.Message}");
            }
        });
    }

    private void OnIceCandidateError(RTCIceCandidate candidate, string error)
    {
        _logWarning?.Invoke(
            $"Host ICE candidate error for session {_sessionId}: {error} " +
            $"(candidate={candidate?.candidate ?? "none"})");
    }

    private void OnIceGatheringStateChanged(RTCIceGatheringState state)
    {
        _logInfo?.Invoke($"Host ICE gathering state for session {_sessionId}: {state}");
    }

    private void OnIceConnectionStateChanged(RTCIceConnectionState state)
    {
        if (IsDisposed)
            return;

        _logInfo?.Invoke($"Host ICE connection state for session {_sessionId}: {state}");

        if (RefreshObservedCandidatePair())
        {
            var observedType = Volatile.Read(ref _lastObservedPair)?.LocalCandidateType;
            _ = Task.Run(async () =>
            {
                await TryReportStateAsync(
                    "IceNominated",
                    observedType,
                    ControllerMediaVerified,
                    $"ICE connection transitioned to {state} (nominated={observedType ?? "unknown"}).");
            });
        }
    }

    private void OnConnectionStateChanged(RTCPeerConnectionState state)
    {
        if (IsDisposed)
            return;

        _logInfo?.Invoke($"WebRTC host peer connection state for session {_sessionId}: {state}");

        if (state == RTCPeerConnectionState.connected)
        {
            ObserveSelectedCandidateType();
            _adaptiveController.RequestKeyFrameOnRecovery("PeerConnected");
            if (!IsDisposed)
            {
                _encoder.ForceKeyFrame();
                Interlocked.Increment(ref _keyFramesRequested);
            }
        }

        var phase = state switch
        {
            RTCPeerConnectionState.connecting => "Connecting",
            RTCPeerConnectionState.connected => "Connected",
            RTCPeerConnectionState.disconnected => "Disconnected",
            RTCPeerConnectionState.failed => "Failed",
            RTCPeerConnectionState.closed => "Closed",
            _ => state.ToString()
        };

        _ = Task.Run(async () =>
        {
            await TryReportStateAsync(
                phase,
                ObserveSelectedCandidateType(),
                ControllerMediaVerified,
                $"Peer connection transitioned to {state}.");
        });
    }

    private void OnRtcpReceiveReport(IPEndPoint _, SDPMediaTypesEnum mediaType, RTCPCompoundPacket packet)
    {
        if (IsDisposed || mediaType != SDPMediaTypesEnum.video)
            return;

        var observed = WebRtcIceDiagnostics.ExtractRtcpMetrics(packet, DateTime.UtcNow);
        if (observed.RttMs is null && observed.PacketLossPercent is null)
            return;

        lock (_telemetrySync)
        {
            if (observed.RttMs is double rttMs)
                _latestRtcpRttMs = rttMs;

            if (observed.PacketLossPercent is double lossPct)
                _latestRtcpLossPercent = lossPct;
        }
    }

    private async Task TryReportAdaptiveStatusAsync(AdaptiveQualityDecision decision)
    {
        if (IsDisposed || _sessionCts.IsCancellationRequested || _reportAdaptiveQualityAsync is null)
            return;

        try
        {
            var ack = Volatile.Read(ref _lastControllerAck);
            double? encMs;
            double? rttMs;
            double? lossPct;
            lock (_telemetrySync)
            {
                encMs = _latestEncodeMs;
                rttMs = _latestRtcpRttMs;
                lossPct = _latestRtcpLossPercent;
            }

            var status = new AdaptiveQualityStatusDto(
                SessionId: _sessionId,
                TargetWidth: decision.TargetWidth,
                TargetHeight: decision.TargetHeight,
                TargetFps: decision.TargetFps,
                TargetBitrateKbps: decision.TargetBitrateKbps,
                QuantizerIndex: decision.QuantizerIndex,
                AdaptationReason: decision.Reason,
                MeasuredEncodeMs: decision.SmoothedEncodeMs ?? encMs,
                MeasuredDecodeMs: decision.SmoothedDecodeMs ?? ack?.DecodeProcessingMs,
                MeasuredRttMs: decision.SmoothedRttMs ?? ack?.RttMs ?? rttMs,
                MeasuredPacketLossPercent: decision.SmoothedPacketLossPercent ?? ack?.PacketLossPercent ?? lossPct,
                KeyFramesRequested: Volatile.Read(ref _keyFramesRequested),
                IceRestartCount: Volatile.Read(ref _iceRestartCount),
                IsAdaptiveEnabled: _qualityConfig.EnableAdaptation,
                UpdatedAtUtc: DateTimeOffset.UtcNow);

            await _reportAdaptiveQualityAsync(status, _sessionCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore teardown cancellation.
        }
        catch (Exception ex)
        {
            _logWarning?.Invoke($"Unable to report adaptive quality status for session {_sessionId}: {ex.Message}");
        }
    }

    private bool RefreshObservedCandidatePair()
    {
        var observed = WebRtcIceDiagnostics.TryObserveSelectedCandidatePair(_peerConnection);
        if (observed is null)
            return false;

        var previous = Volatile.Read(ref _lastObservedPair);
        if (Equals(previous, observed))
            return false;

        Volatile.Write(ref _lastObservedPair, observed);
        return true;
    }

    private string? ObserveSelectedCandidateType()
    {
        RefreshObservedCandidatePair();
        return Volatile.Read(ref _lastObservedPair)?.LocalCandidateType;
    }

    private async Task TryReportStateAsync(string phase, string? selectedCandidateType, bool mediaVerified, string? detail)
    {
        CancellationToken token;
        try
        {
            if (IsDisposed || _sessionCts.IsCancellationRequested)
                return;
            token = _sessionCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            var policyLabel = _icePolicy == IceTransportPolicy.RelayOnly ? "relay" : "all";
            await _reportStateAsync(
                new WebRtcNegotiationStateDto(
                    _sessionId,
                    phase,
                    policyLabel,
                    selectedCandidateType,
                    mediaVerified,
                    detail,
                    DateTimeOffset.UtcNow),
                token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation during teardown.
        }
        catch (Exception ex)
        {
            _logWarning?.Invoke($"Unable to report WebRTC state '{phase}' for session {_sessionId}: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _peerConnection.onicecandidate -= OnLocalIceCandidate;
        _peerConnection.onicecandidateerror -= OnIceCandidateError;
        _peerConnection.onicegatheringstatechange -= OnIceGatheringStateChanged;
        _peerConnection.oniceconnectionstatechange -= OnIceConnectionStateChanged;
        _peerConnection.onconnectionstatechange -= OnConnectionStateChanged;
        _peerConnection.OnReceiveReport -= OnRtcpReceiveReport;
        if (_remoteAudioCodec is not null)
            _peerConnection.OnRtpPacketReceived -= OnRemoteAudioPacket;

        _latestFrameChannel.Writer.TryComplete();
        _remoteAudioChannel?.Writer.TryComplete();
        await _sessionCts.CancelAsync().ConfigureAwait(false);

        Task? capTask;
        Task? encTask;
        Task? audTask;
        Task? remoteAudTask;
        lock (_lifecycleSync)
        {
            capTask = _captureTask;
            encTask = _encodeSendTask;
            audTask = _audioTask;
            remoteAudTask = _remoteAudioTask;
        }

        var pending = new[] { capTask, encTask, audTask, remoteAudTask }.Where(t => t is not null).Cast<Task>().ToArray();
        if (pending.Length > 0)
        {
            var allTasks = Task.WhenAll(pending);
            var completed = await Task.WhenAny(allTasks, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
            if (completed != allTasks)
                _logWarning?.Invoke("WebRTC media tasks did not stop within 10 seconds; disposing after cancellation.");
        }

        try
        {
            if (!_peerConnection.IsClosed)
                _peerConnection.Close("Session terminated");
        }
        catch
        {
            // Ignore peer connection close exceptions on teardown.
        }

        if (_audioCaptureSource is not null)
        {
            try { await _audioCaptureSource.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _audioCodec?.Dispose();
        _remoteAudioCodec?.Dispose();
        if (_remoteAudioSink is not null)
        {
            try { await _remoteAudioSink.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _peerConnection.Dispose();
        _encoder.Dispose();
        _sessionCts.Dispose();
    }
}
