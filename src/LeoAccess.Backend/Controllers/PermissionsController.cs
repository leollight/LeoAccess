using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Infrastructure.Persistence;

namespace LeoAccess.Backend.Controllers;

[ApiController]
[Route("api/permissions")]
[Authorize(Policy = "UserAuthenticated")]
public sealed class PermissionsController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly ControlPlaneNotifier _notifier;
    private readonly HostCreditService _creditService;

    public PermissionsController(
        ApplicationDbContext db,
        ControlPlaneNotifier notifier,
        HostCreditService creditService)
    {
        _db = db;
        _notifier = notifier;
        _creditService = creditService;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<PermissionDto>>> ListPermissions(CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerId);
        var isAdmin = User.IsInRole(AppRoles.Administrator);

        var query = _db.DevicePermissions.AsNoTracking();
        if (!isAdmin)
        {
            query = query.Where(p => p.UserId == callerId);
        }
        else
        {
            // The Hosts permissions panel is strictly scoped to Hosts owned by the signed-in
            // administrator. It must not expose another administrator's or user's Hosts.
            query = query.Where(p => _db.Devices.Any(d => d.Id == p.DeviceId
                && (d.OwnerUserId == callerId || d.OwnerUserId == null)));
        }

        var list = await query
            .Select(p => new PermissionDto(p.Id, p.UserId, p.DeviceId, p.Permissions, p.AllowUnattendedAccess, p.GrantedAt))
            .ToListAsync(cancellationToken);
        return Ok(list);
    }

    [HttpPut]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<PermissionDto>> UpsertPermission(
        [FromBody] UpsertPermissionDto request,
        CancellationToken cancellationToken)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == request.UserId, cancellationToken);
        var device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == request.DeviceId, cancellationToken);
        if (user is null || device is null)
            return NotFound(new { error = "User or target device not found." });

        // Permission changes are Administrator-only and are always bounded by the Host's consent
        // ceiling. Ordinary users receive a read-only permission view.
        if (!User.IsInRole(AppRoles.Administrator))
            return Forbid();

        if (!device.IsApproved || device.IsRevoked)
            return BadRequest(new { error = "Permissions can only be changed for an approved, active Host." });

        if (user.IsDeleted || user.IsDisabled)
            return BadRequest(new { error = "Permissions cannot be changed for a deleted or suspended account." });

        // The Hosts panel is account-owned in the UI. The Administrator API may still manage any
        // Host grant for support, but ordinary users never reach this endpoint.

        // Two-layer ceiling: the target user's effective global policy AND the
        // invitation consent captured when this Host enrolled. Host Devices can only
        // toggle a subset of what the invitation granted.
        var userEffective = UserPermissionPolicy.Effective(
            user.PermissionCeiling,
            user.PermissionSelection);
        var targetCeiling = DevicePermissionGroups.Normalize(
            userEffective & device.ConsentedPermissions);
        var requestedPermissions = DevicePermissionGroups.Normalize(request.Permissions);
        if ((requestedPermissions & ~targetCeiling) != DevicePermission.None)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = $"Cannot grant permissions beyond this Host's invitation consent and the user's effective Administrator ceiling ({targetCeiling})."
            });
        }

        var now = DateTimeOffset.UtcNow;
        var entity = await _db.DevicePermissions
            .FirstOrDefaultAsync(p => p.UserId == request.UserId && p.DeviceId == request.DeviceId, cancellationToken);
        var previousPermissions = entity?.Permissions ?? device.ConsentedPermissions;

        if (entity is null)
        {
            entity = new DevicePermissionEntity
            {
                Id = Guid.NewGuid(),
                UserId = request.UserId,
                DeviceId = request.DeviceId,
                Permissions = requestedPermissions,
                AllowUnattendedAccess = request.AllowUnattendedAccess,
                GrantedAt = now
            };
            _db.DevicePermissions.Add(entity);
        }
        else
        {
            entity.Permissions = requestedPermissions;
            entity.AllowUnattendedAccess = request.AllowUnattendedAccess;
            entity.GrantedAt = now;
        }

        var actorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "PermissionUpdated",
            ActorEmail = actorEmail,
            TargetDeviceId = device.Id,
            Summary = $"Updated permissions for {user.Email} on {device.DisplayName}: {requestedPermissions} (Unattended={request.AllowUnattendedAccess}).",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);

        // Enforce stricter restrictions immediately on active sessions (ViewScreen removed, Unattended removed, or capabilities narrowed).
        var lostView = !requestedPermissions.HasFlag(DevicePermission.ViewScreen);
        var lostUnattended = !request.AllowUnattendedAccess && !AppRoles.IsAdministrator(user.Role);
        var narrowedCapabilities = (previousPermissions & ~requestedPermissions) != DevicePermission.None;
        var activeSessionsToRevoke = (lostView || lostUnattended || narrowedCapabilities)
            ? await _db.Sessions.Where(s => s.HostDeviceId == device.Id
                    && s.ControllerUserId == user.Id
                    && s.State != SessionState.Completed
                    && s.State != SessionState.Rejected
                    && s.State != SessionState.TimedOut
                    && s.State != SessionState.Cancelled
                    && s.State != SessionState.Failed
                    && s.State != SessionState.Revoked
                    && (lostView || narrowedCapabilities || s.RequestUnattended))
                .ToListAsync(cancellationToken)
            : new List<SessionEntity>();

        foreach (var s in activeSessionsToRevoke)
        {
            var prev = s.State;
            s.State = SessionState.Revoked;
            s.EndedAt = now;
            s.EndReason = lostView
                ? "ViewScreen permission revoked by Administrator"
                : narrowedCapabilities
                    ? "Session permissions restricted by Administrator"
                    : "Unattended permission revoked by Administrator";
            _db.SessionEvents.Add(new SessionEventEntity
            {
                Id = Guid.NewGuid(),
                SessionId = s.Id,
                PreviousState = prev,
                NewState = SessionState.Revoked,
                ActorIdentity = actorEmail,
                Note = s.EndReason,
                OccurredAt = now
            });
        }

        if (activeSessionsToRevoke.Count > 0 && device.Status == DeviceStatus.InSession)
        {
            device.Status = DeviceStatus.Online;
        }

        await _db.SaveChangesAsync(cancellationToken);

        foreach (var s in activeSessionsToRevoke)
        {
            await _creditService.ReleaseLeonReservationAsync(
                s.Id,
                s.EndReason ?? "Permission revoked before connection",
                cancellationToken);
            await _notifier.NotifySessionRevokedAsync(s.Id, s.EndReason ?? "Permission revoked", cancellationToken);
            await _notifier.NotifySessionUpdatedAsync(EntityMappers.ToDto(s), cancellationToken);
        }

        var dto = new PermissionDto(entity.Id, entity.UserId, entity.DeviceId, entity.Permissions, entity.AllowUnattendedAccess, entity.GrantedAt);
        Hubs.SignallingHub.InvalidateSessionVerifications(hostDeviceId: entity.DeviceId, actorUserId: entity.UserId);
        await _notifier.NotifyPermissionUpdatedAsync(dto, cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Ok(dto);
    }
}
