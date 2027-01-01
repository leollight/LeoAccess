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
using Microsoft.AspNetCore.SignalR;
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
    public async Task<(SessionDto Session, string RelayDetail)> ConnectToDeviceAsync(
        DeviceDto device,
        bool unattended,
        bool localTest = false,
        string? localMachineHardwareId = null,
        CancellationToken ct = default)
    {
        EnsureAuthenticated();
        await EnsureControlHubConnectedAsync(ct);

        // Never leave a previous session Authorised/Connected when a new Connect begins.
        if (_activeSessionId is Guid previousSession && previousSession != Guid.Empty)
        {
            try { await TerminateSessionAsync(previousSession, ct: ct); } catch { }
        }

        CancelActiveRecovery();
        await StopWebRtcMediaSessionAsync();

        using var res = await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"{_backendBaseUrl}/api/sessions")
            {
                Content = JsonContent.Create(
                    new SessionRequestDto(
                        device.Id,
                        _controllerDeviceId == Guid.Empty ? null : _controllerDeviceId,
                        _controllerDeviceName,
                        unattended,
                        LocalTest: localTest,
                        LocalMachineHardwareId: localMachineHardwareId),
                    options: JsonOptions)
            },
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"Session request rejected ({(int)res.StatusCode}): {body}");
        }

        var session = await res.Content.ReadFromJsonAsync<SessionDto>(JsonOptions, ct)
            ?? throw new InvalidOperationException("Invalid session response.");

        _activeSessionId = session.Id;
        _activeHostDeviceId = device.Id;
        _activeHostDisplayName = device.DisplayName;
        _lastKnownHostStatus = device.Status;
        _activeSessionPermissions = session.GrantedPermissions;
        ActiveSessionAccessLevel = session.AccessLevel;
        ActiveSessionLeonCharged = session.LeonCharged;
        ActiveSessionLeonReference = session.LeonReference;
        ActiveSessionAccessReductionMessage = session.AccessReductionMessage;
        _remoteAudioEnabled = session.GrantedPermissions.HasFlag(DevicePermission.AudioAccess);
        Interlocked.Exchange(ref _inputSequence, 0);
        _lastFrameNumber = 0;
        ResetRecoveryStateForNewSession();
        EmitRecoveryProgress(new SessionRecoveryProgressDto(
            session.Id,
            SessionRecoveryState.Connecting,
            RecoveryFailureCategory.None,
            AttemptNumber: 0,
            MaxAttempts: _recoveryBackoff.MaxAttempts,
            NextRetryAtUtc: null,
            GracePeriodExpiresAtUtc: null,
            Headline: "Connecting",
            Detail: $"Authorised shared-screen session with {device.DisplayName}. Waiting for Host media stream...",
            CanCancel: false,
            CanRetryNow: false,
            RequiresNewConnection: false));
        try
        {
            await _hubConnection!.InvokeAsync("JoinSessionChannel", session.Id, ct);
            StartClipboardSync(session.Id);
        }
        catch
        {
            _activeSessionId = null;
            throw;
        }

        using var turnRes = await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"{_backendBaseUrl}/api/sessions/{session.Id}/turn-credentials"),
            ct);

        string relayDetail;
        var isAdmin = AppRoles.IsAdministrator(_auth!.Role);
        if (turnRes.IsSuccessStatusCode)
        {
            var creds = await turnRes.Content.ReadFromJsonAsync<TurnCredentialsDto>(JsonOptions, ct);
            if (creds is not null)
            {
                var modeText = creds.RelayOnly ? "TURN Relay-Only" : "Adaptive Direct WebRTC + TURN Fallback";
                relayDetail = isAdmin
                    ? $"Session {session.Id} authorised ({modeText}). Relay credentials issued ({string.Join(", ", creds.Urls)})."
                    : $"Session {session.Id} authorised ({modeText}). Ephemeral media transport credentials issued.";
            }
            else
            {
                relayDetail = "Session authorised; TURN response empty.";
            }
        }
        else
        {
            var turnErr = await turnRes.Content.ReadAsStringAsync(ct);
            var safeErr = isAdmin ? turnErr : AuditSecretRedactor.RedactIpAddresses(AuditSecretRedactor.Sanitize(turnErr));
            relayDetail = $"Session {session.Id} authorised and SignalR channel joined, but TURN relay unavailable ({(int)turnRes.StatusCode}): {safeErr}";
        }

        StatusMessage?.Invoke(relayDetail);
        return (session, relayDetail);
    }

    public Task TerminateSessionAsync(Guid sessionId, CancellationToken ct = default) =>
        TerminateSessionAsync(sessionId, currentState: null, reason: null, ct);

    public async Task<SessionDto> TerminateSessionAsync(
        Guid sessionId,
        SessionState? currentState,
        string? reason = null,
        CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var isActiveLocal = _activeSessionId == sessionId;
        if (isActiveLocal)
        {
            StopClipboardSync();
            _intentionalDisconnectInProgress = true;
            _activeSessionId = null;
            _activeHostDeviceId = null;
            _activeSessionPermissions = DevicePermission.None;
            _lastFrameNumber = 0;
            _recoveryDeadlineUtc = null;
            _recoveryCancelledByUser = false;
            CancelActiveRecovery();
            EmitRecoveryProgress(new SessionRecoveryProgressDto(
                sessionId,
                SessionRecoveryState.SessionEnded,
                RecoveryFailureCategory.UserTerminatedSession,
                0,
                _recoveryBackoff.MaxAttempts,
                null,
                null,
                "Session Ended",
                "You ended the remote session.",
                CanCancel: false,
                CanRetryNow: false,
                RequiresNewConnection: true));
            await StopWebRtcMediaSessionAsync();

            if (_hubConnection is not null && _hubConnection.State == HubConnectionState.Connected)
            {
                try
                {
                    await _hubConnection.InvokeAsync("LeaveSessionChannel", sessionId, ct);
                }
                catch
                {
                    // Best-effort channel leave before HTTP transition.
                }
            }
            _intentionalDisconnectInProgress = false;
        }

        var nextState = currentState == SessionState.Created ? SessionState.Cancelled : SessionState.Revoked;
        var cleanReason = string.IsNullOrWhiteSpace(reason) ? "Terminated by LEO ACCESS User" : reason.Trim();

        using var res = await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"{_backendBaseUrl}/api/sessions/{sessionId}/transition")
            {
                Content = JsonContent.Create(
                    new TransitionSessionRequestDto(nextState, null, cleanReason),
                    options: JsonOptions)
            },
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"Terminating session {sessionId} failed ({(int)res.StatusCode}): {body}");
        }

        var updated = await res.Content.ReadFromJsonAsync<SessionDto>(JsonOptions, ct)
            ?? throw new InvalidOperationException($"Empty response terminating session {sessionId}.");
        SessionUpdated?.Invoke(updated);
        if (isActiveLocal)
            SessionEnded?.Invoke($"Session {sessionId} terminated.");
        StatusMessage?.Invoke($"Session {sessionId} terminated ({updated.State}).");
        return updated;
    }

    public bool ValidateSelectedCandidate(IceTransportPolicy policy, string selectedCandidateLine)
    {
        if (!TurnRelayConfiguration.IsCandidateAllowed(selectedCandidateLine, policy))
        {
            throw new InvalidOperationException("Session aborted: relay-only policy rejected non-relayed ICE candidate.");
        }
        return true;
    }

    public RelayVerificationResultDto VerifyCandidatePair(SelectedCandidatePairDto pair, IceTransportPolicy policy = IceTransportPolicy.RelayOnly)
    {
        var result = TurnRelayConfiguration.VerifySelectedCandidatePair(pair, policy);
        if (policy == IceTransportPolicy.RelayOnly && !result.IsRelayVerified)
        {
            throw new InvalidOperationException($"Session aborted: {result.Reason}");
        }
        return result;
    }

    public RelayVerificationResultDto VerifyActiveSessionCandidatePair(SelectedCandidatePairDto pair) =>
        VerifyCandidatePair(pair, _activeSessionIcePolicy);

    public bool CanRequestTransition(SessionState current, SessionState target) =>
        SessionStateTransitions.CanTransition(current, target);

    public Task<IceServerConfigDto> GetSessionIceConfigAsync(Guid sessionId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<IceServerConfigDto>(HttpMethod.Post, $"/api/sessions/{sessionId}/ice-config", payload: null, ct);

    public async Task SendWebRtcOfferAsync(OfferDto offer, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        await EnsureControlHubConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("ForwardOffer", offer, ct);
    }

    public async Task StartCameraStreamAsync(Guid sessionId, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        await EnsureControlHubConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("StartCameraStreamWithStepUp", sessionId, ValidStepUpToken, ct);
    }

    public async Task StopCameraStreamAsync(Guid sessionId, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        await EnsureControlHubConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("StopCameraStream", sessionId, ct);
    }

    public async Task SendCameraOfferAsync(OfferDto offer, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        await EnsureControlHubConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("ForwardCameraOffer", offer, ct);
    }

    public async Task SendCameraAnswerAsync(AnswerDto answer, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        await EnsureControlHubConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("ForwardCameraAnswer", answer, ct);
    }

    public async Task SendCameraIceCandidateAsync(IceCandidateDto candidate, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        await EnsureControlHubConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("ForwardCameraIceCandidate", candidate, ct);
    }

    private void StartClipboardSync(Guid sessionId)
    {
        StopClipboardSync();
        if (_hubConnection is null
            || !_activeSessionPermissions.HasFlag(DevicePermission.ClipboardAccess))
        {
            return;
        }

        var hub = _hubConnection;
        _clipboardSync = new LeoAccess.Windows.ClipboardSyncService(
            text => hub.SendAsync(
                "ForwardClipboardText",
                new ClipboardTextDto(sessionId, text, DateTimeOffset.UtcNow)),
            message => StatusMessage?.Invoke(message));
        _clipboardSync.Start();
        StatusMessage?.Invoke("Clipboard sync active.");
    }

    private void StopClipboardSync()
    {
        try { _clipboardSync?.Dispose(); } catch { }
        _clipboardSync = null;
    }

    public async Task SendWebRtcIceCandidateAsync(IceCandidateDto candidate, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        await EnsureControlHubConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("ForwardIceCandidate", candidate, ct);
    }

    public async Task RequestIceRestartAsync(IceRestartRequestDto request, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        await EnsureControlHubConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("RequestIceRestart", request, ct);
    }

    public async Task ReportWebRtcNegotiationStateAsync(WebRtcNegotiationStateDto state, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        await EnsureControlHubConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("ReportWebRtcNegotiationState", state, ct);
    }

    public async Task ReportControllerMediaAcknowledgementAsync(ControllerMediaAcknowledgementDto ack, CancellationToken ct = default)
    {
        EnsureAuthenticated();
        await EnsureControlHubConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("ReportControllerMediaAcknowledgement", ack, ct);
    }

    public long AllocateNextInputSequence() => Interlocked.Increment(ref _inputSequence);

    public async Task SendRemoteInputAsync(RemoteInputEventDto input, CancellationToken ct = default)
    {
        // The Host guard rejects out-of-order sequence numbers. Allocate the sequence while
        // holding the same gate that serializes transmission, so send order and sequence order
        // are identical. This also covers ReleaseAll; it waits briefly for the gate and only
        // bypasses a genuinely stalled movement call so emergency release stays reliable.
        var isReleaseAll = input.Kind == RemoteInputEventKind.ReleaseAll;

        // Hard View Only guard: until the Host has confirmed an active control lease,
        // no pointer/keyboard event may leave the Controller. ReleaseAll is always sent
        // so stale held keys or buttons are cleared on mode changes.
        if (!isReleaseAll && !_lastControlActive)
            return;

        EnsureAuthenticated();
        await EnsureControlHubConnectedAsync(ct).ConfigureAwait(false);

        var gateAcquired = false;
        if (isReleaseAll)
        {
            gateAcquired = await _inputSendGate.WaitAsync(TimeSpan.FromMilliseconds(250), ct);
        }
        else
        {
            await _inputSendGate.WaitAsync(ct);
            gateAcquired = true;
        }

        try
        {
            var orderedInput = input with { SequenceNumber = AllocateNextInputSequence() };
            // Pointer motion is sent fire-and-forget: the Host coalesces to its own event
            // queue and never needs a Controller round-trip. Clicks, keys and releases still
            // use InvokeAsync so permission/sequence rejections surface to the Controller.
            // Every non-release event is sent fire-and-forget. The Host executes inputs
            // in SignalR arrival order and keeps its own sequence guard; waiting for a
            // hub acknowledgement on every click or keypress added a full network
            // round-trip to keyboard and mouse latency. ReleaseAll remains an Invoke so
            // the emergency release is confirmed.
            if (orderedInput.Kind == RemoteInputEventKind.ReleaseAll)
            {
                await _hubConnection!.InvokeAsync("ForwardRemoteInput", orderedInput, ct);
            }
            else if (orderedInput.Kind is RemoteInputEventKind.MouseMoveAbsolute or RemoteInputEventKind.MouseMoveRelative)
            {
                await _hubConnection!.SendAsync("ForwardRemoteInput", orderedInput, ct);
            }
            else
            {
                try
                {
                    await _hubConnection!.InvokeAsync("ForwardRemoteInput", orderedInput, ct);
                }
                catch (HubException ex) when (ex.Message.Contains("not joined", StringComparison.OrdinalIgnoreCase))
                {
                    // The hub reconnected but this connection had not rejoined the session
                    // group yet. Rejoin once, notify the policy resync path, then retry.
                    if (!await JoinSessionChannelWithRetryAsync(orderedInput.SessionId).ConfigureAwait(false))
                        throw;
                    SessionChannelRejoined?.Invoke(orderedInput.SessionId);
                    await _hubConnection!.InvokeAsync("ForwardRemoteInput", orderedInput, ct);
                }
            }
        }
        finally
        {
            if (gateAcquired)
                _inputSendGate.Release();
        }
    }

    public async Task ReportRemoteControlStateAsync(
        Guid sessionId,
        bool controlActive,
        bool audioEnabled,
        ControlMode mode = ControlMode.Shared,
        bool privacyScreenEnabled = false,
        CancellationToken ct = default,
        string? emergencyShortcut = null,
        long? policySequence = null)
    {
        EnsureAuthenticated();
        await EnsureControlHubConnectedAsync(ct);
        var audioChanged = _remoteAudioEnabled != audioEnabled;
        _remoteAudioEnabled = audioEnabled;
        ActiveWebRtcSession?.SetAudioPlaybackEnabled(audioEnabled);
        _lastControlActive = controlActive;
        _lastControlMode = mode;
        _lastPrivacyScreen = privacyScreenEnabled;
        _lastEmergencyShortcut = emergencyShortcut;
        var effectivePolicySequence = policySequence ?? AllocateNextControlPolicySequence();
        if (audioChanged)
            RemoteAudioStateChanged?.Invoke(audioEnabled);
        await _hubConnection!.InvokeAsync(
            "ReportRemoteControlState",
            new RemoteControlStateDto(
                sessionId,
                controlActive,
                audioEnabled,
                _activeSessionPermissions,
                DateTimeOffset.UtcNow,
                mode,
                privacyScreenEnabled,
                emergencyShortcut,
                effectivePolicySequence),
            ct);
    }

    /// <summary>Changes only the Host audio playback state, preserving the last control policy.</summary>
    public async Task SetRemoteAudioPlaybackAsync(bool enabled, CancellationToken ct = default)
    {
        if (_activeSessionId is not Guid sessionId)
            return;

        var audioChanged = _remoteAudioEnabled != enabled;
        _remoteAudioEnabled = enabled;
        ActiveWebRtcSession?.SetAudioPlaybackEnabled(enabled);
        if (audioChanged)
            RemoteAudioStateChanged?.Invoke(enabled);

        await ReportRemoteControlStateAsync(
            sessionId,
            _lastControlActive,
            enabled,
            _lastControlMode,
            _lastPrivacyScreen,
            ct,
            _lastEmergencyShortcut);
    }

    public Task SetRemoteAudioEnabledAsync(
        Guid sessionId,
        bool enabled,
        bool controlActive,
        ControlMode mode = ControlMode.Shared,
        bool privacyScreenEnabled = false,
        CancellationToken ct = default) =>
        ReportRemoteControlStateAsync(sessionId, controlActive, enabled, mode, privacyScreenEnabled, ct);

    public Task StartWebRtcMediaSessionAsync(Guid sessionId, CancellationToken ct = default) =>
        StartWebRtcMediaSessionCoreAsync(sessionId, isRecovery: false, ct);

    public Task<IReadOnlyList<SessionModeCapabilityDto>> GetSessionModesAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<IReadOnlyList<SessionModeCapabilityDto>>(HttpMethod.Get, "/api/sessions/modes", payload: null, ct);

    public void CancelReconnect()
    {
        var sid = _activeSessionId ?? Guid.Empty;
        _recoveryCancelledByUser = true;
        CancelActiveRecovery();

        EmitRecoveryProgress(new SessionRecoveryProgressDto(
            sid,
            SessionRecoveryState.CancelledByUser,
            RecoveryFailureCategory.UserTerminatedSession,
            Volatile.Read(ref _consecutiveRecoveryFailures),
            _recoveryBackoff.MaxAttempts,
            NextRetryAtUtc: null,
            GracePeriodExpiresAtUtc: _recoveryDeadlineUtc,
            Headline: "Reconnection Cancelled",
            Detail: "Automatic reconnection was cancelled. Select Connect to try again.",
            CanCancel: false,
            CanRetryNow: sid != Guid.Empty,
            RequiresNewConnection: false));
        StatusMessage?.Invoke("Automatic reconnection cancelled by User.");
    }

    public async Task<bool> RetryReconnectNowAsync(CancellationToken ct = default)
    {
        if (_activeSessionId is not Guid sid || sid == Guid.Empty)
            return false;

        lock (_recoveryStateSync)
        {
            _recoveryCancelledByUser = false;
            _recoveryDeadlineUtc = DateTimeOffset.UtcNow.Add(_recoveryGracePeriod);
            _activeSessionRecoveryCts?.Cancel();
            _activeSessionRecoveryCts?.Dispose();
            _activeSessionRecoveryCts = new CancellationTokenSource();
        }

        Interlocked.Exchange(ref _consecutiveRecoveryFailures, 0);
        return await TriggerIceRecoveryAsync(sid, "ManualRetryNow", ct).ConfigureAwait(false);
    }

    public async Task<bool> NotifyNetworkChangedAsync(string reason = "NetworkInterfaceChanged", CancellationToken ct = default)
    {
        if (_activeSessionId is not Guid sid || sid == Guid.Empty)
            return false;

        return await TriggerIceRecoveryAsync(sid, reason, ct).ConfigureAwait(false);
    }

}
