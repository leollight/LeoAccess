using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Ipc;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Media;
using LeoAccess.Media.Audio;
using LeoAccess.Media.WebRtc;
using LeoAccess.Media.Windows;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Bridges a controller WebRTC session to the local capture/input engine:
/// screen capture -> VP8 -> SIPSorcery peer connection, controller input -> Win32 SendInput.
/// One active session at a time (LEO ACCESS v1 model).
///
/// Control policy (Shared / Exclusive / Privacy Screen) is applied here because this is the only
/// component that owns both the Win32 input layer and the capture session on the Host.
/// </summary>
public sealed class AgentMediaBridge : IAsyncDisposable
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ControlStateTimeout = HostInputMonitor.DefaultExclusiveLeaseDuration;

    private readonly HttpClient _http;
    private readonly Func<string?> _accessToken;
    private readonly Func<AnswerDto, Task> _sendAnswer;
    private readonly Func<IceCandidateDto, Task> _sendIce;
    private readonly Func<HostCursorPositionDto, Task> _sendCursor;
    private readonly Func<WebRtcNegotiationStateDto, Task> _reportState;
    private readonly Func<AdaptiveQualityStatusDto, Task> _reportAdaptive;
    private readonly Func<ControlPolicyStateDto, Task> _reportPolicy;
    private readonly AgentLogger _log;
    private readonly HostInputController _inputAuthority;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly SemaphoreSlim _policyLock = new(1, 1);

    private WebRtcHostMediaSession? _session;
    private PrivacyScreenController? _privacyScreen;
    private readonly List<IceCandidateDto> _pendingIceCandidates = new();
    private CancellationTokenSource? _controlWatchdogCts;
    private CancellationTokenSource? _cursorHeartbeatCts;
    private Guid _sessionId;
    private long _sessionEpoch;
    private DevicePermission _permissions;
    private HostPhysicalPointerSample? _lastPointer;
    private volatile bool _controlActive;
    private volatile bool _webRtcHealthy;
    private volatile bool _privacyRequested;
    private ControlMode _controlMode = ControlMode.Shared;
    private long _lastAppliedPolicySequence = -1;
    private DateTimeOffset _lastControlStateUtc = DateTimeOffset.MinValue;

    public AgentMediaBridge(
        HttpClient http,
        Func<string?> accessToken,
        Func<AnswerDto, Task> sendAnswer,
        Func<IceCandidateDto, Task> sendIce,
        Func<HostCursorPositionDto, Task> sendCursor,
        Func<WebRtcNegotiationStateDto, Task> reportState,
        Func<AdaptiveQualityStatusDto, Task> reportAdaptive,
        Func<ControlPolicyStateDto, Task> reportPolicy,
        AgentLogger log)
    {
        _http = http;
        _accessToken = accessToken;
        _sendAnswer = sendAnswer;
        _sendIce = sendIce;
        _sendCursor = sendCursor;
        _reportState = reportState;
        _reportAdaptive = reportAdaptive;
        _reportPolicy = reportPolicy;
        _log = log;
        _inputAuthority = new HostInputController(log);
        _inputAuthority.PointerMoved += OnPhysicalPointerMoved;
        _inputAuthority.PhysicalActivity += OnPhysicalActivity;
        _inputAuthority.EmergencyReleaseWithReason += reason => _ = RestoreHostInputAfterEmergencyAsync(reason);
        _inputAuthority.LeaseExpired += reason => _ = RestoreHostInputAfterEmergencyAsync(reason);
        _privacyScreen = new PrivacyScreenController(log);
    }

    public Guid? ActiveSessionId => _sessionId == Guid.Empty ? null : _sessionId;

    public bool ControlActive => _controlActive;

    /// <summary>Asks the active Host media session to emit a fresh key frame after a decode stall.</summary>
    public void RequestKeyFrame(string reason)
    {
        var session = _session;
        if (session is { IsDisposed: false })
        {
            try { session.RequestRecoveryKeyFrame(reason); } catch { }
        }
    }
    public bool WebRtcHealthy => _webRtcHealthy;
    public event Action<bool>? WebRtcHealthyChanged;

    public async Task AuthoriseAsync(SessionGrantPayload grant)
    {
        await _lock.WaitAsync();
        try
        {
            if (_sessionId != Guid.Empty && _sessionId != grant.SessionId)
                await TeardownLockedAsync();

            _sessionId = grant.SessionId;
            _permissions = grant.GrantedPermissions;
            _inputAuthority.BeginSession(grant.SessionId, grant.GrantedPermissions);
            _controlActive = false;
            _privacyRequested = false;
            _controlMode = ControlMode.Shared;
            Interlocked.Exchange(ref _lastAppliedPolicySequence, -1);
            _lastControlStateUtc = DateTimeOffset.UtcNow;
            _lastPointer = _inputAuthority.LastPointer ?? _inputAuthority.GetCurrentPointer();
            StartCursorHeartbeat();
            StartControlWatchdog();
            _log.Info($"Media session {grant.SessionId} authorised (permissions={grant.GrantedPermissions}).");
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task HandleOfferAsync(OfferDto offer)
    {
        // Fetch ICE before taking the media lock. RevokeAsync/DisposeAsync must not
        // wait for the HTTP request; the answer/ICE handlers still serialize on the lock.
        var offerEpoch = Volatile.Read(ref _sessionEpoch);
        var iceConfig = await FetchIceConfigAsync(offer.SessionId);

        await _lock.WaitAsync();
        try
        {
            if (offerEpoch != Volatile.Read(ref _sessionEpoch))
            {
                _log.Info($"WebRTC offer for session {offer.SessionId} ignored: it raced a session teardown.");
                return;
            }
            if (_sessionId == Guid.Empty || _sessionId != offer.SessionId)
            {
                _log.Info($"WebRTC offer for session {offer.SessionId} ignored: no active session grant.");
                return;
            }

            // Never stream the desktop without ViewScreen permission. This closes the
            // control-only/camera-only offer path that previously leaked the screen.
            if ((_permissions & DevicePermission.ViewScreen) == 0)
            {
                _log.Info($"WebRTC offer for session {offer.SessionId} ignored: ViewScreen permission is not granted.");
                return;
            }

            var offerFingerprint = WebRtcSdpFingerprint.ExtractSha256(offer.Sdp);
            if (_session is not null
                && WebRtcSdpFingerprint.RequiresRecreation(_session.RemoteFingerprint, offerFingerprint))
            {
                _log.Info($"WebRTC DTLS fingerprint changed for session {offer.SessionId}; recreating the media session.");
                await _session.DisposeAsync();
                _session = null;
            }

            if (_session is null)
            {
                var relayOnly = string.Equals(iceConfig.IceTransportPolicy, "relay", StringComparison.OrdinalIgnoreCase);
                var captureManager = new CaptureManager(CaptureManager.CreateDefaultWindowsProviders());

                IAudioCaptureSource? audioSource = null;
                if (_permissions.HasFlag(DevicePermission.AudioAccess))
                {
                    // The session Audio control must stream the Host's system playback so
                    // movies, calls and notifications are heard on the Controller. WASAPI
                    // loopback also emits continuously from the moment it starts, so audio
                    // is live immediately instead of waiting for a microphone to pick up
                    // room sound. Only fall back to the microphone when the Host has no
                    // render endpoint at all.
                    try
                    {
                        var loopback = new WasapiLoopbackCaptureSource();
                        if (loopback.IsSupported())
                        {
                            audioSource = loopback;
                            // The Host microphone is part of the session Audio permission.
                            // It must not depend on CameraAccess: operators need to hear the
                            // person at the Host immediately on connect even when the camera
                            // was never opened.
                            try
                            {
                                var microphone = new WasapiMicrophoneCaptureSource();
                                if (microphone.IsSupported())
                                {
                                    audioSource = new MixedAudioCaptureSource(loopback, microphone);
                                    _log.Info("Host audio: mixing WASAPI loopback with the Host microphone.");
                                }
                                else
                                {
                                    _log.Warn("Host microphone is unavailable; streaming system audio only.");
                                    await microphone.DisposeAsync();
                                }
                            }
                            catch (Exception ex)
                            {
                                _log.Warn($"Host microphone capture is unavailable; streaming system audio only: {ex.Message}");
                            }
                        }
                        else
                        {
                            _log.Warn("No default Windows playback endpoint is available for system audio; using the Host microphone.");
                            await loopback.DisposeAsync();
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Warn($"System audio capture is unavailable: {ex.Message}");
                    }

                    if (audioSource is null)
                    {
                        try
                        {
                            audioSource = new WasapiMicrophoneCaptureSource();
                        }
                        catch (Exception ex)
                        {
                            _log.Warn($"Host microphone capture is unavailable: {ex.Message}");
                        }
                    }
                }

                try
                {
                    _session = new WebRtcHostMediaSession(
                        offer.SessionId,
                        iceConfig,
                        relayOnly ? IceTransportPolicy.RelayOnly : IceTransportPolicy.All,
                        // Desktop text needs native-ish resolution to stay readable. The old
                        // 800x450/Q58 profile was then upscaled on the Controller, which made
                        // every character soft and broken. Start at 1080p, never drop below
                        // 720p, and let adaptive quality raise/lower the bitrate (and only
                        // step resolution down when the network genuinely cannot carry it).
                        new MediaQualityConfigDto(
                            MaxWidth: 1920,
                            MaxHeight: 1080,
                            MinWidth: 1280,
                            MinHeight: 720,
                            MinFps: 15,
                            TargetFps: 30,
                            MinBitrateKbps: 2500,
                            MaxBitrateKbps: 12000,
                            EnableAdaptation: true),
                        new CaptureOptions(MonitorIndex: 0, TargetFps: 30, IncludeCursor: true),
                        captureManager,
                        sendAnswerAsync: (answer, _) => _sendAnswer(answer),
                        sendIceCandidateAsync: (candidate, _) => _sendIce(candidate),
                        reportStateAsync: async (state, ct) =>
                        {
                            if (string.Equals(state.Phase, "failed", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(state.Phase, "closed", StringComparison.OrdinalIgnoreCase))
                            {
                                _inputAuthority.SetExclusive(false);
                                _controlMode = ControlMode.Shared;
                                _controlActive = false;
                                _privacyRequested = false;
                                _webRtcHealthy = false;
                                try { WebRtcHealthyChanged?.Invoke(false); } catch { }
                                try
                                {
                                    if (_privacyScreen is not null)
                                        _ = _privacyScreen.DisableAsync();
                                }
                                catch { }
                            }
                            var healthy = string.Equals(state.Phase, "Connected", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(state.Phase, "HostTransmitting", StringComparison.OrdinalIgnoreCase);
                            if (healthy != _webRtcHealthy)
                            {
                                _webRtcHealthy = healthy;
                                try { WebRtcHealthyChanged?.Invoke(healthy); } catch { }
                            }
                            await _reportState(state);
                        },
                        reportAdaptiveQualityAsync: (status, _) => _reportAdaptive(status),
                        logInfo: message => _log.Info($"[WebRTC] {message}"),
                        logWarning: message => _log.Warn($"[WebRTC] {message}"),
                        audioCaptureSource: audioSource,
                        enableAudioTrack: audioSource is not null,
                        grantedPermissions: _permissions,
                        remoteAudioPlaybackSink: _permissions.HasFlag(DevicePermission.AudioAccess)
                            ? new WasapiAudioPlaybackSink()
                            : null);
                }
                catch
                {
                    if (audioSource is not null)
                    {
                        try { await audioSource.DisposeAsync(); } catch { }
                    }
                    throw;
                }

                _log.Info($"WebRTC session {offer.SessionId} created (relayOnly={relayOnly}, audio={audioSource is not null}).");
                RefreshCaptureMonitor();
            }

            await _session.ApplyRemoteOfferAndCreateAnswerAsync(offer.Sdp);
            await FlushPendingIceCandidatesLockedAsync(offer.SessionId);
            _log.Info($"Answered WebRTC offer for session {offer.SessionId}.");
        }
        catch (ObjectDisposedException)
        {
            // Expected when the offer races a session teardown/replacement.
        }
        catch (OperationCanceledException)
        {
            // Expected during Agent shutdown.
        }
        catch (Exception ex)
        {
            _log.Warn($"Failed handling WebRTC offer: {ex.Message}");
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task AddIceCandidateAsync(IceCandidateDto candidate)
    {
        // The offer handler now fetches ICE before taking this lock, so trickled
        // candidates only wait for local SDP/session work.
        await _lock.WaitAsync();
        try
        {
            var session = _session;
            if (session is null)
            {
                if (_pendingIceCandidates.Count < 128)
                    _pendingIceCandidates.Add(candidate);
                return;
            }
            if (candidate.SessionId != _sessionId)
                return;
            try
            {
                await session.AddRemoteIceCandidateAsync(candidate);
            }
            catch (Exception ex)
            {
                _log.Warn($"Failed adding ICE candidate: {ex.Message}");
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public void HandleRemoteInput(RemoteInputEventDto input)
    {
        if (input.SessionId != _sessionId)
            return;

        // View Only is Controller-side, but a racing click or a coalesced pointer flush
        // must never move the Host cursor after control has been released. ReleaseAll is
        // always allowed so held keys/buttons are cleared.
        if (!_controlActive && input.Kind != RemoteInputEventKind.ReleaseAll)
            return;

        if (!_inputAuthority.TryEnqueue(input))
            _log.Warn("Remote input event rejected by the input authority (permission or rate limit).");
    }

    /// <summary>
    /// Applies the Controller's selected policy. The Host acknowledgement is sent only after the
    /// input hook and privacy overlay have actually entered the requested state.
    /// </summary>
    public async Task ApplyRemoteControlStateAsync(RemoteControlStateDto state)
    {
        if (state is null || state.SessionId == Guid.Empty || state.SessionId != _sessionId)
            return;

        var requestedSequence = state.PolicySequence;
        if (requestedSequence is long beforeLockSequence
            && beforeLockSequence < Interlocked.Read(ref _lastAppliedPolicySequence))
            return;

        if (!string.IsNullOrWhiteSpace(state.EmergencyShortcut))
            _inputAuthority.SetEmergencyShortcut(state.EmergencyShortcut);

        var requestedEffectiveMode = state.ControlActive ? state.Mode : ControlMode.Shared;
        var exclusiveRequested = requestedEffectiveMode == ControlMode.Exclusive;

        await _policyLock.WaitAsync();
        try
        {
            var appliedSequence = Interlocked.Read(ref _lastAppliedPolicySequence);
            if (requestedSequence is long lockedSequence && lockedSequence < appliedSequence)
                return;

            if (requestedSequence is long acceptedSequence)
                Interlocked.Exchange(ref _lastAppliedPolicySequence, acceptedSequence);

            _lastControlStateUtc = DateTimeOffset.UtcNow;

            var error = (string?)null;
            var exclusiveEnforced = false;
            var privacyActive = false;

            try
            {
                exclusiveEnforced = exclusiveRequested
                    ? _inputAuthority.SetExclusive(true)
                    : !_inputAuthority.SetExclusive(false) && _inputAuthority.IsExclusive;
                if (!exclusiveRequested)
                    exclusiveEnforced = false;

                if (exclusiveRequested && !exclusiveEnforced)
                    error = "Exclusive Control is unavailable: the Host input authority is not installed.";

                var hasInputPermission = _permissions.HasFlag(DevicePermission.ControlMouse)
                    || _permissions.HasFlag(DevicePermission.ControlKeyboard);

                // Privacy must be turned OFF on every path that is not a fully enforced,
                // permissioned Exclusive request. Otherwise releasing Exclusive can leave
                // the physical display covered by a stale privacy overlay.
                if (state.PrivacyScreenEnabled && exclusiveEnforced && hasInputPermission)
                {
                    var result = await _privacyScreen!.EnableAsync();
                    privacyActive = result.Active;
                    if (!result.Success)
                        error = AppendError(error, result.Error ?? "Host Privacy Screen could not be enabled.");
                }
                else
                {
                    if (state.PrivacyScreenEnabled && !exclusiveEnforced)
                        error = AppendError(error, "Host Privacy Screen requires Exclusive Control, which could not be established.");
                    if (state.PrivacyScreenEnabled && !hasInputPermission)
                        error = AppendError(error, "Host Privacy Screen is unavailable: remote control permission is missing.");
                    await _privacyScreen!.DisableAsync();
                }
            }
            catch (Exception ex)
            {
                error = AppendError(error, ex.Message);
                try { _privacyScreen?.Dispose(); } catch { }
                _privacyScreen = new PrivacyScreenController(_log);
            }

            // Report the ACTUAL enforced mode, never an unconfirmed request.
            var confirmedMode = exclusiveRequested && exclusiveEnforced
                ? ControlMode.Exclusive
                : ControlMode.Shared;
            _controlMode = confirmedMode;
            _privacyRequested = privacyActive;
            _controlActive = state.ControlActive;

            try
            {
                _session?.SetAudioEnabled(state.AudioEnabled && _permissions.HasFlag(DevicePermission.AudioAccess));
            }
            catch (Exception ex)
            {
                _log.Warn($"Audio toggle failed for session {state.SessionId}: {ex.Message}");
            }

            if (_controlActive && state.SessionId == _sessionId)
                await SendLastPointerAsync(state.SessionId);

            await ReportPolicyAsync(
                state.SessionId,
                confirmedMode,
                _controlActive,
                exclusiveEnforced,
                privacyActive,
                error,
                Interlocked.Read(ref _lastAppliedPolicySequence));
        }
        finally
        {
            _policyLock.Release();
        }
    }

    /// <summary>
    /// Publishes the Host's authoritative post-reconnect policy. The Controller uses this
    /// to resync its local control state when the signalling channel was re-established.
    /// </summary>
    public async Task PublishCurrentPolicyStateAsync(Guid sessionId)
    {
        if (sessionId == Guid.Empty || sessionId != _sessionId)
            return;

        var acquired = await _policyLock.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            _inputAuthority.SetExclusive(false);
            _controlActive = false;
            _controlMode = ControlMode.Shared;
            _privacyRequested = false;
            if (_privacyScreen is not null)
                await _privacyScreen.DisableAsync();
            await ReportPolicyAsync(
                sessionId,
                ControlMode.Shared,
                controlActive: false,
                exclusiveEnforced: false,
                privacyScreenActive: false,
                error: "Signalling reconnected; Host control state reset for resynchronisation.",
                policySequence: Interlocked.Read(ref _lastAppliedPolicySequence));
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not publish post-reconnect policy state: {ex.Message}");
        }
        finally
        {
            if (acquired)
                _policyLock.Release();
        }
    }

    /// <summary>
    /// Restores physical Host input and the physical display immediately when the signalling
    /// connection drops. This is faster and more reliable than waiting for the controller heartbeat.
    /// </summary>
    public void OnSignallingDisconnected()
    {
        try
        {
            _inputAuthority.SetExclusive(false);
        }
        catch
        {
        }

        try
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (_privacyScreen is not null)
                        await _privacyScreen.DisableAsync();
                }
                catch
                {
                    // Best-effort restore; never block the SignalR callback.
                }
            });
        }
        catch
        {
        }

        _controlActive = false;
        _privacyRequested = false;
        _controlMode = ControlMode.Shared;
    }

    public async Task RevokeAsync(Guid sessionId)
    {
        await _lock.WaitAsync();
        try
        {
            if (sessionId == _sessionId)
                await TeardownLockedAsync();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Stops desktop capture/encoding for a Controller-side disconnect without revoking the
    /// session grant. A Controller that rejoins within the grace window can send a fresh
    /// offer and recreate the peer using the retained permissions.
    /// </summary>
    public async Task SuspendAsync(Guid sessionId)
    {
        await _lock.WaitAsync();
        try
        {
            if (sessionId != _sessionId)
                return;

            _pendingIceCandidates.Clear();
            _inputAuthority.SetExclusive(false);
            _controlActive = false;
            _controlMode = ControlMode.Shared;
            _privacyRequested = false;
            _webRtcHealthy = false;

            try
            {
                await _policyLock.WaitAsync();
                try
                {
                    if (_privacyScreen is not null)
                        await _privacyScreen.DisableAsync();
                }
                finally
                {
                    _policyLock.Release();
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"Privacy-screen suspend failed: {ex.Message}");
            }

            if (_session is not null)
            {
                await _session.DisposeAsync();
                _session = null;
            }

            // Invalidate work captured for the previous peer while keeping _sessionId and
            // _permissions alive for the Controller's rejoin offer.
            Interlocked.Increment(ref _sessionEpoch);
        }
        catch (Exception ex)
        {
            _log.Warn($"Media suspend error: {ex.Message}");
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task FlushPendingIceCandidatesLockedAsync(Guid sessionId)
    {
        if (_session is null || _pendingIceCandidates.Count == 0)
            return;

        var pending = _pendingIceCandidates
            .Where(candidate => candidate.SessionId == sessionId)
            .ToList();
        _pendingIceCandidates.RemoveAll(candidate => candidate.SessionId == sessionId);

        foreach (var candidate in pending)
        {
            try
            {
                await _session.AddRemoteIceCandidateAsync(candidate);
            }
            catch (Exception ex)
            {
                _log.Warn($"Failed adding buffered ICE candidate: {ex.Message}");
            }
        }
    }

    private async Task TeardownLockedAsync()
    {
        try
        {
            _pendingIceCandidates.Clear();
            StopControlWatchdog();
            StopCursorHeartbeat();
            _inputAuthority.SetExclusive(false);
            _inputAuthority.RevokeSession();
            _lastPointer = null;
            await _policyLock.WaitAsync();
            try
            {
                if (_privacyScreen is not null)
                    await _privacyScreen.DisableAsync();
            }
            finally
            {
                _policyLock.Release();
            }

            if (_session is not null)
            {
                await _session.DisposeAsync();
                _session = null;
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Media teardown error: {ex.Message}");
        }
        finally
        {
            _sessionId = Guid.Empty;
            _permissions = DevicePermission.None;
            _controlActive = false;
            _privacyRequested = false;
            _controlMode = ControlMode.Shared;
            Interlocked.Exchange(ref _lastAppliedPolicySequence, -1);
            Interlocked.Increment(ref _sessionEpoch);
        }
    }

    private async Task RestoreHostInputAfterEmergencyAsync(string reason)
    {
        // Always release local input suppression immediately BEFORE waiting on any lock.
        try { _inputAuthority.SetExclusive(false); } catch { }
        _controlActive = false;
        _privacyRequested = false;
        _controlMode = ControlMode.Shared;

        var acquired = false;
        try
        {
            acquired = await _policyLock.WaitAsync(TimeSpan.FromSeconds(2));
            _log.Warn($"Host emergency/fail-safe release: {reason}");
            _inputAuthority.SetExclusive(false);
            if (_privacyScreen is not null)
                await _privacyScreen.DisableAsync();
            _controlActive = false;
            _privacyRequested = false;
            _controlMode = ControlMode.Shared;
            if (_sessionId != Guid.Empty)
            {
                await ReportPolicyAsync(
                    _sessionId,
                    ControlMode.Shared,
                    controlActive: false,
                    exclusiveEnforced: false,
                    privacyScreenActive: false,
                    error: reason,
                    policySequence: Interlocked.Read(ref _lastAppliedPolicySequence));
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Host emergency release cleanup encountered an error: {ex.Message}");
        }
        finally
        {
            if (acquired)
                _policyLock.Release();
        }
    }

    private void StartCursorHeartbeat()
    {
        StopCursorHeartbeat();
        var sessionId = _sessionId;
        if (sessionId == Guid.Empty)
            return;

        _cursorHeartbeatCts = new CancellationTokenSource();
        var token = _cursorHeartbeatCts.Token;
        _log.Info($"Host cursor heartbeat starting for session {sessionId}.");
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            try
            {
                // Seed the Controller immediately; the Host's SessionAuthorised can arrive before the
                // Controller has joined the session group, so the constructor-time sample is not enough.
                await SendLastPointerAsync(sessionId);
                while (await timer.WaitForNextTickAsync(token))
                {
                    if (sessionId != _sessionId || _sessionId == Guid.Empty)
                        break;
                    RefreshCaptureMonitor();
                    await SendLastPointerAsync(sessionId);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _log.Warn($"Host cursor heartbeat stopped: {ex.Message}");
            }
        }, token);
    }

    private async Task SendLastPointerAsync(Guid sessionId)
    {
        var pointer = _lastPointer ?? _inputAuthority.GetCurrentPointer();
        if (pointer is null)
            return;

        _lastPointer = pointer;
        // Privacy Mode replaces the Host system cursor with a blank image, so the cursor
        // composited into the captured desktop is no longer visible to the Controller.
        // Report it as hidden; the Controller then keeps its own pointer visible for aiming.
        var cursorVisible = pointer.Visible && !_privacyRequested;
        // CapturedAtUtc is the freshness of this heartbeat, not the time the pointer last
        // moved. A stationary Host pointer must remain visible instead of expiring after
        // the first few seconds of the session. The original movement time is preserved
        // in LastPhysicalInputUtc for diagnostics.
        await SendCursorSafeAsync(new HostCursorPositionDto(
            sessionId,
            pointer.NormalizedX,
            pointer.NormalizedY,
            cursorVisible,
            DateTimeOffset.UtcNow,
            pointer.CapturedAtUtc));
    }

    private void StopCursorHeartbeat()
    {
        try
        {
            _cursorHeartbeatCts?.Cancel();
            _cursorHeartbeatCts?.Dispose();
        }
        catch
        {
        }
        finally
        {
            _cursorHeartbeatCts = null;
        }
    }

    private void RefreshCaptureMonitor()
    {
        try
        {
            _inputAuthority.UpdateCaptureMonitor(Win32MonitorEnumerator.ResolveMonitor(0));
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not update the cursor capture monitor: {ex.Message}");
        }
    }

    private void OnPhysicalPointerMoved(HostPhysicalPointerSample sample)
    {
        // The cursor itself is inside the captured video. Keep only the latest sample for the
        // low-rate diagnostics heartbeat; never put mouse movement on a hub telemetry queue.
        _lastPointer = sample;
    }

    private void OnPhysicalActivity(DateTimeOffset when)
    {
        _ = when;
    }

    private async Task SendCursorSafeAsync(HostCursorPositionDto cursor)
    {
        try
        {
            await _sendCursor(cursor);
        }
        catch (Exception ex)
        {
            _log.Warn($"Host cursor send failed: {ex.Message}");
        }
    }

    private void StartControlWatchdog()
    {
        StopControlWatchdog();
        _controlWatchdogCts = new CancellationTokenSource();
        var token = _controlWatchdogCts.Token;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(token))
                {
                    if (!_controlActive && !_privacyRequested && !_inputAuthority.IsExclusive)
                        continue;
                    if (DateTimeOffset.UtcNow - _lastControlStateUtc < ControlStateTimeout)
                        continue;

                    // Immediately release input hooks BEFORE taking _policyLock so a blocked lock
                    // can never keep the Host trapped in Exclusive Control.
                    _inputAuthority.SetExclusive(false);
                    _controlActive = false;
                    _controlMode = ControlMode.Shared;

                    var acquired = await _policyLock.WaitAsync(TimeSpan.FromSeconds(2), token);
                    try
                    {
                        _log.Warn("Controller control-state lease timed out; restoring Host input and display.");
                        _inputAuthority.SetExclusive(false);
                        if (_privacyScreen is not null)
                            await _privacyScreen.DisableAsync();
                        _controlActive = false;
                        _privacyRequested = false;
                        _controlMode = ControlMode.Shared;
                        if (_sessionId != Guid.Empty)
                        {
                            await ReportPolicyAsync(
                                _sessionId,
                                ControlMode.Shared,
                                controlActive: false,
                                exclusiveEnforced: false,
                                privacyScreenActive: false,
                                error: "Controller control-state lease timed out; Host input and display were restored.",
                                policySequence: Interlocked.Read(ref _lastAppliedPolicySequence));
                        }
                    }
                    finally
                    {
                        if (acquired)
                            _policyLock.Release();
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _log.Warn($"Control watchdog stopped: {ex.Message}");
            }
        }, token);
    }

    private void StopControlWatchdog()
    {
        try
        {
            _controlWatchdogCts?.Cancel();
            _controlWatchdogCts?.Dispose();
        }
        catch
        {
        }
        finally
        {
            _controlWatchdogCts = null;
        }
    }

    private async Task ReportPolicyAsync(
        Guid sessionId,
        ControlMode mode,
        bool controlActive,
        bool exclusiveEnforced,
        bool privacyScreenActive,
        string? error,
        long? policySequence = null)
    {
        try
        {
            await _reportPolicy(new ControlPolicyStateDto(
                sessionId,
                mode,
                controlActive,
                exclusiveEnforced,
                privacyScreenActive,
                error,
                DateTimeOffset.UtcNow,
                policySequence));
        }
        catch (Exception ex)
        {
            _log.Warn($"Failed to report control policy state: {ex.Message}");
        }
    }

    private static string AppendError(string? current, string next)
        => string.IsNullOrWhiteSpace(current) ? next : $"{current} {next}";

    public async Task<IceServerConfigDto> FetchIceConfigAsync(Guid sessionId)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        cts.CancelAfter(TimeSpan.FromSeconds(6));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/sessions/{sessionId}/ice-config");
        var token = _accessToken();
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await _http.SendAsync(request, cts.Token);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new InvalidOperationException(
                $"Failed to fetch ICE configuration for session {sessionId} (HTTP {(int)response.StatusCode}): {body}");
        }

        return await response.Content.ReadFromJsonAsync<IceServerConfigDto>(WebJson)
            ?? throw new InvalidOperationException("Backend returned empty ICE configuration.");
    }

    public async ValueTask DisposeAsync()
    {
        await _lock.WaitAsync();
        try
        {
            await TeardownLockedAsync();
        }
        finally
        {
            _lock.Release();
            await _inputAuthority.DisposeAsync();
            _privacyScreen?.Dispose();
            _policyLock.Dispose();
            _lock.Dispose();
        }
    }
}
