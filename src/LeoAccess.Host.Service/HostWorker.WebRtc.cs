using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Win32;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Ipc;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Host.Service.Configuration;
using LeoAccess.Media;
using LeoAccess.Media.Audio;
using LeoAccess.Media.Input;
using LeoAccess.Media.WebRtc;
using LeoAccess.Security;
using LeoAccess.Windows;

namespace LeoAccess.Host.Service;

public sealed partial class HostWorker
{
    public async Task SendWebRtcAnswerAsync(LeoAccess.Contracts.Signalling.AnswerDto answer, CancellationToken ct = default)
    {
        if (!IsAuthorisedSession(answer.SessionId))
            throw new InvalidOperationException("Cannot send WebRTC answer outside an authorised host session.");
        if (_hubConnection is not { State: HubConnectionState.Connected })
            throw new InvalidOperationException("SignalR hub connection is not active.");

        await _hubConnection.InvokeAsync("ForwardAnswer", answer, ct);
    }

    public async Task SendWebRtcIceCandidateAsync(LeoAccess.Contracts.Signalling.IceCandidateDto candidate, CancellationToken ct = default)
    {
        if (!IsAuthorisedSession(candidate.SessionId))
            throw new InvalidOperationException("Cannot send ICE candidate outside an authorised host session.");
        if (_hubConnection is not { State: HubConnectionState.Connected })
            throw new InvalidOperationException("SignalR hub connection is not active.");

        await _hubConnection.InvokeAsync("ForwardIceCandidate", candidate, ct);
    }

    public async Task ReportWebRtcNegotiationStateAsync(WebRtcNegotiationStateDto state, CancellationToken ct = default)
    {
        if (!IsAuthorisedSession(state.SessionId))
            throw new InvalidOperationException("Cannot report negotiation state outside an authorised host session.");
        if (_hubConnection is not null && _hubConnection.State == HubConnectionState.Connected)
        {
            await _hubConnection.InvokeAsync("ReportWebRtcNegotiationState", state, ct);
            return;
        }

        throw new InvalidOperationException("SignalR hub connection is not active.");
    }

    private async Task ReportAdaptiveQualityStatusAsync(AdaptiveQualityStatusDto status, CancellationToken ct)
    {
        var enriched = status with
        {
            IceRestartCount = Math.Max(status.IceRestartCount, Volatile.Read(ref _cumulativeIceRestartCount))
        };
        AdaptiveQualityStatusUpdated?.Invoke(enriched);

        if (_hubConnection is not null && _hubConnection.State == HubConnectionState.Connected)
        {
            await _hubConnection.InvokeAsync("ReportAdaptiveQualityStatus", enriched, ct);
        }
    }

    private void HandleOsNetworkAddressChanged()
    {
        if (!_options.EnableWebRtcHostPipeline || State is HostServiceRuntimeState.Stopping or HostServiceRuntimeState.Stopped or HostServiceRuntimeState.Revoked)
            return;

        // Wake the backend control loop immediately when a network interface comes back (e.g., Wi-Fi/Ethernet restored after sleep or disconnect)
        if (_hubConnection is null || _hubConnection.State != HubConnectionState.Connected)
        {
            SignalControlLoopWake();
        }

        if (ActiveAuthorisedSessionId is not Guid sessionId || sessionId == Guid.Empty)
            return;

        var nowTicks = Environment.TickCount64;
        var prevTicks = Volatile.Read(ref _lastNetworkChangeTicks);
        if (nowTicks - prevTicks < 500)
            return;

        Volatile.Write(ref _lastNetworkChangeTicks, nowTicks);
        _webRtcSignalQueue.Writer.TryWrite(async () =>
        {
            if (_activeWebRtcSession is { IsDisposed: false } session && session.SessionId == sessionId)
            {
                session.RequestRecoveryKeyFrame("HostNetworkAddressChanged");
                await ReportWebRtcNegotiationStateAsync(
                    new WebRtcNegotiationStateDto(
                        sessionId,
                        "NetworkChanged",
                        ActiveAuthorisedRelayOnly ? "relay" : "all",
                        session.ObservedCandidatePair?.LocalCandidateType,
                        session.ControllerMediaVerified,
                        "Host observed network interface address change; requested keyframe and notified signalling.",
                        DateTimeOffset.UtcNow),
                    CancellationToken.None).ConfigureAwait(false);
            }
        });
    }

    private async Task RunWebRtcSignallingWorkerLoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var work in _webRtcSignalQueue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await work();
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Unhandled error processing queued WebRTC signalling task.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }

        // Wait cleanly until cancellation so ExecuteAsync does not treat queue completion before StopAsync finishes as unexpected exit.
        await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task<IceServerConfigDto> FetchSessionIceConfigAsync(Guid sessionId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_accessToken))
            throw new InvalidOperationException("Host device access token is unavailable for WebRTC ICE configuration.");

        var client = _httpClientFactory.CreateClient();
        client.BaseAddress = new Uri(_config.BackendBaseUrl.TrimEnd('/'));
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/sessions/{sessionId}/ice-config");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);

        using var res = await client.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"Failed to retrieve ICE configuration for session {sessionId} (HTTP {(int)res.StatusCode}): {body}");
        }

        var iceConfig = await res.Content.ReadFromJsonAsync<IceServerConfigDto>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web),
            ct);
        return iceConfig ?? throw new InvalidOperationException("Backend returned empty ICE configuration payload.");
    }

    private async Task HandleWebRtcOfferAsync(OfferDto offer)
    {
        await _webRtcSessionLock.WaitAsync();
        try
        {
            if (!IsAuthorisedFrameSession(offer.SessionId))
            {
                _logger.LogWarning("Ignoring WebRTC offer for session {SessionId} because ViewScreen session is not active.", offer.SessionId);
                return;
            }

            var offerFingerprint = WebRtcSdpFingerprint.ExtractSha256(offer.Sdp);
            if (_activeWebRtcSession is not null &&
                (_activeWebRtcSession.SessionId != offer.SessionId
                 || _activeWebRtcSession.IsDisposed
                 || WebRtcSdpFingerprint.RequiresRecreation(
                     _activeWebRtcSession.RemoteFingerprint, offerFingerprint)))
            {
                // A new DTLS fingerprint belongs to a new peer connection. Applying it to the
                // old SIPSorcery transport leaves media on a stale DTLS session after ICE
                // recovery, so recreate the whole media session.
                await _activeWebRtcSession.DisposeAsync();
                _activeWebRtcSession = null;
            }

            if (_activeWebRtcSession is null)
            {
                var iceConfig = await FetchSessionIceConfigAsync(offer.SessionId, CancellationToken.None);
                var policy = string.Equals(iceConfig.IceTransportPolicy, "relay", StringComparison.OrdinalIgnoreCase)
                             || ActiveAuthorisedRelayOnly
                    ? IceTransportPolicy.RelayOnly
                    : IceTransportPolicy.All;

                var captureManager = _options.WebRtcCaptureManagerOverride
                    ?? new CaptureManager(CaptureManager.CreateDefaultWindowsProviders());

                var perms = ActiveAuthorisedPermissions;
                var enableAudio = _options.EnableWebRtcAudio && perms.HasFlag(DevicePermission.AudioAccess);
                IAudioCaptureSource? audioSource = null;
                if (enableAudio)
                {
#if WINDOWS10_0_19041_0_OR_GREATER
                    audioSource = _options.WebRtcAudioCaptureSourceFactory?.Invoke()
                        ?? (OperatingSystem.IsWindows() ? new LeoAccess.Media.Windows.WasapiLoopbackCaptureSource() : null);
#else
                    audioSource = _options.WebRtcAudioCaptureSourceFactory?.Invoke();
#endif
                }

                _activeWebRtcSession = new WebRtcHostMediaSession(
                    offer.SessionId,
                    iceConfig,
                    policy,
                    _options.WebRtcQualityConfig,
                    _options.WebRtcCaptureOptions,
                    captureManager,
                    sendAnswerAsync: SendWebRtcAnswerAsync,
                    sendIceCandidateAsync: SendWebRtcIceCandidateAsync,
                    reportStateAsync: ReportWebRtcNegotiationStateAsync,
                    logInfo: msg => _logger.LogInformation("{WebRtcMessage}", msg),
                    logWarning: msg => _logger.LogWarning("{WebRtcMessage}", msg),
                    reportAdaptiveQualityAsync: ReportAdaptiveQualityStatusAsync,
                    audioCaptureSource: audioSource,
                    enableAudioTrack: enableAudio && audioSource is not null,
                    grantedPermissions: perms,
                    remoteAudioPlaybackSink: enableAudio
                        ? _options.WebRtcAudioPlaybackSinkFactory?.Invoke()
                        : null);
            }

            await _activeWebRtcSession.ApplyRemoteOfferAndCreateAnswerAsync(offer.Sdp, CancellationToken.None);
        }
        catch (ObjectDisposedException) when (!IsAuthorisedFrameSession(offer.SessionId))
        {
            // Expected teardown race after the session was revoked or replaced.
        }
        catch (OperationCanceledException)
        {
            // Expected when the service is stopping or the media session is replaced.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error handling WebRTC offer for session {SessionId}.", offer.SessionId);
        }
        finally
        {
            _webRtcSessionLock.Release();
        }
    }

    private async Task HandleWebRtcIceCandidateAsync(IceCandidateDto candidate)
    {
        await _webRtcSessionLock.WaitAsync();
        try
        {
            if (_activeWebRtcSession is { IsDisposed: false } session &&
                session.SessionId == candidate.SessionId &&
                IsAuthorisedFrameSession(candidate.SessionId))
            {
                await session.AddRemoteIceCandidateAsync(candidate, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error applying remote ICE candidate for session {SessionId}.", candidate.SessionId);
        }
        finally
        {
            _webRtcSessionLock.Release();
        }
    }

    private async Task HandleWebRtcIceRestartAsync(IceRestartRequestDto restart)
    {
        await _webRtcSessionLock.WaitAsync();
        try
        {
            if (!IsAuthorisedFrameSession(restart.SessionId))
                return;

            lock (_sessionStateLock)
            {
                if (_cumulativeRestartSessionId != restart.SessionId)
                {
                    _cumulativeRestartSessionId = restart.SessionId;
                    _cumulativeIceRestartCount = 0;
                }
                _cumulativeIceRestartCount++;
            }

            if (restart.Reason.StartsWith("Rebuild:", StringComparison.OrdinalIgnoreCase))
            {
                if (_activeWebRtcSession is { SessionId: var existingSid } existing && existingSid == restart.SessionId)
                {
                    _activeWebRtcSession = null;
                    await existing.DisposeAsync();
                }

                await ReportWebRtcNegotiationStateAsync(
                    new WebRtcNegotiationStateDto(
                        restart.SessionId,
                        "IceRestarting",
                        ActiveAuthorisedRelayOnly ? "relay" : "all",
                        null,
                        false,
                        $"Host prepared fresh peer connection for coordinated recovery: {restart.Reason}",
                        DateTimeOffset.UtcNow),
                    CancellationToken.None);
                return;
            }

            if (_activeWebRtcSession is { IsDisposed: false } session && session.SessionId == restart.SessionId)
            {
                await session.HandleIceRestartAsync(restart, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error handling WebRTC ICE restart for session {SessionId}.", restart.SessionId);
        }
        finally
        {
            _webRtcSessionLock.Release();
        }
    }

    private async Task DisposeActiveWebRtcSessionAsync(Guid? expectedSessionId)
    {
        await _webRtcSessionLock.WaitAsync();
        try
        {
            if (_activeWebRtcSession is null)
                return;

            if (expectedSessionId is Guid targetId && _activeWebRtcSession.SessionId != targetId)
                return;

            var session = _activeWebRtcSession;
            _activeWebRtcSession = null;
            await session.DisposeAsync();
        }
        finally
        {
            _webRtcSessionLock.Release();
        }
    }
}
