using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Reflection;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Common;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Contracts.Credits;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Diagnostics;
using LeoAccess.Contracts.EmailNotifications;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Network;
using LeoAccess.Contracts.Notifications;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Media;
using LeoAccess.Media.Audio;
using LeoAccess.Media.WebRtc;
using LeoAccess.Security;

namespace LeoAccess.Controller.Services;

public sealed partial class SessionClient
{
    private void OnControllerPeerConnectionStateChanged(
        Guid sessionId,
        WebRtcControllerMediaSession session,
        string state)
    {
        if (Volatile.Read(ref _disposed) != 0 || _activeSessionId != sessionId || session.IsDisposed)
            return;

        if (string.Equals(state, "connected", StringComparison.OrdinalIgnoreCase))
        {
            Volatile.Write(ref _consecutiveRecoveryFailures, 0);
            _recoveryDeadlineUtc = null;
            _recoveryCancelledByUser = false;
            session.SetRecoveryMetadata(_sessionIceRestartCount, _reconnectAttemptCount);
            EmitRecoveryProgress(new SessionRecoveryProgressDto(
                sessionId,
                SessionRecoveryState.SessionActive,
                RecoveryFailureCategory.None,
                AttemptNumber: 0,
                MaxAttempts: _recoveryBackoff.MaxAttempts,
                NextRetryAtUtc: null,
                GracePeriodExpiresAtUtc: null,
                Headline: "Session Active",
                Detail: $"Connected to {_activeHostDisplayName ?? "the Host"}.",
                CanCancel: false,
                CanRetryNow: false,
                RequiresNewConnection: false));
            _ = ApplyRemoteMicrophoneStateAsync(session);
            return;
        }

        if (string.Equals(state, "disconnected", StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, "failed", StringComparison.OrdinalIgnoreCase))
        {
            if (_recoveryCancelledByUser)
                return;

            _recoveryDeadlineUtc ??= DateTimeOffset.UtcNow.Add(_recoveryGracePeriod);
            EnqueueWebRtcSignal(async () =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
                if (Volatile.Read(ref _disposed) != 0
                    || _recoveryCancelledByUser
                    || _activeSessionId != sessionId
                    || !ReferenceEquals(ActiveWebRtcSession, session)
                    || session.IsDisposed
                    || session.IsPeerConnected)
                {
                    return;
                }

                await TriggerIceRecoveryAsync(sessionId, $"PeerConnection_{state}").ConfigureAwait(false);
            });
        }
    }

    private void HandleOsNetworkAddressChanged()
    {
        if (Volatile.Read(ref _disposed) != 0 || _activeSessionId is not Guid sid || sid == Guid.Empty)
            return;

        var nowTicks = Environment.TickCount64;
        var prevTicks = Volatile.Read(ref _lastNetworkChangeTicks);
        if (nowTicks - prevTicks < 500)
            return;

        Volatile.Write(ref _lastNetworkChangeTicks, nowTicks);
        EnqueueWebRtcSignal(() => TriggerIceRecoveryAsync(sid, "NetworkAddressChanged"));
    }

    private async Task TryReportRecoveryStateSafeAsync(Guid sessionId, string phase, string detail)
    {
        if (_hubConnection is null || _hubConnection.State != HubConnectionState.Connected)
            return;

        try
        {
            var policyLabel = _activeSessionIcePolicy == IceTransportPolicy.RelayOnly ? "relay" : "all";
            await _hubConnection.InvokeAsync(
                "ReportWebRtcNegotiationState",
                new WebRtcNegotiationStateDto(
                    sessionId,
                    phase,
                    policyLabel,
                    ActiveWebRtcSession?.GetDiagnosticsSnapshot().SelectedLocalCandidateType,
                    ActiveWebRtcSession?.EndToEndMediaVerified ?? false,
                    detail,
                    DateTimeOffset.UtcNow)).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort diagnostics during recovery.
        }
    }

    private void ResetRecoveryStateForNewSession()
    {
        lock (_recoveryStateSync)
        {
            _activeSessionRecoveryCts?.Cancel();
            _activeSessionRecoveryCts?.Dispose();
            _activeSessionRecoveryCts = new CancellationTokenSource();
            _recoveryDeadlineUtc = null;
            _recoveryCancelledByUser = false;
        }

        Interlocked.Exchange(ref _sessionIceRestartCount, 0);
        Interlocked.Exchange(ref _reconnectAttemptCount, 0);
        Interlocked.Exchange(ref _consecutiveRecoveryFailures, 0);
    }

    private void CancelActiveRecovery()
    {
        lock (_recoveryStateSync)
        {
            if (_activeSessionRecoveryCts is not null)
            {
                _activeSessionRecoveryCts.Cancel();
                _activeSessionRecoveryCts.Dispose();
                _activeSessionRecoveryCts = null;
            }
        }
    }

    private CancellationToken GetActiveRecoveryToken()
    {
        lock (_recoveryStateSync)
        {
            return _activeSessionRecoveryCts?.Token ?? new CancellationToken(canceled: true);
        }
    }

    public void NotifyWebRtcFrameRendered(Guid sessionId, long frameSequence, int width, int height)
    {
        if (_activeWebRtcSession is { IsDisposed: false } session && session.SessionId == sessionId)
        {
            session.NotifyFrameRendered(sessionId, frameSequence, width, height);
            _ = TryReportMediaConnectedAsync(sessionId);
        }
    }

    private void ResetConnectedReporting()
    {
        Interlocked.Exchange(ref _connectedReported, 0);
        Interlocked.Exchange(ref _connectedReportInFlight, 0);
        Interlocked.Exchange(ref _lastConnectedReportTicks, 0);
    }

    /// <summary>
    /// Moves the backend session from Authorised/RelayConnecting to Connected once the Controller has
    /// actually decoded and rendered a WebRTC frame. Without this the backend's stale-session cleanup
    /// keeps seeing a pre-media session and terminates live sessions after the signalling timeout
    /// (default five minutes) even though video is flowing.
    /// </summary>
    private async Task TryReportMediaConnectedAsync(Guid sessionId)
    {
        if (Volatile.Read(ref _connectedReported) != 0)
            return;
        if (Environment.TickCount64 - Interlocked.Read(ref _lastConnectedReportTicks) < 2000)
            return;

        var snapshot = ActiveWebRtcSession?.GetDiagnosticsSnapshot();
        if (snapshot is null
            || snapshot.SessionId != sessionId
            || !snapshot.EndToEndMediaVerified
            || string.IsNullOrWhiteSpace(snapshot.SelectedLocalCandidateType)
            || string.IsNullOrWhiteSpace(snapshot.SelectedRemoteCandidateType))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _connectedReportInFlight, 1, 0) != 0)
            return;

        Interlocked.Exchange(ref _lastConnectedReportTicks, Environment.TickCount64);
        try
        {
            EnsureAuthenticated();
            var pair = new SelectedCandidatePairDto(
                sessionId,
                snapshot.SelectedLocalCandidateType!,
                snapshot.SelectedRemoteCandidateType!,
                string.IsNullOrWhiteSpace(snapshot.SelectedTransportProtocol) ? "udp" : snapshot.SelectedTransportProtocol!,
                snapshot.SelectedRelayServerAddress ?? string.Empty,
                "succeeded");

            // The backend state machine requires Authorised -> RelayConnecting -> Connected.
            // Send the intermediate state first; a conflict means it has already advanced.
            using (await SendAuthorizedAsync(
                       () => CreateTransitionRequest(
                           sessionId,
                           new TransitionSessionRequestDto(
                               SessionState.RelayConnecting,
                               null,
                               "WebRTC negotiation started")),
                       CancellationToken.None).ConfigureAwait(false))
            {
                // Best-effort: the Connected transition below reports the authoritative result.
            }

            using var res = await SendAuthorizedAsync(
                () => CreateTransitionRequest(
                    sessionId,
                    new TransitionSessionRequestDto(
                        SessionState.Connected,
                        pair,
                        "WebRTC media verified by Controller")),
                CancellationToken.None).ConfigureAwait(false);
            var body = res.IsSuccessStatusCode
                ? string.Empty
                : await res.Content.ReadAsStringAsync().ConfigureAwait(false);

            if (res.IsSuccessStatusCode
                || ((int)res.StatusCode == 409 && !body.Contains("Authorised -> Connected", StringComparison.Ordinal)))
            {
                Interlocked.Exchange(ref _connectedReported, 1);
                if (res.IsSuccessStatusCode)
                {
                    var updated = await res.Content.ReadFromJsonAsync<SessionDto>(JsonOptions).ConfigureAwait(false);
                    if (updated is not null)
                        SessionUpdated?.Invoke(updated);
                }
            }
        }
        catch
        {
            // Retry on a later rendered frame (throttled to once every two seconds).
        }
        finally
        {
            Interlocked.Exchange(ref _connectedReportInFlight, 0);
        }
    }

    private HttpRequestMessage CreateTransitionRequest(Guid sessionId, TransitionSessionRequestDto payload)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{_backendBaseUrl}/api/sessions/{sessionId}/transition")
        {
            Content = JsonContent.Create(payload, options: JsonOptions)
        };
        Authorize(request);
        return request;
    }

    public void RecordWebRtcPreRenderDrop(Guid sessionId)
    {
        if (_activeWebRtcSession is { IsDisposed: false } session && session.SessionId == sessionId)
            session.RecordDroppedPreRenderFrame(sessionId);
    }

    public async Task StopWebRtcMediaSessionAsync()
    {
        WebRtcControllerMediaSession? sessionToDispose;
        await _webRtcSessionLock.WaitAsync();
        try
        {
            sessionToDispose = Interlocked.Exchange(ref _activeWebRtcSession, null);
            Volatile.Write(ref _activeRecordingAudioSink, null);
        }
        finally
        {
            _webRtcSessionLock.Release();
        }

        if (sessionToDispose is not null)
        {
            // A start may be in progress outside the lock. Let its offer path finish or
            // fail before disposing the peer, so StartAndSendOffer cannot use a disposed
            // session.
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (Volatile.Read(ref _webRtcSessionStarting) != 0
                   && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(20).ConfigureAwait(false);
            }

            await sessionToDispose.DisposeAsync();
        }

        ResetConnectedReporting();
    }

    private void EnsureWebRtcSignalWorkerStarted()
    {
        lock (_webRtcWorkerSync)
        {
            if (_webRtcSignalWorkerTask is { IsCompleted: false })
                return;

            _webRtcSignalWorkerCts?.Dispose();
            _webRtcSignalWorkerCts = new CancellationTokenSource();
            var ct = _webRtcSignalWorkerCts.Token;
            var queue = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
            _webRtcSignalQueue = queue;
            _webRtcSignalWorkerTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (var work in queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                    {
                        try
                        {
                            await work().ConfigureAwait(false);
                        }
                        catch
                        {
                            // Ignore transient signalling race on teardown.
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Normal shutdown.
                }
            }, CancellationToken.None);
        }
    }

    private void EnqueueWebRtcSignal(Func<Task> work)
    {
        Channel<Func<Task>>? queue;
        lock (_webRtcWorkerSync)
        {
            if (_webRtcSignalQueue is null || _webRtcSignalWorkerTask is null || _webRtcSignalWorkerTask.IsCompleted)
                EnsureWebRtcSignalWorkerStarted();
            queue = _webRtcSignalQueue;
        }
        queue?.Writer.TryWrite(work);
    }

    private async Task HandleIncomingAnswerAsync(AnswerDto answer)
    {
        await _webRtcSessionLock.WaitAsync();
        try
        {
            if (_activeWebRtcSession is { IsDisposed: false } session &&
                session.SessionId == answer.SessionId &&
                _activeSessionId == answer.SessionId)
            {
                await session.ApplyRemoteAnswerAsync(answer.Sdp, CancellationToken.None);
            }
        }
        finally
        {
            _webRtcSessionLock.Release();
        }
    }

    private async Task HandleIncomingIceCandidateAsync(IceCandidateDto candidate)
    {
        await _webRtcSessionLock.WaitAsync();
        try
        {
            if (_activeWebRtcSession is { IsDisposed: false } session &&
                session.SessionId == candidate.SessionId &&
                _activeSessionId == candidate.SessionId)
            {
                await session.AddRemoteIceCandidateAsync(candidate, CancellationToken.None);
            }
        }
        finally
        {
            _webRtcSessionLock.Release();
        }
    }

}
