using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Credits;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Ipc;
using LeoAccess.Contracts.Network;
using LeoAccess.Contracts.Notifications;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Media;
using LeoAccess.Security;

namespace LeoAccess.Backend.Controllers;

[ApiController]
[Route("api/sessions")]
public sealed class SessionsController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly ISessionAuthorisationService _sessionAuth;
    private readonly ISessionParticipantAuthorizer _participantAuthorizer;
    private readonly IEffectiveRelayService _relayService;
    private readonly ControlPlaneNotifier _notifier;
    private readonly NetworkObservationService _networkService;
    private readonly HostCreditService _creditService;
    private readonly SignallingConnectionTracker _tracker;
    private readonly Microsoft.Extensions.Logging.ILogger<SessionsController> _logger;
    private readonly UserNotificationService _userNotifications;

    public SessionsController(
        ApplicationDbContext db,
        ISessionAuthorisationService sessionAuth,
        ISessionParticipantAuthorizer participantAuthorizer,
        IEffectiveRelayService relayService,
        ControlPlaneNotifier notifier,
        NetworkObservationService networkService,
        HostCreditService creditService,
        SignallingConnectionTracker tracker,
        Microsoft.Extensions.Logging.ILogger<SessionsController> logger,
        UserNotificationService userNotifications)
    {
        _db = db;
        _sessionAuth = sessionAuth;
        _participantAuthorizer = participantAuthorizer;
        _relayService = relayService;
        _notifier = notifier;
        _networkService = networkService;
        _creditService = creditService;
        _tracker = tracker;
        _logger = logger;
        _userNotifications = userNotifications;
    }

    [HttpGet("modes")]
    [Authorize(Policy = "UserAuthenticated")]
    public ActionResult<IReadOnlyList<SessionModeCapabilityDto>> GetSessionModes()
    {
        return Ok(new SessionModeCapabilityDto[]
        {
            new(
                Mode: RemoteSessionMode.SharedDesktopSupport,
                DisplayName: "Mode A — Shared Screen / Remote Support",
                IsSupported: true,
                Summary: "The computer owner and remote operator view and interact with the same interactive Windows desktop. Remote mouse cursor movements and opened pages are visible on the owner's screen, and the owner can stop access immediately."),
            new(
                Mode: RemoteSessionMode.SeparateIsolatedSession,
                DisplayName: "Mode B — Separate Isolated Remote Session",
                IsSupported: false,
                Summary: "Not supported on consumer Windows desktop editions. LeoAccess captures the active interactive desktop (DXGI / WGC) and forwards input via Win32 SendInput.",
                LimitationOrRequirement: "Genuine isolated multi-user sessions require Windows Server Remote Desktop Services (RDS) or Azure Virtual Desktop multi-session with RDS CALs and separate user logons. Consumer Windows 10/11 editions enforce a single interactive console session.")
        });
    }

    [HttpGet]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<IReadOnlyList<SessionDto>>> GetSessions(CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerId);
        var isAdmin = User.IsInRole(AppRoles.Administrator);

        var query = _db.Sessions.AsNoTracking();
        if (!isAdmin)
            query = query.Where(s => s.ControllerUserId == callerId);

        var list = await query.OrderByDescending(s => s.CreatedAt).Take(100).ToListAsync(cancellationToken);
        if (list.Count == 0)
            return Ok(Array.Empty<SessionDto>());

        var userIds = list.Select(s => s.ControllerUserId).Distinct().ToList();
        var deviceIds = list.Select(s => s.HostDeviceId).Distinct().ToList();
        var usersById = await _db.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, cancellationToken);
        var devicesById = await _db.Devices.AsNoTracking()
            .Where(d => deviceIds.Contains(d.Id))
            .ToDictionaryAsync(d => d.Id, cancellationToken);
        var grants = await _db.DevicePermissions.AsNoTracking()
            .Where(p => userIds.Contains(p.UserId) && deviceIds.Contains(p.DeviceId))
            .ToListAsync(cancellationToken);
        var grantLookup = grants.ToDictionary(g => (g.UserId, g.DeviceId));

        var result = list.Select(s =>
        {
            usersById.TryGetValue(s.ControllerUserId, out var u);
            devicesById.TryGetValue(s.HostDeviceId, out var d);
            grantLookup.TryGetValue((s.ControllerUserId, s.HostDeviceId), out var g);
            var perms = u is null
                ? DevicePermission.None
                : PermissionResolution.Resolve(
                    _sessionAuth,
                    u.Role,
                    g?.Permissions ?? DevicePermission.None,
                    d?.OwnerUserId == u.Id,
                    hasExplicitGrantRecord: g is not null,
                    hostConsentedCeiling: d?.ConsentedPermissions ?? DevicePermission.None,
                    u.PermissionCeiling,
                    u.PermissionSelection);
            return EntityMappers.ToDto(
                s,
                perms,
                d,
                d is null ? null : _tracker.GetDevicePresence(d.Id));
        }).ToList();

        return Ok(result);
    }

    [HttpGet("{id:guid}")]
    [Authorize]
    public async Task<ActionResult<SessionDto>> GetSession(Guid id, CancellationToken cancellationToken)
    {
        var session = await _db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (session is null)
            return NotFound(new { error = "Session not found." });

        var grantedPermissions = DevicePermission.None;
        if (!User.IsInRole(AppRoles.Administrator))
        {
            var verification = await _participantAuthorizer.VerifyParticipantAsync(User, id, cancellationToken);
            if (!verification.IsAuthorised)
            {
                var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
                if (!Guid.TryParse(userIdStr, out var callerId) || session.ControllerUserId != callerId)
                    return StatusCode(StatusCodes.Status403Forbidden, new { error = "Access to this session is forbidden." });
            }
            else
            {
                grantedPermissions = verification.EffectivePermissions;
            }
        }
        else
        {
            var hostDev = await _db.Devices.AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == session.HostDeviceId, cancellationToken);
            if (hostDev is not null)
            {
                var sessionUser = await _db.Users.AsNoTracking()
                    .FirstOrDefaultAsync(u => u.Id == session.ControllerUserId, cancellationToken);
                var sessionGrant = await _db.DevicePermissions.AsNoTracking()
                    .FirstOrDefaultAsync(
                        p => p.UserId == session.ControllerUserId && p.DeviceId == hostDev.Id,
                        cancellationToken);
                grantedPermissions = PermissionResolution.Resolve(
                    _sessionAuth,
                    sessionUser?.Role ?? AppRoles.Controller,
                    sessionGrant?.Permissions ?? DevicePermission.None,
                    isOwner: hostDev.OwnerUserId == session.ControllerUserId,
                    hasExplicitGrantRecord: sessionGrant is not null,
                    hostConsentedCeiling: hostDev.ConsentedPermissions,
                    sessionUser?.PermissionCeiling,
                    sessionUser?.PermissionSelection);
            }
        }

        var hostDevice = await _db.Devices.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == session.HostDeviceId, cancellationToken);
        return Ok(EntityMappers.ToDto(
            session,
            grantedPermissions,
            hostDevice,
            hostDevice is null ? null : _tracker.GetDevicePresence(hostDevice.Id)));
    }

    [HttpPost]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<SessionDto>> RequestSession(
        [FromBody] SessionRequestDto request,
        CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(userIdStr, out var userId))
            return Unauthorized();

        var caller = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (caller is null || caller.IsDisabled)
            return Unauthorized(new { error = "Caller account is missing or disabled." });

        var email = caller.Email;
        var isAdmin = AppRoles.IsAdministrator(caller.Role);

        var device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == request.HostDeviceId, cancellationToken);
        if (device is null)
            return NotFound(new { error = "Target host device not found." });

        if (device.IsRevoked || !device.IsApproved)
        {
            _db.AuditEvents.Add(new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "SessionDenied",
                ActorUserId = userId,
                ActorEmail = email,
                TargetDeviceId = device.Id,
                Summary = $"Denied session request to {device.DisplayName}: device is {(device.IsRevoked ? "revoked" : "pending approval")}.",
                OccurredAt = DateTimeOffset.UtcNow
            });
            await _db.SaveChangesAsync(cancellationToken);
            return device.IsRevoked
                ? StatusCode(StatusCodes.Status403Forbidden, new
                {
                    error = "DEVICE_REVOKED: Access to this computer was revoked by an administrator.",
                    code = "DEVICE_REVOKED"
                })
                : StatusCode(StatusCodes.Status403Forbidden, new
                {
                    error = "DEVICE_PENDING_APPROVAL: This Host is waiting for administrator approval.",
                    code = "DEVICE_PENDING_APPROVAL"
                });
        }

        if (request.SessionMode == RemoteSessionMode.SeparateIsolatedSession)
        {
            return BadRequest(new
            {
                error = "Separate isolated remote sessions (Mode B) are not supported on consumer Windows desktop editions. LeoAccess currently operates in Mode A (Shared Screen / Remote Support), where remote actions are visible on the owner's screen."
            });
        }

        var effectiveDeviceStatus = EntityMappers.ResolveEffectiveDeviceStatus(
            device,
            _tracker.GetDevicePresence(device.Id),
            _tracker.HasActiveDeviceConnection(device.Id));

        if (effectiveDeviceStatus != device.Status && effectiveDeviceStatus is DeviceStatus.Offline or DeviceStatus.Sleeping)
        {
            device.Status = effectiveDeviceStatus;
            device.LastDisconnectedAt ??= device.LastSeenAt ?? device.LastOnlineAt ?? DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
        }

        if (effectiveDeviceStatus == DeviceStatus.Sleeping)
            return Conflict(new { error = "Target host is asleep (lid closed or Windows Sleep), or it is restarting after an agent update. It reconnects automatically — try Connect again in a few seconds." });

        if (effectiveDeviceStatus == DeviceStatus.Unreachable)
            return Conflict(new { error = "Target host device is temporarily unreachable (it may be restarting or finishing an agent update). Try again in a few seconds." });

        if (effectiveDeviceStatus == DeviceStatus.Offline)
            return Conflict(new { error = "Target host device is offline (asleep, restarting, or finishing an agent update). It reconnects automatically — try again in a few seconds." });

        // Enforce server-side simultaneous user limits for invitations configured with SimultaneousUsers mode.
        if (device.EnrolledViaTokenId is Guid enrolledTokenId && enrolledTokenId != Guid.Empty)
        {
            var inviteToken = await _db.EnrolmentTokens
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == enrolledTokenId, cancellationToken);
            if (inviteToken is not null && inviteToken.LimitMode == InvitationLimitMode.SimultaneousUsers && inviteToken.MaxUses > 0)
            {
                var tokenDeviceIds = await _db.Devices
                    .AsNoTracking()
                    .Where(d => d.EnrolledViaTokenId == inviteToken.Id)
                    .Select(d => d.Id)
                    .ToListAsync(cancellationToken);

                var activeStates = new[]
                {
                    SessionState.AuthorisationPending,
                    SessionState.Authorised,
                    SessionState.RelayConnecting,
                    SessionState.Connected
                };
                var activeSimultaneous = await _db.Sessions
                    .AsNoTracking()
                    .CountAsync(s => tokenDeviceIds.Contains(s.HostDeviceId) && activeStates.Contains(s.State), cancellationToken);

                if (activeSimultaneous >= inviteToken.MaxUses)
                {
                    _db.AuditEvents.Add(new AuditEventEntity
                    {
                        Id = Guid.NewGuid(),
                        EventType = "SessionDeniedSimultaneousLimit",
                        ActorUserId = userId,
                        ActorEmail = email,
                        TargetDeviceId = device.Id,
                        Summary = $"Denied session to {device.DisplayName}: invitation simultaneous user limit ({activeSimultaneous}/{inviteToken.MaxUses}) reached.",
                        OccurredAt = DateTimeOffset.UtcNow
                    });
                    await _db.SaveChangesAsync(cancellationToken);
                    return Conflict(new
                    {
                        error = $"Maximum simultaneous users limit ({inviteToken.MaxUses}) has been reached for this invitation. Wait for an active connection to finish."
                    });
                }
            }
        }

        if (request.ControllerDeviceId is Guid ctrlDeviceId && ctrlDeviceId != Guid.Empty)
        {
            var ctrlDevice = await _db.ControllerDevices
                .FirstOrDefaultAsync(c => c.Id == ctrlDeviceId, cancellationToken);
            if (ctrlDevice is not null && ctrlDevice.TrustStatus != ControllerTrustStatus.Trusted)
            {
                var denyMsg = ctrlDevice.TrustStatus == ControllerTrustStatus.Revoked
                    ? "user workstation trust has been revoked by an administrator."
                    : "user workstation is pending administrator approval.";
                _db.AuditEvents.Add(new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    EventType = "SessionDenied",
                    ActorUserId = userId,
                    ActorEmail = email,
                    TargetDeviceId = device.Id,
                    Summary = $"Denied session from Controller {ctrlDevice.DeviceName} ({ctrlDevice.Id}): {denyMsg}",
                    OccurredAt = DateTimeOffset.UtcNow
                });
                await _db.SaveChangesAsync(cancellationToken);
                return StatusCode(StatusCodes.Status403Forbidden, new { error = denyMsg });
            }

            if (ctrlDevice is not null)
                ctrlDevice.LastSeenAt = DateTimeOffset.UtcNow;
        }

        var grant = await _db.DevicePermissions
            .FirstOrDefaultAsync(p => p.UserId == userId && p.DeviceId == device.Id, cancellationToken);

        var isOwner = device.OwnerUserId == userId;
        var effectivePermissions = PermissionResolution.Resolve(
            _sessionAuth,
            caller.Role,
            grant?.Permissions ?? DevicePermission.None,
            isOwner,
            hasExplicitGrantRecord: grant is not null,
            hostConsentedCeiling: device.ConsentedPermissions,
            caller.PermissionCeiling,
            caller.PermissionSelection);

        var sessionId = Guid.NewGuid();
        var requestedLevel = ConnectionAccessPolicy.RequestedLevel(effectivePermissions);
        if (requestedLevel == ConnectionAccessLevel.None
            && effectivePermissions.HasFlag(DevicePermission.ViewScreen))
        {
            requestedLevel = ConnectionAccessLevel.ViewOnly;
        }

        var localTest = request.LocalTest
            && !string.IsNullOrWhiteSpace(request.LocalMachineHardwareId)
            && string.Equals(
                device.MachineHardwareId,
                request.LocalMachineHardwareId.Trim(),
                StringComparison.OrdinalIgnoreCase);
        var affordableLevel = isAdmin || localTest
            ? ConnectionAccessLevel.FullAccess
            : ConnectionAccessPolicy.AffordableLevel(caller.HostCreditBalance);
        if (!isAdmin && !localTest && affordableLevel == ConnectionAccessLevel.None)
        {
            return StatusCode(StatusCodes.Status402PaymentRequired, new
            {
                error = ConnectionAccessPolicy.RequiredBalanceMessage(ConnectionAccessLevel.ViewOnly),
                code = "insufficient_leon",
                leonBalance = caller.HostCreditBalance,
                requiredBalance = ConnectionAccessPolicy.ViewOnlyCost
            });
        }

        var effectiveLevel = (ConnectionAccessLevel)Math.Min((int)requestedLevel, (int)affordableLevel);
        if (effectiveLevel == ConnectionAccessLevel.None && (isAdmin || localTest))
            effectiveLevel = affordableLevel;
        effectivePermissions = ConnectionAccessPolicy.PermissionsForLevel(effectivePermissions, effectiveLevel);
        var leonCharged = isAdmin || localTest ? 0 : ConnectionAccessPolicy.Cost(effectiveLevel);
        var leonReference = leonCharged > 0 ? CreditReferencePolicy.Create(sessionId) : null;

        var allowed = _sessionAuth.CanInitiateSession(
            device.IsApproved,
            device.IsRevoked,
            request.RequestUnattended,
            device.UnattendedAccessEnabled,
            (grant?.AllowUnattendedAccess ?? false) || (isOwner && device.UnattendedAccessEnabled),
            effectivePermissions,
            isAdmin);

        var now = DateTimeOffset.UtcNow;
        var effectiveRelay = await _relayService.GetEffectiveOptionsAsync(cancellationToken);
        if (!allowed)
        {
            var reason = request.RequestUnattended
                ? "Unattended access is not explicitly authorised for both device and user."
                : "Caller does not hold ViewScreen permission on this device.";

            var rejected = new SessionEntity
            {
                Id = Guid.NewGuid(),
                HostDeviceId = device.Id,
                ControllerUserId = userId,
                ControllerDeviceId = request.ControllerDeviceId ?? Guid.NewGuid(),
                ControllerDeviceName = string.IsNullOrWhiteSpace(request.ControllerDeviceName) ? "WINDOWS-CONTROLLER" : request.ControllerDeviceName.Trim(),
                State = SessionState.Rejected,
                RelayOnlyEnforced = effectiveRelay.RelayOnly,
                RequestUnattended = request.RequestUnattended,
                CreatedAt = now,
                EndedAt = now,
                EndReason = reason
            };

            _db.Sessions.Add(rejected);
            var denyAudit = new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "SessionDenied",
                ActorUserId = userId,
                ActorEmail = email,
                TargetDeviceId = device.Id,
                SessionId = rejected.Id,
                Summary = $"Denied session to {device.DisplayName}: {reason}",
                OccurredAt = now
            };
            _db.AuditEvents.Add(denyAudit);
            await _db.SaveChangesAsync(cancellationToken);

            await _notifier.NotifySessionUpdatedAsync(EntityMappers.ToDto(rejected), cancellationToken);
            await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(denyAudit), cancellationToken);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = reason, session = EntityMappers.ToDto(rejected) });
        }

        if (!isAdmin && !localTest)
        {
            var reservation = await _creditService.TryReserveLeonForSessionAsync(
                userId,
                sessionId,
                device.Id,
                effectiveLevel,
                cancellationToken);
            if (!reservation.Success)
            {
                return StatusCode(StatusCodes.Status402PaymentRequired, new
                {
                    error = ConnectionAccessPolicy.RequiredBalanceMessage(effectiveLevel),
                    code = "insufficient_leon",
                    leonBalance = reservation.Balance,
                    requiredBalance = ConnectionAccessPolicy.MinimumBalance(effectiveLevel)
                });
            }
        }

        var (ctrlObservedIp, _) = NetworkObservationService.ExtractClientAddresses(HttpContext);
        var ctrlEntity = request.ControllerDeviceId is Guid cid && cid != Guid.Empty
            ? await _db.ControllerDevices.AsNoTracking().FirstOrDefaultAsync(c => c.Id == cid, cancellationToken)
            : null;
        var session = new SessionEntity
        {
            Id = sessionId,
            HostDeviceId = device.Id,
            ControllerUserId = userId,
            ControllerDeviceId = request.ControllerDeviceId ?? Guid.NewGuid(),
            ControllerDeviceName = string.IsNullOrWhiteSpace(request.ControllerDeviceName) ? "WINDOWS-CONTROLLER" : request.ControllerDeviceName.Trim(),
            State = SessionState.Authorised,
            RelayOnlyEnforced = effectiveRelay.RelayOnly,
            RequestUnattended = request.RequestUnattended,
            HostPublicIp = device.LastObservedPublicIp,
            HostPrivateIp = device.LastReportedPrivateIp,
            ControllerPublicIp = ctrlObservedIp ?? ctrlEntity?.LastObservedPublicIp,
            ControllerPrivateIp = ctrlEntity?.LastReportedPrivateIp,
            ConnectionMode = NetworkConnectionMode.ControlPlaneHttps,
            AccessLevel = effectiveLevel,
            LeonCharged = leonCharged,
            LeonReference = leonReference,
            IsLocalTest = localTest,
            CreatedAt = now
        };

        _db.Sessions.Add(session);
        var policyLabel = session.RelayOnlyEnforced ? "relay-only" : "STUN/TURN adaptive";
        _db.SessionEvents.Add(new SessionEventEntity
        {
            Id = Guid.NewGuid(),
            SessionId = session.Id,
            PreviousState = SessionState.Created,
            NewState = SessionState.Authorised,
            ActorIdentity = email,
            Note = $"Session authorised under {policyLabel} policy (Unattended={request.RequestUnattended}).",
            OccurredAt = now
        });

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "SessionAuthorised",
            ActorUserId = userId,
            ActorEmail = email,
            TargetDeviceId = device.Id,
            SessionId = session.Id,
            Summary = $"Authorised {policyLabel} session {session.Id} targeting {device.DisplayName}.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);

        var dto = EntityMappers.ToDto(session, effectivePermissions) with
        {
            AccessReductionMessage = effectiveLevel < requestedLevel
                ? $"Access reduced to {ConnectionAccessPolicy.DisplayName(effectiveLevel)} because your Leon balance only covers that level."
                : null
        };
        var controllerIdentity = $"{caller.DisplayName} ({caller.Email})";
        await _notifier.NotifySessionAuthorisedToDeviceAsync(
            device.Id,
            new SessionGrantPayload(
                session.Id,
                userId,
                effectivePermissions,
                RelayOnlyEnforced: session.RelayOnlyEnforced,
                ControllerIdentity: controllerIdentity,
                ControllerRole: caller.Role),
            cancellationToken);
        // The device must be in the session group before the controller can send its WebRTC
        // offer/ICE candidates. Older per-user agents do not call JoinSessionChannel themselves,
        // so the control plane attaches the live device connection here (and records the tracker
        // membership required by ForwardAnswer/ForwardIceCandidate).
        await _notifier.AttachDeviceToSessionChannelAsync(device.Id, session.Id, cancellationToken);
        await _notifier.NotifySessionUpdatedAsync(dto, cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Created(string.Empty, dto);
    }

    [HttpPost("{id:guid}/ice-config")]
    [Authorize]
    public async Task<ActionResult<IceServerConfigDto>> GetIceServerConfig(
        Guid id,
        CancellationToken cancellationToken)
    {
        var verification = await _participantAuthorizer.VerifyParticipantAsync(User, id, cancellationToken);
        if (!verification.IsAuthorised)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = verification.FailureReason });
        }

        var effective = await _relayService.GetEffectiveOptionsAsync(cancellationToken);
        var provider = await _relayService.GetTurnCredentialProviderAsync(cancellationToken);
        TurnCredentialsDto? turnCreds = provider.IsConfigured
            ? provider.GenerateEphemeralCredentials(id, TimeSpan.FromMinutes(10))
            : null;

        if (verification.RelayOnlyEnforced && turnCreds is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                error = "TURN relay is required by RelayOnly policy but is not configured on the backend."
            });
        }

        var stunUrls = verification.RelayOnlyEnforced
            ? Array.Empty<string>()
            : effective.BuildStunUris();

        return Ok(new IceServerConfigDto(
            StunUrls: stunUrls,
            TurnUrls: turnCreds?.Urls ?? Array.Empty<string>(),
            TurnUsername: turnCreds?.Username,
            TurnCredential: turnCreds?.Credential,
            ExpiresAt: turnCreds?.ExpiresAt,
            IceTransportPolicy: verification.RelayOnlyEnforced ? "relay" : "all"));
    }

    [HttpPost("{id:guid}/turn-credentials")]
    [Authorize]
    public async Task<ActionResult<TurnCredentialsDto>> GetTurnCredentials(
        Guid id,
        CancellationToken cancellationToken)
    {
        var verification = await _participantAuthorizer.VerifyParticipantAsync(User, id, cancellationToken);
        if (!verification.IsAuthorised)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = verification.FailureReason });
        }

        var provider = await _relayService.GetTurnCredentialProviderAsync(cancellationToken);
        if (!provider.IsConfigured)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                error = "TURN relay is not configured on the backend. Media relay credentials cannot be issued until TURN host, realm, and server-side TURN_SHARED_SECRET are configured."
            });
        }

        var creds = provider.GenerateEphemeralCredentials(id, TimeSpan.FromMinutes(10));
        return Ok(creds);
    }

    [HttpPost("{id:guid}/transition")]
    [Authorize]
    public async Task<ActionResult<SessionDto>> TransitionSession(
        Guid id,
        [FromBody] TransitionSessionRequestDto request,
        CancellationToken cancellationToken)
    {
        var session = await _db.Sessions
            .Include(s => s.HostDevice)
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (session is null)
            return NotFound(new { error = "Session not found." });

        var verification = await _participantAuthorizer.VerifyParticipantAsync(User, id, cancellationToken);
        var isAdmin = User.IsInRole(AppRoles.Administrator);
        var isAdminTermination = isAdmin && request.NextState is SessionState.Cancelled or SessionState.Revoked or SessionState.Completed;

        if (!verification.IsAuthorised && !isAdminTermination)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = verification.FailureReason });
        }

        if (session.HostDevice.IsRevoked && request.NextState != SessionState.Revoked)
            return Conflict(new { error = "DEVICE_REVOKED: Host device is revoked; session can only transition to Revoked." });

        if (!session.HostDevice.IsApproved && request.NextState is not (SessionState.Revoked or SessionState.Cancelled))
            return Conflict(new { error = "DEVICE_PENDING_APPROVAL: Host device is not approved." });

        if (session.RelayOnlyEnforced && request.NextState is SessionState.RelayConnecting or SessionState.Connected)
        {
            var provider = await _relayService.GetTurnCredentialProviderAsync(cancellationToken);
            if (!provider.IsConfigured)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                {
                    error = "TURN relay is not configured. Relayed media connections are unavailable."
                });
            }
        }

        if (!SessionStateTransitions.CanTransition(session.State, request.NextState))
            return Conflict(new { error = $"Invalid session state transition: {session.State} -> {request.NextState}" });

        var now = DateTimeOffset.UtcNow;
        var actor = verification.IsAuthorised
            ? verification.ActorIdentity
            : (User.FindFirst(ClaimTypes.Email)?.Value ?? "admin");

        if (request.NextState == SessionState.Connected)
        {
            var policy = session.RelayOnlyEnforced ? IceTransportPolicy.RelayOnly : IceTransportPolicy.All;
            var relayCheck = TurnRelayConfiguration.VerifySelectedCandidatePair(
                request.SelectedCandidatePair,
                policy);

            if (!relayCheck.IsRelayVerified)
            {
                var prev = session.State;
                session.State = SessionState.Failed;
                session.EndedAt = now;
                session.EndReason = relayCheck.Reason;

                _db.SessionEvents.Add(new SessionEventEntity
                {
                    Id = Guid.NewGuid(),
                    SessionId = session.Id,
                    PreviousState = prev,
                    NewState = SessionState.Failed,
                    ActorIdentity = actor,
                    Note = relayCheck.Reason,
                    OccurredAt = now
                });

                var rejectAudit = new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    EventType = "RelayCandidateRejected",
                    ActorEmail = actor,
                    TargetDeviceId = session.HostDeviceId,
                    SessionId = session.Id,
                    Summary = $"Aborted session {session.Id}: {relayCheck.Reason}",
                    OccurredAt = now
                };
                _db.AuditEvents.Add(rejectAudit);
                await _db.SaveChangesAsync(cancellationToken);

                await _notifier.NotifySessionUpdatedAsync(EntityMappers.ToDto(session), cancellationToken);
                await _notifier.DetachDeviceFromSessionChannelAsync(session.HostDeviceId, session.Id, cancellationToken);
                await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(rejectAudit), cancellationToken);
                return BadRequest(new { error = relayCheck.Reason, session = EntityMappers.ToDto(session) });
            }

            var localType = request.SelectedCandidatePair!.LocalCandidateType.Trim().ToLowerInvariant();
            var remoteType = request.SelectedCandidatePair.RemoteCandidateType.Trim().ToLowerInvariant();
            var isRelay = localType == "relay" || remoteType == "relay";
            session.SelectedCandidateType = isRelay ? "relay" : localType;
            session.SelectedRelayAddress = request.SelectedCandidatePair.RelayServerAddress;
            session.ConnectionMode = isRelay ? NetworkConnectionMode.TurnRelay : NetworkConnectionMode.DirectWebRtc;
            session.ConnectedAt = now;
            session.HostDevice.Status = DeviceStatus.InSession;
            session.HostDevice.LastConnectedAt = now;
            session.HostDevice.LastSeenAt = now;

            // Record TURN relay vs Direct WebRTC mode separately without overwriting ObservedPublicIp with a TURN relay address.
            await _networkService.RecordObservationAsync(
                NetworkObservationKind.Host,
                session.HostDevice.Id,
                session.HostDevice.DisplayName,
                session.HostDevice.OwnerUserId,
                httpContext: null,
                reportedPrivateIp: null,
                sessionId: session.Id,
                connectionMode: session.ConnectionMode,
                turnRelayAddress: isRelay ? request.SelectedCandidatePair.RelayServerAddress : null,
                cancellationToken: cancellationToken);

            await _notifier.NotifyDeviceUpdatedAsync(EntityMappers.ToDto(session.HostDevice), cancellationToken);
        }

        var oldState = session.State;
        session.State = request.NextState;
        if (SessionStateTransitions.IsTerminal(request.NextState) || request.NextState == SessionState.Disconnected)
        {
            if (SessionStateTransitions.IsTerminal(request.NextState))
                session.EndedAt = now;

            session.EndReason = string.IsNullOrWhiteSpace(request.Reason)
                ? $"Transitioned to {request.NextState}"
                : request.Reason.Trim();

            session.HostDevice.LastDisconnectedAt = now;
            session.HostDevice.LastSeenAt = now;

            if (session.HostDevice.Status == DeviceStatus.InSession)
            {
                session.HostDevice.Status = DeviceStatus.Online;
                await _notifier.NotifyDeviceUpdatedAsync(
                    EntityMappers.ToDto(
                        session.HostDevice,
                        presence: _tracker.GetDevicePresence(session.HostDeviceId),
                        hasActiveConnection: _tracker.HasActiveDeviceConnection(session.HostDeviceId)),
                    cancellationToken);
            }
        }

        _db.SessionEvents.Add(new SessionEventEntity
        {
            Id = Guid.NewGuid(),
            SessionId = session.Id,
            PreviousState = oldState,
            NewState = request.NextState,
            ActorIdentity = actor,
            Note = request.Reason ?? $"Transitioned to {request.NextState}",
            OccurredAt = now
        });

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = $"Session{request.NextState}",
            ActorEmail = actor,
            TargetDeviceId = session.HostDeviceId,
            SessionId = session.Id,
            Summary = $"Session {session.Id} transitioned {oldState} -> {request.NextState}.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);

        if (request.NextState == SessionState.Connected)
        {
            // Fault isolation: the Connected transition above is already committed. A credit-ledger
            // failure must never turn an established session into a 500; consumption is idempotent
            // (session-connect:{id}), so a later retry is safe. An explicit InsufficientCredits
            // outcome is different: it must end the session immediately.
            var outcome = SessionChargeOutcome.ExemptOrAlreadyCharged;
            try
            {
                outcome = await _creditService.ChargeConnectedSessionAsync(session, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Leon consumption failed for session {SessionId} after Connected transition was committed; idempotency key session-connect:{SessionId} allows safe retry.",
                    session.Id,
                    session.Id);
            }

            if (outcome == SessionChargeOutcome.InsufficientCredits)
            {
                var previous = session.State;
                session.State = SessionState.Revoked;
                session.EndedAt = now;
                session.EndReason = "Insufficient Leon credits to establish the connection.";
                session.HostDevice.Status = DeviceStatus.Online;
                session.HostDevice.LastDisconnectedAt = now;
                session.HostDevice.LastSeenAt = now;

                _db.SessionEvents.Add(new SessionEventEntity
                {
                    Id = Guid.NewGuid(),
                    SessionId = session.Id,
                    PreviousState = previous,
                    NewState = SessionState.Revoked,
                    ActorIdentity = actor,
                    Note = session.EndReason,
                    OccurredAt = now
                });
                _db.AuditEvents.Add(new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    EventType = "SessionInsufficientCredits",
                    ActorEmail = actor,
                    TargetDeviceId = session.HostDeviceId,
                    SessionId = session.Id,
                    Summary = $"Session {session.Id} revoked at connect time: insufficient Leon credits.",
                    OccurredAt = now
                });
                await _db.SaveChangesAsync(cancellationToken);

                try
                {
                    await _creditService.ReleaseLeonReservationAsync(
                        session.Id,
                        "Reservation released because the Controller had insufficient credits.",
                        cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not release the Leon reservation for insufficient-credit session {SessionId}.", session.Id);
                }

                Hubs.SignallingHub.InvalidateSessionVerifications(sessionId: session.Id);
                _tracker.ClearRemoteInputState(session.Id);
                Hubs.SignallingHub.ClearSessionAnswerOwner(session.Id);
                await _notifier.DetachDeviceFromSessionChannelAsync(
                    session.HostDeviceId,
                    session.Id,
                    cancellationToken);
                await _notifier.NotifySessionRevokedAsync(
                    session.Id,
                    session.EndReason,
                    cancellationToken);
                return StatusCode(
                    StatusCodes.Status402PaymentRequired,
                    new
                    {
                        error = session.EndReason,
                        code = "InsufficientCredits",
                        session = EntityMappers.ToDto(session, verification.EffectivePermissions)
                    });
            }

            await _userNotifications.CreateAsync(
                session.ControllerUserId,
                NotificationEventTypes.HostConnected,
                "Host connected",
                $"{session.HostDevice.DisplayName} connected successfully at {now:yyyy-MM-dd HH:mm} UTC.",
                $"host-connected:{session.Id:N}",
                "connections",
                cancellationToken);
        }
        else if (request.NextState is SessionState.Cancelled or SessionState.Rejected
                 or SessionState.TimedOut or SessionState.Failed or SessionState.Revoked)
        {
            try
            {
                await _creditService.ReleaseLeonReservationAsync(
                    session.Id,
                    $"Reservation released because session ended as {request.NextState}.",
                    cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not release the Leon reservation for session {SessionId}.", session.Id);
            }
        }

        var dto = EntityMappers.ToDto(session, verification.EffectivePermissions);
        if (request.NextState is SessionState.Cancelled or SessionState.Revoked or SessionState.Completed)
        {
            Hubs.SignallingHub.InvalidateSessionVerifications(sessionId: session.Id);
            // Completed ends the remote-control stream just like Revoked. The Host must
            // receive the same teardown signal, otherwise media and input stay attached
            // until the next Agent restart.
            await _notifier.NotifySessionRevokedAsync(
                session.Id,
                session.EndReason ?? $"Session {request.NextState}",
                cancellationToken);
        }
        await _notifier.NotifySessionUpdatedAsync(dto, cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        if (SessionStateTransitions.IsTerminal(request.NextState))
        {
            _tracker.ClearRemoteInputState(session.Id);
            Hubs.SignallingHub.ClearSessionAnswerOwner(session.Id);
            await _notifier.DetachDeviceFromSessionChannelAsync(session.HostDeviceId, session.Id, cancellationToken);
        }
        return Ok(dto);
    }
}
