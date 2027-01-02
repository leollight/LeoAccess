using System.Collections.Concurrent;
using System.Diagnostics;
using LeoAccess.Backend.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Ipc;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Media;
using LeoAccess.Media.Input;
using LeoAccess.Security;

namespace LeoAccess.Backend.Hubs;

[Authorize]
public sealed class SignallingHub : Hub
{
    public const string ControlPlaneGroup = "control-plane-observers";
    public const string AllDevicesGroup = "all-devices";

    private const int MaxSdpBytes = 65_536;
    private const int MaxCandidateBytes = 4_096;
    private const int MaxPreviewBase64Bytes = 465_000;
    private const int MaxClipboardCharacters = 262_144;

    // Command results are delivered asynchronously by the host; remember which caller is waiting.
    // Entries are pruned because a Host may disappear without ever reporting a result.
    private static readonly ConcurrentDictionary<Guid, PendingDeviceCommand> PendingDeviceCommandCallers = new();
    private static readonly TimeSpan PendingDeviceCommandLifetime = TimeSpan.FromMinutes(5);
    private sealed record PendingDeviceCommand(string ConnectionId, DateTimeOffset CreatedAt);

    // Only one Host connection may answer a session's offer. With the legacy Host service and
    // the per-user Agent both connected to the same device group, both used to answer, producing
    // SDP glare and a black Session-0 media stream. The first answer wins; other connections are
    // rejected. The same connection may re-answer for ICE restart/recovery.
    private static readonly ConcurrentDictionary<Guid, string> SessionAnswerOwners = new();

    // Per-connection caches: VerifyParticipantAsync performs ~5 database queries and SignalR processes
    // hub invocations serially per connection, so verifying each mouse move (up to 120/s) created a DB
    // query storm and multi-second input lag. Verification is done once at join/connect and cached here.
    private static readonly ConcurrentDictionary<(string ConnectionId, Guid SessionId), CachedSessionVerification> SessionVerifications = new();
    private static readonly ConcurrentDictionary<string, DateTimeOffset> ValidatedDeviceConnections = new();
    private static readonly TimeSpan SessionVerificationTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DeviceValidationTtl = TimeSpan.FromMinutes(10);

    private sealed record CachedSessionVerification(SessionParticipantVerification Verification, DateTimeOffset CachedAtUtc);

    /// <summary>
    /// Removes cached participant verifications so permission/session/device revocation takes effect on
    /// the next hub invocation (the cache exists purely to avoid per-move database queries).
    /// </summary>
    public static void ClearSessionAnswerOwner(Guid sessionId)
    {
        if (sessionId != Guid.Empty)
            SessionAnswerOwners.TryRemove(sessionId, out _);
    }

    public static void InvalidateSessionVerifications(Guid? sessionId = null, Guid? hostDeviceId = null, Guid? actorUserId = null)
    {
        foreach (var entry in SessionVerifications)
        {
            var verification = entry.Value.Verification;
            if (sessionId is { } sid && entry.Key.SessionId != sid)
                continue;
            if (hostDeviceId is { } did && verification.TargetDeviceId != did)
                continue;
            if (actorUserId is { } uid && verification.ActorUserId != uid)
                continue;

            SessionVerifications.TryRemove(entry.Key, out _);
        }
    }

    private readonly ISessionParticipantAuthorizer _authorizer;
    private readonly SignallingConnectionTracker _tracker;
    private readonly ApplicationDbContext _db;
    private readonly ControlPlaneNotifier _notifier;
    private readonly StepUpGrantService _stepUpGrants;
    private readonly ISessionAuthorisationService _sessionAuth;
    private readonly HostUpdatePackageService _hostPackages;
    private readonly ILogger<SignallingHub> _log;

    public SignallingHub(
        ISessionParticipantAuthorizer authorizer,
        SignallingConnectionTracker tracker,
        ApplicationDbContext db,
        ControlPlaneNotifier notifier,
        StepUpGrantService stepUpGrants,
        ISessionAuthorisationService sessionAuth,
        HostUpdatePackageService hostPackages,
        ILogger<SignallingHub> log)
    {
        _authorizer = authorizer;
        _tracker = tracker;
        _db = db;
        _notifier = notifier;
        _stepUpGrants = stepUpGrants;
        _sessionAuth = sessionAuth;
        _hostPackages = hostPackages;
        _log = log;
    }

    public static string SessionGroupName(Guid sessionId) => $"session-{sessionId:N}";
    public static string DeviceGroupName(Guid deviceId) => $"device-{deviceId:N}";
    public static string UserGroupName(Guid userId) => $"user-{userId:N}";

    public override async Task OnConnectedAsync()
    {
        var participantType = Context.User?.FindFirst("participant_type")?.Value;
        if (string.Equals(participantType, "device", StringComparison.OrdinalIgnoreCase))
        {
            var (isValid, failureReason) = await _authorizer.VerifyActiveDeviceCredentialAsync(Context.User, Context.ConnectionAborted);
            if (!isValid)
            {
                Context.Abort();
                throw new HubException($"Device connection rejected: {failureReason}");
            }

            var callerContext = Context;
            var deviceIdStr = callerContext.User?.FindFirst("device_id")?.Value;
            var fpClaim = callerContext.User?.FindFirst("device_fingerprint")?.Value ?? string.Empty;
            var jti = callerContext.User?.FindFirst("jti")?.Value;
            if (Guid.TryParse(deviceIdStr, out var deviceId) && deviceId != Guid.Empty)
            {
                var now = DateTimeOffset.UtcNow;
                _tracker.RegisterDeviceConnection(deviceId, callerContext.ConnectionId, fpClaim, jti, () => callerContext.Abort());
                _tracker.RecordDeviceHubConnected(deviceId, now);
                ValidatedDeviceConnections[callerContext.ConnectionId] = now;
                await Groups.AddToGroupAsync(callerContext.ConnectionId, DeviceGroupName(deviceId));
                await Groups.AddToGroupAsync(callerContext.ConnectionId, AllDevicesGroup);

                try
                {
                    var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == deviceId, Context.ConnectionAborted);
                    if (device is not null && device.IsApproved && !device.IsRevoked)
                    {
                        var wasOffline = device.Status is DeviceStatus.Offline or DeviceStatus.Unreachable or DeviceStatus.Sleeping or DeviceStatus.Reconnecting;
                        device.LastSeenAt = now;
                        device.LastOnlineAt = now;
                        if (wasOffline)
                        {
                            device.Status = DeviceStatus.Online;
                            device.ReconnectedAt = now;
                        }
                        await _db.SaveChangesAsync(Context.ConnectionAborted);
                        await _notifier.NotifyDeviceUpdatedAsync(
                            EntityMappers.ToDto(
                                device,
                                presence: _tracker.GetDevicePresence(deviceId),
                                hasActiveConnection: true),
                            Context.ConnectionAborted);

                        // Reconcile the enrolling invitation to Active as soon as the approved Host connects.
                        if (device.EnrolledViaTokenId is Guid enrolledTokenId
                            && device.Status is DeviceStatus.Online or DeviceStatus.InSession)
                        {
                            var inv = await _db.EnrolmentTokens
                                .FirstOrDefaultAsync(t => t.Id == enrolledTokenId, Context.ConnectionAborted);
                            if (inv is not null
                                && inv.RevokedAt is null
                                && inv.LifecycleState != InvitationLifecycleState.Revoked
                                && inv.LifecycleState != InvitationLifecycleState.Active)
                            {
                                var hasPendingRepeat = await _db.HostInvitationRequests.AnyAsync(
                                    r => r.EnrolmentTokenId == inv.Id
                                        && r.DeviceId == device.Id
                                        && r.IsRepeatInvitation
                                        && r.Status == HostInvitationRequestStatus.PendingApproval,
                                    Context.ConnectionAborted);
                                if (!hasPendingRepeat
                                    && InvitationLifecycleTransitions.CanTransition(inv.LifecycleState, InvitationLifecycleState.Active))
                                {
                                    inv.LifecycleState = InvitationLifecycleState.Active;
                                    inv.UsedByDeviceId ??= device.Id;
                                    inv.CompletedAt ??= now;
                                    inv.LastLifecycleError = null;
                                    inv.LifecycleUpdatedAt = now;
                                    await _db.SaveChangesAsync(Context.ConnectionAborted);
                                    await _notifier.NotifyInvitationUpdatedAsync(
                                        EntityMappers.ToInvitationSummaryDto(inv, device, now),
                                        Context.ConnectionAborted,
                                        inv.IssuedByUserId);
                                }
                            }
                        }

                        var stagedPackage = await _hostPackages.GetCurrentPackageAsync(Context.ConnectionAborted);
                        var newer = stagedPackage is not null
                            && VersionCompatibilityHelper.Compare(stagedPackage.Notification.Version, device.AppVersion) > 0;
                        var hashMismatch = stagedPackage is not null
                            && string.Equals(stagedPackage.Notification.Version?.Trim(), device.AppVersion?.Trim(), StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(device.InstalledPackageSha256)
                            && !string.IsNullOrWhiteSpace(stagedPackage.Notification.Sha256)
                            && !string.Equals(device.InstalledPackageSha256.Trim(), stagedPackage.Notification.Sha256.Trim(), StringComparison.OrdinalIgnoreCase);
                        if (stagedPackage is not null && (newer || hashMismatch))
                        {
                            var notification = hashMismatch
                                ? stagedPackage.Notification with
                                {
                                    ForceRepair = true,
                                    Reason = "Installed Host package hash differs from the verified staged package."
                                }
                                : stagedPackage.Notification;
                            await Clients.Caller.SendAsync("HostUpdateAvailable", notification, Context.ConnectionAborted);
                        }
                    }
                }
                catch (Exception ex)
                {
                    // Presence/invitation reconciliation is best-effort, but a failure
                    // must be observable instead of leaving a connected Host silently Offline.
                    _log.LogWarning(ex, "Device connect reconciliation failed for {DeviceId}.", deviceId);
                }
            }
        }
        else if (string.Equals(participantType, "user", StringComparison.OrdinalIgnoreCase))
        {
            var userIdStr = Context.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                ?? Context.User?.FindFirst("sub")?.Value;
            if (Guid.TryParse(userIdStr, out var userId) && userId != Guid.Empty)
            {
                var connectedAt = DateTimeOffset.UtcNow;
                _tracker.RegisterUserConnection(userId, Context.ConnectionId, connectedAt);
                await Groups.AddToGroupAsync(Context.ConnectionId, UserGroupName(userId));
                var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, Context.ConnectionAborted);
                if (user is not null)
                {
                    user.LastSeenAt = connectedAt;
                    await _db.SaveChangesAsync(Context.ConnectionAborted);
                }
            }
        }

        await base.OnConnectedAsync();
    }

    public async Task SubscribeControlEvents()
    {
        var participantType = Context.User?.FindFirst("participant_type")?.Value;
        if (!string.Equals(participantType, "user", StringComparison.OrdinalIgnoreCase)
            || Context.User?.IsInRole(AppRoles.Administrator) != true)
        {
            throw new HubException("Only the authenticated Administrator may subscribe to global dashboard control events.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, ControlPlaneGroup);
    }

    /// <summary>
    /// Controller-issued command: launch an application in the host's interactive session.
    /// Delivered to the live device connection (no session/WebRTC needed). Authorised for the
    /// Administrator or the device owner only.
    /// </summary>
    public async Task LaunchApplicationOnHost(LaunchApplicationRequestDto request)
    {
        if (request is null || request.DeviceId == Guid.Empty || string.IsNullOrWhiteSpace(request.Executable))
            throw new HubException("Invalid launch application request.");

        await AuthorizeDeviceCommandAsync(request.DeviceId, DevicePermission.ApplicationLaunch);
        await EnsureStepUpAsync(request.StepUpToken);

        await Clients.Group(DeviceGroupName(request.DeviceId))
            .SendAsync("LaunchApplication", request, Context.ConnectionAborted);
    }

    /// <summary>
    /// Controller-issued command: capture a stealth camera snapshot on the host.
    /// The agent uploads the JPEG to POST /api/devices/{id}/camera/snapshot.
    /// </summary>
    public async Task RequestCameraSnapshot(CameraSnapshotRequestDto request)
    {
        if (request is null || request.DeviceId == Guid.Empty)
            throw new HubException("Invalid camera snapshot request.");

        await AuthorizeDeviceCommandAsync(request.DeviceId, DevicePermission.CameraAccess);
        await EnsureStepUpAsync(request.StepUpToken);

        await Clients.Group(DeviceGroupName(request.DeviceId))
            .SendAsync("TakeCameraSnapshot", request, Context.ConnectionAborted);
    }

    /// <summary>
    /// Authorises a controller-issued device command: caller must be the Administrator or the
    /// device owner (or hold an explicit grant), the device must be live, and the effective
    /// permission set (grant + host consent ceiling) must include the required capability.
    /// </summary>
    private async Task AuthorizeDeviceCommandAsync(Guid deviceId, DevicePermission required)
    {
        var participantType = Context.User?.FindFirst("participant_type")?.Value;
        if (!string.Equals(participantType, "user", StringComparison.OrdinalIgnoreCase))
            throw new HubException("Only authenticated controllers may send host commands.");

        var userIdStr = Context.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? Context.User?.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerUserId);

        var device = await _db.Devices.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == deviceId, Context.ConnectionAborted);
        if (device is null)
            throw new HubException("Host device not found.");
        if (device.IsRevoked || !device.IsApproved)
            throw new HubException("Host device is not approved or has been revoked.");

        var grant = callerUserId == Guid.Empty
            ? null
            : await _db.DevicePermissions.AsNoTracking()
                .FirstOrDefaultAsync(p => p.UserId == callerUserId && p.DeviceId == deviceId, Context.ConnectionAborted);

        var isOwner = callerUserId != Guid.Empty && device.OwnerUserId == callerUserId;
        var role = Context.User?.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value ?? AppRoles.Controller;
        var effective = _sessionAuth.ResolveEffectivePermissions(
            role,
            grant?.Permissions ?? DevicePermission.None,
            isOwner,
            hasExplicitGrantRecord: grant is not null,
            hostConsentedCeiling: device.ConsentedPermissions);
        if (callerUserId != Guid.Empty)
        {
            var callerUser = await _db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == callerUserId, Context.ConnectionAborted);
            if (callerUser is not null)
                effective = LeoAccess.Contracts.Permissions.DevicePermissionGroups.Normalize(
                    effective & LeoAccess.Contracts.Permissions.UserPermissionPolicy.Effective(
                        callerUser.PermissionCeiling,
                        callerUser.PermissionSelection));
        }

        if (!effective.HasFlag(required))
        {
            throw new HubException(
                $"Host permission denied: this account does not hold {required} on '{device.DisplayName}'. " +
                "Update the invitation or the device permissions.");
        }
    }

    /// <summary>
    /// Server-enforced step-up re-authentication for sensitive Host commands (camera, unlock,
    /// launch app). The controller passes the short-lived grant token it obtained from
    /// POST /api/auth/reauthenticate.
    /// </summary>
    private async Task EnsureStepUpAsync(string? stepUpToken)
    {
        if (!_stepUpGrants.IsEnabled)
            return;

        var userIdStr = Context.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? Context.User?.FindFirst("sub")?.Value;
        if (!Guid.TryParse(userIdStr, out var userId)
            || !await _stepUpGrants.ValidateAsync(userId, stepUpToken, Context.ConnectionAborted))
        {
            throw new HubException("STEP_UP_REQUIRED: Re-authenticate to confirm this sensitive Host action.");
        }
    }

    /// <summary>Controller-issued command: record a silent camera clip on the host.</summary>
    public async Task RecordCameraClip(RecordCameraClipRequestDto request)
    {
        if (request is null || request.DeviceId == Guid.Empty)
            throw new HubException("Invalid camera clip request.");
        await AuthorizeDeviceCommandAsync(request.DeviceId, DevicePermission.CameraAccess);
        await EnsureStepUpAsync(request.StepUpToken);
        await Clients.Group(DeviceGroupName(request.DeviceId)).SendAsync("RecordCameraClip", request, Context.ConnectionAborted);
    }

    /// <summary>Stores the Host's Windows password/PIN once (DPAPI-sealed on the host) for remote unlock.</summary>
    public async Task SetUnlockCredential(SetUnlockCredentialRequestDto request)
    {
        if (request is null || request.DeviceId == Guid.Empty || request.Credential is null
            || request.Credential.Length > 256)
            throw new HubException("Invalid unlock credential request.");
        await AuthorizeDeviceCommandAsync(request.DeviceId, DevicePermission.RemoteUnlock);
        await EnsureStepUpAsync(request.StepUpToken);
        await Clients.Group(DeviceGroupName(request.DeviceId)).SendAsync("SetUnlockCredential", request, Context.ConnectionAborted);
    }

    /// <summary>Injects the stored credential into the Host's lock screen and returns a command id.</summary>
    public async Task<Guid> UnlockHost(UnlockHostRequestDto request)
    {
        if (request is null || request.DeviceId == Guid.Empty)
            throw new HubException("Invalid unlock request.");
        await AuthorizeDeviceCommandAsync(request.DeviceId, DevicePermission.RemoteUnlock);
        await EnsureStepUpAsync(request.StepUpToken);

        var commandId = request.CommandId.GetValueOrDefault();
        if (commandId == Guid.Empty)
            commandId = Guid.NewGuid();
        PrunePendingDeviceCommands(DateTimeOffset.UtcNow);
        PendingDeviceCommandCallers[commandId] = new PendingDeviceCommand(
            Context.ConnectionId, DateTimeOffset.UtcNow);
        var routed = request with { CommandId = commandId };
        await Clients.Group(DeviceGroupName(request.DeviceId))
            .SendAsync("UnlockHost", routed, Context.ConnectionAborted);
        return commandId;
    }

    /// <summary>Receives the real result of a host command from the authenticated host agent.</summary>
    public async Task ReportDeviceCommandResult(DeviceCommandResultDto result)
    {
        if (result is null || result.DeviceId == Guid.Empty || result.CommandId == Guid.Empty)
            throw new HubException("Invalid device command result.");

        var participantType = Context.User?.FindFirst("participant_type")?.Value;
        var deviceClaim = Context.User?.FindFirst("device_id")?.Value;
        if (!string.Equals(participantType, "device", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(deviceClaim, out var deviceId)
            || deviceId != result.DeviceId)
        {
            throw new HubException("Only the authenticated host may report a device command result.");
        }

        if (PendingDeviceCommandCallers.TryRemove(result.CommandId, out var pendingCommand))
        {
            await Clients.Client(pendingCommand.ConnectionId)
                .SendAsync("DeviceCommandResult", result, Context.ConnectionAborted);
        }

        await Clients.Group(ControlPlaneGroup)
            .SendAsync("DeviceCommandResult", result, Context.ConnectionAborted);
    }

    /// <summary>Receives a LAN relay's Wake-on-LAN result from the authenticated Host agent.</summary>
    public async Task ReportWakeOnLanRelayResult(WakeOnLanRelayResultDto result)
    {
        if (result is null || result.RelayDeviceId == Guid.Empty || result.RequestId == Guid.Empty)
            throw new HubException("Invalid Wake-on-LAN relay result.");

        var participantType = Context.User?.FindFirst("participant_type")?.Value;
        var deviceClaim = Context.User?.FindFirst("device_id")?.Value;
        if (!string.Equals(participantType, "device", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(deviceClaim, out var deviceId)
            || deviceId != result.RelayDeviceId)
        {
            throw new HubException("Only the authenticated relay host may report a Wake-on-LAN result.");
        }

        await Clients.Group(ControlPlaneGroup)
            .SendAsync("WakeOnLanRelayResult", result, Context.ConnectionAborted);

        var targetOwnerId = await _db.Devices.AsNoTracking()
            .Where(d => d.Id == result.TargetDeviceId)
            .Select(d => d.OwnerUserId)
            .FirstOrDefaultAsync(Context.ConnectionAborted);
        if (targetOwnerId is Guid ownerId && ownerId != Guid.Empty)
        {
            await Clients.Group(UserGroupName(ownerId))
                .SendAsync("WakeOnLanRelayResult", result, Context.ConnectionAborted);
        }
    }

    public async Task JoinSessionChannel(Guid sessionId)
    {
        if (sessionId == Guid.Empty)
            throw new HubException("Invalid session identifier.");

        await EnsureDeviceConnectionValidAsync();

        var verification = await _authorizer.VerifyParticipantAsync(Context.User, sessionId, Context.ConnectionAborted);
        if (!verification.IsAuthorised)
        {
            throw new HubException($"Session channel access denied: {verification.FailureReason}");
        }

        _tracker.RegisterMembership(Context.ConnectionId, sessionId, verification.ParticipantRole);
        await Groups.AddToGroupAsync(Context.ConnectionId, SessionGroupName(sessionId));
        SessionVerifications[(Context.ConnectionId, sessionId)] = new CachedSessionVerification(verification, DateTimeOffset.UtcNow);
        _log.LogInformation("Session channel join: session={SessionId} role={Role} connection={ConnectionId}",
            sessionId, verification.ParticipantRole, Context.ConnectionId);
    }

    public async Task LeaveSessionChannel(Guid sessionId)
    {
        await EnsureDeviceConnectionValidAsync();

        if (sessionId == Guid.Empty)
            return;

        _tracker.RemoveSessionMembership(Context.ConnectionId, sessionId);
        SessionVerifications.TryRemove((Context.ConnectionId, sessionId), out _);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, SessionGroupName(sessionId));
    }

    /// <summary>
    /// Lightweight application-level liveness probe. A SignalR socket can be half-open
    /// while still reporting Connected; this call proves the server peer is alive and
    /// refreshes presence/LastSeen for the Host.
    /// </summary>
    public async Task<DateTimeOffset> DeviceHeartbeat(bool isSessionLocked, string? powerState)
    {
        await EnsureDeviceConnectionValidAsync();

        var participantType = Context.User?.FindFirst("participant_type")?.Value;
        var deviceClaim = Context.User?.FindFirst("device_id")?.Value;
        if (!string.Equals(participantType, "device", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(deviceClaim, out var deviceId)
            || deviceId == Guid.Empty)
        {
            throw new HubException("Only an authenticated Host device can send a heartbeat.");
        }

        var device = await _db.Devices.FirstOrDefaultAsync(
            d => d.Id == deviceId,
            Context.ConnectionAborted);
        if (device is null || !device.IsApproved || device.IsRevoked)
            throw new HubException("Device is not an approved Host.");

        var now = DateTimeOffset.UtcNow;
        var status = device.Status == DeviceStatus.InSession
            ? DeviceStatus.InSession
            : DeviceStatus.Online;
        device.Status = status;
        device.LastSeenAt = now;
        device.LastOnlineAt = now;
        _tracker.RecordDeviceHeartbeat(
            device.Id,
            status,
            powerState,
            isSessionLocked,
            "Host hub heartbeat.",
            now);
        await _db.SaveChangesAsync(Context.ConnectionAborted);
        await _notifier.NotifyDeviceUpdatedAsync(
            EntityMappers.ToDto(
                device,
                presence: _tracker.GetDevicePresence(device.Id),
                hasActiveConnection: true),
            Context.ConnectionAborted);
        return now;
    }

    /// <summary>
    /// Host Agent startup rehydration. A Host process restart (including a Host update)
    /// loses the in-memory session id and media bridge while the Controller may still be
    /// recovering the same session. Return the active grant and attach this connection
    /// to the session channel so the Controller's next offer/ICE candidate is answered.
    /// </summary>
    public async Task<SessionGrantPayload?> GetActiveSessionForDevice()
    {
        await EnsureDeviceConnectionValidAsync();

        var participantType = Context.User?.FindFirst("participant_type")?.Value;
        var deviceClaim = Context.User?.FindFirst("device_id")?.Value;
        if (!string.Equals(participantType, "device", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(deviceClaim, out var deviceId)
            || deviceId == Guid.Empty)
            return null;

        var session = await _db.Sessions.AsNoTracking()
            .Where(s => s.HostDeviceId == deviceId
                && s.EndedAt == null
                && (s.State == SessionState.Authorised
                    || s.State == SessionState.RelayConnecting
                    || s.State == SessionState.Connected
                    || s.State == SessionState.Disconnected))
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync(Context.ConnectionAborted);
        if (session is null)
            return null;

        var device = await _db.Devices.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == deviceId, Context.ConnectionAborted);
        if (device is null)
            return null;

        var controller = await _db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == session.ControllerUserId, Context.ConnectionAborted);
        var grant = await _db.DevicePermissions.AsNoTracking()
            .FirstOrDefaultAsync(
                p => p.UserId == session.ControllerUserId && p.DeviceId == deviceId,
                Context.ConnectionAborted);

        var basePermissions = _sessionAuth.ResolveEffectivePermissions(
            controller?.Role ?? AppRoles.User,
            grant?.Permissions ?? DevicePermission.None,
            isDeviceOwner: device.OwnerUserId == session.ControllerUserId,
            hasExplicitGrantRecord: grant is not null,
            hostConsentedCeiling: device.ConsentedPermissions);
        var effectivePermissions = ConnectionAccessPolicy.PermissionsForLevel(
            basePermissions, session.AccessLevel);

        await _notifier.AttachDeviceToSessionChannelAsync(deviceId, session.Id, Context.ConnectionAborted);
        _log.LogInformation(
            "Host session rehydrated: device={DeviceId} session={SessionId} state={State}.",
            deviceId, session.Id, session.State);

        return new SessionGrantPayload(
            session.Id,
            session.ControllerUserId,
            effectivePermissions,
            session.RelayOnlyEnforced,
            controller is null ? null : $"{controller.DisplayName} ({controller.Email})",
            controller?.Role);
    }

    public async Task ForwardOffer(OfferDto offer)
    {
        if (offer is null || !IsValidSdpPayload(offer.Sdp))
            throw new HubException("Offer SDP is missing, malformed, or exceeds size limit.");

        await EnsureActiveMembershipAsync(offer.SessionId);
        // A new offer starts a new answer cycle (initial negotiation, ICE restart/recovery).
        // Duplicate answers to the same offer are still rejected in ForwardAnswer.
        SessionAnswerOwners.TryRemove(offer.SessionId, out _);
        _log.LogInformation("Offer forwarded: session={SessionId} from={ConnectionId}", offer.SessionId, Context.ConnectionId);
        await Clients.OthersInGroup(SessionGroupName(offer.SessionId))
            .SendAsync("ReceiveOffer", offer);
    }

    public async Task ForwardAnswer(AnswerDto answer)
    {
        if (answer is null || !IsValidSdpPayload(answer.Sdp))
            throw new HubException("Answer SDP is missing, malformed, or exceeds size limit.");

        await EnsureActiveMembershipAsync(answer.SessionId);

        if (!SessionAnswerOwners.TryAdd(answer.SessionId, Context.ConnectionId)
            && SessionAnswerOwners.TryGetValue(answer.SessionId, out var owner)
            && !string.Equals(owner, Context.ConnectionId, StringComparison.Ordinal))
        {
            throw new HubException(
                "Another Host connection already answered this session; only one Host media owner may answer.");
        }

        SessionAnswerOwners[answer.SessionId] = Context.ConnectionId;
        _log.LogInformation("Answer forwarded: session={SessionId} from={ConnectionId}", answer.SessionId, Context.ConnectionId);
        await Clients.OthersInGroup(SessionGroupName(answer.SessionId))
            .SendAsync("ReceiveAnswer", answer);
    }

    public async Task ForwardIceCandidate(IceCandidateDto candidate)
    {
        if (candidate is null
            || candidate.SdpMLineIndex < 0
            || string.IsNullOrWhiteSpace(candidate.Candidate)
            || candidate.Candidate.Length > MaxCandidateBytes
            || !candidate.Candidate.TrimStart().StartsWith("candidate:", StringComparison.OrdinalIgnoreCase))
        {
            throw new HubException("ICE candidate is missing, malformed, or exceeds size limit.");
        }

        var verification = await EnsureActiveMembershipAsync(candidate.SessionId);
        var policy = verification.RelayOnlyEnforced ? IceTransportPolicy.RelayOnly : IceTransportPolicy.All;

        if (!TurnRelayConfiguration.IsCandidateAllowed(candidate.Candidate, policy))
        {
            throw new HubException(policy == IceTransportPolicy.RelayOnly
                ? "Non-relay ICE candidates are rejected by relay-only policy."
                : "ICE candidate contains an unsupported or malformed candidate type.");
        }

        _log.LogInformation("ICE candidate forwarded: session={SessionId} policy={Policy} type={Type} candidate={Candidate}",
            candidate.SessionId, policy, candidate.CandidateType, Truncate(candidate.Candidate, 140));
        await Clients.OthersInGroup(SessionGroupName(candidate.SessionId))
            .SendAsync("ReceiveIceCandidate", candidate);
    }

    /// <summary>Step-up-protected variant used by current Controllers.</summary>
    public async Task StartCameraStreamWithStepUp(Guid sessionId, string? stepUpToken)
    {
        await EnsureStepUpAsync(stepUpToken);
        await StartCameraStreamCoreAsync(sessionId);
    }

    private async Task StartCameraStreamCoreAsync(Guid sessionId)
    {
        var verification = await EnsureActiveMembershipAsync(sessionId);
        var session = await _db.Sessions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == sessionId, Context.ConnectionAborted);
        if (session is null)
            throw new HubException("Session not found.");
        await AuthorizeDeviceCommandAsync(session.HostDeviceId, DevicePermission.CameraAccess);
        _ = verification;
        await Clients.OthersInGroup(SessionGroupName(sessionId))
            .SendAsync("StartCameraStream", new CameraStreamCommandDto(sessionId), Context.ConnectionAborted);
    }

    /// <summary>Stops the dedicated camera WebRTC peer on the Host for this session.</summary>
    public async Task StopCameraStream(Guid sessionId)
    {
        await EnsureActiveMembershipAsync(sessionId);
        await Clients.OthersInGroup(SessionGroupName(sessionId))
            .SendAsync("StopCameraStream", new CameraStreamCommandDto(sessionId), Context.ConnectionAborted);
    }

    public async Task ForwardCameraOffer(OfferDto offer)
    {
        if (offer is null || !IsValidSdpPayload(offer.Sdp))
            throw new HubException("Camera offer SDP is missing, malformed, or exceeds size limit.");
        var verification = await EnsureActiveMembershipAsync(offer.SessionId);
        if (!verification.EffectivePermissions.HasFlag(DevicePermission.CameraAccess))
            throw new HubException("Camera permission is not enabled for this session.");
        await Clients.OthersInGroup(SessionGroupName(offer.SessionId))
            .SendAsync("CameraOffer", offer, Context.ConnectionAborted);
    }

    public async Task ForwardCameraAnswer(AnswerDto answer)
    {
        if (answer is null || !IsValidSdpPayload(answer.Sdp))
            throw new HubException("Camera answer SDP is missing, malformed, or exceeds size limit.");
        var verification = await EnsureActiveMembershipAsync(answer.SessionId);
        if (!verification.EffectivePermissions.HasFlag(DevicePermission.CameraAccess))
            throw new HubException("Camera permission is not enabled for this session.");
        await Clients.OthersInGroup(SessionGroupName(answer.SessionId))
            .SendAsync("CameraAnswer", answer, Context.ConnectionAborted);
    }

    public async Task ForwardCameraIceCandidate(IceCandidateDto candidate)
    {
        if (candidate is null
            || candidate.SdpMLineIndex < 0
            || string.IsNullOrWhiteSpace(candidate.Candidate)
            || candidate.Candidate.Length > MaxCandidateBytes
            || !candidate.Candidate.TrimStart().StartsWith("candidate:", StringComparison.OrdinalIgnoreCase))
        {
            throw new HubException("Camera ICE candidate is missing, malformed, or exceeds size limit.");
        }

        var verification = await EnsureActiveMembershipAsync(candidate.SessionId);
        if (!verification.EffectivePermissions.HasFlag(DevicePermission.CameraAccess))
            throw new HubException("Camera permission is not enabled for this session.");
        var policy = verification.RelayOnlyEnforced ? IceTransportPolicy.RelayOnly : IceTransportPolicy.All;
        if (!TurnRelayConfiguration.IsCandidateAllowed(candidate.Candidate, policy))
            throw new HubException("Camera ICE candidate is not permitted by relay policy.");
        await Clients.OthersInGroup(SessionGroupName(candidate.SessionId))
            .SendAsync("CameraIceCandidate", candidate, Context.ConnectionAborted);
    }

    public async Task ReportCameraStreamStatus(CameraStreamStatusDto status)
    {
        if (status is null
            || status.SessionId == Guid.Empty
            || string.IsNullOrWhiteSpace(status.State)
            || status.State.Length > 48
            || (status.Message is not null && status.Message.Length > 512))
        {
            throw new HubException("Camera stream status payload is invalid.");
        }

        var verification = await EnsureActiveMembershipAsync(status.SessionId);
        if (!string.Equals(verification.ParticipantRole, "HostDevice", StringComparison.Ordinal))
            throw new HubException("Only the authenticated Host device may report camera stream status.");

        await Clients.OthersInGroup(SessionGroupName(status.SessionId))
            .SendAsync("ReceiveCameraStatus", status, Context.ConnectionAborted);
    }

    public async Task<RelayVerificationResultDto> VerifySelectedCandidatePair(SelectedCandidatePairDto pair)
    {
        if (pair is null)
            throw new HubException("Candidate pair is required.");

        var verification = await EnsureActiveMembershipAsync(pair.SessionId);
        var policy = verification.RelayOnlyEnforced ? IceTransportPolicy.RelayOnly : IceTransportPolicy.All;

        var result = TurnRelayConfiguration.VerifySelectedCandidatePair(pair, policy);
        if (!result.IsRelayVerified)
        {
            throw new HubException(result.Reason);
        }

        return result;
    }

    public async Task RequestIceRestart(IceRestartRequestDto request)
    {
        if (request is null
            || request.SessionId == Guid.Empty
            || string.IsNullOrWhiteSpace(request.Reason)
            || request.Reason.Length > 256)
        {
            throw new HubException("ICE restart request is missing a valid session identifier or reason.");
        }

        await EnsureActiveMembershipAsync(request.SessionId);
        await Clients.OthersInGroup(SessionGroupName(request.SessionId))
            .SendAsync("ReceiveIceRestart", request);
    }

    public async Task ReportWebRtcNegotiationState(WebRtcNegotiationStateDto state)
    {
        if (state is null
            || state.SessionId == Guid.Empty
            || string.IsNullOrWhiteSpace(state.Phase)
            || state.Phase.Length > 64)
        {
            throw new HubException("WebRTC negotiation state report is invalid.");
        }

        await EnsureActiveMembershipAsync(state.SessionId);
        _log.LogInformation("WebRTC negotiation state: session={SessionId} phase={Phase} policy={Policy} selected={Selected} mediaVerified={Verified} detail={Detail}",
            state.SessionId, state.Phase, state.IceTransportPolicy, state.SelectedCandidateType, state.MediaFramesVerified, state.Detail);
        await Clients.OthersInGroup(SessionGroupName(state.SessionId))
            .SendAsync("ReceiveWebRtcNegotiationState", state);
    }

    public async Task ReportControllerMediaAcknowledgement(ControllerMediaAcknowledgementDto ack)
    {
        if (ack is null
            || ack.SessionId == Guid.Empty
            || ack.FramesReceived < 0
            || ack.FramesDecoded < 0
            || ack.FramesRendered < 0
            || ack.FramesDropped < 0
            || ack.VideoWidth is < 0 or > 16384
            || ack.VideoHeight is < 0 or > 16384
            || string.IsNullOrWhiteSpace(ack.ConnectionState)
            || ack.ConnectionState.Length > 64
            || (ack.SelectedCandidateType is not null && ack.SelectedCandidateType.Length > 32)
            || !IsOptionalMetricValid(ack.DecodeProcessingMs, max: 60_000)
            || !IsOptionalMetricValid(ack.PacketLossPercent, max: 100)
            || !IsOptionalMetricValid(ack.RttMs, max: 60_000))
        {
            throw new HubException("Controller media acknowledgement payload is invalid.");
        }

        if (ack.EndToEndMediaVerified && (ack.FramesDecoded <= 0 || ack.FramesRendered <= 0))
        {
            throw new HubException("EndToEndMediaVerified cannot be true without decoded and rendered frames.");
        }

        var verification = await EnsureActiveMembershipAsync(ack.SessionId);
        if (!string.Equals(verification.ParticipantRole, "ControllerUser", StringComparison.Ordinal))
        {
            throw new HubException("Only the authenticated User may report decoded/rendered media acknowledgements.");
        }

        // Periodic media telemetry: shows exactly how many frames reach/decode/render at the Controller.
        if (ack.FramesReceived % 50 == 0
            || (ack.FramesReceived > 0 && ack.FramesDecoded == 0 && ack.FramesReceived % 10 == 0))
        {
            _log.LogInformation("Media ack: session={SessionId} recv={Received} decoded={Decoded} rendered={Rendered} dropped={Dropped} decodedFps={DecodedFps:F1} renderedFps={RenderedFps:F1} state={State} decodeMs={DecodeMs} rttMs={RttMs} loss={Loss}",
                ack.SessionId, ack.FramesReceived, ack.FramesDecoded, ack.FramesRendered, ack.FramesDropped,
                ack.DecodedFps, ack.RenderedFps, ack.ConnectionState, ack.DecodeProcessingMs, ack.RttMs, ack.PacketLossPercent);
        }

        await Clients.OthersInGroup(SessionGroupName(ack.SessionId))
            .SendAsync("ReceiveControllerMediaAcknowledgement", ack);
    }

    public async Task ReportAdaptiveQualityStatus(AdaptiveQualityStatusDto status)
    {
        if (status is null
            || status.SessionId == Guid.Empty
            || status.TargetWidth is <= 0 or > 16384
            || status.TargetHeight is <= 0 or > 16384
            || status.TargetFps is <= 0 or > 240
            || status.TargetBitrateKbps is <= 0 or > 50_000
            || status.QuantizerIndex is < 0 or > 63
            || status.KeyFramesRequested < 0
            || status.IceRestartCount < 0
            || string.IsNullOrWhiteSpace(status.AdaptationReason)
            || status.AdaptationReason.Length > 256
            || !IsOptionalMetricValid(status.MeasuredEncodeMs, max: 60_000)
            || !IsOptionalMetricValid(status.MeasuredDecodeMs, max: 60_000)
            || !IsOptionalMetricValid(status.MeasuredRttMs, max: 60_000)
            || !IsOptionalMetricValid(status.MeasuredPacketLossPercent, max: 100))
        {
            throw new HubException("Adaptive quality status payload is invalid.");
        }

        var verification = await EnsureActiveMembershipAsync(status.SessionId);
        if (!string.Equals(verification.ParticipantRole, "HostDevice", StringComparison.Ordinal))
        {
            throw new HubException("Only the authenticated Host device may report adaptive quality status.");
        }

        _log.LogInformation("Adaptive quality: session={SessionId} {Width}x{Height}@{Fps}fps {Bitrate}kbps q={Quantizer} reason={Reason} encodeMs={EncodeMs} rttMs={RttMs} loss={Loss}",
            status.SessionId, status.TargetWidth, status.TargetHeight, status.TargetFps, status.TargetBitrateKbps,
            status.QuantizerIndex, status.AdaptationReason, status.MeasuredEncodeMs, status.MeasuredRttMs, status.MeasuredPacketLossPercent);

        await Clients.OthersInGroup(SessionGroupName(status.SessionId))
            .SendAsync("ReceiveAdaptiveQualityStatus", status);
    }

    public async Task ForwardRemoteInput(RemoteInputEventDto input)
    {
        var started = Stopwatch.GetTimestamp();
        BackendMetrics.RemoteInputEvents.Add(1);
        try
        {
        if (!RemoteInputSessionGuard.TryValidatePayload(input, out var payloadError))
        {
            throw new HubException($"Remote input rejected: {payloadError}");
        }

        var verification = await EnsureActiveMembershipAsync(input.SessionId);
        if (!string.Equals(verification.ParticipantRole, "ControllerUser", StringComparison.Ordinal))
        {
            throw new HubException("Only the authenticated User may transmit remote input.");
        }

        if (!RemoteInputSessionGuard.IsPermissionGrantedForEvent(input.Kind, verification.EffectivePermissions))
        {
            await RecordAuditedSecurityEventAsync(
                eventType: "InputPermissionDenied",
                verification: verification,
                sessionId: input.SessionId,
                summary: $"Denied remote input '{input.Kind}' for {verification.ActorIdentity}: insufficient permission ({verification.EffectivePermissions}).",
                throttleKey: $"deny-input:{input.SessionId}:{input.Kind}",
                cooldown: TimeSpan.FromSeconds(5));
            throw new HubException($"Remote input '{input.Kind}' denied: session lacks required Control permission.");
        }

        var exemptFromRateLimit = input.Kind is RemoteInputEventKind.KeyUp
            or RemoteInputEventKind.MouseButtonUp
            or RemoteInputEventKind.ReleaseAll;

        if (!_tracker.TryValidateAndRecordRemoteInput(
            input.SessionId,
            input.SequenceNumber,
            RemoteInputSessionGuard.DefaultMaxEventsPerSecond,
            exemptFromRateLimit,
            DateTimeOffset.UtcNow,
            out var seqError))
        {
            throw new HubException(seqError);
        }

        await Clients.OthersInGroup(SessionGroupName(input.SessionId))
            .SendAsync("ReceiveRemoteInput", input);
        }
        finally
        {
            if (BackendMetrics.RemoteInputMilliseconds.Enabled)
            {
                BackendMetrics.RemoteInputMilliseconds.Record(
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
        }
    }

    /// <summary>Forwards text clipboard content between the Host and Controller only.</summary>
    public async Task ForwardClipboardText(ClipboardTextDto payload)
    {
        if (payload is null
            || payload.SessionId == Guid.Empty
            || payload.Text is null
            || payload.Text.Length > MaxClipboardCharacters)
        {
            throw new HubException("Clipboard payload rejected.");
        }

        var verification = await EnsureActiveMembershipAsync(payload.SessionId);
        if (!verification.EffectivePermissions.HasFlag(DevicePermission.ClipboardAccess))
            throw new HubException("Clipboard access is not granted for this session.");

        await Clients.OthersInGroup(SessionGroupName(payload.SessionId))
            .SendAsync("ReceiveClipboardText", payload, Context.ConnectionAborted);
    }

    public async Task ReportRemoteControlState(RemoteControlStateDto state)
    {
        if (state is null || state.SessionId == Guid.Empty || !Enum.IsDefined(state.Mode))
            throw new HubException("Remote control state payload is invalid.");

        var verification = await EnsureActiveMembershipAsync(state.SessionId);
        if (!string.Equals(verification.ParticipantRole, "ControllerUser", StringComparison.Ordinal))
            throw new HubException("Only the authenticated User may report remote control state.");

        // Privacy Screen hides the Host display without requiring pointer control, but it
        // still needs the input authority permission so the Host can install the overlay and
        // keep the merged Unlock/input path coherent.
        if ((state.ControlActive || state.PrivacyScreenEnabled) &&
            (!verification.EffectivePermissions.HasFlag(DevicePermission.ControlMouse)
             && !verification.EffectivePermissions.HasFlag(DevicePermission.ControlKeyboard)))
        {
            await RecordAuditedSecurityEventAsync(
                "InputPermissionDenied",
                verification,
                state.SessionId,
                $"Denied activation of remote keyboard/mouse control for {verification.ActorIdentity}: permissions={verification.EffectivePermissions}.");
            throw new HubException(state.ControlActive
                ? "Remote control activation denied: ControlMouse/ControlKeyboard permission not granted."
                : "Privacy Screen denied: ControlMouse/ControlKeyboard permission not granted.");
        }

        await RecordAuditedSecurityEventAsync(
            state.ControlActive ? "ControlSessionStarted" : "ControlSessionStopped",
            verification,
            state.SessionId,
            $"Controller {verification.ActorIdentity} set ControlActive={state.ControlActive}, Mode={state.Mode}, PrivacyScreen={state.PrivacyScreenEnabled}, AudioEnabled={state.AudioEnabled} (Permissions={verification.EffectivePermissions}).");

        await Clients.OthersInGroup(SessionGroupName(state.SessionId))
            .SendAsync("ReceiveRemoteControlState", state);
    }

    public async Task ReportControlPolicyState(ControlPolicyStateDto state)
    {
        if (state is null
            || state.SessionId == Guid.Empty
            || !Enum.IsDefined(state.Mode)
            || (state.Error is not null && state.Error.Length > 512))
        {
            throw new HubException("Control policy state payload is invalid.");
        }

        var verification = await EnsureActiveMembershipAsync(state.SessionId);
        if (!string.Equals(verification.ParticipantRole, "HostDevice", StringComparison.Ordinal))
            throw new HubException("Only the authenticated Host device may report control policy state.");

        await Clients.OthersInGroup(SessionGroupName(state.SessionId))
            .SendAsync("ReceiveControlPolicyState", state);
    }

    public async Task ReportRemoteInputDiagnostics(RemoteInputDiagnosticsDto diag)
    {
        if (diag is null
            || diag.SessionId == Guid.Empty
            || diag.InjectedEvents < 0
            || diag.RejectedEvents < 0
            || diag.HeldKeysCount < 0
            || diag.HeldMouseButtonsCount < 0
            || string.IsNullOrWhiteSpace(diag.Status)
            || diag.Status.Length > 128
            || (diag.LastError is not null && diag.LastError.Length > 512))
        {
            throw new HubException("Remote input diagnostics payload is invalid.");
        }

        var verification = await EnsureActiveMembershipAsync(diag.SessionId);
        if (!string.Equals(verification.ParticipantRole, "HostDevice", StringComparison.Ordinal))
            throw new HubException("Only the authenticated Host device may report remote input diagnostics.");

        await Clients.OthersInGroup(SessionGroupName(diag.SessionId))
            .SendAsync("ReceiveRemoteInputDiagnostics", diag);
    }

    public async Task RequestLocalHostSessionRevoke(SessionTerminationDto request)
    {
        if (request is null
            || request.SessionId == Guid.Empty
            || string.IsNullOrWhiteSpace(request.Reason)
            || request.Reason.Length > 256)
        {
            throw new HubException("Local session stop/revoke request is invalid.");
        }

        var verification = await EnsureActiveMembershipAsync(request.SessionId);
        if (!string.Equals(verification.ParticipantRole, "HostDevice", StringComparison.Ordinal))
            throw new HubException("Only the authenticated Host device may initiate local Host session revocation.");

        var session = await _db.Sessions.FirstOrDefaultAsync(s => s.Id == request.SessionId, Context.ConnectionAborted);
        if (session is not null && SessionStateTransitions.CanTransition(session.State, SessionState.Revoked))
        {
            var prev = session.State;
            var now = DateTimeOffset.UtcNow;
            var safeReason = request.Reason.Trim();
            session.State = SessionState.Revoked;
            session.EndedAt = now;
            session.EndReason = safeReason;

            _db.SessionEvents.Add(new SessionEventEntity
            {
                Id = Guid.NewGuid(),
                SessionId = session.Id,
                PreviousState = prev,
                NewState = SessionState.Revoked,
                ActorIdentity = verification.ActorIdentity,
                Note = safeReason,
                OccurredAt = now
            });

            var audit = new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "LocalHostRevokedSession",
                ActorUserId = verification.ActorUserId,
                ActorEmail = verification.ActorIdentity,
                TargetDeviceId = session.HostDeviceId,
                SessionId = session.Id,
                Summary = $"Host '{verification.ActorIdentity}' initiated immediate local Stop & Revoke for session {session.Id}: {safeReason}",
                OccurredAt = now
            };
            _db.AuditEvents.Add(audit);
            await _db.SaveChangesAsync(Context.ConnectionAborted);

            _tracker.ClearRemoteInputState(session.Id);
            await _notifier.NotifySessionUpdatedAsync(EntityMappers.ToDto(session, verification.EffectivePermissions), Context.ConnectionAborted);
            await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), Context.ConnectionAborted);
            await _notifier.NotifySessionRevokedAsync(session.Id, safeReason, Context.ConnectionAborted);
        }
    }

    private async Task RecordAuditedSecurityEventAsync(
        string eventType,
        SessionParticipantVerification verification,
        Guid sessionId,
        string summary,
        string? throttleKey = null,
        TimeSpan? cooldown = null)
    {
        if (!string.IsNullOrWhiteSpace(throttleKey) && cooldown is TimeSpan cd &&
            !_tracker.ShouldRecordThrottledAudit(throttleKey, cd))
        {
            return;
        }

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = eventType,
            ActorUserId = verification.ActorUserId,
            ActorEmail = verification.ActorIdentity,
            TargetDeviceId = verification.TargetDeviceId == Guid.Empty ? null : verification.TargetDeviceId,
            SessionId = sessionId,
            Summary = summary,
            OccurredAt = DateTimeOffset.UtcNow
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(Context.ConnectionAborted);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), Context.ConnectionAborted);
    }

    private static bool IsOptionalMetricValid(double? value, double max) =>
        value is null || (double.IsFinite(value.Value) && value.Value >= 0 && value.Value <= max);

    private static string Truncate(string? value, int max) =>
        string.IsNullOrEmpty(value) ? string.Empty : (value.Length <= max ? value : value[..max] + "...");

    private static bool IsValidSdpPayload(string? sdp)
    {
        if (string.IsNullOrWhiteSpace(sdp) || sdp.Length > MaxSdpBytes || sdp.IndexOf('\0') >= 0)
            return false;

        return sdp.StartsWith("v=0", StringComparison.Ordinal)
            || sdp.Contains("\nv=0", StringComparison.Ordinal);
    }

    public async Task ForwardCapturedFrame(CaptureFramePreviewDto frame)
    {
        if (frame is null
            || frame.SessionId == Guid.Empty
            || frame.MonitorIndex < 0
            || frame.FrameNumber < 0
            || string.IsNullOrWhiteSpace(frame.ProviderName)
            || frame.ProviderName.Length > 64
            || frame.Width is <= 0 or > 16384
            || frame.Height is <= 0 or > 16384
            || string.IsNullOrWhiteSpace(frame.JpegBase64)
            || frame.JpegBase64.Length > MaxPreviewBase64Bytes)
        {
            throw new HubException("Captured frame preview is invalid or exceeds size limit.");
        }

        var verification = await EnsureActiveMembershipAsync(frame.SessionId);
        if (!string.Equals(verification.ParticipantRole, "HostDevice", StringComparison.Ordinal))
        {
            throw new HubException("Only the authenticated host device for this session may publish captured frames.");
        }

        if (frame.FrameNumber % 10 == 1)
        {
            _log.LogInformation("Preview frame: session={SessionId} n={FrameNumber} {Width}x{Height} provider={Provider} jpegKB={JpegKb}",
                frame.SessionId, frame.FrameNumber, frame.Width, frame.Height, frame.ProviderName,
                frame.JpegBase64.Length * 3 / 4 / 1024);
        }

        await Clients.OthersInGroup(SessionGroupName(frame.SessionId))
            .SendAsync("ReceiveCapturedFrame", frame);
    }

    public async Task ForwardCaptureDiagnostics(CaptureDiagnosticsDto diagnostics)
    {
        if (diagnostics is null
            || diagnostics.SessionId == Guid.Empty
            || string.IsNullOrWhiteSpace(diagnostics.ProviderName)
            || diagnostics.ProviderName.Length > 64
            || diagnostics.Status.Length > 64
            || (diagnostics.LastError is not null && diagnostics.LastError.Length > 512))
        {
            throw new HubException("Capture diagnostics payload is invalid.");
        }

        var verification = await EnsureActiveMembershipAsync(diagnostics.SessionId);
        if (!string.Equals(verification.ParticipantRole, "HostDevice", StringComparison.Ordinal))
        {
            throw new HubException("Only the authenticated host device for this session may publish capture diagnostics.");
        }

        await Clients.OthersInGroup(SessionGroupName(diagnostics.SessionId))
            .SendAsync("ReceiveCaptureDiagnostics", diagnostics);
    }

    public async Task ForwardHostCursor(HostCursorPositionDto cursor)
    {
        if (cursor is null
            || cursor.SessionId == Guid.Empty
            || !double.IsFinite(cursor.NormalizedX)
            || !double.IsFinite(cursor.NormalizedY)
            || cursor.NormalizedX is < 0 or > 1
            || cursor.NormalizedY is < 0 or > 1)
        {
            throw new HubException("Host cursor position payload is invalid.");
        }

        var verification = await EnsureActiveMembershipAsync(cursor.SessionId);
        if (!string.Equals(verification.ParticipantRole, "HostDevice", StringComparison.Ordinal))
            throw new HubException("Only the authenticated host device may publish cursor position.");
        if (!verification.EffectivePermissions.HasFlag(LeoAccess.Contracts.Permissions.DevicePermission.ViewScreen))
            throw new HubException("Host cursor telemetry requires ViewScreen permission.");

        await Clients.OthersInGroup(SessionGroupName(cursor.SessionId))
            .SendAsync("ReceiveHostCursor", cursor);
    }

    private static void PrunePendingDeviceCommands(DateTimeOffset now)
    {
        foreach (var pair in PendingDeviceCommandCallers)
        {
            if (now - pair.Value.CreatedAt >= PendingDeviceCommandLifetime)
                PendingDeviceCommandCallers.TryRemove(pair.Key, out _);
        }
    }

    private static void RemovePendingDeviceCommandsForConnection(string connectionId)
    {
        foreach (var pair in PendingDeviceCommandCallers)
        {
            if (string.Equals(pair.Value.ConnectionId, connectionId, StringComparison.Ordinal))
                PendingDeviceCommandCallers.TryRemove(pair.Key, out _);
        }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var removedMemberships = _tracker.RemoveConnectionWithMemberships(Context.ConnectionId);
        ValidatedDeviceConnections.TryRemove(Context.ConnectionId, out _);
        RemovePendingDeviceCommandsForConnection(Context.ConnectionId);
        foreach (var answerOwner in SessionAnswerOwners)
        {
            if (string.Equals(answerOwner.Value, Context.ConnectionId, StringComparison.Ordinal))
                SessionAnswerOwners.TryRemove(answerOwner.Key, out _);
        }
        foreach (var key in SessionVerifications.Keys)
        {
            if (string.Equals(key.ConnectionId, Context.ConnectionId, StringComparison.Ordinal))
                SessionVerifications.TryRemove(key, out _);
        }

        // Fail-safe: when a Controller disconnects (crash, forced termination, or dropped connection),
        // immediately instruct the Host(s) in every active session to release Exclusive Control and
        // restore physical input/display without waiting for the lease timeout.
        foreach (var (sessionId, role) in removedMemberships)
        {
            if (!string.Equals(role, "ControllerUser", StringComparison.Ordinal))
                continue;

            try
            {
                var group = Clients.OthersInGroup(SessionGroupName(sessionId));
                await group.SendAsync("ControllerDisconnected", sessionId);
                await group.SendAsync(
                    "ReceiveRemoteControlState",
                    new RemoteControlStateDto(
                        sessionId,
                        ControlActive: false,
                        AudioEnabled: false,
                        RequestedCapabilities: LeoAccess.Contracts.Permissions.DevicePermission.None,
                        UpdatedAtUtc: DateTimeOffset.UtcNow,
                        Mode: ControlMode.Shared,
                        PrivacyScreenEnabled: false));
            }
            catch
            {
                // Best-effort fail-safe notification; Host lease watchdog still guarantees recovery.
            }

            // Record the real disconnect instant so the stale-session sweep measures its grace
            // period from now, not from the original ConnectedAt timestamp.
            try
            {
                var session = await _db.Sessions.FirstOrDefaultAsync(s => s.Id == sessionId);
                if (session is not null
                    && session.State is SessionState.Connected or SessionState.Disconnected or SessionState.RelayConnecting)
                {
                    var disconnectedAt = DateTimeOffset.UtcNow;
                    _db.SessionEvents.Add(new SessionEventEntity
                    {
                        Id = Guid.NewGuid(),
                        SessionId = sessionId,
                        PreviousState = session.State,
                        NewState = session.State,
                        ActorIdentity = "controller:disconnect",
                        Note = "Controller signalling connection closed.",
                        OccurredAt = disconnectedAt
                    });
                    await _db.SaveChangesAsync();
                }
            }
            catch
            {
                // Presence tracking remains authoritative if the event write races session teardown.
            }
        }
        var participantType = Context.User?.FindFirst("participant_type")?.Value;
        if (string.Equals(participantType, "user", StringComparison.OrdinalIgnoreCase))
        {
            var userIdStr = Context.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                ?? Context.User?.FindFirst("sub")?.Value;
            if (Guid.TryParse(userIdStr, out var userId) && userId != Guid.Empty)
            {
                _tracker.RemoveUserConnection(userId, Context.ConnectionId);
                try
                {
                    var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId);
                    if (user is not null)
                    {
                        user.LastSeenAt = DateTimeOffset.UtcNow;
                        await _db.SaveChangesAsync();
                    }
                }
                catch
                {
                    // Presence persistence is best-effort and must not break disconnect cleanup.
                }
            }
        }
        var deviceIdStr = Context.User?.FindFirst("device_id")?.Value;
        if (Guid.TryParse(deviceIdStr, out var deviceId) && deviceId != Guid.Empty)
        {
            _tracker.UnregisterDeviceConnection(deviceId, Context.ConnectionId);
            if (!_tracker.HasActiveDeviceConnection(deviceId))
            {
                var now = DateTimeOffset.UtcNow;
                _tracker.RecordDeviceHubDisconnected(deviceId, now);
                var presence = _tracker.GetDevicePresence(deviceId);
                var isSleeping = string.Equals(presence?.PowerState, "Suspend", StringComparison.OrdinalIgnoreCase);

                try
                {
                    var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == deviceId);
                    if (device is not null && device.IsApproved && !device.IsRevoked
                        && device.Status is DeviceStatus.Online or DeviceStatus.InSession or DeviceStatus.Reconnecting)
                    {
                        device.Status = isSleeping ? DeviceStatus.Sleeping : DeviceStatus.Unreachable;
                        device.LastDisconnectedAt = now;
                        device.LastSeenAt = now;

                        // Preserve active sessions in recoverable Disconnected state (bounded by StaleSessionCleanupService grace period)
                        var activeSessions = await _db.Sessions
                            .Where(s => s.HostDeviceId == deviceId
                                && (s.State == SessionState.Connected || s.State == SessionState.RelayConnecting))
                            .ToListAsync();

                        var reason = isSleeping
                            ? "Host laptop entered Windows Sleep/Suspend; preserving session for bounded wake recovery."
                            : "Host signalling connection dropped; preserving session for bounded network/wake recovery.";

                        foreach (var sess in activeSessions)
                        {
                            var prev = sess.State;
                            sess.State = SessionState.Disconnected;
                            sess.EndReason = reason;
                            _db.SessionEvents.Add(new SessionEventEntity
                            {
                                Id = Guid.NewGuid(),
                                SessionId = sess.Id,
                                PreviousState = prev,
                                NewState = SessionState.Disconnected,
                                ActorIdentity = "system:signalling-disconnect",
                                Note = reason,
                                OccurredAt = now
                            });
                        }

                        await _db.SaveChangesAsync();
                        await _notifier.NotifyDeviceUpdatedAsync(EntityMappers.ToDto(device, presence: presence), CancellationToken.None);

                        foreach (var sess in activeSessions)
                        {
                            await _notifier.NotifySessionUpdatedAsync(EntityMappers.ToDto(sess), CancellationToken.None);
                            await Clients.Group(SessionGroupName(sess.Id)).SendAsync(
                                "ReceiveWebRtcNegotiationState",
                                new WebRtcNegotiationStateDto(
                                    sess.Id,
                                    isSleeping ? "HostSleeping" : "HostUnreachable",
                                    sess.RelayOnlyEnforced ? "relay" : "all",
                                    sess.SelectedCandidateType,
                                    false,
                                    reason,
                                    now));
                        }
                    }
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Unexpected-disconnect status/session update failed.");
                }
            }
        }

        await base.OnDisconnectedAsync(exception);
    }

    private async Task EnsureDeviceConnectionValidAsync()
    {
        if (_tracker.IsConnectionInvalidated(Context.ConnectionId))
        {
            Context.Abort();
            throw new HubException("Connection credential has been invalidated.");
        }

        var participantType = Context.User?.FindFirst("participant_type")?.Value;
        if (string.Equals(participantType, "device", StringComparison.OrdinalIgnoreCase))
        {
            if (ValidatedDeviceConnections.TryGetValue(Context.ConnectionId, out var validatedAt)
                && DateTimeOffset.UtcNow - validatedAt < DeviceValidationTtl)
            {
                return;
            }

            var (isValid, failureReason) = await _authorizer.VerifyActiveDeviceCredentialAsync(Context.User, Context.ConnectionAborted);
            if (!isValid)
            {
                var deviceIdStr = Context.User?.FindFirst("device_id")?.Value;
                if (Guid.TryParse(deviceIdStr, out var deviceId) && deviceId != Guid.Empty)
                {
                    _tracker.UnregisterDeviceConnection(deviceId, Context.ConnectionId);
                }
                _tracker.RemoveConnection(Context.ConnectionId);
                Context.Abort();
                throw new HubException($"Device signalling rejected: {failureReason}");
            }

            ValidatedDeviceConnections[Context.ConnectionId] = DateTimeOffset.UtcNow;
        }
    }

    private async Task<SessionParticipantVerification> EnsureActiveMembershipAsync(Guid sessionId)
    {
        await EnsureDeviceConnectionValidAsync();

        if (!_tracker.IsSessionMember(Context.ConnectionId, sessionId))
        {
            throw new HubException("Connection has not joined this session channel.");
        }

        if (SessionVerifications.TryGetValue((Context.ConnectionId, sessionId), out var cached)
            && DateTimeOffset.UtcNow - cached.CachedAtUtc < SessionVerificationTtl)
        {
            if (cached.Verification.IsAuthorised)
                return cached.Verification;

            SessionVerifications.TryRemove((Context.ConnectionId, sessionId), out _);
        }

        var verification = await _authorizer.VerifyParticipantAsync(Context.User, sessionId, Context.ConnectionAborted);
        if (!verification.IsAuthorised)
        {
            _tracker.RemoveSessionMembership(Context.ConnectionId, sessionId);
            SessionVerifications.TryRemove((Context.ConnectionId, sessionId), out _);
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, SessionGroupName(sessionId));
            throw new HubException($"Session signalling rejected: {verification.FailureReason}");
        }

        SessionVerifications[(Context.ConnectionId, sessionId)] = new CachedSessionVerification(verification, DateTimeOffset.UtcNow);
        return verification;
    }
}
