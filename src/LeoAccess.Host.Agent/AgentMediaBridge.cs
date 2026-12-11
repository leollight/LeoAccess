using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Ipc;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Media;
using LeoAccess.Media.Audio;
using LeoAccess.Media.Input;
using LeoAccess.Media.WebRtc;
using LeoAccess.Media.Windows;
using SIPSorcery.Net;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Bridges a controller WebRTC session to the local capture/input engine:
/// screen capture -> VP8 -> SIPSorcery peer connection, controller input -> Win32 SendInput.
/// One active session at a time (LEO ACCESS v1 model).
/// </summary>
public sealed class AgentMediaBridge : IAsyncDisposable
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly Func<string?> _accessToken;
    private readonly Func<AnswerDto, Task> _sendAnswer;
    private readonly Func<IceCandidateDto, Task> _sendIce;
    private readonly Func<HostCursorPositionDto, Task> _sendCursor;
    private readonly Func<WebRtcNegotiationStateDto, Task> _reportState;
    private readonly AgentLogger _log;
    private readonly RemoteInputSessionGuard _input;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private WebRtcHostMediaSession? _session;
    private Guid _sessionId;
    private DevicePermission _permissions;
    private CancellationTokenSource? _cursorCts;

    public AgentMediaBridge(
        HttpClient http,
        Func<string?> accessToken,
        Func<AnswerDto, Task> sendAnswer,
        Func<IceCandidateDto, Task> sendIce,
        Func<HostCursorPositionDto, Task> sendCursor,
        Func<WebRtcNegotiationStateDto, Task> reportState,
        AgentLogger log)
    {
        _http = http;
        _accessToken = accessToken;
        _sendAnswer = sendAnswer;
        _sendIce = sendIce;
        _sendCursor = sendCursor;
        _reportState = reportState;
        _log = log;
        _input = new RemoteInputSessionGuard(new Win32SendInputExecutor());
    }

    public Guid? ActiveSessionId => _sessionId == Guid.Empty ? null : _sessionId;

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
                            MaxWidth: 1600,
                            MaxHeight: 900,
                            MinFps: 8,
                            TargetFps: 20,
                            MinBitrateKbps: 600,
                            MaxBitrateKbps: 5000),
                        new CaptureOptions(MonitorIndex: 0, TargetFps: 20, IncludeCursor: false),
                        captureManager,
                        sendAnswerAsync: (answer, _) => _sendAnswer(answer),
                        sendIceCandidateAsync: (candidate, _) => _sendIce(candidate),
                        reportStateAsync: (state, _) => _reportState(state),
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
                StartCursorLoop();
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
            StopCursorLoop();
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
        }
    }

    private void StartCursorLoop()
    {
        StopCursorLoop();
        if (_sessionId == Guid.Empty || !_permissions.HasFlag(DevicePermission.ViewScreen))
            return;

        var sessionId = _sessionId;
        _cursorCts = new CancellationTokenSource();
        var token = _cursorCts.Token;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(33));
            try
            {
                while (await timer.WaitForNextTickAsync(token))
                {
                    if (sessionId != _sessionId || _sessionId == Guid.Empty)
                        break;

                    var width = GetSystemMetrics(SmCxScreen);
                    var height = GetSystemMetrics(SmCyScreen);
                    if (width <= 0 || height <= 0 || !GetCursorPos(out var point))
                        continue;

                    var visible = point.X >= 0 && point.Y >= 0 && point.X <= width - 1 && point.Y <= height - 1;
                    var x = Math.Clamp((double)point.X / width, 0, 1);
                    var y = Math.Clamp((double)point.Y / height, 0, 1);
                    try
                    {
                        await _sendCursor(new HostCursorPositionDto(
                            sessionId,
                            x,
                            y,
                            visible,
                            DateTimeOffset.UtcNow));
                    }
                    catch
                    {
                        // Cursor telemetry is best-effort; the video/control session must continue.
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _log.Warn($"Host cursor telemetry stopped: {ex.Message}");
            }
        }, token);
    }

    private void StopCursorLoop()
    {
        try
        {
            _cursorCts?.Cancel();
            _cursorCts?.Dispose();
        }
        catch
        {
        }
        finally
        {
            _cursorCts = null;
        }
    }

    private const int SmCxScreen = 0;
    private const int SmCyScreen = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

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
            _lock.Dispose();
        }
    }
}

