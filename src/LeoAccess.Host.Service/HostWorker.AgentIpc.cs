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
    private async Task RunConsoleAgentSupervisorLoopAsync(CancellationToken stoppingToken)
    {
        uint previousObservedSession = 0;
        var nextAllowedLaunchUtc = DateTimeOffset.MinValue;
        var consecutiveLaunchFailures = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await EvaluateConsoleAgentSupervisionStepAsync(
                    () => previousObservedSession,
                    v => previousObservedSession = v,
                    () => nextAllowedLaunchUtc,
                    v => nextAllowedLaunchUtc = v,
                    () => consecutiveLaunchFailures,
                    v => consecutiveLaunchFailures = v,
                    stoppingToken,
                    () => _agentNotConnectedSince,
                    v => _agentNotConnectedSince = v);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Console agent supervisor iteration failed.");
            }

            await Task.Delay(_options.AgentSupervisorPollInterval, stoppingToken);
        }
    }

    internal async Task EvaluateConsoleAgentSupervisionStepAsync(
        Func<uint> getPreviousSession,
        Action<uint> setPreviousSession,
        Func<DateTimeOffset> getNextAllowedLaunch,
        Action<DateTimeOffset> setNextAllowedLaunch,
        Func<int> getFailures,
        Action<int> setFailures,
        CancellationToken ct,
        Func<DateTimeOffset?>? getNotConnectedSince = null,
        Action<DateTimeOffset?>? setNotConnectedSince = null)
    {
        var activeSession = _sessionSupervisor.GetActiveConsoleSessionId();
        var prevSession = getPreviousSession();

        if (activeSession != prevSession)
        {
            _logger.LogInformation(
                "Active Windows console session changed from {PreviousSession} to {CurrentSession}.",
                prevSession,
                activeSession);
            setPreviousSession(activeSession);
            setFailures(0);
            setNextAllowedLaunch(DateTimeOffset.MinValue);
            setNotConnectedSince?.Invoke(null);

            if (prevSession is not 0 and not 0xFFFFFFFF && IsIpcClientConnected)
            {
                await BroadcastToAgentAsync(
                    AgentIpcMessageType.SessionRevocationCommand,
                    new SessionRevokePayload(Guid.Empty, "Interactive console session switched."),
                    ct);
            }
        }

        if (IsIpcClientConnected)
        {
            setFailures(0);
            setNextAllowedLaunch(DateTimeOffset.MinValue);
            setNotConnectedSince?.Invoke(null);
            return;
        }

        if (activeSession is 0 or 0xFFFFFFFF)
        {
            setNotConnectedSince?.Invoke(null);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (_sessionSupervisor.IsAgentRunningInSession(activeSession))
        {
            if (getNotConnectedSince is null || setNotConnectedSince is null)
                return;

            var notConnectedSince = getNotConnectedSince();
            if (notConnectedSince is null)
            {
                setNotConnectedSince(now);
                return;
            }

            if (now - notConnectedSince.Value < _options.AgentIpcRecoveryTimeout)
                return;

            // The process is alive but never established its authenticated Agent pipe.
            // That is a hung/partially-started Agent; replace it instead of waiting forever.
            _logger.LogWarning(
                "Agent process in session {SessionId} has not connected to the service for {Seconds:F0}s; restarting it.",
                activeSession,
                (now - notConnectedSince.Value).TotalSeconds);
            if (!_sessionSupervisor.TerminateAgentInSession(activeSession))
            {
                setNotConnectedSince(now);
                return;
            }

            setNotConnectedSince(null);
            setFailures(0);
            setNextAllowedLaunch(DateTimeOffset.MinValue);
        }

        if (now < getNextAllowedLaunch())
            return;

        var expectedAgentPath = ResolveExpectedAgentExecutablePath();
        Interlocked.Increment(ref _agentLaunchAttempts);
        if (_sessionSupervisor.TryLaunchAgentInSession(activeSession, expectedAgentPath, out var msg))
        {
            _logger.LogInformation("Launched interactive Desktop Agent for session {SessionId}: {LaunchMessage}", activeSession, msg);
            setNotConnectedSince?.Invoke(now);
            var failures = getFailures();
            var delay = ScaleBackoff(_options.AgentInitialLaunchBackoff, _options.AgentMaxLaunchBackoff, failures);
            setFailures(Math.Min(failures + 1, 5));
            setNextAllowedLaunch(now.Add(delay));
        }
        else
        {
            var failures = getFailures();
            var delay = ScaleBackoff(_options.AgentInitialLaunchBackoff, _options.AgentMaxLaunchBackoff, failures);
            setFailures(Math.Min(failures + 1, 5));
            setNextAllowedLaunch(now.Add(delay));
            _logger.LogDebug("Console agent launch deferred for session {SessionId}: {Reason} (NextRetryIn={Delay}s)",
                activeSession, msg, delay.TotalSeconds);
        }
    }

    private async Task RunAgentIpcServerLoopAsync(CancellationToken stoppingToken)
    {
        var expectedAgentPath = ResolveExpectedAgentExecutablePath();
        var requireExeMatch = _options.RequireStrictAgentBinaryVerification && File.Exists(expectedAgentPath);

        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                if (!OperatingSystem.IsWindows())
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }

                var security = NamedPipeSecurityHelper.BuildRestrictedPipeSecurity();
                pipe = NamedPipeServerStreamAcl.Create(
                    _options.PipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    16384,
                    16384,
                    security);

                await pipe.WaitForConnectionAsync(stoppingToken);

                if (!_pipeVerifier.VerifyConnectedAgentProcess(
                    pipe,
                    expectedAgentPath,
                    requireExeMatch,
                    out var clientPid,
                    out var clientSessionId,
                    out var actualExe,
                    out var failureReason))
                {
                    Interlocked.Increment(ref _rejectedIpcClients);
                    _logger.LogWarning("Rejected unauthorized pipe client connection: {Reason} (Exe={Exe}).", failureReason, actualExe);
                    await pipe.DisposeAsync();
                    continue;
                }

                Interlocked.Exchange(ref _activeAgentPipe, pipe);
                Interlocked.Exchange(ref _outboundSeq, 0);
                _logger.LogInformation("Verified pipe process connection (PID={Pid}, WindowsSession={Session}, Exe={Exe}).", clientPid, clientSessionId, actualExe);

                var authenticated = await HandleAgentPipeSessionAsync(pipe, (int)clientPid, (int)clientSessionId, stoppingToken);
                if (!authenticated)
                {
                    Interlocked.Increment(ref _rejectedIpcClients);
                    _logger.LogWarning("Agent pipe client (PID={Pid}) failed IPC challenge-response handshake.", clientPid);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (ex is InvalidDataException or JsonException)
                {
                    Interlocked.Increment(ref _rejectedIpcClients);
                }
                _logger.LogWarning(ex, "Interactive Agent Named Pipe connection ended; awaiting reconnect.");
            }
            finally
            {
                Interlocked.CompareExchange(ref _activeAgentPipe, null, pipe);
                if (pipe is not null)
                {
                    await pipe.DisposeAsync();
                }
            }

            if (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken);
            }
        }
    }

    private async Task<bool> HandleAgentPipeSessionAsync(
        NamedPipeServerStream pipe,
        int osVerifiedPid,
        int osVerifiedSessionId,
        CancellationToken ct)
    {
        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        handshakeCts.CancelAfter(_options.HandshakeTimeout);

        var challengeNonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var challengeSeq = Interlocked.Increment(ref _outboundSeq);
        await AgentIpcProtocol.WriteEnvelopeAsync(
            pipe,
            AgentIpcMessageType.ServiceChallenge,
            new ServiceChallengePayload(challengeNonce, _config.DeviceId ?? Guid.Empty, DateTimeOffset.UtcNow),
            _ipcSecret,
            challengeSeq,
            handshakeCts.Token);

        long expectedInboundSeq = 1;
        var firstMessage = await AgentIpcProtocol.ReadEnvelopeAsync(pipe, handshakeCts.Token);
        if (!AgentIpcProtocol.ValidateSignedEnvelope(firstMessage, _ipcSecret, expectedInboundSeq, out var envError)
            || firstMessage!.MessageType != AgentIpcMessageType.AgentHello)
        {
            _logger.LogWarning("Rejected AgentHello envelope: {Error}", envError);
            return false;
        }

        expectedInboundSeq = firstMessage.SequenceNumber + 1;
        var hello = JsonSerializer.Deserialize<AgentHelloPayload>(firstMessage.PayloadJson);
        if (hello is null
            || hello.ProcessId != osVerifiedPid
            || hello.WindowsSessionId != osVerifiedSessionId
            || !AgentIpcProtocol.VerifyHelloProof(_ipcSecret, challengeNonce, hello))
        {
            var ackSeq = Interlocked.Increment(ref _outboundSeq);
            await AgentIpcProtocol.WriteEnvelopeAsync(
                pipe,
                AgentIpcMessageType.ServiceAck,
                new ServiceAckPayload(false, _config.DeviceId ?? Guid.Empty, "Invalid IPC challenge-response proof or PID/Session mismatch."),
                _ipcSecret,
                ackSeq,
                handshakeCts.Token);
            return false;
        }

        var okSeq = Interlocked.Increment(ref _outboundSeq);
        await AgentIpcProtocol.WriteEnvelopeAsync(
            pipe,
            AgentIpcMessageType.ServiceAck,
            new ServiceAckPayload(true, _config.DeviceId ?? Guid.Empty, "Host Service IPC authenticated."),
            _ipcSecret,
            okSeq,
            handshakeCts.Token);

        // Immediately restore any active authorised session onto the newly connected/restarted interactive Agent
        // so wake, unlock, or transient Agent restart seamlessly resumes capture and remote input!
        await TryResendActiveSessionGrantToAgentAsync(ct);

        using var pipeSessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var outboundFrameChannel = Channel.CreateBounded<LeoAccess.Contracts.Signalling.CaptureFramePreviewDto>(
            new BoundedChannelOptions(1)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.DropOldest
            });

        var frameForwardTask = Task.Run(async () =>
        {
            await foreach (var dto in outboundFrameChannel.Reader.ReadAllAsync(pipeSessionCts.Token))
            {
                if (!IsAuthorisedFrameSession(dto.SessionId) || _hubConnection is not { State: HubConnectionState.Connected })
                    continue;

                try
                {
                    await _hubConnection.InvokeAsync("ForwardCapturedFrame", dto, pipeSessionCts.Token);
                }
                catch (OperationCanceledException) when (pipeSessionCts.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Unable to forward captured frame preview for session {SessionId}.", dto.SessionId);
                }
            }
        }, CancellationToken.None);

        try
        {
            while (pipe.IsConnected && !ct.IsCancellationRequested)
            {
                using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readTimeoutCts.CancelAfter(_options.PipeMessageReadTimeout);

                AgentIpcEnvelope? msg;
                try
                {
                    msg = await AgentIpcProtocol.ReadEnvelopeAsync(pipe, readTimeoutCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning("Agent IPC pipe read timed out after {TimeoutSeconds}s; disconnecting idle client.",
                        _options.PipeMessageReadTimeout.TotalSeconds);
                    break;
                }

                if (msg is null)
                    break;

                if (!AgentIpcProtocol.ValidateSignedEnvelope(msg, _ipcSecret, expectedInboundSeq, out var msgError))
                {
                    Interlocked.Increment(ref _rejectedIpcClients);
                    _logger.LogWarning("Dropped invalid/replayed IPC message from agent: {Error}", msgError);
                    break;
                }

                expectedInboundSeq = msg.SequenceNumber + 1;

                switch (msg.MessageType)
                {
                    case AgentIpcMessageType.Heartbeat:
                        var hb = JsonSerializer.Deserialize<AgentHeartbeatPayload>(msg.PayloadJson);
                        _logger.LogDebug("Agent heartbeat from Windows Session {SessionId}.", hb?.WindowsSessionId);
                        await BroadcastToAgentAsync(
                            AgentIpcMessageType.Heartbeat,
                            new AgentHeartbeatPayload(osVerifiedSessionId, _activeAuthorisedSessionId, DateTimeOffset.UtcNow),
                            ct);
                        break;
                    case AgentIpcMessageType.ConsoleSessionStatus:
                        var cs = JsonSerializer.Deserialize<ConsoleSessionStatusPayload>(msg.PayloadJson);
                        if (cs is not null)
                        {
                            _isInteractiveSessionLocked = cs.IsLocked;
                            _logger.LogInformation("Agent console session {SessionId} status: Locked={Locked}, Active={Active}.",
                                cs.WindowsSessionId, cs.IsLocked, cs.IsConsoleActive);

                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    await ReportDeviceStatusAsync(
                                        ActiveAuthorisedSessionId is not null ? DeviceStatus.InSession : DeviceStatus.Online,
                                        CancellationToken.None,
                                        powerState: _isSystemSuspended ? "Suspend" : "Awake",
                                        isSessionLocked: cs.IsLocked,
                                        reason: cs.IsLocked ? "Windows interactive session locked." : "Windows interactive session unlocked.");

                                    if (ActiveAuthorisedSessionId is Guid activeSid && activeSid != Guid.Empty && _hubConnection is { State: HubConnectionState.Connected })
                                    {
                                        await ReportWebRtcNegotiationStateAsync(
                                            new WebRtcNegotiationStateDto(
                                                activeSid,
                                                cs.IsLocked ? "HostLocked" : "HostUnlocked",
                                                ActiveAuthorisedRelayOnly ? "relay" : "all",
                                                _activeWebRtcSession?.ObservedCandidatePair?.LocalCandidateType,
                                                !cs.IsLocked && (_activeWebRtcSession?.ControllerMediaVerified ?? false),
                                                cs.IsLocked
                                                    ? "Host Windows desktop is locked; waiting for owner to unlock."
                                                    : "Host Windows desktop unlocked; resuming screen capture and input.",
                                                DateTimeOffset.UtcNow),
                                            CancellationToken.None);

                                        if (!cs.IsLocked && _activeWebRtcSession is { IsDisposed: false } s && s.SessionId == activeSid)
                                        {
                                            s.RequestRecoveryKeyFrame("WindowsSessionUnlocked");
                                        }
                                    }
                                }
                                catch
                                {
                                    // Best-effort status sync on lock/unlock.
                                }
                            });
                        }
                        break;
                    case AgentIpcMessageType.PowerStateChanged:
                        var pwr = JsonSerializer.Deserialize<HostPowerEventPayload>(msg.PayloadJson);
                        if (pwr is not null && !string.IsNullOrWhiteSpace(pwr.PowerEvent))
                        {
                            _ = Task.Run(() => HandlePowerEventAsync(pwr.PowerEvent, CancellationToken.None));
                        }
                        break;
                    case AgentIpcMessageType.MediaStatusReport:
                        var media = JsonSerializer.Deserialize<MediaStatusPayload>(msg.PayloadJson);
                        _logger.LogInformation("Agent media status for {SessionId}: {Detail}", media?.SessionId, media?.Detail);
                        break;
                    case AgentIpcMessageType.CaptureFramePreview:
                        var frame = JsonSerializer.Deserialize<CaptureFramePreviewPayload>(msg.PayloadJson);
                        if (frame is not null
                            && IsAuthorisedFrameSession(frame.SessionId)
                            && !string.IsNullOrWhiteSpace(frame.JpegBase64)
                            && frame.JpegBase64.Length <= 465_000
                            && frame.Width is > 0 and <= 16384
                            && frame.Height is > 0 and <= 16384
                            && _hubConnection is { State: HubConnectionState.Connected })
                        {
                            outboundFrameChannel.Writer.TryWrite(new LeoAccess.Contracts.Signalling.CaptureFramePreviewDto(
                                frame.SessionId,
                                frame.MonitorIndex,
                                frame.Width,
                                frame.Height,
                                frame.ProviderName,
                                frame.FrameNumber,
                                frame.JpegBase64,
                                frame.CapturedAtUtc));
                        }
                        break;
                    case AgentIpcMessageType.CaptureDiagnostics:
                        var diag = JsonSerializer.Deserialize<CaptureDiagnosticsPayload>(msg.PayloadJson);
                        if (diag is not null
                            && IsAuthorisedFrameSession(diag.SessionId)
                            && _hubConnection is { State: HubConnectionState.Connected })
                        {
                            try
                            {
                                await _hubConnection.InvokeAsync(
                                    "ForwardCaptureDiagnostics",
                                    new LeoAccess.Contracts.Signalling.CaptureDiagnosticsDto(
                                        diag.SessionId,
                                        diag.ProviderName,
                                        diag.MonitorIndex,
                                        diag.Width,
                                        diag.Height,
                                        diag.CapturedFrames,
                                        diag.ActualFps,
                                        diag.Status,
                                        diag.LastError,
                                        diag.IsSessionUnavailable),
                                    ct);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogDebug(ex, "Unable to forward capture diagnostics for session {SessionId}.", diag.SessionId);
                            }
                        }
                        break;
                    case AgentIpcMessageType.RemoteInputStatus:
                        var inputStatus = JsonSerializer.Deserialize<RemoteInputStatusPayload>(msg.PayloadJson);
                        if (inputStatus?.Diagnostics is not null
                            && IsAuthorisedSession(inputStatus.Diagnostics.SessionId)
                            && _hubConnection is { State: HubConnectionState.Connected })
                        {
                            try
                            {
                                await _hubConnection.InvokeAsync("ReportRemoteInputDiagnostics", inputStatus.Diagnostics, ct);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogDebug(ex, "Unable to forward remote input diagnostics for session {SessionId}.", inputStatus.Diagnostics.SessionId);
                            }
                        }
                        break;
                    case AgentIpcMessageType.LocalSessionStopRequest:
                        var stopReq = JsonSerializer.Deserialize<LocalSessionStopPayload>(msg.PayloadJson);
                        if (stopReq is not null)
                        {
                            var sidToRevoke = stopReq.SessionId != Guid.Empty
                                ? stopReq.SessionId
                                : (ActiveAuthorisedSessionId ?? Guid.Empty);
                            var reason = string.IsNullOrWhiteSpace(stopReq.Reason)
                                ? "Stopped and revoked locally by Host desktop user."
                                : stopReq.Reason;

                            _logger.LogWarning("Host Agent requested immediate local Stop & Revoke for session {SessionId}: {Reason}", sidToRevoke, reason);

                            if (sidToRevoke != Guid.Empty && _hubConnection is { State: HubConnectionState.Connected })
                            {
                                try
                                {
                                    await _hubConnection.InvokeAsync(
                                        "RequestLocalHostSessionRevoke",
                                        new SessionTerminationDto(sidToRevoke, reason),
                                        ct);
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogWarning(ex, "Failed notifying Backend of local Host session revocation for {SessionId}.", sidToRevoke);
                                }
                            }

                            lock (_sessionStateLock)
                            {
                                if (sidToRevoke == Guid.Empty || _activeAuthorisedSessionId == sidToRevoke)
                                {
                                    _activeAuthorisedSessionId = null;
                                    _activeAuthorisedPermissions = DevicePermission.None;
                                    _activeAuthorisedViewScreen = false;
                                }
                            }

                            await DisposeActiveWebRtcSessionAsync(sidToRevoke == Guid.Empty ? null : sidToRevoke);
                            await BroadcastToAgentAsync(
                                AgentIpcMessageType.SessionRevocationCommand,
                                new SessionRevokePayload(sidToRevoke, reason),
                                CancellationToken.None);
                        }
                        break;
                }
            }
        }
        finally
        {
            outboundFrameChannel.Writer.TryComplete();
            await pipeSessionCts.CancelAsync();
            await frameForwardTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        return true;
    }

    private bool IsAuthorisedSession(Guid sessionId)
    {
        if (sessionId == Guid.Empty)
            return false;

        lock (_sessionStateLock)
        {
            return _activeAuthorisedSessionId == sessionId;
        }
    }

    private bool IsAuthorisedFrameSession(Guid sessionId)
    {
        if (sessionId == Guid.Empty)
            return false;

        lock (_sessionStateLock)
        {
            return _activeAuthorisedSessionId == sessionId && _activeAuthorisedViewScreen;
        }
    }

    private async Task ForwardRemoteInputToAgentAsync(RemoteInputEventDto input, DevicePermission grantedPermissions)
    {
        try
        {
            await BroadcastToAgentAsync(
                AgentIpcMessageType.RemoteInputCommand,
                new RemoteInputCommandPayload(input, grantedPermissions),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to forward remote input command to Agent.");
        }
    }

    public Task SendToAgentForTestAsync<T>(AgentIpcMessageType type, T payload, CancellationToken ct) =>
        BroadcastToAgentAsync(type, payload, ct);

    private async Task BroadcastToAgentAsync<T>(AgentIpcMessageType type, T payload, CancellationToken ct)
    {
        var pipe = Volatile.Read(ref _activeAgentPipe);
        if (pipe is null || !pipe.IsConnected)
            return;

        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        writeCts.CancelAfter(_options.PipeWriteTimeout);

        await _pipeWriteLock.WaitAsync(writeCts.Token);
        try
        {
            if (pipe.IsConnected)
            {
                var seq = Interlocked.Increment(ref _outboundSeq);
                await AgentIpcProtocol.WriteEnvelopeAsync(pipe, type, payload, _ipcSecret, seq, writeCts.Token);
            }
        }
        finally
        {
            _pipeWriteLock.Release();
        }
    }

}
