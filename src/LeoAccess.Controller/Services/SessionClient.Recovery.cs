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
    public async Task<bool> TriggerIceRecoveryAsync(Guid sessionId, string reason, CancellationToken ct = default)
    {
        if (sessionId == Guid.Empty || Volatile.Read(ref _disposed) != 0 || _recoveryCancelledByUser)
            return false;

        var sessionRecoveryToken = GetActiveRecoveryToken();
        if (sessionRecoveryToken.IsCancellationRequested)
            return false;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionRecoveryToken);
        var recoveryCt = linkedCts.Token;

        await _recoveryLock.WaitAsync(recoveryCt).ConfigureAwait(false);
        try
        {
            if (_recoveryCancelledByUser || _activeSessionId != sessionId)
                return false;

            _recoveryDeadlineUtc ??= DateTimeOffset.UtcNow.Add(_recoveryGracePeriod);

            while (!recoveryCt.IsCancellationRequested && !_recoveryCancelledByUser && _activeSessionId == sessionId)
            {
                if (_recoveryDeadlineUtc is DateTimeOffset deadline && DateTimeOffset.UtcNow >= deadline)
                {
                    StatusMessage?.Invoke($"WebRTC recovery grace window exhausted ({reason}).");
                    EmitRecoveryProgress(new SessionRecoveryProgressDto(
                        sessionId,
                        SessionRecoveryState.ReconnectionFailed,
                        ClassifyRecoveryCategory(reason),
                        Volatile.Read(ref _consecutiveRecoveryFailures),
                        _recoveryBackoff.MaxAttempts,
                        NextRetryAtUtc: null,
                        GracePeriodExpiresAtUtc: deadline,
                        Headline: "Reconnection Failed",
                        Detail: $"The recovery grace window expired while trying to reach {_activeHostDisplayName ?? "the Host"}. Select Connect once the Host is awake.",
                        CanCancel: false,
                        CanRetryNow: true,
                        RequiresNewConnection: true));
                    await TryReportRecoveryStateSafeAsync(
                        sessionId,
                        "RecoveryFailed",
                        $"Recovery grace window expired for {reason}.").ConfigureAwait(false);
                    return false;
                }

                var attemptIndex = Volatile.Read(ref _consecutiveRecoveryFailures);
                if (!_recoveryBackoff.TryGetNextDelay(attemptIndex, out var backoffDelay))
                {
                    var isHostSleep = _lastKnownHostStatus is DeviceStatus.Sleeping or DeviceStatus.Unreachable;
                    StatusMessage?.Invoke($"WebRTC recovery exhausted after {attemptIndex} attempts ({reason}).");
                    EmitRecoveryProgress(new SessionRecoveryProgressDto(
                        sessionId,
                        isHostSleep ? SessionRecoveryState.HostSleepingOrUnreachable : SessionRecoveryState.ReconnectionFailed,
                        isHostSleep ? RecoveryFailureCategory.HostSleepingOrUnreachable : ClassifyRecoveryCategory(reason),
                        attemptIndex,
                        _recoveryBackoff.MaxAttempts,
                        NextRetryAtUtc: null,
                        GracePeriodExpiresAtUtc: _recoveryDeadlineUtc,
                        Headline: isHostSleep ? "Host Sleeping or Unreachable" : "Reconnection Failed",
                        Detail: isHostSleep
                            ? $"{_activeHostDisplayName ?? "The Host"} is still sleeping or unreachable after {attemptIndex} retry attempts. LeoAccess will resume automatically if the Host wakes within the grace window, or select Connect."
                            : $"Automatic recovery stopped after {attemptIndex} attempts. Select Connect to try again.",
                        CanCancel: false,
                        CanRetryNow: true,
                        RequiresNewConnection: !isHostSleep));
                    await TryReportRecoveryStateSafeAsync(
                        sessionId,
                        "RecoveryFailed",
                        $"Exhausted bounded ICE/reconnect backoff ({attemptIndex} attempts) for {reason}.").ConfigureAwait(false);
                    return false;
                }

                var nextRetryUtc = attemptIndex > 0 ? DateTimeOffset.UtcNow.Add(backoffDelay) : DateTimeOffset.UtcNow;
                EmitRecoveryProgress(new SessionRecoveryProgressDto(
                    sessionId,
                    SessionRecoveryState.Reconnecting,
                    ClassifyRecoveryCategory(reason),
                    attemptIndex + 1,
                    _recoveryBackoff.MaxAttempts,
                    nextRetryUtc,
                    _recoveryDeadlineUtc,
                    Headline: "Reconnecting",
                    Detail: $"Reconnecting to {_activeHostDisplayName ?? "the Host"} ({DescribeRecoveryReason(reason)})...",
                    CanCancel: true,
                    CanRetryNow: true,
                    RequiresNewConnection: false));

                if (attemptIndex > 0)
                {
                    StatusMessage?.Invoke($"WebRTC recovery backoff attempt {attemptIndex + 1}/{_recoveryBackoff.MaxAttempts} in {backoffDelay.TotalMilliseconds:F0} ms ({reason})...");
                    await Task.Delay(backoffDelay, recoveryCt).ConfigureAwait(false);
                }

                if (recoveryCt.IsCancellationRequested || _recoveryCancelledByUser || _activeSessionId != sessionId)
                    return false;

                Interlocked.Increment(ref _reconnectAttemptCount);
                Interlocked.Increment(ref _sessionIceRestartCount);
                Volatile.Write(ref _consecutiveRecoveryFailures, attemptIndex + 1);
                ActiveWebRtcSession?.SetRecoveryMetadata(_sessionIceRestartCount, _reconnectAttemptCount);

                try
                {
                    await EnsureControlHubConnectedAsync(recoveryCt).ConfigureAwait(false);
                    if (_hubConnection is not null && _hubConnection.State == HubConnectionState.Connected)
                    {
                        await _hubConnection.InvokeAsync("JoinSessionChannel", sessionId, recoveryCt).ConfigureAwait(false);
                        StartClipboardSync(sessionId);
                    }

                    await TryReportRecoveryStateSafeAsync(
                        sessionId,
                        "IceRestarting",
                        $"Rebuilding WebRTC peer connection and fetching fresh ICE/TURN config ({reason}, attempt {attemptIndex + 1}).").ConfigureAwait(false);

                    await RequestIceRestartAsync(
                        new IceRestartRequestDto(sessionId, $"Rebuild:{reason}", Guid.NewGuid().ToString("N")),
                        recoveryCt).ConfigureAwait(false);

                    await StartWebRtcMediaSessionCoreAsync(sessionId, isRecovery: true, recoveryCt).ConfigureAwait(false);
                    StatusMessage?.Invoke($"WebRTC recovery offer sent (attempt {attemptIndex + 1}, {reason}).");
                    return true;
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                catch (Exception ex)
                {
                    var sanitized = AuditSecretRedactor.Sanitize(ex.Message);
                    StatusMessage?.Invoke($"WebRTC recovery attempt {attemptIndex + 1} failed ({sanitized}); retrying...");
                }
            }

            return false;
        }
        finally
        {
            _recoveryLock.Release();
        }
    }

    private void EmitRecoveryProgress(SessionRecoveryProgressDto progress)
    {
        Volatile.Write(ref _lastRecoveryProgress, progress);
        RecoveryProgressChanged?.Invoke(progress);
    }

    private static RecoveryFailureCategory ClassifyRecoveryCategory(string reason)
    {
        if (reason.Contains("Sleep", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("Unreachable", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("Resume", StringComparison.OrdinalIgnoreCase))
            return RecoveryFailureCategory.HostSleepingOrUnreachable;
        if (reason.Contains("SignalR", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("Backend", StringComparison.OrdinalIgnoreCase))
            return RecoveryFailureCategory.BackendOutage;
        if (reason.Contains("Revok", StringComparison.OrdinalIgnoreCase))
            return RecoveryFailureCategory.AccessRevoked;
        return RecoveryFailureCategory.TemporaryNetworkInterruption;
    }

    private static string DescribeRecoveryReason(string reason) => reason switch
    {
        "HostChannelRejoined" or "HostResumed" => "Host woke and reconnected",
        "HostUnlocked" => "Windows unlocked on Host",
        "HostBackOnline" => "Host returned online",
        "SignalRReconnected" or "SignalRClosed" => "Signalling connection restored",
        "NetworkAddressChanged" or "NetworkInterfaceChanged" => "Network changed",
        "ManualRetryNow" => "Manual retry requested",
        _ => "Connection interrupted"
    };

    /// <summary>
    /// Toggles the single Controller microphone transmission shared by the Remote Screen
    /// toolbar and the Camera window. The microphone is part of the main remote session,
    /// not a second/parallel camera-session microphone.
    /// </summary>
    public async Task SetRemoteMicrophoneEnabledAsync(bool enabled)
    {
        if (!_activeSessionPermissions.HasFlag(DevicePermission.AudioAccess))
            throw new InvalidOperationException("Camera & Audio permission is required for the microphone.");

        if (enabled == RemoteMicrophoneEnabled)
            return;

        var session = ActiveWebRtcSession;
        try
        {
            if (session is { IsDisposed: false })
                await session.SetMicrophoneCaptureEnabledAsync(enabled);
            Volatile.Write(ref _remoteMicrophoneEnabled, enabled);
            RemoteMicrophoneStateChanged?.Invoke(enabled);
        }
        catch
        {
            if (enabled)
                Volatile.Write(ref _remoteMicrophoneEnabled, false);
            RemoteMicrophoneStateChanged?.Invoke(false);
            throw;
        }
    }

    private async Task ApplyRemoteMicrophoneStateAsync(WebRtcControllerMediaSession session)
    {
        if (!RemoteMicrophoneEnabled || session.IsDisposed)
            return;
        try
        {
            await session.SetMicrophoneCaptureEnabledAsync(true);
            RemoteMicrophoneStateChanged?.Invoke(true);
        }
        catch
        {
            Volatile.Write(ref _remoteMicrophoneEnabled, false);
            RemoteMicrophoneStateChanged?.Invoke(false);
        }
    }

    private async Task StartWebRtcMediaSessionCoreAsync(Guid sessionId, bool isRecovery, CancellationToken ct)
    {
        EnsureAuthenticated();
        if (sessionId == Guid.Empty || _activeSessionId != sessionId)
            throw new InvalidOperationException("Cannot start WebRTC media pipeline outside an active authorised session.");

        await EnsureControlHubConnectedAsync(ct);
        await StopWebRtcMediaSessionAsync();
        ResetConnectedReporting();

        var iceConfig = await GetSessionIceConfigAsync(sessionId, ct);
        var serverPolicy = string.Equals(iceConfig.IceTransportPolicy, "relay", StringComparison.OrdinalIgnoreCase)
            ? IceTransportPolicy.RelayOnly
            : IceTransportPolicy.All;

        var requestedPolicy = isRecovery
            ? (_activeSessionIcePolicy == IceTransportPolicy.RelayOnly || serverPolicy == IceTransportPolicy.RelayOnly
                ? IceTransportPolicy.RelayOnly
                : IceTransportPolicy.All)
            : serverPolicy;

        var icePolicy = ReconnectBackoffPolicy.EnforcePolicyOnRecovery(requestedPolicy);
        if (!isRecovery)
            _activeSessionIcePolicy = icePolicy;

        var enableAudio = _activeSessionPermissions.HasFlag(DevicePermission.AudioAccess);
        var rawAudioSink = enableAudio ? _audioPlaybackSinkFactory?.Invoke() : null;
        var audioSink = rawAudioSink is null ? null : new RecordingAudioPlaybackSink(rawAudioSink);
        var microphoneSource = enableAudio && OperatingSystem.IsWindows()
            ? _microphoneSourceFactory?.Invoke() ?? new LeoAccess.Media.Windows.WasapiMicrophoneCaptureSource()
            : null;

        var session = new WebRtcControllerMediaSession(
            sessionId,
            iceConfig,
            icePolicy,
            sendOfferAsync: SendWebRtcOfferAsync,
            sendIceCandidateAsync: SendWebRtcIceCandidateAsync,
            reportControllerAckAsync: ReportControllerMediaAcknowledgementAsync,
            reportStateAsync: ReportWebRtcNegotiationStateAsync,
            onDecodedFrame: frame => WebRtcFrameDecoded?.Invoke(frame),
            onDiagnosticsUpdated: diag => WebRtcDiagnosticsUpdated?.Invoke(diag),
            audioPlaybackSink: audioSink,
            enableAudioReceive: enableAudio,
            microphoneSource: microphoneSource,
            enableAudioSend: enableAudio);
        if (enableAudio)
            session.SetAudioPlaybackEnabled(_remoteAudioEnabled);

        session.SetRecoveryMetadata(_sessionIceRestartCount, _reconnectAttemptCount);
        session.PeerConnectionStateChanged += state => OnControllerPeerConnectionStateChanged(sessionId, session, state);

        await _webRtcSessionLock.WaitAsync(ct);
        try
        {
            if (_activeSessionId != sessionId)
            {
                await session.DisposeAsync();
                throw new InvalidOperationException("Session ended or changed before WebRTC media pipeline could start.");
            }

            Volatile.Write(ref _activeWebRtcSession, session);
            Volatile.Write(ref _activeRecordingAudioSink, audioSink);
            Interlocked.Exchange(ref _webRtcSessionStarting, 1);
            EnsureWebRtcSignalWorkerStarted();
        }
        finally
        {
            _webRtcSessionLock.Release();
        }

        try
        {
            // Register under the lock, but do not hold the lock across the offer/network
            // path. Incoming answers and ICE candidates must not wait behind StartAndSendOffer.
            await session.StartAndSendOfferAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await _webRtcSessionLock.WaitAsync(CancellationToken.None);
            try
            {
                if (ReferenceEquals(Volatile.Read(ref _activeWebRtcSession), session))
                    Volatile.Write(ref _activeWebRtcSession, null);
            }
            finally
            {
                _webRtcSessionLock.Release();
            }

            try { await session.DisposeAsync(); } catch { }
            throw;
        }
        finally
        {
            Interlocked.Exchange(ref _webRtcSessionStarting, 0);
        }
    }

}
