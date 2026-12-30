using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using LeoAccess.Backend.Configuration;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Common;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;

namespace LeoAccess.Backend.Controllers;

[ApiController]
[Route("api")]
[Authorize(Policy = "UserAuthenticated")]
public sealed class AuditController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IEffectiveRelayService _relayService;
    private readonly ISessionAuthorisationService _sessionAuth;
    private readonly SignallingConnectionTracker _tracker;
    private readonly IHostEnvironment _environment;
    private readonly IConfiguration _configuration;

    public AuditController(
        ApplicationDbContext db,
        IEffectiveRelayService relayService,
        ISessionAuthorisationService sessionAuth,
        SignallingConnectionTracker tracker,
        IHostEnvironment environment,
        IConfiguration configuration)
    {
        _db = db;
        _relayService = relayService;
        _sessionAuth = sessionAuth;
        _tracker = tracker;
        _environment = environment;
        _configuration = configuration;
    }

    [HttpGet("audit")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<IReadOnlyList<AuditEventDto>>> GetAuditEvents(
        [FromQuery] string? search = null,
        [FromQuery] string? eventType = null,
        [FromQuery] int limit = 250,
        CancellationToken cancellationToken = default)
    {
        var boundedLimit = Math.Clamp(limit, 1, 500);
        var events = await _db.AuditEvents
            .AsNoTracking()
            .OrderByDescending(e => e.OccurredAt)
            .Take(500)
            .ToListAsync(cancellationToken);

        var filtered = events.Select(EntityMappers.ToDto);
        if (!string.IsNullOrWhiteSpace(eventType))
        {
            var cleanType = eventType.Trim();
            filtered = filtered.Where(e => string.Equals(e.EventType, cleanType, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            filtered = filtered.Where(e =>
                e.EventType.Contains(term, StringComparison.OrdinalIgnoreCase)
                || e.ActorEmail.Contains(term, StringComparison.OrdinalIgnoreCase)
                || e.Summary.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        return Ok(filtered.Take(boundedLimit).ToList());
    }

    [HttpGet("overview")]
    public async Task<ActionResult<OverviewDto>> GetOverview(
        [FromQuery] bool includeAllHosts = false,
        CancellationToken cancellationToken = default)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerId);
        var isAdmin = User.IsInRole(AppRoles.Administrator);

        var rawUsers = isAdmin
            ? await _db.Users.AsNoTracking()
                .Where(u => !u.IsDeleted && (u.ActivatedAt != null || u.Role == AppRoles.Administrator))
                .OrderBy(u => u.CreatedAt)
                .ToListAsync(cancellationToken)
            : await _db.Users.AsNoTracking()
                .Where(u => u.Id == callerId && !u.IsDeleted)
                .ToListAsync(cancellationToken);

        var primaryBootstrap = await _db.SystemBootstraps.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Key == "PRIMARY_ADMIN", cancellationToken);
        var configuredPrimaryEmail = (_configuration["Security:PrimaryAdministratorEmail"]
            ?? "Leoaccess.online@gmail.com").Trim();
        var primaryUserId = primaryBootstrap?.ClaimedByUserId;
        var users = rawUsers.Select(u => new UserDto(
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
            string.IsNullOrWhiteSpace(u.Username) ? (u.Email.Contains('@') ? u.Email[..u.Email.IndexOf('@')] : u.Email) : u.Username,
            u.ActivatedAt ?? u.CreatedAt,
            u.HostCreditBalance,
            EmailTwoFactorEnabled: u.EmailTwoFactorEnabled,
            IsDeleted: u.IsDeleted,
            DeletedAt: u.DeletedAt,
            IsPrimaryAdministrator: (primaryUserId is Guid pid && u.Id == pid)
                || string.Equals(u.Email, configuredPrimaryEmail, StringComparison.OrdinalIgnoreCase),
            LastKnownIp: u.LastKnownIp,
            PermissionCeiling: LeoAccess.Contracts.Permissions.DevicePermissionGroups.Normalize((LeoAccess.Contracts.Permissions.DevicePermission)u.PermissionCeiling),
            PermissionSelection: LeoAccess.Contracts.Permissions.DevicePermissionGroups.Normalize((LeoAccess.Contracts.Permissions.DevicePermission)u.PermissionSelection),
            AccountCode: u.AccountCode,
            LastSeenAt: u.LastSeenAt,
            IsOnline: _tracker.HasActiveUserConnection(u.Id))).ToList();

        var permissionsQuery = _db.DevicePermissions.AsNoTracking();
        if (!isAdmin)
            permissionsQuery = permissionsQuery.Where(p => p.UserId == callerId);

        var permissions = await permissionsQuery
            .Select(p => new PermissionDto(p.Id, p.UserId, p.DeviceId, p.Permissions, p.AllowUnattendedAccess, p.GrantedAt))
            .ToListAsync(cancellationToken);

        var permittedDeviceIds = permissions.Where(p => p.Permissions != DevicePermission.None).Select(p => p.DeviceId).ToHashSet();

        // Prompt 2 & Prompt 5 Host Separation:
        // Admin's primary Computers dashboard shows ONLY Administrator-owned Hosts (OwnerUserId == null || OwnerUserId == callerId).
        // User-owned Hosts are managed inside People & Accounts -> Select Controller -> Hosts.
        var devicesQuery = _db.Devices.Include(d => d.Keys).AsNoTracking();
        if (!isAdmin)
            devicesQuery = devicesQuery.Where(d => d.OwnerUserId == callerId && d.IsApproved && !d.IsRevoked);
        else if (!includeAllHosts)
            devicesQuery = devicesQuery.Where(d => d.OwnerUserId == null || d.OwnerUserId == callerId);

        var devices = await devicesQuery
            .OrderByDescending(d => d.RegisteredAt)
            .ToListAsync(cancellationToken);

        var ownedDeviceIds = devices.Select(d => d.Id).ToHashSet();
        var sessionsQuery = _db.Sessions.AsNoTracking();
        if (!isAdmin)
            sessionsQuery = sessionsQuery.Where(s => s.ControllerUserId == callerId);
        else if (!includeAllHosts)
            sessionsQuery = sessionsQuery.Where(s => s.ControllerUserId == callerId || ownedDeviceIds.Contains(s.HostDeviceId));

        var sessions = await sessionsQuery
            .OrderByDescending(s => s.CreatedAt)
            .Take(100)
            .ToListAsync(cancellationToken);

        var auditQuery = _db.AuditEvents.AsNoTracking();
        if (!isAdmin)
        {
            auditQuery = auditQuery.Where(e =>
                e.ActorUserId == callerId
                || (e.TargetDeviceId != null && (ownedDeviceIds.Contains(e.TargetDeviceId.Value) || permittedDeviceIds.Contains(e.TargetDeviceId.Value))));
        }

        var audit = await auditQuery
            .OrderByDescending(e => e.OccurredAt)
            .Take(250)
            .ToListAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;
        var activeTokensQuery = _db.EnrolmentTokens
            .AsNoTracking()
            .Where(t => t.UsedAt == null && t.RevokedAt == null && t.ExpiresAt > now);
        if (isAdmin && !includeAllHosts)
        {
            activeTokensQuery = activeTokensQuery.Where(t =>
                t.IssuedByUserId == callerId || t.OwnerUserId == null || t.OwnerUserId == callerId);
        }
        else if (!isAdmin)
        {
            activeTokensQuery = activeTokensQuery.Where(t =>
                t.IssuedByUserId == callerId || t.OwnerUserId == callerId);
        }

        var activeTokens = await activeTokensQuery
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => new EnrolmentTokenDto(
                t.Id, t.TokenPreview, t.IssuedByEmail, t.ExpiresAt, false, false,
                t.TargetDeviceName, t.OwnerUserId, t.AutoApproveOnEnrol, t.EnableUnattendedOnEnrol, t.TargetDeviceId))
            .ToListAsync(cancellationToken);

        List<EnrolmentPackageDto> packages = new();
        if (isAdmin)
        {
            var rawPackages = await _db.EnrolmentPackages
                .OrderByDescending(p => p.CreatedAt)
                .Take(100)
                .ToListAsync(cancellationToken);
            var tokenIds = rawPackages.Select(p => p.TokenId).ToList();
            var tokensById = (await _db.EnrolmentTokens.AsNoTracking()
                    .Where(t => tokenIds.Contains(t.Id))
                    .Select(t => new
                    {
                        t.Id,
                        t.TokenPreview,
                        t.UsedAt,
                        t.RevokedAt,
                        t.UsedByDeviceId
                    })
                    .ToListAsync(cancellationToken))
                .ToDictionary(t => t.Id);
            packages = rawPackages.Select(p =>
            {
                tokensById.TryGetValue(p.TokenId, out var tok);
                return new EnrolmentPackageDto(
                    p.Id, p.TokenId, p.TargetDeviceName, p.OwnerUserId, p.OwnerEmail,
                    p.AutoApprove, p.EnableUnattendedAccess, p.CreatedAt, p.ExpiresAt,
                    tok?.UsedAt != null, p.RevokedAt != null || tok?.RevokedAt != null,
                    tok?.UsedByDeviceId, tok?.TokenPreview);
            }).ToList();
        }

        var effectiveRelay = await _relayService.GetEffectiveOptionsAsync(cancellationToken);
        var hasAdmin = await _db.Users.AnyAsync(u => u.Role == AppRoles.Administrator && !u.IsDisabled, cancellationToken);
        var allowOptionalTurn = _environment.IsDevelopment()
            && _configuration.GetValue("Development:AllowUnconfiguredTurnForNonMediaStages", true);

        // Internal TURN host/realm details are reserved for the Administrator; Controllers only see readiness and policy.
        var relayDto = new RelaySettingsDto(
            _environment.EnvironmentName,
            effectiveRelay.PublicBaseUrl,
            isAdmin ? effectiveRelay.Host : string.Empty,
            isAdmin ? effectiveRelay.Port : 0,
            isAdmin ? effectiveRelay.Transport : string.Empty,
            isAdmin ? effectiveRelay.Realm : string.Empty,
            RelayOnly: effectiveRelay.RelayOnly,
            StunUrls: isAdmin ? effectiveRelay.BuildStunUris() : Array.Empty<string>());

        var validationDto = StartupConfigurationValidator.ToDto(
            _environment.EnvironmentName,
            hasAdmin,
            effectiveRelay,
            allowOptionalTurn);

        var usersById = users.ToDictionary(u => u.Id);
        var devicesById = devices.ToDictionary(d => d.Id);
        var grantLookup = permissions.ToDictionary(p => (p.UserId, p.DeviceId));
        var callerRole = isAdmin ? AppRoles.Administrator : AppRoles.User;
        var callerUser = users.FirstOrDefault(u => u.Id == callerId);
        var sessionDtos = sessions.Select(s =>
        {
            usersById.TryGetValue(s.ControllerUserId, out var u);
            devicesById.TryGetValue(s.HostDeviceId, out var d);
            grantLookup.TryGetValue((s.ControllerUserId, s.HostDeviceId), out var g);
            var perms = u is null
                ? DevicePermission.None
                : _sessionAuth.ResolveEffectivePermissions(
                    u.Role,
                    g?.Permissions ?? DevicePermission.None,
                    d?.OwnerUserId == u.Id,
                    hasExplicitGrantRecord: g is not null,
                    hostConsentedCeiling: d?.ConsentedPermissions);
            if (u is not null)
                perms = LeoAccess.Contracts.Permissions.DevicePermissionGroups.Normalize(
                    perms & LeoAccess.Contracts.Permissions.UserPermissionPolicy.Effective(
                        u.PermissionCeiling,
                        u.PermissionSelection));
            return EntityMappers.ToDto(s, perms);
        }).ToList();

        var ctrlQuery = _db.ControllerDevices.AsNoTracking();
        if (!isAdmin)
            ctrlQuery = ctrlQuery.Where(c => c.UserId == callerId);
        var controllerDevices = await ctrlQuery
            .OrderByDescending(c => c.RegisteredAt)
            .ToListAsync(cancellationToken);

        var enrolmentTokenIds = devices
            .Where(d => d.EnrolledViaTokenId.HasValue)
            .Select(d => d.EnrolledViaTokenId!.Value)
            .Distinct()
            .ToList();
        var enrolmentTokensById = enrolmentTokenIds.Count == 0
            ? new Dictionary<Guid, EnrolmentTokenEntity>()
            : await _db.EnrolmentTokens.AsNoTracking()
                .Where(t => enrolmentTokenIds.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, cancellationToken);

        return Ok(new OverviewDto(
            users,
            devices.Select(d =>
            {
                var token = d.EnrolledViaTokenId is Guid tokenId
                    && enrolmentTokensById.TryGetValue(tokenId, out var found)
                    ? found
                    : null;
                var ownerGrant = isAdmin
                    && d.OwnerUserId.HasValue
                    && grantLookup.TryGetValue((d.OwnerUserId.Value, d.Id), out var foundOwnerGrant)
                        ? foundOwnerGrant
                        : null;
                var callerGrant = grantLookup.TryGetValue((callerId, d.Id), out var foundCallerGrant)
                    ? foundCallerGrant
                    : null;
                var grant = ownerGrant ?? callerGrant;
                var effective = isAdmin
                    ? (grant is null
                        ? d.ConsentedPermissions
                        : DevicePermissionGroups.Normalize(grant.Permissions & d.ConsentedPermissions))
                    : _sessionAuth.ResolveEffectivePermissions(
                        callerRole,
                        grant?.Permissions ?? DevicePermission.None,
                        d.OwnerUserId == callerId,
                        hasExplicitGrantRecord: grant is not null,
                        hostConsentedCeiling: d.ConsentedPermissions);
                if (!isAdmin && callerUser is not null)
                {
                    effective = LeoAccess.Contracts.Permissions.DevicePermissionGroups.Normalize(
                        effective & LeoAccess.Contracts.Permissions.UserPermissionPolicy.Effective(
                            callerUser.PermissionCeiling,
                            callerUser.PermissionSelection));
                }
                return EntityMappers.ToDto(
                    d,
                    includeNetworkAddresses: isAdmin,
                    presence: _tracker.GetDevicePresence(d.Id),
                    includePublicIpOnly: !isAdmin,
                    hasActiveConnection: _tracker.HasActiveDeviceConnection(d.Id),
                    effectivePermissions: effective,
                    enrolmentLinkName: token?.LinkName
                        ?? (token?.DocumentFileName is { Length: > 0 } documentName
                            ? System.IO.Path.GetFileNameWithoutExtension(documentName)
                            : null),
                    enrolmentTokenPreview: token?.TokenPreview);
            }).ToList(),
            permissions,
            sessionDtos,
            audit.Select(a =>
            {
                var dto = EntityMappers.ToDto(a);
                if (!isAdmin)
                {
                    var sanitizedSummary = AuditSecretRedactor.RedactIpAddresses(dto.Summary);
                    if (!string.IsNullOrWhiteSpace(effectiveRelay.Host))
                    {
                        sanitizedSummary = sanitizedSummary.Replace(effectiveRelay.Host, "[redacted-relay]", StringComparison.OrdinalIgnoreCase);
                    }
                    dto = dto with
                    {
                        Summary = sanitizedSummary
                    };
                }
                return dto;
            }).ToList(),
            relayDto,
            validationDto,
            activeTokens,
            packages,
            controllerDevices.Select(EntityMappers.ToDto).ToList()));
    }
}
