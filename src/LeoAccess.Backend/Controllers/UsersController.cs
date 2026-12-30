using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using LeoAccess.Backend.Configuration;
using LeoAccess.Backend.Filters;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Credits;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.EmailNotifications;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;

namespace LeoAccess.Backend.Controllers;

[ApiController]
[Route("api/users")]
[Authorize(Policy = "UserAuthenticated")]
public sealed class UsersController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IPasswordHasher _passwordHasher;
    private readonly ITokenService _tokenService;
    private readonly IEmailSender _emailSender;
    private readonly EmailTemplateService _emailTemplates;
    private readonly EmailNotificationService _emailNotifications;
    private readonly RelayOptions _relayOptions;
    private readonly SecurityOptions _securityOptions;
    private readonly IHostEnvironment _env;
    private readonly IConfiguration _configuration;
    private readonly ControlPlaneNotifier _notifier;
    private readonly HostCreditService _creditService;
    private readonly SignallingConnectionTracker _tracker;

    public UsersController(
        ApplicationDbContext db,
        IPasswordHasher passwordHasher,
        ITokenService tokenService,
        IEmailSender emailSender,
        EmailTemplateService emailTemplates,
        EmailNotificationService emailNotifications,
        RelayOptions relayOptions,
        SecurityOptions securityOptions,
        IHostEnvironment env,
        IConfiguration configuration,
        ControlPlaneNotifier notifier,
        HostCreditService creditService,
        SignallingConnectionTracker tracker)
    {
        _db = db;
        _passwordHasher = passwordHasher;
        _tokenService = tokenService;
        _emailSender = emailSender;
        _emailTemplates = emailTemplates;
        _emailNotifications = emailNotifications;
        _relayOptions = relayOptions;
        _securityOptions = securityOptions;
        _env = env;
        _configuration = configuration;
        _notifier = notifier;
        _creditService = creditService;
        _tracker = tracker;
    }

    private static string ResolveUsername(string? requested, string email)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            if (!UsernamePolicy.TryValidate(requested, out var normalized, out var error))
                throw new ArgumentException(error);
            return normalized;
        }
        return UsernamePolicy.FromEmailLocalPart(email);
    }

    private sealed record PrimaryAdministratorIdentity(Guid? UserId, string Email);

    private async Task<PrimaryAdministratorIdentity> GetPrimaryAdministratorAsync(CancellationToken cancellationToken)
    {
        var bootstrap = await _db.SystemBootstraps.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Key == "PRIMARY_ADMIN", cancellationToken);
        var configuredEmail = (_configuration["Security:PrimaryAdministratorEmail"]
            ?? "Leoaccess.online@gmail.com").Trim().ToLowerInvariant();
        return new PrimaryAdministratorIdentity(
            bootstrap?.ClaimedByUserId == Guid.Empty ? null : bootstrap?.ClaimedByUserId,
            configuredEmail);
    }

    private static bool IsPrimaryAdministrator(UserEntity user, PrimaryAdministratorIdentity primary) =>
        (primary.UserId is Guid primaryId && user.Id == primaryId)
        || string.Equals(user.Email, primary.Email, StringComparison.OrdinalIgnoreCase);

    private static UserDto ToUserDto(UserEntity u, PrimaryAdministratorIdentity? primary = null) =>
        new(
            u.Id,
            u.Email,
            u.Role,
            u.MfaEnabled,
            u.CreatedAt,
            u.IsDisabled,
            u.LockoutEnd,
            u.MaxHostQuota,
            u.EmailVerified,
            u.EmailVerifiedAt,
            string.IsNullOrWhiteSpace(u.Username) ? ResolveUsername(null, u.Email) : u.Username,
            u.ActivatedAt ?? u.CreatedAt,
            u.HostCreditBalance,
            u.EmailTwoFactorEnabled,
            u.IsDeleted,
            u.DeletedAt,
            IsPrimaryAdministrator: primary is not null && IsPrimaryAdministrator(u, primary),
            LastKnownIp: u.LastKnownIp,
            PermissionCeiling: DevicePermissionGroups.Normalize((DevicePermission)u.PermissionCeiling),
            PermissionSelection: DevicePermissionGroups.Normalize((DevicePermission)u.PermissionSelection),
            AccountCode: u.AccountCode,
            LastSeenAt: u.LastSeenAt);

    [Authorize(Policy = "AdminOnly")]
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<UserDto>>> ListUsers(CancellationToken cancellationToken)
    {
        var entities = await _db.Users
            .AsNoTracking()
            .Where(u => !u.IsDeleted && (u.ActivatedAt != null || u.Role == AppRoles.Administrator))
            .OrderBy(u => u.CreatedAt)
            .ToListAsync(cancellationToken);
        var primary = await GetPrimaryAdministratorAsync(cancellationToken);
        return Ok(entities.Select(u => ToUserDto(u, primary) with
        {
            IsOnline = _tracker.HasActiveUserConnection(u.Id)
        }).ToList());
    }

    /// <summary>
    /// Persistent audit trail of Leon funding operations performed by the signed-in administrator.
    /// Rows come directly from host credit transactions; they are never reconstructed from UI state.
    /// </summary>
    [Authorize(Policy = "AdminOnly")]
    [HttpGet("funding-history")]
    public async Task<ActionResult<IReadOnlyList<AdminFundingAuditDto>>> GetFundingHistory(
        [FromQuery] int limit = 500,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 2000);
        var actorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? string.Empty;
        Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value, out var callerId);
        var primary = await GetPrimaryAdministratorAsync(cancellationToken);
        var isPrimary = (primary.UserId is Guid primaryId && primaryId == callerId)
            || string.Equals(actorEmail, primary.Email, StringComparison.OrdinalIgnoreCase);

        var query = _db.HostCreditTransactions.AsNoTracking()
            .Where(t => t.TransactionType == HostCreditTransactionType.AdminIssuance);
        if (!isPrimary && !string.IsNullOrWhiteSpace(actorEmail))
            query = query.Where(t => t.ActorEmail == actorEmail);

        var rows = await query
            .OrderByDescending(t => t.CreatedAt)
            .Take(limit)
            .Join(
                _db.Users.AsNoTracking(),
                t => t.UserId,
                u => u.Id,
                (t, u) => new AdminFundingAuditDto(
                    t.Id,
                    t.UserId,
                    u.Email,
                    u.Username,
                    t.Delta,
                    t.CreatedAt,
                    t.ActorEmail,
                    null,
                    false,
                    null,
                    null,
                    null,
                    null,
                    t.Reason,
                    string.IsNullOrWhiteSpace(t.Reference)
                        ? CreditReferencePolicy.Create(t.Id)
                        : t.Reference))
            .ToListAsync(cancellationToken);

        var reversalKeys = rows.Select(r => $"admin-reversal:{r.Id}").ToList();
        var reversals = await _db.HostCreditTransactions.AsNoTracking()
            .Where(t => t.TransactionType == HostCreditTransactionType.AdminReversal
                && reversalKeys.Contains(t.IdempotencyKey))
            .ToListAsync(cancellationToken);
        var reversalByOriginal = reversals
            .GroupBy(r => r.IdempotencyKey)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.CreatedAt).First());

        var actorEmails = rows
            .Select(r => r.ActorEmail)
            .Concat(reversals.Select(r => r.ActorEmail))
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var actorNames = actorEmails.Count == 0
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : await _db.Users.AsNoTracking()
                .Where(u => actorEmails.Contains(u.Email))
                .ToDictionaryAsync(u => u.Email, u => u.Username, StringComparer.OrdinalIgnoreCase, cancellationToken);

        var enriched = rows.Select(row =>
        {
            reversalByOriginal.TryGetValue($"admin-reversal:{row.Id}", out var reversal);
            return row with
            {
                ActorUsername = row.ActorEmail is null ? null : actorNames.GetValueOrDefault(row.ActorEmail),
                IsReversed = reversal is not null,
                ReversalTransactionId = reversal?.Id,
                ReversedByEmail = reversal?.ActorEmail,
                ReversedByUsername = reversal?.ActorEmail is null ? null : actorNames.GetValueOrDefault(reversal.ActorEmail),
                ReversedAt = reversal?.CreatedAt
            };
        }).ToList();

        return Ok(enriched);
    }

    [HttpPost("funding-history/{id:guid}/reverse")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<HostCreditTransactionDto>> ReverseFunding(
        Guid id,
        CancellationToken cancellationToken)
    {
        var actorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? string.Empty;
        Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value, out var adminId);
        var primary = await GetPrimaryAdministratorAsync(cancellationToken);
        if (!((primary.UserId is Guid primaryId && primaryId == adminId)
            || string.Equals(actorEmail, primary.Email, StringComparison.OrdinalIgnoreCase)))
            return Forbid();

        var (statusCode, error, result) = await _creditService.ReverseAdminFundingAsync(
            id,
            adminId,
            actorEmail,
            cancellationToken);
        if (result is null)
            return StatusCode(statusCode, new { error });

        return Ok(result);
    }

    [Authorize(Policy = "AdminOnly")]
    [HttpPost]
    public async Task<ActionResult<UserDto>> CreateUser(
        [FromBody] CreateUserRequestDto request,
        CancellationToken cancellationToken)
    {
        if (!PasswordPolicyValidator.IsValidEmailFormat(request.Email)
            || string.IsNullOrWhiteSpace(request.DisplayName)
            || !PasswordPolicyValidator.TryValidate(request.Password, out var passError))
        {
            var err = !PasswordPolicyValidator.TryValidate(request.Password, out passError)
                ? passError
                : "Valid email, displayName, and password are required.";
            return BadRequest(new { error = err });
        }

        var cleanEmail = request.Email.Trim().ToLowerInvariant();
        if (await _db.Users.AnyAsync(u => u.Email == cleanEmail, cancellationToken))
            return Conflict(new { error = "A user with this email already exists." });

        var rawRole = string.IsNullOrWhiteSpace(request.Role) ? AppRoles.Controller : request.Role.Trim();
        if (AppRoles.IsAdminEscalationAttempt(rawRole))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Create User accounts here; promote an existing User to Administrator from their account."
            });
        }

        if (!AppRoles.IsController(rawRole))
        {
            return BadRequest(new
            {
                error = $"Only '{AppRoles.Controller}' accounts may be created here. Obsolete Operator/Viewer roles are not permitted."
            });
        }

        var role = AppRoles.Controller;
        var now = DateTimeOffset.UtcNow;
        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        string username;
        try
        {
            username = ResolveUsername(request.Username, cleanEmail);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        if (await _db.Users.AnyAsync(u => u.Username.ToLower() == username, cancellationToken))
            return Conflict(new { error = "That username is already in use.", errorCode = "username_taken" });

        var user = new UserEntity
        {
            Id = Guid.NewGuid(),
            Email = cleanEmail,
            Username = username,
            PasswordHash = _passwordHasher.HashPassword(request.Password),
            Role = role,
            MfaEnabled = false,
            EmailTwoFactorEnabled = false,
            IsDisabled = false,
            EmailVerified = false,
            EmailVerifiedAt = null,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            HostCreditBalance = 0,
            ActivatedAt = now,
            CreatedAt = now
        };

        var actorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value, out var actorId);

        _db.Users.Add(user);
        var initialCreditTransaction = _creditService.PrepareInitialAllocation(
            user,
            request.InitialHostCredits,
            "Initial Leon allocated on Administrator account creation.",
            actorEmail,
            actorId == Guid.Empty ? null : actorId,
            now);

        var (rawVerifyToken, verifyHash) = _tokenService.IssuePrefixedOpaqueToken("VER");
        var verifyExpiresAt = now.AddMinutes(Math.Clamp(_securityOptions.EmailVerificationTokenLifetimeMinutes, 5, 60 * 72));
        _db.EmailVerificationTokens.Add(new EmailVerificationTokenEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = verifyHash,
            CreatedAt = now,
            ExpiresAt = verifyExpiresAt,
            RequestedFromIp = remoteIp
        });

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "UserCreated",
            ActorEmail = actorEmail,
            Summary = $"Created {role} account for {cleanEmail} (Username={username}, InitialCredits={user.HostCreditBalance}, email verification required).",
            OccurredAt = now
        };

        _db.AuditEvents.Add(audit);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            return Conflict(new { error = "That username or email is already in use.", errorCode = "username_taken" });
        }
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        var baseUrl = await AccountEmailComposer.ResolveTrustedPublicBaseUrlAsync(_db, _relayOptions, Request, _env.IsDevelopment(), cancellationToken);
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            var org = _configuration["Branding:OrganisationName"] ?? Environment.GetEnvironmentVariable("ORGANISATION_NAME") ?? "Leo Access";
            var verifyMsg = AccountEmailComposer.BuildEmailVerificationMessage(user.Email, user.DisplayName, baseUrl, rawVerifyToken, verifyExpiresAt, org);
            await _emailSender.SendAsync(verifyMsg, cancellationToken);
        }

        if (initialCreditTransaction is { Delta: > 0 })
        {
            await _creditService.SendAccountFundedNotificationAsync(
                user,
                initialCreditTransaction.Delta,
                initialCreditTransaction.BalanceAfter,
                initialCreditTransaction.BalanceAfter - initialCreditTransaction.Delta,
                initialCreditTransaction.Id,
                initialCreditTransaction.Reason,
                cancellationToken);
        }

        var primary = await GetPrimaryAdministratorAsync(cancellationToken);
        return Created(string.Empty, ToUserDto(user, primary));
    }

    [Authorize(Policy = "AdminOnly")]
    [HttpPatch("{id:guid}/role")]
    public async Task<ActionResult<UserDto>> UpdateUserRole(
        Guid id,
        [FromBody] UpdateUserRoleDto request,
        CancellationToken cancellationToken)
    {
        var requestedRole = request.Role?.Trim() ?? string.Empty;
        if (!AppRoles.IsValidUserAccountRole(requestedRole))
        {
            return BadRequest(new
            {
                error = $"Invalid role '{request.Role}'. Supported account roles are '{AppRoles.Administrator}' and '{AppRoles.User}'."
            });
        }

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (user is null || user.IsDeleted)
            return NotFound(new { error = "User not found." });

        var primary = await GetPrimaryAdministratorAsync(cancellationToken);
        var callerIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        var caller = Guid.TryParse(callerIdStr, out var callerId)
            ? await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == callerId, cancellationToken)
            : null;
        if (caller is null || !IsPrimaryAdministrator(caller, primary))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Only the primary Administrator can change account roles."
            });
        }

        var normalizedRole = AppRoles.IsAdministrator(requestedRole)
            ? AppRoles.Administrator
            : AppRoles.User;
        if (string.Equals(user.Role, normalizedRole, StringComparison.Ordinal))
            return Ok(ToUserDto(user, primary));

        if (IsPrimaryAdministrator(user, primary) && !AppRoles.IsAdministrator(normalizedRole))
        {
            return Conflict(new { error = "The protected primary Administrator account cannot be demoted." });
        }

        if (AppRoles.IsAdministrator(user.Role) && !AppRoles.IsAdministrator(normalizedRole))
        {
            var activeAdmins = await _db.Users.CountAsync(
                u => u.Role == AppRoles.Administrator && !u.IsDisabled && !u.IsDeleted,
                cancellationToken);
            if (activeAdmins <= 1)
                return Conflict(new { error = "At least one active Administrator account must remain." });
        }

        var oldRole = user.Role;
        user.Role = normalizedRole;
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        UserAuthCache.Invalidate();
        var activeRefreshTokens = await _db.RefreshTokens
            .Where(t => t.UserId == user.Id && t.RevokedAt == null)
            .ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        foreach (var token in activeRefreshTokens)
            token.RevokedAt = now;

        var actorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = normalizedRole == AppRoles.Administrator
                ? "AdministratorPrivilegesGranted"
                : "AdministratorPrivilegesRevoked",
            ActorEmail = actorEmail,
            Summary = $"Changed role for {user.Email} ({oldRole} -> {user.Role}); rotated security stamp and revoked {activeRefreshTokens.Count} refresh token(s).",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        var baseUrl = await _emailTemplates.ResolveBaseUrlAsync(Request, cancellationToken);
        var variables = EmailTemplateCatalog.BuildUserVariables(
            user.DisplayName,
            user.Username,
            user.Email,
            user.Id,
            baseUrl,
            _emailTemplates.SupportEmail,
            now,
            user.AccountCode);
        await _emailNotifications.SendAsync(
            new EmailNotificationEvent(
                normalizedRole == AppRoles.Administrator
                    ? EmailTemplateKeys.AdministratorGranted
                    : EmailTemplateKeys.AdministratorRevoked,
                $"role-changed:{user.Id:N}:{audit.Id:N}",
                user.Email,
                user.Id,
                variables),
            cancellationToken);

        return Ok(ToUserDto(user, primary));
    }

    /// <summary>
    /// Administrator-set global permission ceiling for an activated account. The ceiling applies
    /// to every Host available to that user. The user may reduce their own selection below it but
    /// can never exceed it.
    /// </summary>
    [HttpPut("{id:guid}/permission-ceiling")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<UserDto>> UpdateUserPermissionCeiling(
        Guid id,
        [FromBody] LeoAccess.Contracts.Permissions.UpdateUserPermissionCeilingDto request,
        CancellationToken cancellationToken)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == id && !u.IsDeleted, cancellationToken);
        if (user is null)
            return NotFound(new { error = "User not found." });

        var oldCeiling = (DevicePermission)user.PermissionCeiling;
        var newCeiling = DevicePermissionGroups.Normalize(request.Ceiling);
        user.PermissionCeiling = (int)newCeiling;
        // A user selection can never contain bits that the administrator has now removed. Camera
        // and microphone are normalized together so a partial media grant cannot survive.
        user.PermissionSelection = (int)DevicePermissionGroups.Normalize(
            (DevicePermission)user.PermissionSelection & newCeiling);

        var primary = await GetPrimaryAdministratorAsync(cancellationToken);
        var actorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var now = DateTimeOffset.UtcNow;
        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "UserPermissionCeilingUpdated",
            ActorEmail = actorEmail,
            Summary = $"Set global permission ceiling for {user.Email}: {oldCeiling} -> {newCeiling}; user selection clamped to {user.PermissionSelection}.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        Hubs.SignallingHub.InvalidateSessionVerifications(actorUserId: user.Id);

        await RevokePermissionsLostFromActiveSessionsAsync(user, oldCeiling, newCeiling, actorEmail, cancellationToken);
        await _notifier.NotifyUserPermissionUpdatedAsync(ToUserDto(user, primary), cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Ok(ToUserDto(user, primary));
    }

    /// <summary>
    /// Self-service reduction of a user's own permissions. The selection must be a subset of the
    /// administrator ceiling. An Administrator may set another user's selection.
    /// </summary>
    [HttpPut("{id:guid}/permission-selection")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<UserDto>> UpdateUserPermissionSelection(
        Guid id,
        [FromBody] LeoAccess.Contracts.Permissions.UpdateUserPermissionSelectionDto request,
        CancellationToken cancellationToken)
    {
        var callerIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(callerIdStr, out var callerId);
        var isAdmin = User.IsInRole(AppRoles.Administrator);
        if (!isAdmin && callerId != id)
            return Forbid();

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == id && !u.IsDeleted, cancellationToken);
        if (user is null)
            return NotFound(new { error = "User not found." });

        var ceiling = (DevicePermission)user.PermissionCeiling;
        var requestedSelection = DevicePermissionGroups.Normalize(request.Selection);
        if ((requestedSelection & ~ceiling) != DevicePermission.None)
        {
            return BadRequest(new
            {
                error = "One or more selected permissions are disabled by your administrator. Contact admin to be granted that permission."
            });
        }

        var oldSelection = (DevicePermission)user.PermissionSelection;
        user.PermissionSelection = (int)requestedSelection;
        var primary = await GetPrimaryAdministratorAsync(cancellationToken);
        var actorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "user";
        var now = DateTimeOffset.UtcNow;
        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "UserPermissionSelectionUpdated",
            ActorEmail = actorEmail,
            Summary = $"Changed own global permission selection for {user.Email}: {oldSelection} -> {requestedSelection} (ceiling {ceiling}).",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        Hubs.SignallingHub.InvalidateSessionVerifications(actorUserId: user.Id);

        await RevokePermissionsLostFromActiveSessionsAsync(user, oldSelection, requestedSelection, actorEmail, cancellationToken, notifyCameraOnly: true);
        await _notifier.NotifyUserPermissionUpdatedAsync(ToUserDto(user, primary), cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Ok(ToUserDto(user, primary));
    }

    private async Task RevokePermissionsLostFromActiveSessionsAsync(
        UserEntity user,
        LeoAccess.Contracts.Permissions.DevicePermission oldPermissions,
        LeoAccess.Contracts.Permissions.DevicePermission newPermissions,
        string actorEmail,
        CancellationToken cancellationToken,
        bool notifyCameraOnly = false)
    {
        var lost = oldPermissions & ~newPermissions;
        if (lost == LeoAccess.Contracts.Permissions.DevicePermission.None)
            return;

        var now = DateTimeOffset.UtcNow;
        var sessions = await _db.Sessions
            .Include(s => s.HostDevice)
            .Where(s => s.ControllerUserId == user.Id
                && s.State != SessionState.Completed
                && s.State != SessionState.Rejected
                && s.State != SessionState.TimedOut
                && s.State != SessionState.Cancelled
                && s.State != SessionState.Failed
                && s.State != SessionState.Revoked)
            .ToListAsync(cancellationToken);

        var revokedSessions = new List<(Guid SessionId, string Reason)>();
        var cameraRevokedSessions = new List<Guid>();

        foreach (var session in sessions)
        {
            if (!notifyCameraOnly
                && lost.HasFlag(LeoAccess.Contracts.Permissions.DevicePermission.ViewScreen))
            {
                var previousState = session.State;
                session.State = SessionState.Revoked;
                session.EndedAt = now;
                session.EndReason = "ViewScreen permission revoked by Administrator";
                _db.SessionEvents.Add(new SessionEventEntity
                {
                    Id = Guid.NewGuid(),
                    SessionId = session.Id,
                    PreviousState = previousState,
                    NewState = SessionState.Revoked,
                    ActorIdentity = actorEmail,
                    Note = session.EndReason,
                    OccurredAt = now
                });
                revokedSessions.Add((session.Id, session.EndReason));
            }

            if (lost.HasFlag(LeoAccess.Contracts.Permissions.DevicePermission.CameraAccess))
                cameraRevokedSessions.Add(session.Id);
        }

        // Commit the state change before telling clients, so a failed save cannot leave
        // Controller/Host UIs showing a revocation that never reached the database.
        await _db.SaveChangesAsync(cancellationToken);

        foreach (var (sessionId, reason) in revokedSessions)
            await _notifier.NotifySessionRevokedAsync(sessionId, reason, cancellationToken);

        foreach (var sessionId in cameraRevokedSessions)
            await _notifier.NotifyCameraRevokedAsync(sessionId, "Camera permission revoked by Administrator", cancellationToken);
    }

    /// <summary>
    /// Atomically transfers the single Administrator role to an existing verified Controller.
    /// The previous Administrator becomes a Controller, both security stamps rotate, and both
    /// accounts' refresh tokens are revoked so the promotion/demotion cannot be bypassed by
    /// stale tokens. The transition is recorded in the audit log and the promoted user receives
    /// the Administrator Granted notification.
    /// </summary>
    [Authorize(Policy = "AdminOnly")]
    [HttpPost("{id:guid}/transfer-administrator")]
    [RequireStepUp]
    public async Task<ActionResult<TransferAdministratorResponseDto>> TransferAdministrator(
        Guid id,
        CancellationToken cancellationToken)
    {
        var actorIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(actorIdStr, out var actorId))
            return Unauthorized();

        var target = await _db.Users.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (target is null)
            return NotFound(new { error = "User not found." });

        var currentAdmin = await _db.Users.FirstOrDefaultAsync(
            u => u.Id == actorId && u.Role == AppRoles.Administrator,
            cancellationToken);
        if (currentAdmin is null)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only the current Administrator may transfer Administrator access." });

        var primaryIdentity = await GetPrimaryAdministratorAsync(cancellationToken);
        if (IsPrimaryAdministrator(currentAdmin, primaryIdentity))
            return Conflict(new { error = "The protected PRIMARY ADMINISTRATOR designation cannot be transferred." });

        if (target.Id == currentAdmin.Id)
            return Conflict(new { error = "This account is already the Administrator." });

        if (target.IsDisabled)
            return Conflict(new { error = "A suspended account cannot become Administrator." });
        if (!AppRoles.IsController(target.Role))
            return Conflict(new { error = "Only an active User account can be promoted to Administrator." });
        if (!target.EmailVerified)
            return Conflict(new { error = "The target Controller must verify their email address before becoming Administrator." });

        var now = DateTimeOffset.UtcNow;
        var actorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? currentAdmin.Email;
        AuditEventEntity? demotionAudit = null;
        AuditEventEntity? promotionAudit = null;

        await using var transaction = _db.Database.IsRelational()
            ? await _db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        try
        {
            // Save the demotion first: the database's filtered unique index permits exactly one
            // Administrator, so the old and new Administrators cannot be written in one batch.
            currentAdmin.Role = AppRoles.Controller;
            currentAdmin.SecurityStamp = Guid.NewGuid().ToString("N");
            UserAuthCache.Invalidate();

            var affectedTokens = await _db.RefreshTokens
                .Where(t => (t.UserId == currentAdmin.Id || t.UserId == target.Id) && t.RevokedAt == null)
                .ToListAsync(cancellationToken);
            foreach (var token in affectedTokens)
                token.RevokedAt = now;

            demotionAudit = new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "AdministratorPrivilegesTransferred",
                ActorUserId = currentAdmin.Id,
                ActorEmail = actorEmail,
                Summary = $"Administrator role transferred from {currentAdmin.Email} to {target.Email}.",
                OccurredAt = now
            };
            _db.AuditEvents.Add(demotionAudit);
            await _db.SaveChangesAsync(cancellationToken);

            target.Role = AppRoles.Administrator;
            target.SecurityStamp = Guid.NewGuid().ToString("N");
            UserAuthCache.Invalidate();
            promotionAudit = new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "AdministratorPrivilegesGranted",
                ActorUserId = currentAdmin.Id,
                ActorEmail = actorEmail,
                Summary = $"Granted Administrator privileges to {target.Email} (previous Administrator: {currentAdmin.Email}).",
                OccurredAt = now
            };
            _db.AuditEvents.Add(promotionAudit);
            await _db.SaveChangesAsync(cancellationToken);

            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            if (transaction is not null)
                await transaction.RollbackAsync(cancellationToken);
            throw;
        }

        if (demotionAudit is not null)
            await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(demotionAudit), cancellationToken);
        if (promotionAudit is not null)
            await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(promotionAudit), cancellationToken);

        var baseUrl = await _emailTemplates.ResolveBaseUrlAsync(Request, cancellationToken);
        var variables = EmailTemplateCatalog.BuildUserVariables(
            target.DisplayName,
            target.Username,
            target.Email,
            target.Id,
            baseUrl,
            _emailTemplates.SupportEmail,
            DateTimeOffset.UtcNow,
            target.AccountCode);

        await _emailNotifications.SendAsync(
            new EmailNotificationEvent(
                EmailTemplateKeys.AdministratorGranted,
                $"administrator-granted:{target.Id:N}:{now.UtcTicks}",
                target.Email,
                target.Id,
                variables),
            cancellationToken);

        return Ok(new TransferAdministratorResponseDto(
            target.Id,
            target.Email,
            currentAdmin.Id,
            currentAdmin.Email,
            now));
    }

    [Authorize(Policy = "AdminOnly")]
    [HttpPatch("{id:guid}/status")]
    public async Task<ActionResult<UserDto>> UpdateUserStatus(
        Guid id,
        [FromBody] UpdateUserStatusDto request,
        CancellationToken cancellationToken)
    {
        var callerIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (user is null || user.IsDeleted)
            return NotFound(new { error = "User not found." });

        var primary = await GetPrimaryAdministratorAsync(cancellationToken);
        var caller = Guid.TryParse(callerIdStr, out var callerId)
            ? await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == callerId, cancellationToken)
            : null;
        var callerIsPrimary = caller is not null && IsPrimaryAdministrator(caller, primary);
        var targetIsPrimary = IsPrimaryAdministrator(user, primary);

        if (request.IsDisabled && targetIsPrimary && !callerIsPrimary)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only the primary Administrator can manage the protected primary Administrator." });
        if (request.IsDisabled && targetIsPrimary)
            return Conflict(new { error = "The protected primary Administrator account cannot be suspended." });
        if (request.IsDisabled && AppRoles.IsAdministrator(user.Role) && !callerIsPrimary)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only the primary Administrator can suspend another Administrator." });

        if (request.IsDisabled && AppRoles.IsAdministrator(user.Role))
        {
            var activeAdmins = await _db.Users.CountAsync(
                u => u.Role == AppRoles.Administrator && !u.IsDisabled && !u.IsDeleted && u.Id != user.Id,
                cancellationToken);
            if (activeAdmins == 0)
                return Conflict(new { error = "At least one active Administrator account must remain." });
        }
        if (request.IsDisabled && Guid.TryParse(callerIdStr, out var selfId) && selfId == id)
        {
            var otherAdmins = await _db.Users.CountAsync(
                u => u.Role == AppRoles.Administrator && !u.IsDisabled && !u.IsDeleted && u.Id != id,
                cancellationToken);
            if (otherAdmins == 0)
                return Conflict(new { error = "You cannot suspend the last active Administrator account." });
        }

        var now = DateTimeOffset.UtcNow;
        var actorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        user.IsDisabled = request.IsDisabled;
        var reason = request.IsDisabled ? "Account suspended by Administrator" : "Account restored by Administrator";

        var revokedSessions = new List<SessionEntity>();
        var restoredHosts = new List<DeviceEntity>();
        if (request.IsDisabled)
        {
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            UserAuthCache.Invalidate();
            var tokens = await _db.RefreshTokens
                .Where(t => t.UserId == user.Id && t.RevokedAt == null)
                .ToListAsync(cancellationToken);
            foreach (var t in tokens)
                t.RevokedAt = now;

            // Immediately terminate any active sessions initiated by the suspended user.
            revokedSessions = await _db.Sessions
                .Include(s => s.HostDevice)
                .Where(s => s.ControllerUserId == user.Id
                    && s.State != SessionState.Completed
                    && s.State != SessionState.Rejected
                    && s.State != SessionState.TimedOut
                    && s.State != SessionState.Cancelled
                    && s.State != SessionState.Failed
                    && s.State != SessionState.Revoked)
                .ToListAsync(cancellationToken);

            foreach (var s in revokedSessions)
            {
                var prev = s.State;
                s.State = SessionState.Revoked;
                s.EndedAt = now;
                s.EndReason = reason;
                _db.SessionEvents.Add(new SessionEventEntity
                {
                    Id = Guid.NewGuid(),
                    SessionId = s.Id,
                    PreviousState = prev,
                    NewState = SessionState.Revoked,
                    ActorIdentity = actorEmail,
                    Note = reason,
                    OccurredAt = now
                });
                if (s.HostDevice is not null && s.HostDevice.Status == DeviceStatus.InSession)
                {
                    s.HostDevice.Status = DeviceStatus.Online;
                    restoredHosts.Add(s.HostDevice);
                }
            }
        }

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = request.IsDisabled ? "UserSuspended" : "UserReactivated",
            ActorUserId = Guid.TryParse(callerIdStr, out var auditCallerId) && auditCallerId != Guid.Empty ? auditCallerId : null,
            ActorEmail = actorEmail,
            Summary = request.IsDisabled
                ? $"Suspended User account {user.Email} and terminated {revokedSessions.Count} active session(s)."
                : $"Reactivated User account {user.Email}.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        Hubs.SignallingHub.InvalidateSessionVerifications(actorUserId: user.Id);

        foreach (var host in restoredHosts.DistinctBy(h => h.Id))
            await _notifier.NotifyDeviceUpdatedAsync(EntityMappers.ToDto(host), cancellationToken);
        foreach (var s in revokedSessions)
        {
            await _creditService.ReleaseLeonReservationAsync(
                s.Id,
                s.EndReason ?? "User suspended before connection",
                cancellationToken);
            await _notifier.NotifySessionRevokedAsync(s.Id, s.EndReason ?? "User suspended", cancellationToken);
            await _notifier.NotifySessionUpdatedAsync(EntityMappers.ToDto(s), cancellationToken);
        }
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        if (request.IsDisabled)
        {
            var baseUrl = await _emailTemplates.ResolveBaseUrlAsync(Request, cancellationToken);
            var variables = EmailTemplateCatalog.BuildUserVariables(
                user.DisplayName, user.Username, user.Email, user.Id, baseUrl, _emailTemplates.SupportEmail, now, user.AccountCode);
            variables["reason"] = "Account suspended by an Administrator.";
            await _emailNotifications.SendAsync(
                new EmailNotificationEvent(
                    EmailTemplateKeys.AccountSuspended,
                    $"account-suspended:{user.Id:N}:{audit.Id:N}",
                    user.Email,
                    user.Id,
                    variables),
                cancellationToken);
        }

        return Ok(ToUserDto(user, primary));
    }

    [Authorize(Policy = "AdminOnly")]
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> DeleteUserAccount(
        Guid id,
        [FromBody] DeleteUserAccountRequestDto? request,
        CancellationToken cancellationToken)
    {
        var callerIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (Guid.TryParse(callerIdStr, out var callerId) && callerId == id)
            return Conflict(new { error = "You cannot delete the account currently signed in." });

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (user is null || user.IsDeleted)
            return NotFound(new { error = "User not found." });

        var primary = await GetPrimaryAdministratorAsync(cancellationToken);
        var caller = Guid.TryParse(callerIdStr, out var callerUserId)
            ? await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == callerUserId, cancellationToken)
            : null;
        var callerIsPrimary = caller is not null && IsPrimaryAdministrator(caller, primary);

        if (IsPrimaryAdministrator(user, primary) && !callerIsPrimary)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only the primary Administrator can manage the protected primary Administrator." });
        if (IsPrimaryAdministrator(user, primary))
            return Conflict(new { error = "The protected primary Administrator account cannot be deleted." });
        if (AppRoles.IsAdministrator(user.Role) && !callerIsPrimary)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only the primary Administrator can delete another Administrator." });

        if (AppRoles.IsAdministrator(user.Role))
        {
            var otherAdmins = await _db.Users.CountAsync(
                u => u.Role == AppRoles.Administrator && !u.IsDisabled && !u.IsDeleted && u.Id != id,
                cancellationToken);
            if (otherAdmins == 0)
                return Conflict(new { error = "At least one active Administrator account must remain." });
        }

        if (!user.IsDisabled)
            return Conflict(new { error = "Suspend the account before permanently deleting it.", errorCode = "suspension_required" });

        var now = DateTimeOffset.UtcNow;
        var actorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var originalEmail = user.Email;
        var originalUsername = user.Username;
        var originalDisplayName = user.DisplayName;
        var originalId = user.Id;
        var reason = string.IsNullOrWhiteSpace(request?.Reason)
            ? "Account permanently deleted by Administrator"
            : request.Reason.Trim();

        user.IsDeleted = true;
        user.IsDisabled = true;
        user.DeletedAt = now;
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        UserAuthCache.Invalidate();
        // Keep the original email and username on the hidden tombstone so the unique indexes
        // permanently reserve both credentials for this deleted account.
        user.PasswordHash = _passwordHasher.HashPassword(Guid.NewGuid().ToString("N"));
        user.EmailVerified = false;
        user.EmailVerifiedAt = null;
        user.MaxHostQuota = 0;

        var tokens = await _db.RefreshTokens
            .Where(t => t.UserId == user.Id && t.RevokedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var token in tokens)
            token.RevokedAt = now;

        var sessions = await _db.Sessions
            .Include(s => s.HostDevice)
            .Where(s => s.ControllerUserId == user.Id
                && s.State != SessionState.Completed
                && s.State != SessionState.Rejected
                && s.State != SessionState.TimedOut
                && s.State != SessionState.Cancelled
                && s.State != SessionState.Failed
                && s.State != SessionState.Revoked)
            .ToListAsync(cancellationToken);
        foreach (var session in sessions)
        {
            var previous = session.State;
            session.State = SessionState.Revoked;
            session.EndedAt = now;
            session.EndReason = reason;
            _db.SessionEvents.Add(new SessionEventEntity
            {
                Id = Guid.NewGuid(),
                SessionId = session.Id,
                PreviousState = previous,
                NewState = SessionState.Revoked,
                ActorIdentity = actorEmail,
                Note = reason,
                OccurredAt = now
            });
            if (session.HostDevice is { Status: DeviceStatus.InSession })
                session.HostDevice.Status = DeviceStatus.Online;
        }

        // Keep device records for audit/history while removing the deleted owner's access.
        var ownedHosts = await _db.Devices
            .Where(d => d.OwnerUserId == user.Id && !d.IsRevoked)
            .ToListAsync(cancellationToken);
        foreach (var host in ownedHosts)
        {
            host.IsRevoked = true;
            host.IsApproved = false;
            host.Status = DeviceStatus.Revoked;
            host.UnattendedAccessEnabled = false;
        }

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "UserDeleted",
            ActorEmail = actorEmail,
            Summary = $"Soft-deleted User account {originalEmail} (Username={originalUsername}); anonymized login identifiers, preserved financial/audit records. Reason: {reason}.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        Hubs.SignallingHub.InvalidateSessionVerifications(actorUserId: user.Id);
        foreach (var session in sessions)
        {
            await _creditService.ReleaseLeonReservationAsync(
                session.Id,
                "Account deleted before connection",
                cancellationToken);
            await _notifier.NotifySessionRevokedAsync(session.Id, reason, cancellationToken);
            await _notifier.NotifySessionUpdatedAsync(EntityMappers.ToDto(session), cancellationToken);
        }
        foreach (var host in ownedHosts)
            await _notifier.NotifyDeviceUpdatedAsync(EntityMappers.ToDto(host), cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        return Ok(new DeleteUserAccountResponseDto(true, originalId, originalEmail));
    }

    [Authorize(Policy = "AdminOnly")]
    [HttpPost("{id:guid}/unlock")]
    public async Task<ActionResult<UserDto>> UnlockUser(Guid id, CancellationToken cancellationToken)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == id && !u.IsDeleted, cancellationToken);
        if (user is null)
            return NotFound(new { error = "User not found." });

        user.FailedLoginCount = 0;
        user.LockoutEnd = null;
        var actorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "AccountUnlocked",
            ActorEmail = actorEmail,
            Summary = $"Cleared failed-login lockout for {user.Email}.",
            OccurredAt = DateTimeOffset.UtcNow
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        var primary = await GetPrimaryAdministratorAsync(cancellationToken);
        return Ok(ToUserDto(user, primary));
    }

    [Authorize(Policy = "AdminOnly")]
    [HttpGet("{id:guid}/details")]
    public async Task<ActionResult<ControllerAccountDetailDto>> GetControllerAccountDetails(
        Guid id,
        CancellationToken cancellationToken)
    {
        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(
            u => u.Id == id && !u.IsDeleted && (u.ActivatedAt != null || u.Role == AppRoles.Administrator),
            cancellationToken);
        if (user is null)
            return NotFound(new { error = "Account not found." });

        string? keyPreview = null;
        if (user.ActivatedViaKeyId is Guid keyId)
        {
            keyPreview = await _db.ControllerActivationKeys
                .AsNoTracking()
                .Where(k => k.Id == keyId)
                .Select(k => k.KeyPreview)
                .FirstOrDefaultAsync(cancellationToken);
        }

        var permittedIds = await _db.DevicePermissions
            .AsNoTracking()
            .Where(p => p.UserId == user.Id && p.Permissions != LeoAccess.Contracts.Permissions.DevicePermission.None)
            .Select(p => p.DeviceId)
            .ToListAsync(cancellationToken);

        var hostEntities = await _db.Devices
            .AsNoTracking()
            .Include(d => d.Keys)
            .Where(d => d.OwnerUserId == user.Id || permittedIds.Contains(d.Id))
            .OrderByDescending(d => d.RegisteredAt)
            .ToListAsync(cancellationToken);

        var hosts = hostEntities
            .Select(d => EntityMappers.ToDto(
                d,
                includeNetworkAddresses: true,
                presence: _tracker.GetDevicePresence(d.Id),
                hasActiveConnection: _tracker.HasActiveDeviceConnection(d.Id)))
            .ToList();

        var wallet = await _creditService.GetWalletAsync(user.Id, cancellationToken);

        var controllerLastSeen = await _db.ControllerDevices
            .AsNoTracking()
            .Where(c => c.UserId == user.Id)
            .Select(c => (DateTimeOffset?)c.LastSeenAt)
            .MaxAsync(cancellationToken);
        var hostLastSeen = hostEntities
            .Select(d => d.LastSeenAt ?? d.LastOnlineAt)
            .Where(d => d is not null)
            .Max();
        var derivedLastSeen = new[] { controllerLastSeen, hostLastSeen }.Where(d => d is not null).Max();
        var lastOnline = user.LastSeenAt ?? derivedLastSeen;
        var isOnline = _tracker.HasActiveUserConnection(user.Id)
            || await _db.Sessions.AsNoTracking().AnyAsync(
                s => s.ControllerUserId == user.Id
                     && s.State != SessionState.Completed
                     && s.State != SessionState.Rejected
                     && s.State != SessionState.TimedOut
                     && s.State != SessionState.Cancelled
                     && s.State != SessionState.Failed
                     && s.State != SessionState.Revoked,
                cancellationToken);

        var primary = await GetPrimaryAdministratorAsync(cancellationToken);
        return Ok(new ControllerAccountDetailDto(
            ToUserDto(user, primary) with { IsOnline = isOnline },
            user.ActivatedAt ?? user.CreatedAt,
            keyPreview,
            user.HostCreditBalance,
            hosts,
            wallet.Transactions,
            lastOnline,
            isOnline));
    }

    [Authorize(Policy = "AdminOnly")]
    [HttpPost("{id:guid}/credits")]
    public async Task<ActionResult<IssueHostCreditsResponseDto>> IssueHostCredits(
        Guid id,
        [FromBody] IssueHostCreditsRequestDto request,
        CancellationToken cancellationToken)
    {
        if (request is null)
            return BadRequest(new { error = "Credit issuance payload is required." });

        Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value, out var adminId);
        var adminEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";

        var (statusCode, error, result) = await _creditService.IssueCreditsByAdminAsync(
            id,
            request.Credits,
            request.Reason,
            adminId,
            adminEmail,
            request.IdempotencyKey,
            cancellationToken);

        if (result is null)
            return StatusCode(statusCode, new { error });

        return Ok(result);
    }
}
