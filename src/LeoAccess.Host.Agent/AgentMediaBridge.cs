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
using LeoAccess.Media.Input;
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
    private static readonly TimeSpan ControlStateTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly Func<string?> _accessToken;
    private readonly Func<AnswerDto, Task> _sendAnswer;
    private readonly Func<IceCandidateDto, Task> _sendIce;
    private readonly Func<HostCursorPositionDto, Task> _sendCursor;
    private readonly Func<WebRtcNegotiationStateDto, Task> _reportState;
    private readonly Func<AdaptiveQualityStatusDto, Task> _reportAdaptive;
    private readonly Func<ControlPolicyStateDto, Task> _reportPolicy;
    private readonly AgentLogger _log;
    private readonly RemoteInputSessionGuard _input;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly SemaphoreSlim _policyLock = new(1, 1);

    private WebRtcHostMediaSession? _session;
    private HostInputMonitor? _inputMonitor;
    private PrivacyScreenController? _privacyScreen;
    private CancellationTokenSource? _controlWatchdogCts;
    private CancellationTokenSource? _cursorHeartbeatCts;
    private Guid _sessionId;
    private DevicePermission _permissions;
    private HostPhysicalPointerSample? _lastPointer;
    private volatile bool _controlActive;
    private volatile bool _privacyRequested;
    private ControlMode _controlMode = ControlMode.Shared;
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
        _input = new RemoteInputSessionGuard(new Win32SendInputExecutor());
        _privacyScreen = new PrivacyScreenController(log);
    }

    public Guid? ActiveSessionId => _sessionId == Guid.Empty ? null : _sessionId;

    public bool ControlActive => _controlActive;

    public async Task AuthoriseAsync(SessionGrantPayload grant)
    {
        await _lock.WaitAsync();
        try
        {
            if (_sessionId != Guid.Empty && _sessionId != grant.SessionId)
                await TeardownLockedAsync();

            _sessionId = grant.SessionId;
            _permissions = grant.GrantedPermissions;
            _input.BeginSession(grant.SessionId, grant.GrantedPermissions);
            _controlActive = false;
            _privacyRequested = false;
            _controlMode = ControlMode.Shared;
            _lastControlStateUtc = DateTimeOffset.UtcNow;
            StartHostInputMonitor();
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
        await _lock.WaitAsync();
        try
        {
            if (_sessionId == Guid.Empty)
                _sessionId = offer.SessionId;

            if (_sessionId != offer.SessionId)
                return;

            if (_session is null)
            {
                var iceConfig = await FetchIceConfigAsync(offer.SessionId);
                var relayOnly = string.Equals(iceConfig.IceTransportPolicy, "relay", StringComparison.OrdinalIgnoreCase);
                var captureManager = new CaptureManager(CaptureManager.CreateDefaultWindowsProviders());

                IAudioCaptureSource? audioSource = null;
                if (_permissions.HasFlag(DevicePermission.AudioAccess))
                {
                    try
                    {
                        audioSource = new WasapiLoopbackCaptureSource();
                    }
                    catch (Exception ex)
                    {
                        _log.Warn($"System audio capture is unavailable: {ex.Message}");
                    }
                }

                try
                {
                    _session = new WebRtcHostMediaSession(
                        offer.SessionId,
                        iceConfig,
                        relayOnly ? IceTransportPolicy.RelayOnly : IceTransportPolicy.All,
                        new MediaQualityConfigDto(
                            MaxWidth: 1920,
                            MaxHeight: 1080,
                            MinWidth: 1280,
                            MinHeight: 720,
                            MinFps: 10,
                            TargetFps: 30,
                            MinBitrateKbps: 1500,
                            MaxBitrateKbps: 8000),
                        new CaptureOptions(MonitorIndex: 0, TargetFps: 30, IncludeCursor: false),
                        captureManager,
                        sendAnswerAsync: (answer, _) => _sendAnswer(answer),
                        sendIceCandidateAsync: (candidate, _) => _sendIce(candidate),
                        reportStateAsync: (state, _) => _reportState(state),
                        reportAdaptiveQualityAsync: (status, _) => _reportAdaptive(status),
                        logInfo: message => _log.Info($"[WebRTC] {message}"),
                        logWarning: message => _log.Warn($"[WebRTC] {message}"),
                        audioCaptureSource: audioSource,
                        enableAudioTrack: audioSource is not null,
                        grantedPermissions: _permissions);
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
            _log.Info($"Answered WebRTC offer for session {offer.SessionId}.");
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
        // The offer handler holds this lock while it fetches the ICE configuration over HTTP and applies
        // the remote SDP. Taking the lock here makes controllers' trickled candidates wait for that work
        // instead of being dropped while _session is still null (which stalled ICE at "checking" forever).
        await _lock.WaitAsync();
        try
        {
            var session = _session;
            if (session is null || candidate.SessionId != _sessionId)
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
        if (!_input.TryEnqueue(input))
            _log.Warn("Remote input event rejected by the session guard (permission or rate limit).");
    }

    /// <summary>
    /// Applies the Controller's selected policy. The Host acknowledgement is sent only after the
    /// input hook and privacy overlay have actually entered the requested state.
    /// </summary>
    public async Task ApplyRemoteControlStateAsync(RemoteControlStateDto state)
    {
        if (state is null || state.SessionId == Guid.Empty || state.SessionId != _sessionId)
            return;

        await _policyLock.WaitAsync();
        try
        {
            _lastControlStateUtc = DateTimeOffset.UtcNow;

            var effectiveMode = state.ControlActive ? state.Mode : ControlMode.Shared;
            var exclusiveRequested = effectiveMode == ControlMode.Exclusive;
            var error = (string?)null;
            var exclusiveEnforced = false;
            var privacyActive = false;

            try
            {
                _inputMonitor?.SetExclusive(exclusiveRequested);
                exclusiveEnforced = !exclusiveRequested || _inputMonitor?.IsExclusive == true;
                if (exclusiveRequested && !exclusiveEnforced)
                    error = "Exclusive Control is unavailable: the Host input hook is not installed.";

                if (exclusiveRequested
                    && exclusiveEnforced
                    && state.ControlActive
                    && state.PrivacyScreenEnabled)
                {
                    var result = await _privacyScreen!.EnableAsync();
                    privacyActive = result.Active;
                    if (!result.Success)
                        error = AppendError(error, result.Error ?? "Host Privacy Screen could not be enabled.");
                }
                else
                {
                    await _privacyScreen!.DisableAsync();
                }
            }
            catch (Exception ex)
            {
                error = AppendError(error, ex.Message);
                try { _privacyScreen?.Dispose(); } catch { }
                _privacyScreen = new PrivacyScreenController(_log);
            }

            _controlMode = effectiveMode;
            _privacyRequested = state.ControlActive && privacyActive;
            _controlActive = state.ControlActive;

            await ReportPolicyAsync(
                state.SessionId,
                _controlMode,
                _controlActive,
                exclusiveEnforced,
                privacyActive,
                error);
        }
        finally
        {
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
            _inputMonitor?.SetExclusive(false);
        }
        catch
        {
        }

        try
        {
            _privacyScreen?.DisableAsync().Wait(TimeSpan.FromSeconds(2));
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

    private async Task TeardownLockedAsync()
    {
        try
        {
            StopControlWatchdog();
            StopHostInputMonitor();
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

            _input.RevokeSession();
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
        }
    }

    private void StartHostInputMonitor()
    {
        StopHostInputMonitor();
        if (_sessionId == Guid.Empty || !_permissions.HasFlag(DevicePermission.ViewScreen))
            return;

        try
        {
            var monitor = new HostInputMonitor(Win32MonitorEnumerator.ResolveMonitor(0));
            if (!monitor.IsInstalled)
            {
                _log.Warn("Host input hook did not install; exclusive control and source-aware cursor tracking are unavailable.");
                monitor.Dispose();
                return;
            }

            monitor.PhysicalPointerMoved += OnPhysicalPointerMoved;
            monitor.PhysicalActivity += OnPhysicalActivity;
            _inputMonitor = monitor;
            _lastPointer = monitor.LastSample ?? monitor.GetCurrentSample();
            _log.Info($"Host input hook installed; installed={monitor.IsInstalled}; initialPointer={(monitor.LastSample is null ? "none" : "available")}.");
            StartCursorHeartbeat();
        }
        catch (Exception ex)
        {
            _log.Warn($"Host input monitor unavailable: {ex.Message}");
        }
    }

    private void StopHostInputMonitor()
    {
        StopCursorHeartbeat();
        var monitor = _inputMonitor;
        _inputMonitor = null;
        if (monitor is null)
            return;

        monitor.PhysicalPointerMoved -= OnPhysicalPointerMoved;
        monitor.PhysicalActivity -= OnPhysicalActivity;
        try { monitor.Dispose(); } catch { }
        _lastPointer = null;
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
        var pointer = _lastPointer ?? _inputMonitor?.GetCurrentSample();
        if (pointer is null)
            return;

        _lastPointer = pointer;
        await SendCursorSafeAsync(new HostCursorPositionDto(
            sessionId,
            pointer.NormalizedX,
            pointer.NormalizedY,
            pointer.Visible,
            pointer.CapturedAtUtc,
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
            _inputMonitor?.UpdateCaptureMonitor(Win32MonitorEnumerator.ResolveMonitor(0));
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not update the cursor capture monitor: {ex.Message}");
        }
    }

    private void OnPhysicalPointerMoved(HostPhysicalPointerSample sample)
    {
        _lastPointer = sample;
        var sessionId = _sessionId;
        if (sessionId == Guid.Empty)
            return;

        _ = SendCursorSafeAsync(new HostCursorPositionDto(
            sessionId,
            sample.NormalizedX,
            sample.NormalizedY,
            sample.Visible,
            sample.CapturedAtUtc,
            sample.CapturedAtUtc));
    }

    private void OnPhysicalActivity(DateTimeOffset when)
    {
        var sessionId = _sessionId;
        var pointer = _lastPointer;
        if (sessionId == Guid.Empty || pointer is null)
            return;

        _ = SendCursorSafeAsync(new HostCursorPositionDto(
            sessionId,
            pointer.NormalizedX,
            pointer.NormalizedY,
            pointer.Visible,
            pointer.CapturedAtUtc,
            when));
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
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            try
            {
                while (await timer.WaitForNextTickAsync(token))
                {
                    if (!_controlActive && !_privacyRequested)
                        continue;
                    if (DateTimeOffset.UtcNow - _lastControlStateUtc < ControlStateTimeout)
                        continue;

                    await _policyLock.WaitAsync(token);
                    try
                    {
                        if (!_controlActive && !_privacyRequested)
                            continue;
                        if (DateTimeOffset.UtcNow - _lastControlStateUtc < ControlStateTimeout)
                            continue;

                        _log.Warn("Controller control-state heartbeat timed out; restoring Host input and display.");
                        _inputMonitor?.SetExclusive(false);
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
                                error: "Controller control-state heartbeat timed out; Host input and display were restored.");
                        }
                    }
                    finally
                    {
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
        string? error)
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
                DateTimeOffset.UtcNow));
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
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/sessions/{sessionId}/ice-config");
        var token = _accessToken();
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await _http.SendAsync(request);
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
            await _input.DisposeAsync();
            _privacyScreen?.Dispose();
            _policyLock.Dispose();
            _lock.Dispose();
        }
    }
}
