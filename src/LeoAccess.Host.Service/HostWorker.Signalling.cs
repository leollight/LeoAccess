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
    private async Task RunBackendAuthAndSignallingLoopAsync(CancellationToken stoppingToken)
    {
        var backoff = _options.AuthFailureInitialBackoff;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_forceHubReconnectAfterResume)
                {
                    _forceHubReconnectAfterResume = false;
                    if (_hubConnection is not null)
                    {
                        try { await _hubConnection.DisposeAsync(); } catch { }
                        _hubConnection = null;
                    }
                    // Force fresh challenge-response auth so expired or pre-sleep tokens are replaced cleanly.
                    _accessToken = null;
                    _tokenExpiresAt = DateTimeOffset.MinValue;
                }

                if (_accessToken is null || _tokenExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(5))
                {
                    var authResult = await AuthenticateDeviceAsync(stoppingToken);
                    if (!authResult.Authenticated)
                    {
                        if (authResult.IsRevoked)
                        {
                            State = HostServiceRuntimeState.Revoked;
                            _logger.LogError("Device has been REVOKED by administrator. Halting session acceptance.");
                            await BroadcastToAgentAsync(
                                AgentIpcMessageType.SessionRevocationCommand,
                                new SessionRevokePayload(Guid.Empty, "Device revoked by administrator"),
                                stoppingToken);
                            await WaitControlLoopDelayAsync(TimeSpan.FromSeconds(30), stoppingToken);
                            continue;
                        }

                        State = HostServiceRuntimeState.DegradedBackend;
                        Interlocked.Increment(ref _failedBackendAttempts);
                        _logger.LogWarning("Device authentication deferred: {Reason}. Retrying in {Delay}s.", authResult.Reason, backoff.TotalSeconds);
                        await WaitControlLoopDelayAsync(backoff, stoppingToken);
                        backoff = NextBackoffWithJitter(backoff, _options.AuthFailureMaxBackoff);
                        continue;
                    }
                }

                if (_hubConnection is null || _hubConnection.State == HubConnectionState.Disconnected)
                {
                    await ConnectSignallingHubAsync(stoppingToken);
                    await ReportDeviceStatusAsync(
                        DeviceStatus.Online,
                        stoppingToken,
                        powerState: "Awake",
                        isSessionLocked: _isInteractiveSessionLocked);
                    await RejoinActiveSessionAfterHubConnectedAsync(isResume: _lastResumedAtUtc.HasValue && (DateTimeOffset.UtcNow - _lastResumedAtUtc.Value) < TimeSpan.FromMinutes(3), stoppingToken);
                }

                if (_hubConnection?.State == HubConnectionState.Connected)
                {
                    State = HostServiceRuntimeState.Running;
                    backoff = _options.AuthFailureInitialBackoff;

                    // Send periodic live heartbeat while awake so Backend always has truthful Host availability!
                    if (!_isSystemSuspended)
                    {
                        // Application-level probe: a half-open SignalR socket still reports
                        // Connected, and only a real server round-trip proves the peer is alive.
                        try
                        {
                            await _hubConnection.InvokeAsync<DateTimeOffset>(
                                "DeviceHeartbeat",
                                _isInteractiveSessionLocked,
                                "Awake",
                                stoppingToken);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _logger.LogDebug(ex, "Hub liveness probe failed; the HTTP status report still refreshes presence.");
                        }

                        await ReportDeviceStatusAsync(
                            DeviceStatus.Online,
                            stoppingToken,
                            powerState: "Awake",
                            isSessionLocked: _isInteractiveSessionLocked);
                    }
                }
                else
                {
                    State = HostServiceRuntimeState.DegradedBackend;
                    Interlocked.Increment(ref _failedBackendAttempts);
                }

                await WaitControlLoopDelayAsync(_options.BackendPollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                State = HostServiceRuntimeState.DegradedBackend;
                Interlocked.Increment(ref _failedBackendAttempts);
                _logger.LogWarning(ex, "Backend connectivity unavailable in Host Service control loop; retrying in {Delay}s.", backoff.TotalSeconds);
                await WaitControlLoopDelayAsync(backoff, stoppingToken);
                backoff = NextBackoffWithJitter(backoff, _options.AuthFailureMaxBackoff);
            }
        }
    }

    private async Task<(bool Authenticated, bool IsRevoked, string Reason)> AuthenticateDeviceAsync(CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient();
        client.BaseAddress = new Uri(_config.BackendBaseUrl.TrimEnd('/'));
        var deviceId = _config.DeviceId!.Value;

        using var challengeRes = await client.PostAsJsonAsync("/api/devices/challenge", new DeviceChallengeRequestDto(deviceId), ct);
        if (challengeRes.StatusCode == HttpStatusCode.Forbidden)
        {
            return (false, IsRevoked: true, "Device rejected or revoked during challenge.");
        }
        challengeRes.EnsureSuccessStatusCode();

        var challenge = await challengeRes.Content.ReadFromJsonAsync<DeviceChallengeDto>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Empty challenge payload from backend.");

        var protectedKey = await File.ReadAllBytesAsync(_config.IdentityFilePath, ct);
        var nonceBytes = Convert.FromBase64String(challenge.NonceBase64);
        var signature = _identityService.SignChallenge(protectedKey, nonceBytes);

        var authReq = new DeviceChallengeResponseDto(deviceId, challenge.NonceBase64, Convert.ToBase64String(signature));
        using var authRes = await client.PostAsJsonAsync("/api/devices/authenticate", authReq, ct);

        if (authRes.StatusCode == HttpStatusCode.Forbidden)
        {
            var body = await authRes.Content.ReadAsStringAsync(ct);
            var revoked = body.Contains("revoked", StringComparison.OrdinalIgnoreCase);
            return (false, revoked, body);
        }

        authRes.EnsureSuccessStatusCode();
        var authDto = await authRes.Content.ReadFromJsonAsync<DeviceAuthResponseDto>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Empty authentication response from backend.");

        _accessToken = authDto.AccessToken;
        _tokenExpiresAt = authDto.ExpiresAt;

        var runtimeConfig = await _configStore.FetchRuntimeConfigAsync(client, _config, _accessToken, ct);
        await TryApplySignedServerMigrationAsync(runtimeConfig, ct);
        Interlocked.Increment(ref _successfulAuthCount);
        _logger.LogInformation("Device authenticated via ECDSA challenge-response (DeviceId={DeviceId}, TokenExpires={ExpiresAt}).",
            deviceId, _tokenExpiresAt);
        return (true, false, string.Empty);
    }

    internal async Task<bool> TryApplySignedServerMigrationAsync(
        LeoAccess.Contracts.Configuration.RuntimeConfigurationDto? runtimeConfig,
        CancellationToken ct)
    {
        var migration = runtimeConfig?.ServerMigration;
        if (migration is null)
            return false;

        if (!ServerMigrationApplyPolicy.TryValidate(
                migration,
                _serverMigrationVerifier,
                DateTimeOffset.UtcNow,
                _config.LastAppliedConfigVersion,
                allowHttpLoopback: false,
                out var targetUrl,
                out var validationError))
        {
            _logger.LogWarning(
                "Rejected server migration v{Version}: {Error}. Current server remains '{Current}'.",
                migration.ConfigVersion,
                validationError,
                _config.BackendBaseUrl);
            return false;
        }

        if (string.Equals(targetUrl, _config.BackendBaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            _config.LastAppliedConfigVersion = migration.ConfigVersion;
            _configStore.Save(_config);
            return false;
        }

        try
        {
            var targetUri = new Uri(targetUrl, UriKind.Absolute);
            var probeClient = _httpClientFactory.CreateClient();
            probeClient.Timeout = TimeSpan.FromSeconds(8);
            using var healthRes = await probeClient.GetAsync(new Uri(targetUri, "/api/health"), ct);
            if (!healthRes.IsSuccessStatusCode)
            {
                _logger.LogWarning("Server migration target '{TargetUrl}' failed health verification (HTTP {Status}); retaining current server '{Current}'.",
                    targetUrl, (int)healthRes.StatusCode, _config.BackendBaseUrl);
                return false;
            }

            _config.PreviousBackendBaseUrl = _config.BackendBaseUrl;
            _config.BackendBaseUrl = targetUrl;
            _config.LastAppliedConfigVersion = migration.ConfigVersion;
            _configStore.Save(_config);
            _forceHubReconnectAfterResume = true;
            _logger.LogInformation("Applied signed server configuration update v{Version}: migrated backend endpoint from '{Old}' to '{New}'.",
                migration.ConfigVersion, _config.PreviousBackendBaseUrl, _config.BackendBaseUrl);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not verify replacement server endpoint '{TargetUrl}'; retaining current server '{Current}'.",
                targetUrl, _config.BackendBaseUrl);
            return false;
        }
    }

    private async Task ReportDeviceStatusAsync(
        DeviceStatus status,
        CancellationToken ct,
        string? powerState = null,
        bool? isSessionLocked = null,
        string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(_accessToken) || _config.DeviceId is null)
            return;

        var client = _httpClientFactory.CreateClient();
        client.BaseAddress = new Uri(_config.BackendBaseUrl.TrimEnd('/'));
        using var req = new HttpRequestMessage(HttpMethod.Patch, $"/api/devices/{_config.DeviceId}/status")
        {
            Content = JsonContent.Create(new UpdateDeviceStatusDto(status, ReportedPrivateIp: null, PowerState: powerState, IsSessionLocked: isSessionLocked, Reason: reason))
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        using var res = await client.SendAsync(req, ct);
        if (res.StatusCode == HttpStatusCode.Unauthorized)
        {
            // The service token is short-lived. Invalidate it so the control loop performs
            // a fresh challenge-response instead of retrying the same rejected token.
            _accessToken = null;
            _tokenExpiresAt = DateTimeOffset.MinValue;
            _logger.LogInformation("Device status token was rejected; scheduling re-authentication.");
            return;
        }

        if (!res.IsSuccessStatusCode)
        {
            _logger.LogDebug("Device status update to {Status} returned HTTP {Code}.", status, (int)res.StatusCode);
        }
    }

    private async Task RejoinActiveSessionAfterHubConnectedAsync(bool isResume, CancellationToken ct)
    {
        if (ActiveAuthorisedSessionId is not Guid activeSessionId || activeSessionId == Guid.Empty)
            return;
        if (_hubConnection is not { State: HubConnectionState.Connected })
            return;

        try
        {
            await _hubConnection.InvokeAsync("JoinSessionChannel", activeSessionId, ct);
            var phase = isResume ? "HostResumed" : "HostChannelRejoined";
            var detail = isResume
                ? (_isInteractiveSessionLocked
                    ? "Host resumed from Windows Sleep and reconnected; waiting for Windows desktop unlock."
                    : "Host resumed from Windows Sleep and rejoined active session channel.")
                : "Host SignalR rejoined active session channel after reconnect.";
            await ReportWebRtcNegotiationStateAsync(
                new WebRtcNegotiationStateDto(
                    activeSessionId,
                    phase,
                    ActiveAuthorisedRelayOnly ? "relay" : "all",
                    _activeWebRtcSession?.ObservedCandidatePair?.LocalCandidateType,
                    _activeWebRtcSession?.ControllerMediaVerified ?? false,
                    detail,
                    DateTimeOffset.UtcNow),
                ct);
            if (isResume)
            {
                await ReportWebRtcNegotiationStateAsync(
                    new WebRtcNegotiationStateDto(
                        activeSessionId,
                        "HostChannelRejoined",
                        ActiveAuthorisedRelayOnly ? "relay" : "all",
                        _activeWebRtcSession?.ObservedCandidatePair?.LocalCandidateType,
                        false,
                        "Host ready to renegotiate WebRTC after Windows wake/reconnect.",
                        DateTimeOffset.UtcNow),
                    ct);
            }
            if (_options.EnableWebRtcHostPipeline
                && _activeWebRtcSession is { IsDisposed: false } session
                && session.SessionId == activeSessionId)
            {
                session.RequestRecoveryKeyFrame(isResume ? "HostPowerResume" : "SignallingReconnected");
            }
            await TryResendActiveSessionGrantToAgentAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to re-join session channel {SessionId} after SignalR connect/resume; checking if session ended or was revoked.", activeSessionId);
            if (ex.Message.Contains("denied", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("revoked", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("ended", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("terminal", StringComparison.OrdinalIgnoreCase))
            {
                ClearActiveAuthorisedSession(activeSessionId);
                await DisposeActiveWebRtcSessionAsync(activeSessionId);
                await BroadcastToAgentAsync(
                    AgentIpcMessageType.SessionRevocationCommand,
                    new SessionRevokePayload(activeSessionId, "Session is no longer active on backend after reconnect."),
                    CancellationToken.None);
            }
        }
    }

    private void ClearActiveAuthorisedSession(Guid? expectedSessionId)
    {
        lock (_sessionStateLock)
        {
            if (expectedSessionId is null || expectedSessionId == Guid.Empty || _activeAuthorisedSessionId == expectedSessionId)
            {
                _activeAuthorisedSessionId = null;
                _activeAuthorisedControllerUserId = Guid.Empty;
                _activeAuthorisedControllerIdentity = null;
                _activeAuthorisedControllerRole = null;
                _activeAuthorisedPermissions = DevicePermission.None;
                _activeAuthorisedViewScreen = false;
            }
        }
    }

    private async Task TryResendActiveSessionGrantToAgentAsync(CancellationToken ct)
    {
        SessionGrantPayload? grant = null;
        lock (_sessionStateLock)
        {
            if (_activeAuthorisedSessionId is Guid sid && sid != Guid.Empty)
            {
                grant = new SessionGrantPayload(
                    sid,
                    _activeAuthorisedControllerUserId,
                    _activeAuthorisedPermissions,
                    _activeAuthorisedRelayOnly,
                    _activeAuthorisedControllerIdentity,
                    _activeAuthorisedControllerRole);
            }
        }

        if (grant is not null && IsIpcClientConnected)
        {
            await BroadcastToAgentAsync(AgentIpcMessageType.SessionAuthorisationGrant, grant, ct);
        }
    }

    private async Task ConnectSignallingHubAsync(CancellationToken ct)
    {
        if (_hubConnection is not null)
        {
            await _hubConnection.DisposeAsync();
        }

        var hubUrl = $"{_config.BackendBaseUrl.TrimEnd('/')}/hubs/signalling";
        var hubBuilder = new HubConnectionBuilder()
            .WithUrl(hubUrl, options =>
            {
                options.AccessTokenProvider = async () =>
                {
                    try
                    {
                        if (_accessToken is null || _tokenExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(2))
                        {
                            await AuthenticateDeviceAsync(CancellationToken.None);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Token refresh during SignalR reconnect failed; retrying on next loop.");
                    }
                    return _accessToken;
                };
            })
            .AddJsonProtocol(opt => opt.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        _hubConnection = _options.HubReconnectDelays is { Length: > 0 } delays
            ? hubBuilder.WithAutomaticReconnect(delays).Build()
            : hubBuilder.WithAutomaticReconnect(new InfiniteHubRetryPolicy()).Build();

        _hubConnection.Reconnecting += ex =>
        {
            State = HostServiceRuntimeState.DegradedBackend;
            _logger.LogWarning(ex, "SignalR hub connection lost; attempting automatic reconnect.");
            return Task.CompletedTask;
        };

        _hubConnection.Closed += ex =>
        {
            if (State != HostServiceRuntimeState.Stopping && State != HostServiceRuntimeState.Revoked)
            {
                State = HostServiceRuntimeState.DegradedBackend;
                _logger.LogWarning(ex, "SignalR hub closed; control loop will recover connection.");
            }
            return Task.CompletedTask;
        };

        _hubConnection.Reconnected += async _ =>
        {
            State = HostServiceRuntimeState.Running;
            _logger.LogInformation("SignalR hub reconnected; rejoining active session channel and updating device status.");

            await RejoinActiveSessionAfterHubConnectedAsync(isResume: false, CancellationToken.None);

            try
            {
                await ReportDeviceStatusAsync(
                    ActiveAuthorisedSessionId is not null ? DeviceStatus.InSession : DeviceStatus.Online,
                    CancellationToken.None,
                    powerState: "Awake",
                    isSessionLocked: _isInteractiveSessionLocked);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to update device status after SignalR reconnect.");
            }
        };

        _hubConnection.On<SessionGrantPayload>("SessionAuthorised", async grant =>
        {
            _logger.LogInformation("Received SessionAuthorised for {SessionId} (RelayOnly={RelayOnly}, Perms={Perms}).",
                grant.SessionId, grant.RelayOnlyEnforced, grant.GrantedPermissions);

            Guid? previousSessionId;
            lock (_sessionStateLock)
            {
                previousSessionId = _activeAuthorisedSessionId;
                _activeAuthorisedSessionId = grant.SessionId;
                _activeAuthorisedControllerUserId = grant.ControllerUserId;
                _activeAuthorisedControllerIdentity = grant.ControllerIdentity;
                _activeAuthorisedControllerRole = grant.ControllerRole;
                _activeAuthorisedPermissions = grant.GrantedPermissions;
                _activeAuthorisedViewScreen = grant.GrantedPermissions.HasFlag(DevicePermission.ViewScreen);
                _activeAuthorisedRelayOnly = grant.RelayOnlyEnforced;
            }

            if (previousSessionId is Guid prevSession && prevSession != Guid.Empty && prevSession != grant.SessionId)
            {
                await DisposeActiveWebRtcSessionAsync(prevSession);
            }

            if (_hubConnection is not null && _hubConnection.State == HubConnectionState.Connected)
            {
                if (previousSessionId is Guid prevId && prevId != Guid.Empty && prevId != grant.SessionId)
                {
                    try
                    {
                        await _hubConnection.InvokeAsync("LeaveSessionChannel", prevId);
                    }
                    catch
                    {
                        // Best-effort cleanup of prior session group.
                    }
                }

                try
                {
                    await _hubConnection.InvokeAsync("JoinSessionChannel", grant.SessionId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to join SignalR channel for session {SessionId}.", grant.SessionId);
                }
            }

            await BroadcastToAgentAsync(
                AgentIpcMessageType.SessionAuthorisationGrant,
                grant,
                CancellationToken.None);
        });

        _hubConnection.On<OfferDto>("ReceiveOffer", offer =>
        {
            if (!IsAuthorisedSession(offer.SessionId))
                return;

            OfferReceived?.Invoke(offer);
            if (_options.EnableWebRtcHostPipeline && IsAuthorisedFrameSession(offer.SessionId))
            {
                // Offload off SignalR receive dispatcher so outbound ForwardAnswer InvokeAsync does not deadlock the receive loop.
                _webRtcSignalQueue.Writer.TryWrite(() => HandleWebRtcOfferAsync(offer));
            }
        });

        _hubConnection.On<IceCandidateDto>("ReceiveIceCandidate", candidate =>
        {
            if (!IsAuthorisedSession(candidate.SessionId))
                return;

            IceCandidateReceived?.Invoke(candidate);
            if (_options.EnableWebRtcHostPipeline && IsAuthorisedFrameSession(candidate.SessionId))
            {
                _webRtcSignalQueue.Writer.TryWrite(() => HandleWebRtcIceCandidateAsync(candidate));
            }
        });

        _hubConnection.On<IceRestartRequestDto>("ReceiveIceRestart", restart =>
        {
            if (!IsAuthorisedSession(restart.SessionId))
                return;

            IceRestartRequested?.Invoke(restart);
            if (_options.EnableWebRtcHostPipeline && IsAuthorisedFrameSession(restart.SessionId))
            {
                _webRtcSignalQueue.Writer.TryWrite(() => HandleWebRtcIceRestartAsync(restart));
            }
        });

        _hubConnection.On<WebRtcNegotiationStateDto>("ReceiveWebRtcNegotiationState", state =>
        {
            if (IsAuthorisedSession(state.SessionId))
                WebRtcNegotiationStateReceived?.Invoke(state);
        });

        _hubConnection.On<ControllerMediaAcknowledgementDto>("ReceiveControllerMediaAcknowledgement", ack =>
        {
            if (!IsAuthorisedSession(ack.SessionId))
                return;

            ControllerMediaAcknowledgementReceived?.Invoke(ack);
            if (_activeWebRtcSession is { IsDisposed: false } session && session.SessionId == ack.SessionId)
                session.RecordControllerAcknowledgement(ack);
        });

        _hubConnection.On<RemoteInputEventDto>("ReceiveRemoteInput", input =>
        {
            DevicePermission currentPerms;
            lock (_sessionStateLock)
            {
                if (input is null || input.SessionId == Guid.Empty || _activeAuthorisedSessionId != input.SessionId)
                    return;

                currentPerms = _activeAuthorisedPermissions;
            }

            if (!RemoteInputSessionGuard.TryValidatePayload(input, out _)
                || !RemoteInputSessionGuard.IsPermissionGrantedForEvent(input.Kind, currentPerms))
            {
                return;
            }

            RemoteInputReceived?.Invoke(input);
            // Forward input over HMAC-signed IPC to the interactive desktop Agent (never inject from Session 0).
            _webRtcSignalQueue.Writer.TryWrite(() => ForwardRemoteInputToAgentAsync(input, currentPerms));
        });

        _hubConnection.On<RemoteControlStateDto>("ReceiveRemoteControlState", state =>
        {
            if (state is null || !IsAuthorisedSession(state.SessionId))
                return;

            if (_activeWebRtcSession is { IsDisposed: false } session && session.SessionId == state.SessionId)
            {
                var allowAudio = ActiveAuthorisedPermissions.HasFlag(DevicePermission.AudioAccess) && state.AudioEnabled;
                session.SetAudioEnabled(allowAudio);
            }
        });

        _hubConnection.On<SessionTerminationDto>("SessionRevoked", async termination =>
        {
            _logger.LogWarning("Received SessionRevoked for {SessionId}: {Reason}", termination.SessionId, termination.Reason);
            lock (_sessionStateLock)
            {
                if (termination.SessionId == Guid.Empty || _activeAuthorisedSessionId == termination.SessionId)
                {
                    _activeAuthorisedSessionId = null;
                    _activeAuthorisedPermissions = DevicePermission.None;
                    _activeAuthorisedViewScreen = false;
                }
            }

            await DisposeActiveWebRtcSessionAsync(termination.SessionId == Guid.Empty ? null : termination.SessionId);

            if (_hubConnection is not null && _hubConnection.State == HubConnectionState.Connected && termination.SessionId != Guid.Empty)
            {
                try
                {
                    await _hubConnection.InvokeAsync("LeaveSessionChannel", termination.SessionId);
                }
                catch
                {
                    // Best-effort group leave.
                }
            }

            await BroadcastToAgentAsync(
                AgentIpcMessageType.SessionRevocationCommand,
                new SessionRevokePayload(termination.SessionId, termination.Reason),
                CancellationToken.None);
        });

        _hubConnection.On<RepeatInvitationResolutionDto>("RepeatInvitationResolved", async resolution =>
        {
            _logger.LogInformation(
                "Repeat invitation {RequestId} resolved for device {DeviceId}: approved={Approved}.",
                resolution.RequestId,
                resolution.DeviceId,
                resolution.Approved);

            var config = _configStore.LoadOrCreate();
            var stagedPath = string.IsNullOrWhiteSpace(config.StagedIdentityFilePath)
                ? _configStore.ResolveStagedIdentityKeyFilePath()
                : config.StagedIdentityFilePath;

            if (resolution.Approved && File.Exists(stagedPath))
            {
                var identityPath = string.IsNullOrWhiteSpace(config.IdentityFilePath)
                    ? _configStore.ResolveIdentityKeyFilePath()
                    : config.IdentityFilePath;
                try
                {
                    var stagedBytes = await File.ReadAllBytesAsync(stagedPath);
                    _configStore.WriteProtectedIdentityKeyFile(identityPath, stagedBytes);

                    config.IdentityFilePath = identityPath;
                    config.PublicKeyFingerprint = resolution.ApprovedKeyFingerprint
                        ?? config.StagedKeyFingerprint
                        ?? config.PublicKeyFingerprint;
                    config.StagedIdentityFilePath = null;
                    config.StagedKeyFingerprint = null;
                    config.PendingEnrolmentToken = null;
                    _configStore.Save(config);

                    // The old key remains valid on the backend. Clear the token so the next
                    // reconnect/restart authenticates with the newly promoted key.
                    _accessToken = null;
                    _tokenExpiresAt = DateTimeOffset.MinValue;
                    _logger.LogInformation("Promoted approved repeat-invitation identity for device {DeviceId}.", resolution.DeviceId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not promote approved repeat-invitation identity for device {DeviceId}.", resolution.DeviceId);
                }
            }
            else
            {
                // Rejected/expired: discard the proposed key and keep the old identity.
                try
                {
                    if (File.Exists(stagedPath))
                        File.Delete(stagedPath);
                }
                catch
                {
                    // Best-effort cleanup.
                }

                config.StagedIdentityFilePath = null;
                config.StagedKeyFingerprint = null;
                _configStore.Save(config);
            }

            await Task.CompletedTask;
        });

        _hubConnection.On<SessionTerminationDto>("DeviceRevoked", async termination =>
        {
            _logger.LogError("Received DeviceRevoked: {Reason}", termination.Reason);
            State = HostServiceRuntimeState.Revoked;
            lock (_sessionStateLock)
            {
                _activeAuthorisedSessionId = null;
                _activeAuthorisedPermissions = DevicePermission.None;
                _activeAuthorisedViewScreen = false;
            }
            _accessToken = null;
            _tokenExpiresAt = DateTimeOffset.MinValue;

            await DisposeActiveWebRtcSessionAsync(null);
            await BroadcastToAgentAsync(
                AgentIpcMessageType.SessionRevocationCommand,
                new SessionRevokePayload(Guid.Empty, termination.Reason),
                CancellationToken.None);

            if (_hubConnection is not null)
            {
                try
                {
                    await _hubConnection.StopAsync();
                }
                catch
                {
                    // Best-effort SignalR disconnect on device revocation.
                }
            }
        });

        await _hubConnection.StartAsync(ct);
        _logger.LogInformation("Host Service connected to SignalR hub.");
    }
}
