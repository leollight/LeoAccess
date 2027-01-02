using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using LeoAccess.Backend.Filters;
using LeoAccess.Backend.Hubs;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Network;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;

namespace LeoAccess.Backend.Controllers;

[ApiController]
[Route("api/devices")]
public sealed class DevicesController : ControllerBase
{
    private const int MaxFailedDeviceAuthAttempts = 10;
    private static readonly TimeSpan DeviceAuthLockoutDuration = TimeSpan.FromMinutes(5);
    private sealed record EnrolmentTokenSummary(
        Guid Id,
        string TokenPreview,
        string? LinkName,
        string? DocumentFileName,
        DateTimeOffset? UsedAt = null,
        DateTimeOffset? RevokedAt = null,
        Guid? UsedByDeviceId = null);
    private static readonly SemaphoreSlim InMemoryEnrolLock = new(1, 1);

    private readonly ApplicationDbContext _db;
    private readonly IDeviceIdentityService _identityService;
    private readonly IDeviceChallengeStore _challengeStore;
    private readonly ITokenService _tokenService;
    private readonly ControlPlaneNotifier _notifier;
    private readonly SignallingConnectionTracker _tracker;
    private readonly IHostEnvironment _environment;
    private readonly NetworkObservationService _networkService;
    private readonly AtRestProtector _atRest;
    private readonly ISessionAuthorisationService _sessionAuth;
    private readonly HostCreditService _creditService;
    private readonly IHubContext<SignallingHub> _hub;

    public DevicesController(
        ApplicationDbContext db,
        IDeviceIdentityService identityService,
        IDeviceChallengeStore challengeStore,
        ITokenService tokenService,
        ControlPlaneNotifier notifier,
        SignallingConnectionTracker tracker,
        IHostEnvironment environment,
        NetworkObservationService networkService,
        AtRestProtector atRest,
        ISessionAuthorisationService sessionAuth,
        HostCreditService creditService,
        IHubContext<SignallingHub> hub)
    {
        _db = db;
        _identityService = identityService;
        _challengeStore = challengeStore;
        _tokenService = tokenService;
        _notifier = notifier;
        _tracker = tracker;
        _environment = environment;
        _networkService = networkService;
        _atRest = atRest;
        _sessionAuth = sessionAuth;
        _creditService = creditService;
        _hub = hub;
    }

    [HttpGet]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<IReadOnlyList<DeviceDto>>> GetDevices(
        [FromQuery] string? scope = null,
        [FromQuery] Guid? ownerUserId = null,
        [FromQuery] bool includePending = false,
        [FromQuery] int limit = 500,
        [FromQuery] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 1000);
        offset = Math.Max(0, offset);
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerId);
        var isAdmin = User.IsInRole(AppRoles.Administrator);

        var query = _db.Devices
            .Include(d => d.Keys)
            .AsNoTracking();

        if (!isAdmin)
        {
            // Ordinary accounts see the Hosts they invited. The awaiting-approval queue
            // needs unapproved (pending) Hosts too, while normal Connect lists only use approved ones.
            query = query.Where(d =>
                d.OwnerUserId == callerId && !d.IsRevoked && (d.IsApproved || includePending));
        }
        else if (ownerUserId.HasValue && ownerUserId.Value != Guid.Empty)
        {
            var targetId = ownerUserId.Value;
            var targetPermittedIds = await _db.DevicePermissions
                .Where(p => p.UserId == targetId && p.Permissions != DevicePermission.None)
                .Select(p => p.DeviceId)
                .ToListAsync(cancellationToken);

            query = query.Where(d => d.OwnerUserId == targetId || targetPermittedIds.Contains(d.Id));
        }
        else if (string.Equals(scope, "mine", StringComparison.OrdinalIgnoreCase))
        {
            // Prompt 2 & Prompt 5 Host Separation: Administrator's main Computers dashboard excludes User-owned Hosts.
            query = query.Where(d => d.OwnerUserId == null || d.OwnerUserId == callerId);
        }

        var devices = await query
            .OrderByDescending(d => d.RegisteredAt)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(cancellationToken);

        var caller = callerId == Guid.Empty
            ? null
            : await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == callerId, cancellationToken);
        var grants = caller is null
            ? new List<DevicePermissionEntity>()
            : await _db.DevicePermissions.AsNoTracking()
                .Where(p => p.UserId == caller.Id && devices.Select(d => d.Id).Contains(p.DeviceId))
                .ToListAsync(cancellationToken);
        var grantsByDevice = grants.ToDictionary(g => g.DeviceId);

        // The administrator's Host Devices column shows the permissions actually assigned
        // to the Host's owning account, not the administrator's own separate grant.
        var ownerGrantsByDevice = new Dictionary<(Guid DeviceId, Guid UserId), DevicePermissionEntity>();
        if (isAdmin)
        {
            var deviceIds = devices.Select(d => d.Id).ToList();
            var ownerIds = devices
                .Where(d => d.OwnerUserId.HasValue)
                .Select(d => d.OwnerUserId!.Value)
                .Distinct()
                .ToList();
            if (ownerIds.Count > 0)
            {
                ownerGrantsByDevice = (await _db.DevicePermissions.AsNoTracking()
                        .Where(p => ownerIds.Contains(p.UserId) && deviceIds.Contains(p.DeviceId))
                        .ToListAsync(cancellationToken))
                    .GroupBy(p => (p.DeviceId, p.UserId))
                    .ToDictionary(g => g.Key, g => g.First());
            }
        }

        var enrolmentTokenIds = devices
            .Where(d => d.EnrolledViaTokenId.HasValue)
            .Select(d => d.EnrolledViaTokenId!.Value)
            .Distinct()
            .ToList();
        var enrolmentTokensById = enrolmentTokenIds.Count == 0
            ? new Dictionary<Guid, EnrolmentTokenSummary>()
            : (await _db.EnrolmentTokens.AsNoTracking()
                .Where(t => enrolmentTokenIds.Contains(t.Id))
                .Select(t => new EnrolmentTokenSummary(
                    t.Id,
                    t.TokenPreview,
                    t.LinkName,
                    t.DocumentFileName))
                .ToListAsync(cancellationToken))
                .ToDictionary(t => t.Id);

        return Ok(devices.Select(d =>
        {
            var callerGrant = grantsByDevice.TryGetValue(d.Id, out var found) ? found : null;
            var ownerGrant = isAdmin
                && d.OwnerUserId.HasValue
                && ownerGrantsByDevice.TryGetValue((d.Id, d.OwnerUserId!.Value), out var foundOwnerGrant)
                    ? foundOwnerGrant
                    : null;
            var grant = ownerGrant ?? callerGrant;
            // Administrator display follows the owning account's per-Host grant when one
            // exists; only fall back to the Host consent ceiling when none is stored.
            var effective = isAdmin
                ? (grant is null
                    ? d.ConsentedPermissions
                    : DevicePermissionGroups.Normalize(grant.Permissions & d.ConsentedPermissions))
                : PermissionResolution.Resolve(
                    _sessionAuth,
                    caller?.Role ?? AppRoles.User,
                    grant?.Permissions ?? DevicePermission.None,
                    d.OwnerUserId == callerId,
                    hasExplicitGrantRecord: grant is not null,
                    hostConsentedCeiling: d.ConsentedPermissions,
                    caller?.PermissionCeiling,
                    caller?.PermissionSelection);
            var enrolmentToken = d.EnrolledViaTokenId is Guid tokenId
                && enrolmentTokensById.TryGetValue(tokenId, out var foundToken)
                ? foundToken
                : null;
            return EntityMappers.ToDto(
                d,
                includeNetworkAddresses: isAdmin,
                presence: _tracker.GetDevicePresence(d.Id),
                includePublicIpOnly: !isAdmin,
                hasActiveConnection: _tracker.HasActiveDeviceConnection(d.Id),
                effectivePermissions: effective,
                enrolmentLinkName: enrolmentToken?.LinkName
                    ?? (enrolmentToken?.DocumentFileName is { Length: > 0 } documentName
                        ? System.IO.Path.GetFileNameWithoutExtension(documentName)
                        : null),
                enrolmentTokenPreview: enrolmentToken?.TokenPreview);
        }).ToList());
    }

    [HttpGet("enrolment-tokens")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<IReadOnlyList<EnrolmentTokenDto>>> ListEnrolmentTokens(CancellationToken cancellationToken)
    {
        var tokens = await _db.EnrolmentTokens
            .OrderByDescending(t => t.CreatedAt)
            .Take(100)
            .Select(t => new EnrolmentTokenDto(
                t.Id,
                t.TokenPreview,
                t.IssuedByEmail,
                t.ExpiresAt,
                t.UsedAt != null,
                t.RevokedAt != null,
                t.TargetDeviceName,
                t.OwnerUserId,
                t.AutoApproveOnEnrol,
                t.EnableUnattendedOnEnrol,
                t.TargetDeviceId,
                t.GrantedPermissions))
            .ToListAsync(cancellationToken);

        return Ok(tokens);
    }

    [HttpPost("enrolment-token")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<EnrolmentTokenDto>> IssueEnrolmentToken(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CreateEnrolmentTokenRequestDto? request,
        CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerUserId);
        var callerEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";

        var ownerUserId = request?.OwnerUserId ?? (callerUserId == Guid.Empty ? (Guid?)null : callerUserId);
        var ownerEmail = callerEmail;
        if (ownerUserId.HasValue && ownerUserId.Value != callerUserId)
        {
            var ownerUser = await _db.Users.FirstOrDefaultAsync(u => u.Id == ownerUserId.Value && !u.IsDisabled, cancellationToken);
            if (ownerUser is null)
                return NotFound(new { error = "Target owner user account not found or is disabled." });
            ownerEmail = ownerUser.Email;
        }

        if (request?.TargetDeviceId is Guid targetDevId)
        {
            var existingDevice = await _db.Devices.AnyAsync(d => d.Id == targetDevId, cancellationToken);
            if (!existingDevice)
                return NotFound(new { error = "Target device for re-enrolment was not found." });
        }

        var ttlMinutes = Math.Clamp(request?.ExpiresInMinutes ?? 15, 1, 1440);
        var rawToken = $"ENR-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4))}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4))}";
        var now = DateTimeOffset.UtcNow;
        var grantedPerms = DevicePermissionGroups.Normalize(
            request?.GrantedPermissions ?? DevicePermissionBundles.FullStealth);
        if (ownerUserId is Guid ownerIdForPolicy)
        {
            var policyOwner = await _db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == ownerIdForPolicy, cancellationToken);
            if (policyOwner is not null)
            {
                grantedPerms = DevicePermissionGroups.Normalize(
                    grantedPerms & UserPermissionPolicy.Effective(
                        (DevicePermission)policyOwner.PermissionCeiling,
                        (DevicePermission)policyOwner.PermissionSelection));
            }
        }
        var entity = new EnrolmentTokenEntity
        {
            Id = Guid.NewGuid(),
            TokenHash = EntityMappers.HashToken(rawToken),
            TokenPreview = $"{rawToken[..8]}…",
            IssuedByUserId = callerUserId,
            IssuedByEmail = callerEmail,
            OwnerUserId = ownerUserId,
            OwnerEmail = ownerEmail,
            TargetDeviceName = string.IsNullOrWhiteSpace(request?.TargetDeviceName) ? null : request.TargetDeviceName.Trim(),
            TargetDeviceId = request?.TargetDeviceId,
            AutoApproveOnEnrol = request?.AutoApprove ?? false,
            EnableUnattendedOnEnrol = request?.EnableUnattended ?? false,
            GrantedPermissions = grantedPerms,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(ttlMinutes)
        };

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "EnrolmentTokenIssued",
            ActorUserId = callerUserId == Guid.Empty ? null : callerUserId,
            ActorEmail = callerEmail,
            TargetDeviceId = request?.TargetDeviceId,
            Summary = $"Issued single-use {ttlMinutes}-minute device enrolment token ({grantedPerms}){(entity.TargetDeviceId.HasValue ? " for re-enrolment" : string.Empty)}.",
            OccurredAt = now
        };

        _db.EnrolmentTokens.Add(entity);
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        return Created(string.Empty, new EnrolmentTokenDto(
            entity.Id,
            rawToken,
            entity.IssuedByEmail,
            entity.ExpiresAt,
            Used: false,
            Revoked: false,
            entity.TargetDeviceName,
            entity.OwnerUserId,
            entity.AutoApproveOnEnrol,
            entity.EnableUnattendedOnEnrol,
            entity.TargetDeviceId,
            entity.GrantedPermissions));
    }

    [HttpPost("enrolment-token/{id:guid}/revoke")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<IActionResult> RevokeEnrolmentToken(Guid id, CancellationToken cancellationToken)
    {
        var tokenEntity = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (tokenEntity is null)
            return NotFound(new { error = "Enrolment token not found." });

        if (tokenEntity.UsedAt is not null)
            return Conflict(new { error = "Enrolment token has already been used." });

        if (tokenEntity.RevokedAt is not null)
            return Ok(new { status = "already_revoked" });

        var now = DateTimeOffset.UtcNow;
        var email = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        tokenEntity.RevokedAt = now;
        tokenEntity.RevokedByEmail = email;
        tokenEntity.LifecycleState = InvitationLifecycleState.Revoked;
        tokenEntity.LifecycleUpdatedAt = now;

        if (tokenEntity.PackageId is Guid pkgId)
        {
            var pkg = await _db.EnrolmentPackages.FirstOrDefaultAsync(p => p.Id == pkgId, cancellationToken);
            if (pkg is not null && pkg.RevokedAt is null)
                pkg.RevokedAt = now;
        }

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "EnrolmentTokenRevoked",
            ActorEmail = email,
            Summary = $"Revoked unused enrolment token {tokenEntity.TokenPreview}.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyInvitationUpdatedAsync(EntityMappers.ToInvitationSummaryDto(tokenEntity, null, now), cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        return Ok(new { status = "revoked", id = tokenEntity.Id });
    }

    [HttpPost("{id:guid}/re-enrol-token")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<EnrolmentTokenDto>> IssueReEnrolToken(Guid id, CancellationToken cancellationToken)
    {
        var device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null)
            return NotFound(new { error = "Device not found." });

        var callerIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(callerIdStr, out var callerUserId);
        var callerEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";

        var rawToken = $"RENR-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4))}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4))}";
        var now = DateTimeOffset.UtcNow;

        var entity = new EnrolmentTokenEntity
        {
            Id = Guid.NewGuid(),
            TokenHash = EntityMappers.HashToken(rawToken),
            TokenPreview = $"{rawToken[..9]}…",
            IssuedByUserId = callerUserId,
            IssuedByEmail = callerEmail,
            OwnerUserId = device.OwnerUserId ?? (callerUserId == Guid.Empty ? null : callerUserId),
            OwnerEmail = device.OwnerEmail ?? callerEmail,
            TargetDeviceName = device.DisplayName,
            TargetDeviceId = device.Id,
            AutoApproveOnEnrol = false,
            EnableUnattendedOnEnrol = false,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(30)
        };

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "ReEnrolmentTokenIssued",
            ActorEmail = callerEmail,
            TargetDeviceId = device.Id,
            Summary = $"Issued single-use 30-minute re-enrolment token for device {device.DisplayName}.",
            OccurredAt = now
        };
        _db.EnrolmentTokens.Add(entity);
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        return Created(string.Empty, new EnrolmentTokenDto(
            entity.Id,
            rawToken,
            entity.IssuedByEmail,
            entity.ExpiresAt,
            Used: false,
            Revoked: false,
            entity.TargetDeviceName,
            entity.OwnerUserId,
            entity.AutoApproveOnEnrol,
            entity.EnableUnattendedOnEnrol,
            entity.TargetDeviceId));
    }

    [HttpGet("enrolment-packages")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<IReadOnlyList<EnrolmentPackageDto>>> ListEnrolmentPackages(CancellationToken cancellationToken)
    {
        var packages = await _db.EnrolmentPackages
            .OrderByDescending(p => p.CreatedAt)
            .Take(100)
            .ToListAsync(cancellationToken);

        var tokenIds = packages.Select(p => p.TokenId).ToList();
        var tokens = (await _db.EnrolmentTokens.AsNoTracking()
                .Where(t => tokenIds.Contains(t.Id))
                .Select(t => new EnrolmentTokenSummary(
                    t.Id,
                    t.TokenPreview,
                    t.LinkName,
                    t.DocumentFileName,
                    t.UsedAt,
                    t.RevokedAt,
                    t.UsedByDeviceId))
                .ToListAsync(cancellationToken))
            .ToDictionary(t => t.Id);

        var result = packages.Select(p =>
        {
            tokens.TryGetValue(p.TokenId, out var tok);
            return new EnrolmentPackageDto(
                p.Id,
                p.TokenId,
                p.TargetDeviceName,
                p.OwnerUserId,
                p.OwnerEmail,
                p.AutoApprove,
                p.EnableUnattendedAccess,
                p.CreatedAt,
                p.ExpiresAt,
                Used: tok?.UsedAt != null,
                Revoked: p.RevokedAt != null || tok?.RevokedAt != null,
                EnrolledDeviceId: tok?.UsedByDeviceId,
                TokenPreview: tok?.TokenPreview);
        }).ToList();

        return Ok(result);
    }

    [HttpPost("enrolment-packages")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<object>> CreateEnrolmentPackage(
        [FromBody] CreateEnrolmentPackageRequestDto request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.TargetDeviceName))
            return BadRequest(new { error = "TargetDeviceName is required." });

        var callerIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(callerIdStr, out var callerUserId);
        var callerEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";

        var ownerId = request.OwnerUserId ?? callerUserId;
        var owner = await _db.Users.FirstOrDefaultAsync(u => u.Id == ownerId && !u.IsDisabled, cancellationToken);
        if (owner is null)
            return NotFound(new { error = "Authorised owner user account was not found or is disabled." });

        var ttlMinutes = Math.Clamp(request.ExpiresInMinutes, 5, 1440);
        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.AddMinutes(ttlMinutes);
        var rawToken = $"PKG-{Convert.ToHexString(RandomNumberGenerator.GetBytes(8))}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(8))}";
        var packageId = Guid.NewGuid();
        var tokenId = Guid.NewGuid();

        var tokenEntity = new EnrolmentTokenEntity
        {
            Id = tokenId,
            TokenHash = EntityMappers.HashToken(rawToken),
            TokenPreview = $"{rawToken[..10]}…",
            IssuedByUserId = callerUserId,
            IssuedByEmail = callerEmail,
            OwnerUserId = owner.Id,
            OwnerEmail = owner.Email,
            TargetDeviceName = request.TargetDeviceName.Trim(),
            PackageId = packageId,
            AutoApproveOnEnrol = request.AutoApprove,
            EnableUnattendedOnEnrol = request.EnableUnattendedAccess,
            CreatedAt = now,
            ExpiresAt = expiresAt
        };

        var packageEntity = new EnrolmentPackageEntity
        {
            Id = packageId,
            TokenId = tokenId,
            TargetDeviceName = request.TargetDeviceName.Trim(),
            OwnerUserId = owner.Id,
            OwnerEmail = owner.Email,
            AutoApprove = request.AutoApprove,
            EnableUnattendedAccess = request.EnableUnattendedAccess,
            CreatedAt = now,
            ExpiresAt = expiresAt
        };

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "EnrolmentPackageCreated",
            ActorUserId = callerUserId == Guid.Empty ? null : callerUserId,
            ActorEmail = callerEmail,
            Summary = $"Prepared unattended enrolment package '{packageEntity.TargetDeviceName}' owned by {owner.Email} (AutoApprove={request.AutoApprove}, Unattended={request.EnableUnattendedAccess}, TTL={ttlMinutes}m).",
            OccurredAt = now
        };

        _db.EnrolmentTokens.Add(tokenEntity);
        _db.EnrolmentPackages.Add(packageEntity);
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        var backendBaseUrl = $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
        var setting = await _db.DeploymentSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, cancellationToken);
        if (setting is not null && !string.IsNullOrWhiteSpace(setting.BackendBaseUrl))
            backendBaseUrl = setting.BackendBaseUrl.TrimEnd('/');

        var pkgDto = new EnrolmentPackageDto(
            packageEntity.Id,
            tokenEntity.Id,
            packageEntity.TargetDeviceName,
            packageEntity.OwnerUserId,
            packageEntity.OwnerEmail,
            packageEntity.AutoApprove,
            packageEntity.EnableUnattendedAccess,
            packageEntity.CreatedAt,
            packageEntity.ExpiresAt,
            Used: false,
            Revoked: false,
            EnrolledDeviceId: null,
            TokenPreview: tokenEntity.TokenPreview);

        var bootstrapDto = new EnrolmentBootstrapDto(
            packageEntity.Id,
            backendBaseUrl,
            rawToken,
            packageEntity.TargetDeviceName,
            packageEntity.ExpiresAt);

        return Created(string.Empty, new { package = pkgDto, bootstrap = bootstrapDto });
    }

    [HttpPost("enrolment-packages/{id:guid}/revoke")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<IActionResult> RevokeEnrolmentPackage(Guid id, CancellationToken cancellationToken)
    {
        var pkg = await _db.EnrolmentPackages.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (pkg is null)
            return NotFound(new { error = "Enrolment package not found." });

        var token = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.Id == pkg.TokenId, cancellationToken);
        if (token?.UsedAt is not null)
            return Conflict(new { error = "Enrolment package has already been consumed by a device." });

        var now = DateTimeOffset.UtcNow;
        var email = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        pkg.RevokedAt = now;
        if (token is not null && token.RevokedAt is null)
        {
            token.RevokedAt = now;
            token.RevokedByEmail = email;
        }

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "EnrolmentPackageRevoked",
            ActorEmail = email,
            Summary = $"Revoked unattended enrolment package '{pkg.TargetDeviceName}'.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        return Ok(new { status = "revoked", packageId = pkg.Id });
    }

    [HttpPost("enrolment-packages/bundle")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<IActionResult> DownloadPackageBundle(
        [FromBody] EnrolmentBootstrapDto bootstrap,
        CancellationToken cancellationToken)
    {
        var tokenHash = EntityMappers.HashToken(bootstrap.EnrolmentToken);
        var now = DateTimeOffset.UtcNow;
        var token = await _db.EnrolmentTokens.AsNoTracking()
            .FirstOrDefaultAsync(t => t.PackageId == bootstrap.PackageId && t.TokenHash == tokenHash, cancellationToken);

        if (token is null || token.UsedAt is not null || token.RevokedAt is not null || token.ExpiresAt <= now)
            return BadRequest(new { error = "Enrolment package is missing, expired, revoked, or already consumed." });

        await using var memoryStream = new MemoryStream();
        using (var archive = new ZipArchive(memoryStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var bootstrapEntry = archive.CreateEntry("enrolment-bootstrap.json", CompressionLevel.Optimal);
            await using (var entryStream = bootstrapEntry.Open())
            {
                await JsonSerializer.SerializeAsync(
                    entryStream,
                    bootstrap,
                    new JsonSerializerOptions { WriteIndented = true },
                    cancellationToken);
            }

            var scriptEntry = archive.CreateEntry("Install-UnattendedHost.ps1", CompressionLevel.Optimal);
            await using (var writer = new StreamWriter(scriptEntry.Open(), Encoding.UTF8))
            {
                await writer.WriteAsync(BuildLauncherPowerShellScript(bootstrap.IntendedDeviceName));
            }

            var readmeEntry = archive.CreateEntry("README-UNATTENDED-INSTALL.txt", CompressionLevel.Optimal);
            await using (var writer = new StreamWriter(readmeEntry.Open(), Encoding.UTF8))
            {
                await writer.WriteAsync(BuildInstallerReadme(bootstrap));
            }

            var stagedInstallerDir = Path.Combine(_environment.ContentRootPath, "App_Data", "HostInstaller");
            if (Directory.Exists(stagedInstallerDir))
            {
                foreach (var file in Directory.EnumerateFiles(stagedInstallerDir, "*", SearchOption.AllDirectories))
                {
                    var relPath = Path.GetRelativePath(stagedInstallerDir, file).Replace('\\', '/');
                    var entry = archive.CreateEntry($"HostInstaller/{relPath}", CompressionLevel.Optimal);
                    await using var es = entry.Open();
                    await using var fs = System.IO.File.OpenRead(file);
                    await fs.CopyToAsync(es, cancellationToken);
                }
            }
        }

        memoryStream.Position = 0;
        var safeName = new string(bootstrap.IntendedDeviceName
            .Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-')
            .ToArray())
            .Trim('-');
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "host";

        return File(memoryStream.ToArray(), "application/zip", $"LeoAccess-Host-{safeName}.zip");
    }

    [HttpPost("enrol")]
    [AllowAnonymous]
    [EnableRateLimiting("DeviceAuthEndpoints")]
    public async Task<ActionResult<DeviceDto>> EnrolDevice(
        [FromBody] DeviceRegistrationDto request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.DisplayName)
            || string.IsNullOrWhiteSpace(request.PublicKeyBase64)
            || string.IsNullOrWhiteSpace(request.EnrolmentToken))
        {
            return BadRequest(new { error = "DisplayName, PublicKeyBase64, and EnrolmentToken are required." });
        }

        if (InvitationHandoffTokenService.IsDownloadAuthorizationToken(request.EnrolmentToken))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Download authorisation tokens cannot be used as device enrolment credentials." });
        }

        string fingerprint;
        try
        {
            fingerprint = _identityService.ComputeFingerprint(request.PublicKeyBase64);
        }
        catch
        {
            return BadRequest(new { error = "PublicKeyBase64 must be valid ECDSA P-256 SubjectPublicKeyInfo base64." });
        }

        var now = DateTimeOffset.UtcNow;
        var tokenHash = EntityMappers.HashToken(request.EnrolmentToken);
        var cleanHardwareId = string.IsNullOrWhiteSpace(request.MachineHardwareId)
            ? null
            : request.MachineHardwareId.Trim();

        if (await _db.DeviceKeys.AnyAsync(k => k.Fingerprint == fingerprint, cancellationToken)
            || await _db.HostInvitationRequests.AnyAsync(
                r => r.ProposedKeyFingerprint == fingerprint && r.Status == HostInvitationRequestStatus.PendingApproval,
                cancellationToken))
        {
            return Conflict(new { error = "A device with this cryptographic public key fingerprint is already enrolled or pending approval." });
        }

        DeviceEntity device;
        HostInvitationRequestEntity? pendingRepeatRequest;
        List<AuditEventEntity> audits;
        List<SessionEntity> terminatedSessions;
        bool isReEnrol;
        DevicePermissionEntity? ownerPermission;
        EnrolmentTokenEntity? consumedTokenEntity;

        if (_db.Database.IsRelational())
        {
            await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);
            var tokenEntity = await _db.EnrolmentTokens
                .FirstOrDefaultAsync(t => t.TokenHash == tokenHash && t.UsedAt == null && t.UsedCount < t.MaxUses && t.RevokedAt == null && t.ExpiresAt > now, cancellationToken);

            if (tokenEntity is null || !InvitationLifecycleTransitions.IsEnrolablePreState(tokenEntity.LifecycleState))
            {
                await RecordRejectedEnrolmentAsync(request.DisplayName, now, cancellationToken);
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Invalid, expired, revoked, or already-used enrolment token." });
            }

            var matchedExistingDevice = await ResolveExistingDeviceForEnrolmentAsync(
                tokenEntity.TargetDeviceId,
                request.ExistingDeviceId,
                cleanHardwareId,
                cancellationToken);
            if (matchedExistingDevice is not null && tokenEntity.TargetDeviceId is null)
                tokenEntity.TargetDeviceId = matchedExistingDevice.Id;

            var isDirectAdminToken = IsDirectAdministrativeToken(tokenEntity);
            var targetDeviceId = matchedExistingDevice?.Id ?? tokenEntity.TargetDeviceId ?? Guid.NewGuid();
            var isRepeatOnApprovedDevice = !isDirectAdminToken
                && matchedExistingDevice is not null
                && matchedExistingDevice.IsApproved
                && !matchedExistingDevice.IsRevoked;

            var expectedUsedCount = tokenEntity.UsedCount;
            var nextUsedCount = expectedUsedCount + 1;
            var maxUses = Math.Max(1, tokenEntity.MaxUses);
            var fullyConsumed = nextUsedCount >= maxUses;
            // Repeat invitations on already-approved computers require explicit approval unless
            // the invitation itself was created with AutoApprove enabled. Auto-approve keeps the
            // repeat invitation flow moving without a second Controller approval prompt.
            var repeatNeedsApproval = false;
            var postEnrolState = isRepeatOnApprovedDevice
                ? (fullyConsumed ? InvitationLifecycleState.Consumed : InvitationLifecycleState.Approved)
                : repeatNeedsApproval
                    ? InvitationLifecycleState.EnrolmentPending
                    : fullyConsumed
                        ? (tokenEntity.AutoApproveOnEnrol ? InvitationLifecycleState.Consumed : InvitationLifecycleState.EnrolmentPending)
                        : (tokenEntity.AutoApproveOnEnrol ? InvitationLifecycleState.Approved : InvitationLifecycleState.EnrolmentPending);
            DateTimeOffset? nextUsedAt = fullyConsumed ? now : null;

            var claimed = await _db.EnrolmentTokens
                .Where(t => t.Id == tokenEntity.Id && t.UsedAt == null && t.UsedCount == expectedUsedCount && t.UsedCount < t.MaxUses && t.RevokedAt == null && t.ExpiresAt > now)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.UsedCount, nextUsedCount)
                    .SetProperty(t => t.UsedAt, nextUsedAt)
                    .SetProperty(t => t.UsedByDeviceId, targetDeviceId)
                    .SetProperty(t => t.CompletedAt, now)
                    .SetProperty(t => t.LifecycleUpdatedAt, now)
                    .SetProperty(t => t.LastLifecycleError, (string?)null)
                    .SetProperty(t => t.LifecycleState, postEnrolState),
                    cancellationToken);

            if (claimed != 1)
            {
                await tx.RollbackAsync(cancellationToken);
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Enrolment token was already consumed." });
            }

            tokenEntity.UsedCount = nextUsedCount;
            tokenEntity.UsedAt = nextUsedAt;
            tokenEntity.UsedByDeviceId = targetDeviceId;
            tokenEntity.CompletedAt = now;
            tokenEntity.LifecycleUpdatedAt = now;
            tokenEntity.LastLifecycleError = null;
            tokenEntity.LifecycleState = postEnrolState;
            consumedTokenEntity = tokenEntity;

            (device, pendingRepeatRequest, audits, terminatedSessions, isReEnrol, ownerPermission) = await ApplyEnrolmentMutationAsync(
                tokenEntity, targetDeviceId, request, fingerprint, cleanHardwareId, now, cancellationToken);
            tokenEntity.UsedByDeviceId = device.Id;
            if (request.IsFreshInstall && request.ExistingDeviceId is null)
                tokenEntity.TargetDeviceId = device.Id;
            await _db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        else
        {
            await InMemoryEnrolLock.WaitAsync(cancellationToken);
            try
            {
                var tokenEntity = await _db.EnrolmentTokens
                    .FirstOrDefaultAsync(t => t.TokenHash == tokenHash && t.UsedAt == null && t.UsedCount < t.MaxUses && t.RevokedAt == null && t.ExpiresAt > now, cancellationToken);

                if (tokenEntity is null || !InvitationLifecycleTransitions.IsEnrolablePreState(tokenEntity.LifecycleState))
                {
                    await RecordRejectedEnrolmentAsync(request.DisplayName, now, cancellationToken);
                    return StatusCode(StatusCodes.Status403Forbidden, new { error = "Invalid, expired, revoked, or already-used enrolment token." });
                }

                var matchedExistingDevice = await ResolveExistingDeviceForEnrolmentAsync(
                    tokenEntity.TargetDeviceId,
                    request.ExistingDeviceId,
                    cleanHardwareId,
                    cancellationToken);
                if (matchedExistingDevice is not null && tokenEntity.TargetDeviceId is null)
                    tokenEntity.TargetDeviceId = matchedExistingDevice.Id;

                var isDirectAdminToken = IsDirectAdministrativeToken(tokenEntity);
                var targetDeviceId = matchedExistingDevice?.Id ?? tokenEntity.TargetDeviceId ?? Guid.NewGuid();
                var isRepeatOnApprovedDevice = !isDirectAdminToken
                    && matchedExistingDevice is not null
                    && matchedExistingDevice.IsApproved
                    && !matchedExistingDevice.IsRevoked;

                var maxUses = Math.Max(1, tokenEntity.MaxUses);
                tokenEntity.UsedCount += 1;
                var fullyConsumed = tokenEntity.UsedCount >= maxUses;
                tokenEntity.UsedAt = fullyConsumed ? now : null;
                tokenEntity.UsedByDeviceId = targetDeviceId;
                tokenEntity.CompletedAt = now;
                tokenEntity.LifecycleUpdatedAt = now;
                tokenEntity.LastLifecycleError = null;
                var repeatNeedsApproval = false;
                tokenEntity.LifecycleState = isRepeatOnApprovedDevice
                    ? (fullyConsumed ? InvitationLifecycleState.Consumed : InvitationLifecycleState.Approved)
                    : repeatNeedsApproval
                        ? InvitationLifecycleState.EnrolmentPending
                        : fullyConsumed
                            ? (tokenEntity.AutoApproveOnEnrol ? InvitationLifecycleState.Consumed : InvitationLifecycleState.EnrolmentPending)
                            : (tokenEntity.AutoApproveOnEnrol ? InvitationLifecycleState.Approved : InvitationLifecycleState.EnrolmentPending);
                consumedTokenEntity = tokenEntity;

                (device, pendingRepeatRequest, audits, terminatedSessions, isReEnrol, ownerPermission) = await ApplyEnrolmentMutationAsync(
                    tokenEntity, targetDeviceId, request, fingerprint, cleanHardwareId, now, cancellationToken);
                tokenEntity.UsedByDeviceId = device.Id;
                if (request.IsFreshInstall && request.ExistingDeviceId is null)
                    tokenEntity.TargetDeviceId = device.Id;
                await _db.SaveChangesAsync(cancellationToken);
            }
            finally
            {
                InMemoryEnrolLock.Release();
            }
        }

        if (isReEnrol && pendingRepeatRequest is null)
        {
            await _notifier.DisconnectObsoleteDeviceConnectionsAsync(
                device.Id,
                fingerprint,
                "Host device re-enrolled with new cryptographic identity",
                cancellationToken);
            foreach (var session in terminatedSessions)
            {
                await _notifier.NotifySessionRevokedAsync(
                    session.Id,
                    session.EndReason ?? "Host device re-enrolled with new cryptographic identity",
                    cancellationToken);
                await _notifier.NotifySessionUpdatedAsync(EntityMappers.ToDto(session), cancellationToken);
            }
        }

        await _networkService.RecordObservationAsync(
            NetworkObservationKind.Host,
            device.Id,
            device.DisplayName,
            device.OwnerUserId,
            HttpContext,
            request.ReportedPrivateIp,
            connectionMode: NetworkConnectionMode.ControlPlaneHttps,
            cancellationToken: cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        if (pendingRepeatRequest is null)
            await NotifyRenamedDeviceInvitationsAsync(device.Id, now, cancellationToken);

        DeviceDto dto;
        if (pendingRepeatRequest is not null)
        {
            dto = EntityMappers.ToPendingQueueDto(pendingRepeatRequest, device, consumedTokenEntity, includeNetworkAddresses: true);
            await _notifier.NotifyRepeatInvitationPendingAsync(dto, cancellationToken);
        }
        else
        {
            dto = EntityMappers.ToDto(device, fingerprint);
            await _notifier.NotifyDeviceUpdatedAsync(dto, cancellationToken);
            if (ownerPermission is not null)
            {
                await _notifier.NotifyPermissionUpdatedAsync(
                    new PermissionDto(
                        ownerPermission.Id,
                        ownerPermission.UserId,
                        ownerPermission.DeviceId,
                        ownerPermission.Permissions,
                        ownerPermission.AllowUnattendedAccess,
                        ownerPermission.GrantedAt),
                    cancellationToken);
            }
        }

        if (consumedTokenEntity is not null)
            await _notifier.NotifyInvitationUpdatedAsync(EntityMappers.ToInvitationSummaryDto(consumedTokenEntity, device, now), cancellationToken, consumedTokenEntity.IssuedByUserId);
        foreach (var audit in audits)
            await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Created(string.Empty, dto);
    }

    [HttpPost("{id:guid}/rotate-key")]
    [Authorize(Policy = "DeviceAuthenticated")]
    public async Task<ActionResult<RotateDeviceKeyResponseDto>> RotateDeviceKey(
        Guid id,
        [FromBody] RotateDeviceKeyRequestDto request,
        CancellationToken cancellationToken)
    {
        var claimDeviceIdStr = User.FindFirst("device_id")?.Value;
        if (!Guid.TryParse(claimDeviceIdStr, out var claimDeviceId) || claimDeviceId != id)
            return Forbid();

        if (!_identityService.IsValidEcdsaPublicKey(request.NewPublicKeyBase64))
            return BadRequest(new { error = "NewPublicKeyBase64 must be valid ECDSA P-256 SubjectPublicKeyInfo base64." });

        var newFingerprint = _identityService.ComputeFingerprint(request.NewPublicKeyBase64);
        if (await _db.DeviceKeys.AnyAsync(k => k.Fingerprint == newFingerprint, cancellationToken))
            return Conflict(new { error = "Public key fingerprint is already in use." });

        var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null || device.IsRevoked || !device.IsApproved)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Device is missing, revoked, or not approved." });

        var now = DateTimeOffset.UtcNow;
        foreach (var k in device.Keys.Where(k => k.RevokedAt == null))
            k.RevokedAt = now;

        _db.DeviceKeys.Add(new DeviceKeyEntity
        {
            Id = Guid.NewGuid(),
            DeviceId = device.Id,
            PublicKeyBase64 = request.NewPublicKeyBase64.Trim(),
            Fingerprint = newFingerprint,
            CreatedAt = now
        });

        var jti = User.FindFirst("jti")?.Value;
        await RevokeTrackedDeviceCredentialsAsync(device.Id, "Device cryptographic key rotated", now, newFingerprint, jti, cancellationToken);

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "DeviceKeyRotated",
            ActorEmail = device.DisplayName,
            TargetDeviceId = device.Id,
            Summary = $"Device {device.DisplayName} rotated ECDSA identity key to fingerprint {newFingerprint[..Math.Min(12, newFingerprint.Length)]}…",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);

        await _notifier.DisconnectObsoleteDeviceConnectionsAsync(
            device.Id,
            newFingerprint,
            "Device rotated cryptographic identity key",
            cancellationToken);
        await _notifier.NotifyDeviceUpdatedAsync(EntityMappers.ToDto(device, newFingerprint), cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Ok(new RotateDeviceKeyResponseDto(device.Id, newFingerprint, now));
    }

    [HttpPost("challenge")]
    [AllowAnonymous]
    [EnableRateLimiting("DeviceAuthEndpoints")]
    public async Task<ActionResult<DeviceChallengeDto>> IssueChallenge(
        [FromBody] DeviceChallengeRequestDto request,
        CancellationToken cancellationToken)
    {
        var device = await _db.Devices.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == request.DeviceId, cancellationToken);

        if (device is null)
            return NotFound(new { error = "Enrolled device not found." });

        if (device.IsRevoked)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Device has been revoked." });

        if (device.AuthLockoutEnd is DateTimeOffset lockEnd && lockEnd > DateTimeOffset.UtcNow)
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Device authentication temporarily locked due to repeated failures." });

        var challenge = await _challengeStore.IssueChallengeAsync(device.Id, cancellationToken);
        return Ok(new DeviceChallengeDto(challenge.DeviceId, challenge.NonceBase64, challenge.ExpiresAt));
    }

    [HttpPost("authenticate")]
    [AllowAnonymous]
    [EnableRateLimiting("DeviceAuthEndpoints")]
    public async Task<ActionResult<DeviceAuthResponseDto>> AuthenticateDevice(
        [FromBody] DeviceChallengeResponseDto request,
        CancellationToken cancellationToken)
    {
        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var now = DateTimeOffset.UtcNow;
        var device = await _db.Devices
            .Include(d => d.Keys)
            .FirstOrDefaultAsync(d => d.Id == request.DeviceId, cancellationToken);

        if (device is null)
            return NotFound(new { error = "Device not found." });

        if (device.IsRevoked)
        {
            await RecordDeviceAuthFailureAsync(device, "Device credentials have been revoked.", remoteIp, now, cancellationToken);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Device credentials have been revoked." });
        }

        if (!device.IsApproved)
        {
            await RecordDeviceAuthFailureAsync(device, "Device is awaiting explicit administrator approval.", remoteIp, now, cancellationToken);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Device is awaiting explicit administrator approval." });
        }

        if (device.AuthLockoutEnd is DateTimeOffset lockEnd && lockEnd > now)
        {
            await RecordDeviceAuthFailureAsync(device, $"Device authentication locked until {lockEnd:O}.", remoteIp, now, cancellationToken);
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Device authentication temporarily locked due to repeated failures." });
        }

        if (!await _challengeStore.TryConsumeChallengeAsync(request.DeviceId, request.NonceBase64, cancellationToken))
        {
            await RecordDeviceAuthFailureAsync(device, "Challenge nonce is missing, expired, or already used.", remoteIp, now, cancellationToken);
            return Unauthorized(new { error = "Challenge nonce is missing, expired, or already used." });
        }

        var activeKeys = device.Keys
            .Where(k => k.RevokedAt == null)
            .OrderByDescending(k => k.CreatedAt)
            .ToList();

        if (activeKeys.Count == 0)
        {
            await RecordDeviceAuthFailureAsync(device, "No active public key bound to device.", remoteIp, now, cancellationToken);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "No active public key is bound to this device." });
        }

        byte[] nonceBytes;
        byte[] sigBytes;
        try
        {
            nonceBytes = Convert.FromBase64String(request.NonceBase64);
            sigBytes = Convert.FromBase64String(request.SignatureBase64);
        }
        catch
        {
            return BadRequest(new { error = "Invalid base64 challenge or signature." });
        }

        // A Host can legitimately have more than one active identity key after a repeat
        // invitation: the interactive agent rotates its key while the machine service keeps
        // its established key. Accept a signature from any non-revoked key so both can
        // authenticate instead of one locking the device out.
        var activeKey = activeKeys.FirstOrDefault(k =>
            _identityService.VerifyChallengeSignature(k.PublicKeyBase64, nonceBytes, sigBytes));

        if (activeKey is null)
        {
            await RecordDeviceAuthFailureAsync(device, "ECDSA challenge signature verification failed.", remoteIp, now, cancellationToken);
            return Unauthorized(new { error = "Device signature verification failed." });
        }

        // Keep every active key operational. Auto-approve repeat adoption adds the new
        // key alongside the old one so a Host that is still reconnecting never drops
        // offline merely because the invitation was replaced.

        device.FailedAuthCount = 0;
        device.AuthLockoutEnd = null;
        var wasOffline = device.Status is DeviceStatus.Offline or DeviceStatus.Unreachable or DeviceStatus.Sleeping or DeviceStatus.Reconnecting;
        device.LastOnlineAt = now;
        device.LastSeenAt = now;
        if (wasOffline)
        {
            device.Status = DeviceStatus.Online;
            device.ReconnectedAt = now;
        }
        _tracker.RecordDeviceHeartbeat(device.Id, device.Status, "Awake", false, "Host authenticated.", now);

        _db.AuthenticationEvents.Add(new AuthenticationEventEntity
        {
            Id = Guid.NewGuid(),
            SubjectType = "Device",
            SubjectIdentifier = device.Id.ToString(),
            Succeeded = true,
            FailureReason = string.Empty,
            RemoteIp = remoteIp,
            OccurredAt = now
        });
        await _networkService.RecordObservationAsync(
            NetworkObservationKind.Host,
            device.Id,
            device.DisplayName,
            device.OwnerUserId,
            HttpContext,
            reportedPrivateIp: null,
            connectionMode: NetworkConnectionMode.ControlPlaneHttps,
            cancellationToken: cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyDeviceUpdatedAsync(EntityMappers.ToDto(device, activeKey.Fingerprint), cancellationToken);
        await SyncInvitationLifecycleForDeviceAsync(device, now, cancellationToken);

        var (token, expiresAt, jti) = _tokenService.IssueDeviceToken(device.Id, device.DisplayName, activeKey.Fingerprint);
        _tracker.TrackIssuedDeviceToken(device.Id, jti, activeKey.Fingerprint, expiresAt);
        return Ok(new DeviceAuthResponseDto(device.Id, device.IsApproved, device.IsRevoked, token, expiresAt));
    }

    private bool CallerCanManageDevice(DeviceEntity device)
    {
        if (User.IsInRole(AppRoles.Administrator))
            return true;
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        return Guid.TryParse(userIdStr, out var callerId) && callerId != Guid.Empty && device.OwnerUserId == callerId;
    }

    [HttpPost("{id:guid}/approve")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<DeviceDto>> ApproveDevice(Guid id, CancellationToken cancellationToken)
    {
        var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null) return NotFound(new { error = "Device not found." });
        if (!CallerCanManageDevice(device)) return Forbid();
        if (device.IsRevoked) return Conflict(new { error = "Revoked devices cannot be re-approved; re-enrol with a new key." });

        // A repeat invitation on an already-approved Host must be resolved through the
        // invitation-request flow so the proposed key, permissions and owner are applied.
        // Approving the device alone previously marked the request approved without rotating
        // the key, which left the Host unable to authenticate and the queue row stuck.
        var pendingRepeat = await _db.HostInvitationRequests
            .Where(r => r.DeviceId == device.Id
                && r.Status == HostInvitationRequestStatus.PendingApproval
                && r.IsRepeatInvitation)
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (pendingRepeat is not null)
            return await ApproveRepeatInvitationRequest(device.Id, pendingRepeat.Id, cancellationToken);

        var wasApproved = device.IsApproved;
        device.IsApproved = true;
        if (!wasApproved || device.Status is DeviceStatus.PendingApproval or DeviceStatus.Revoked)
        {
            // A Host that was already heartbeating while awaiting approval should appear Online as
            // soon as approval completes instead of dropping into the Offline list.
            var approvedAt = DateTimeOffset.UtcNow;
            var heartbeatRecent = device.LastSeenAt is DateTimeOffset heartbeat
                && heartbeat > approvedAt.AddMinutes(-3);
            device.Status = heartbeatRecent ? DeviceStatus.Online : DeviceStatus.Offline;
        }

        var email = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "DeviceApproved",
            ActorEmail = email,
            TargetDeviceId = device.Id,
            Summary = $"Approved trusted device {device.DisplayName} (status remains {device.Status} until authenticated connection).",
            OccurredAt = DateTimeOffset.UtcNow
        };
        _db.AuditEvents.Add(audit);
        var approveTimestamp = DateTimeOffset.UtcNow;
        var pendingReq = await _db.HostInvitationRequests
            .Where(r => r.DeviceId == device.Id
                && r.Status == HostInvitationRequestStatus.PendingApproval
                && !r.IsRepeatInvitation)
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (pendingReq is not null)
        {
            pendingReq.Status = HostInvitationRequestStatus.Approved;
            pendingReq.LifecycleState = InvitationLifecycleState.Approved;
            pendingReq.ReviewedAt = approveTimestamp;
            pendingReq.ReviewedByEmail = email;
        }
        await _db.SaveChangesAsync(cancellationToken);

        await SyncInvitationLifecycleForDeviceAsync(device, approveTimestamp, cancellationToken);
        var dto = EntityMappers.ToDto(device);
        await _notifier.NotifyDeviceUpdatedAsync(dto, cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Ok(dto);
    }

    [HttpPost("{id:guid}/reject")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<DeviceDto>> RejectPendingDevice(Guid id, CancellationToken cancellationToken)
    {
        var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null) return NotFound(new { error = "Device not found." });
        if (!CallerCanManageDevice(device)) return Forbid();
        if (device.IsApproved) return Conflict(new { error = "Approved devices cannot be rejected; revoke them instead." });
        if (device.IsRevoked) return Conflict(new { error = "Device has already been revoked or rejected." });

        var now = DateTimeOffset.UtcNow;
        device.IsApproved = false;
        device.IsRevoked = true;
        device.UnattendedAccessEnabled = false;
        device.Status = DeviceStatus.Revoked;

        foreach (var key in device.Keys.Where(k => k.RevokedAt == null))
        {
            key.RevokedAt = now;
        }

        await InvalidatePendingDeviceChallengesAsync(device.Id, now, cancellationToken);

        var email = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var pendingReqs = await _db.HostInvitationRequests
            .Where(r => r.DeviceId == device.Id && r.Status == HostInvitationRequestStatus.PendingApproval)
            .ToListAsync(cancellationToken);
        foreach (var req in pendingReqs)
        {
            req.Status = HostInvitationRequestStatus.Rejected;
            req.LifecycleState = InvitationLifecycleState.Failed;
            req.ReviewedAt = now;
            req.ReviewedByEmail = email;
            req.Notes = "Pending device rejected by administrator.";
        }

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "DeviceRejected",
            ActorEmail = email,
            TargetDeviceId = device.Id,
            Summary = $"Rejected pending device {device.DisplayName} prior to approval.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);

        // Rejection must cut the Host off immediately, not only on its next token refresh.
        // Revoke every live credential and drop the SignalR connection before returning.
        await RevokeTrackedDeviceCredentialsAsync(
            device.Id,
            "Host invitation rejected",
            now,
            validFingerprintToKeep: null,
            explicitJtiToRevoke: null,
            cancellationToken);
        await _notifier.DisconnectObsoleteDeviceConnectionsAsync(
            device.Id,
            validFingerprintToKeep: null,
            "Host invitation rejected",
            cancellationToken);
        await _notifier.NotifyDeviceRevokedAsync(device.Id, "Host invitation rejected", cancellationToken);
        Hubs.SignallingHub.InvalidateSessionVerifications(hostDeviceId: device.Id);
        JwtRevocationCache.Invalidate();

        await SyncInvitationLifecycleForDeviceAsync(device, now, cancellationToken, rejectionReason: "Pending device rejected by administrator.");
        var dto = EntityMappers.ToDto(device);
        await _notifier.NotifyDeviceUpdatedAsync(dto, cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Ok(dto);
    }

    [HttpGet("pending-invitation-requests")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<IReadOnlyList<DeviceDto>>> ListPendingInvitationRequests(CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerId);
        var isAdmin = User.IsInRole(AppRoles.Administrator);

        var query = _db.HostInvitationRequests
            .Include(r => r.Device)
            .Include(r => r.EnrolmentToken)
            .AsNoTracking()
            .Where(r => r.Status == HostInvitationRequestStatus.PendingApproval
                && r.IsRepeatInvitation
                && !r.Device.IsRevoked);

        if (!isAdmin)
        {
            query = query.Where(r => r.Device.OwnerUserId == callerId || r.ProposedOwnerUserId == callerId);
        }

        var pending = await query
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(cancellationToken);

        return Ok(pending
            .Select(r => EntityMappers.ToPendingQueueDto(
                r,
                r.Device,
                r.EnrolmentToken,
                includeNetworkAddresses: isAdmin,
                includePublicIpOnly: !isAdmin))
            .ToList());
    }

    [HttpGet("{id:guid}/invitation-history")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<IReadOnlyList<HostInvitationRequestDto>>> GetDeviceInvitationHistory(
        Guid id,
        CancellationToken cancellationToken)
    {
        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null) return NotFound(new { error = "Device not found." });
        if (!CallerCanManageDevice(device)) return Forbid();

        var history = await _db.HostInvitationRequests
            .Include(r => r.EnrolmentToken)
            .AsNoTracking()
            .Where(r => r.DeviceId == id)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(cancellationToken);

        return Ok(history.Select(r => EntityMappers.ToDto(r, device, r.EnrolmentToken)).ToList());
    }

    [HttpPost("{id:guid}/invitation-requests/{requestId:guid}/approve")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<DeviceDto>> ApproveRepeatInvitationRequest(
        Guid id,
        Guid requestId,
        CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerId);
        var email = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var now = DateTimeOffset.UtcNow;

        DeviceEntity? device = null;
        HostInvitationRequestEntity? req = null;
        EnrolmentTokenEntity? token = null;
        DevicePermissionEntity? ownerPermission = null;
        AuditEventEntity? audit = null;
        bool rotatedKey = false;
        List<string>? activeKeyFingerprints = null;

        async Task<ActionResult?> ExecuteApprovalAsync()
        {
            device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
            if (device is null) return NotFound(new { error = "Device not found." });
            if (device.IsRevoked) return Conflict(new { error = "Revoked devices cannot approve repeat invitations." });

            req = await _db.HostInvitationRequests.FirstOrDefaultAsync(
                r => r.Id == requestId && r.DeviceId == id,
                cancellationToken);
            if (req is null) return NotFound(new { error = "Invitation request not found." });
            if (!CallerCanManageDevice(device) && !(req.ProposedOwnerUserId.HasValue && req.ProposedOwnerUserId == callerId))
                return Forbid();
            if (req.Status != HostInvitationRequestStatus.PendingApproval)
                return Conflict(new { error = $"Invitation request is already {req.Status}." });

            token = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.Id == req.EnrolmentTokenId, cancellationToken);

            // Preserve device.Id, registration timestamp, DeviceCameraMediaEntity, KeystrokeEntity, and stored files.
            req.Status = HostInvitationRequestStatus.Approved;
            req.ReviewedAt = now;
            req.ReviewedByEmail = email;

            if (string.IsNullOrWhiteSpace(device.DisplayName) && !string.IsNullOrWhiteSpace(req.RequestedDisplayName))
                device.DisplayName = req.RequestedDisplayName;
            if (!string.IsNullOrWhiteSpace(req.RequestedOperatingSystem))
                device.OperatingSystem = req.RequestedOperatingSystem;
            if (!string.IsNullOrWhiteSpace(req.RequestedAppVersion))
                device.AppVersion = req.RequestedAppVersion;
            if (!string.IsNullOrWhiteSpace(req.RequestedHardwareId))
                device.MachineHardwareId = req.RequestedHardwareId;

            device.EnrolmentMode = req.ProposedEnrolmentMode;
            var previousEnrolledTokenId = device.EnrolledViaTokenId;
            device.EnrolledViaTokenId = req.EnrolmentTokenId;
            device.IsRevoked = false;
            device.IsApproved = true;
            device.UnattendedAccessEnabled = req.ProposedUnattendedAccess;
            device.ConsentedUnattendedAccess = req.ProposedUnattendedAccess;

            if (token is not null)
            {
                await InvitationSupersessionService.SupersedeIncompleteAsync(
                    _db,
                    token,
                    device.Id,
                    device.MachineHardwareId,
                    explicitSupersededTokenHash: null,
                    hostName: device.DisplayName,
                    now,
                    cancellationToken);
                await InvitationSupersessionService.SupersedeConnectedAfterEnrolAsync(
                    _db,
                    token,
                    device,
                    previousEnrolledTokenId,
                    now,
                    cancellationToken);
            }

            var targetPerms = DevicePermissionGroups.Normalize(req.ProposedPermissions);
            var targetOwnerId = req.ProposedOwnerUserId ?? device.OwnerUserId;
            if (req.ProposedOwnerUserId.HasValue)
            {
                device.OwnerUserId = req.ProposedOwnerUserId;
                if (!string.IsNullOrWhiteSpace(req.ProposedOwnerEmail))
                    device.OwnerEmail = req.ProposedOwnerEmail;
            }

            if (targetOwnerId is Guid ownerGuid && ownerGuid != Guid.Empty)
            {
                var ownerUser = await _db.Users.AsNoTracking()
                    .FirstOrDefaultAsync(u => u.Id == ownerGuid && !u.IsDisabled, cancellationToken);
                if (ownerUser is not null)
                {
                    targetPerms = DevicePermissionGroups.Normalize(
                        targetPerms & UserPermissionPolicy.Effective(
                            (DevicePermission)ownerUser.PermissionCeiling,
                            (DevicePermission)ownerUser.PermissionSelection));

                    var perm = await _db.DevicePermissions
                        .FirstOrDefaultAsync(p => p.UserId == ownerGuid && p.DeviceId == device.Id, cancellationToken);
                    if (perm is null)
                    {
                        perm = new DevicePermissionEntity
                        {
                            Id = Guid.NewGuid(),
                            UserId = ownerGuid,
                            DeviceId = device.Id,
                            Permissions = targetPerms,
                            AllowUnattendedAccess = req.ProposedUnattendedAccess,
                            GrantedAt = now
                        };
                        _db.DevicePermissions.Add(perm);
                    }
                    else
                    {
                        perm.Permissions = targetPerms;
                        perm.AllowUnattendedAccess = req.ProposedUnattendedAccess;
                        perm.GrantedAt = now;
                    }
                    ownerPermission = perm;
                }
            }

            device.ConsentedPermissions = targetPerms;

            if (!string.IsNullOrWhiteSpace(req.ProposedPublicKeyBase64)
                && !string.IsNullOrWhiteSpace(req.ProposedKeyFingerprint))
            {
                // Preserve every existing non-revoked key. The interactive agent and the machine
                // service can hold separate device identities; retiring the service's key here
                // left it unable to reconnect after approval. Both keys remain valid and auth
                // accepts a signature from any active key.
                var activeFingerprints = device.Keys
                    .Where(k => k.RevokedAt == null)
                    .Select(k => k.Fingerprint)
                    .ToList();
                if (!activeFingerprints.Contains(req.ProposedKeyFingerprint, StringComparer.Ordinal))
                    activeFingerprints.Add(req.ProposedKeyFingerprint);

                if (!device.Keys.Any(k => k.Fingerprint == req.ProposedKeyFingerprint))
                {
                    _db.DeviceKeys.Add(new DeviceKeyEntity
                    {
                        Id = Guid.NewGuid(),
                        DeviceId = device.Id,
                        PublicKeyBase64 = req.ProposedPublicKeyBase64,
                        Fingerprint = req.ProposedKeyFingerprint,
                        CreatedAt = now
                    });
                }

                activeKeyFingerprints = activeFingerprints;
                await RevokeTrackedDeviceCredentialsAsync(
                    device.Id,
                    "Repeat invitation approved and cryptographic key updated",
                    now,
                    validFingerprintsToKeep: activeFingerprints,
                    explicitJtiToRevoke: null,
                    cancellationToken);
                await InvalidatePendingDeviceChallengesAsync(device.Id, now, cancellationToken);
                rotatedKey = true;
            }

            var hasLiveConn = _tracker.HasActiveDeviceConnection(device.Id);
            req.LifecycleState = hasLiveConn ? InvitationLifecycleState.Active : InvitationLifecycleState.Approved;
            if (token is not null)
            {
                token.UsedByDeviceId = device.Id;
                token.LifecycleState = req.LifecycleState;
                token.LifecycleUpdatedAt = now;
                await InvitationHostCycleService.UpsertAsync(
                    _db,
                    token.Id,
                    device.DisplayName,
                    device,
                    req.LifecycleState,
                    now,
                    cancellationToken,
                    device.Id);
            }

            audit = new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "RepeatInvitationApproved",
                ActorUserId = callerId == Guid.Empty ? null : callerId,
                ActorEmail = email,
                TargetDeviceId = device.Id,
                Summary = $"Approved repeat invitation request {req.Id} for {device.DisplayName}; preserved existing device identity and stored files.",
                OccurredAt = now
            };
            _db.AuditEvents.Add(audit);
            await _db.SaveChangesAsync(cancellationToken);
            return null;
        }

        if (_db.Database.IsRelational())
        {
            await using var tx = await _db.Database.BeginTransactionAsync(cancellationToken);
            var early = await ExecuteApprovalAsync();
            if (early is not null)
                return early;
            await tx.CommitAsync(cancellationToken);
        }
        else
        {
            await InMemoryEnrolLock.WaitAsync(cancellationToken);
            try
            {
                var early = await ExecuteApprovalAsync();
                if (early is not null)
                    return early;
            }
            finally
            {
                InMemoryEnrolLock.Release();
            }
        }

        var resolution = new RepeatInvitationResolutionDto(
            req!.Id,
            device!.Id,
            req.EnrolmentTokenId,
            Approved: true,
            ApprovedKeyFingerprint: req.ProposedKeyFingerprint,
            Reason: "Repeat invitation approved.",
            ResolvedAtUtc: now);
        await _notifier.NotifyRepeatInvitationResolvedAsync(device.Id, resolution, cancellationToken);

        if (rotatedKey && !string.IsNullOrWhiteSpace(req.ProposedKeyFingerprint))
        {
            JwtRevocationCache.Invalidate();
            var fingerprintsToKeep = activeKeyFingerprints
                ?? new List<string> { req.ProposedKeyFingerprint };
            await _notifier.DisconnectObsoleteDeviceConnectionsAsync(
                device.Id,
                fingerprintsToKeep,
                "Repeat invitation approved with updated device key",
                cancellationToken);
        }

        var dto = EntityMappers.ToDto(
            device,
            req.ProposedKeyFingerprint,
            includeNetworkAddresses: true,
            presence: _tracker.GetDevicePresence(device.Id),
            hasActiveConnection: _tracker.HasActiveDeviceConnection(device.Id),
            effectivePermissions: device.ConsentedPermissions,
            enrolmentLinkName: token?.LinkName,
            enrolmentTokenPreview: token?.TokenPreview);
        await _notifier.NotifyDeviceUpdatedAsync(dto, cancellationToken);
        if (ownerPermission is not null)
        {
            await _notifier.NotifyPermissionUpdatedAsync(
                new PermissionDto(
                    ownerPermission.Id,
                    ownerPermission.UserId,
                    ownerPermission.DeviceId,
                    ownerPermission.Permissions,
                    ownerPermission.AllowUnattendedAccess,
                    ownerPermission.GrantedAt),
                cancellationToken);
        }
        if (token is not null)
            await _notifier.NotifyInvitationUpdatedAsync(EntityMappers.ToInvitationSummaryDto(token, device, now), cancellationToken, token.IssuedByUserId);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit!), cancellationToken);
        return Ok(dto);
    }

    [HttpPost("{id:guid}/invitation-requests/{requestId:guid}/reject")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<HostInvitationRequestDto>> RejectRepeatInvitationRequest(
        Guid id,
        Guid requestId,
        CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerId);

        var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null) return NotFound(new { error = "Device not found." });

        var req = await _db.HostInvitationRequests.FirstOrDefaultAsync(
            r => r.Id == requestId && r.DeviceId == id,
            cancellationToken);
        if (req is null) return NotFound(new { error = "Invitation request not found." });
        if (!CallerCanManageDevice(device) && !(req.ProposedOwnerUserId.HasValue && req.ProposedOwnerUserId == callerId))
            return Forbid();
        if (req.Status != HostInvitationRequestStatus.PendingApproval)
            return Conflict(new { error = $"Invitation request is already {req.Status}." });

        // Rejecting a repeat invitation NEVER revokes or disables the existing approved computer,
        // its keys, active sessions, permissions, or stored files.
        var now = DateTimeOffset.UtcNow;
        var email = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        req.Status = HostInvitationRequestStatus.Rejected;
        req.LifecycleState = InvitationLifecycleState.Failed;
        req.ReviewedAt = now;
        req.ReviewedByEmail = email;
        req.Notes = "Repeat invitation request rejected; existing approved computer preserved.";

        var token = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.Id == req.EnrolmentTokenId, cancellationToken);
        if (token is not null)
        {
            token.LifecycleState = InvitationLifecycleState.Failed;
            token.LastLifecycleError = "Repeat invitation request rejected by administrator.";
            token.LifecycleUpdatedAt = now;
        }

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "RepeatInvitationRejected",
            ActorUserId = callerId == Guid.Empty ? null : callerId,
            ActorEmail = email,
            TargetDeviceId = device.Id,
            Summary = $"Rejected repeat invitation request {req.Id} for {device.DisplayName}; kept existing approved device active.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);

        await _notifier.NotifyRepeatInvitationResolvedAsync(
            device.Id,
            new RepeatInvitationResolutionDto(
                req.Id,
                device.Id,
                req.EnrolmentTokenId,
                Approved: false,
                Reason: "Repeat invitation request rejected; existing device remains active.",
                ResolvedAtUtc: now),
            cancellationToken);

        if (token is not null)
            await _notifier.NotifyInvitationUpdatedAsync(EntityMappers.ToInvitationSummaryDto(token, device, now), cancellationToken, token.IssuedByUserId);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Ok(EntityMappers.ToDto(req, device, token));
    }

    [HttpPost("{id:guid}/revoke")]
    [Authorize(Policy = "UserAuthenticated")]
    [RequireStepUp]
    public async Task<ActionResult<DeviceDto>> RevokeDevice(Guid id, CancellationToken cancellationToken)
    {
        var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null) return NotFound(new { error = "Device not found." });
        if (!CallerCanManageDevice(device)) return Forbid();

        var now = DateTimeOffset.UtcNow;
        var email = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var activeSessions = await RevokeDeviceCoreAsync(
            device,
            email,
            "Host device revoked by administrator",
            now,
            cancellationToken);

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "DeviceRevoked",
            ActorEmail = email,
            TargetDeviceId = device.Id,
            Summary = $"Revoked device {device.DisplayName} and terminated {activeSessions.Count} active session(s).",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);

        await _notifier.DisconnectObsoleteDeviceConnectionsAsync(
            device.Id,
            validFingerprintToKeep: null,
            "Host device revoked by administrator",
            cancellationToken);
        await _notifier.NotifyDeviceRevokedAsync(device.Id, "Host device revoked by administrator", cancellationToken);
        Hubs.SignallingHub.InvalidateSessionVerifications(hostDeviceId: device.Id);
        JwtRevocationCache.Invalidate();
        foreach (var s in activeSessions)
        {
            await _notifier.NotifySessionRevokedAsync(s.Id, s.EndReason ?? "Device revoked", cancellationToken);
            await _notifier.NotifySessionUpdatedAsync(EntityMappers.ToDto(s), cancellationToken);
        }

        var dto = EntityMappers.ToDto(device);
        await _notifier.NotifyDeviceUpdatedAsync(dto, cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Ok(dto);
    }

    /// <summary>
    /// Voluntary unregister sent by the host agent during local uninstall, so the server does not
    /// keep a stale device row and re-installation can proceed cleanly.
    /// </summary>
    [HttpPost("{id:guid}/unregister")]
    [Authorize]
    public async Task<IActionResult> UnregisterDevice(Guid id, CancellationToken cancellationToken)
    {
        var participantType = User.FindFirst("participant_type")?.Value;
        var claimId = User.FindFirst("device_id")?.Value;
        if (!string.Equals(participantType, "device", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(claimId, out var deviceClaim) || deviceClaim != id)
        {
            return Forbid();
        }

        var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null)
            return NotFound(new { error = "Device not found." });

        if (!device.IsRevoked)
        {
            var now = DateTimeOffset.UtcNow;
            const string reason = "Host agent uninstalled by the local user";
            var activeSessions = await RevokeDeviceCoreAsync(
                device,
                $"device:{device.DisplayName}",
                reason,
                now,
                cancellationToken);

            var linkedTokens = await _db.EnrolmentTokens
                .Where(t => t.RevokedAt == null
                    && (t.UsedByDeviceId == device.Id
                        || t.TargetDeviceId == device.Id
                        || t.Id == device.EnrolledViaTokenId))
                .ToListAsync(cancellationToken);
            foreach (var token in linkedTokens)
            {
                token.RevokedAt = now;
                token.RevokedByEmail = "system: Host uninstalled";
                token.LifecycleState = InvitationLifecycleState.Revoked;
                token.LastLifecycleError = "Host was uninstalled; invitation retired.";
                token.LifecycleUpdatedAt = now;
            }

            var pendingRequests = await _db.HostInvitationRequests
                .Where(r => r.DeviceId == device.Id
                    && r.Status == HostInvitationRequestStatus.PendingApproval)
                .ToListAsync(cancellationToken);
            foreach (var request in pendingRequests)
            {
                request.Status = HostInvitationRequestStatus.Rejected;
                request.LifecycleState = InvitationLifecycleState.Failed;
                request.ReviewedAt = now;
                request.ReviewedByEmail = "system: Host uninstalled";
                request.Notes = "Host was uninstalled; pending invitation cancelled.";
            }

            var audit = new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "DeviceUnregistered",
                ActorEmail = $"device:{device.DisplayName}",
                TargetDeviceId = device.Id,
                Summary = $"Host agent on {device.DisplayName} uninstalled itself and terminated {activeSessions.Count} active session(s).",
                OccurredAt = now
            };
            _db.AuditEvents.Add(audit);
            await _db.SaveChangesAsync(cancellationToken);

            foreach (var token in linkedTokens)
            {
                await _notifier.NotifyInvitationUpdatedAsync(
                    EntityMappers.ToInvitationSummaryDto(token, device, now),
                    cancellationToken,
                    token.IssuedByUserId);
            }
            foreach (var request in pendingRequests)
            {
                await _notifier.NotifyRepeatInvitationResolvedAsync(
                    device.Id,
                    new RepeatInvitationResolutionDto(
                        request.Id,
                        request.DeviceId,
                        request.EnrolmentTokenId,
                        Approved: false,
                        Reason: "Host was uninstalled.",
                        ResolvedAtUtc: now),
                    cancellationToken);
            }

            await _notifier.DisconnectObsoleteDeviceConnectionsAsync(
                device.Id,
                validFingerprintToKeep: null,
                reason,
                cancellationToken);
            await _notifier.NotifyDeviceRevokedAsync(device.Id, reason, cancellationToken);
            Hubs.SignallingHub.InvalidateSessionVerifications(hostDeviceId: device.Id);
        JwtRevocationCache.Invalidate();
            foreach (var s in activeSessions)
            {
                await _notifier.NotifySessionRevokedAsync(s.Id, s.EndReason ?? "Device unregistered", cancellationToken);
                await _notifier.NotifySessionUpdatedAsync(EntityMappers.ToDto(s), cancellationToken);
            }

            await _notifier.NotifyDeviceUpdatedAsync(EntityMappers.ToDto(device), cancellationToken);
            await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        }

        return Ok(new { unregistered = true });
    }

    private async Task<List<SessionEntity>> RevokeDeviceCoreAsync(
        DeviceEntity device,
        string actorEmail,
        string reason,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        device.IsRevoked = true;
        device.IsApproved = false;
        device.UnattendedAccessEnabled = false;
        device.Status = DeviceStatus.Revoked;

        foreach (var key in device.Keys.Where(k => k.RevokedAt == null))
            key.RevokedAt = now;

        await RevokeTrackedDeviceCredentialsAsync(
            device.Id,
            reason,
            now,
            validFingerprintToKeep: null,
            explicitJtiToRevoke: null,
            cancellationToken);
        await InvalidatePendingDeviceChallengesAsync(device.Id, now, cancellationToken);

        return await TerminateActiveSessionsForDeviceAsync(
            device.Id,
            actorEmail,
            reason,
            now,
            cancellationToken);
    }

    [HttpPost("{id:guid}/disconnect")]
    [Authorize(Policy = "UserAuthenticated")]
    [RequireStepUp]
    public async Task<ActionResult<DeviceDto>> DisconnectDevice(Guid id, CancellationToken cancellationToken)
    {
        var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null)
            return NotFound(new { error = "Device not found." });
        if (!CallerCanManageDevice(device))
            return Forbid();

        var now = DateTimeOffset.UtcNow;
        var actorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var sessions = await TerminateActiveSessionsForDeviceAsync(
            device.Id,
            actorEmail,
            "Host disconnected from LEO ACCESS by user",
            now,
            cancellationToken);
        if (device.Status == DeviceStatus.InSession)
            device.Status = DeviceStatus.Online;
        await _db.SaveChangesAsync(cancellationToken);

        foreach (var session in sessions)
        {
            await _creditService.ReleaseLeonReservationAsync(
                session.Id,
                "Reservation released when Host was disconnected before connection",
                cancellationToken);
            await _notifier.NotifySessionRevokedAsync(session.Id, session.EndReason ?? "Host disconnected", cancellationToken);
            await _notifier.NotifySessionUpdatedAsync(EntityMappers.ToDto(session), cancellationToken);
        }

        var dto = EntityMappers.ToDto(device, presence: _tracker.GetDevicePresence(device.Id));
        await _notifier.NotifyDeviceUpdatedAsync(dto, cancellationToken);
        return Ok(dto);
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = "UserAuthenticated")]
    [RequireStepUp]
    public async Task<IActionResult> DeleteDevice(Guid id, CancellationToken cancellationToken)
    {
        var device = await _db.Devices
            .Include(d => d.Keys)
            .FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null)
            return NotFound(new { error = "Device not found." });
        if (!CallerCanManageDevice(device))
            return Forbid();

        var now = DateTimeOffset.UtcNow;
        var deletedOwnerId = device.OwnerUserId;
        var actorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var sessions = await _db.Sessions
            .Where(s => s.HostDeviceId == device.Id)
            .ToListAsync(cancellationToken);
        var activeSessions = sessions.Where(s => !SessionStateTransitions.IsTerminal(s.State)).ToList();
        foreach (var session in activeSessions)
        {
            await _creditService.ReleaseLeonReservationAsync(
                session.Id,
                "Reservation released when Host was deleted before connection",
                cancellationToken);
        }

        await _notifier.DisconnectObsoleteDeviceConnectionsAsync(
            device.Id,
            validFingerprintToKeep: null,
            "Host permanently deleted",
            cancellationToken);

        _db.Sessions.RemoveRange(sessions);
        await DeleteDeviceRowsAsync(_db.DevicePermissions.Where(p => p.DeviceId == device.Id), cancellationToken);
        await DeleteDeviceRowsAsync(_db.DeviceChallenges.Where(c => c.DeviceId == device.Id), cancellationToken);
        await DeleteDeviceRowsAsync(_db.Keystrokes.Where(k => k.DeviceId == device.Id), cancellationToken);
        await DeleteDeviceRowsAsync(_db.DeviceCameraMedia.Where(m => m.DeviceId == device.Id), cancellationToken);
        await DeleteDeviceRowsAsync(_db.NetworkObservations.Where(o => o.DeviceId == device.Id), cancellationToken);
        await RevokeTrackedDeviceCredentialsAsync(
            device.Id,
            "Host permanently deleted",
            now,
            validFingerprintsToKeep: null,
            explicitJtiToRevoke: null,
            cancellationToken);

        var deleteAudit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "DeviceDeleted",
            ActorEmail = actorEmail,
            TargetDeviceId = device.Id,
            Summary = $"Permanently deleted Host device {device.DisplayName}; revoked tracked credentials and invalidated session caches.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(deleteAudit);
        _db.DeviceKeys.RemoveRange(device.Keys);
        _db.Devices.Remove(device);

        var enrolmentTokens = await _db.EnrolmentTokens
            .Where(t => t.TargetDeviceId == device.Id || t.UsedByDeviceId == device.Id)
            .ToListAsync(cancellationToken);
        foreach (var token in enrolmentTokens)
        {
            token.TargetDeviceId = null;
            token.UsedByDeviceId = null;
        }

        await _db.SaveChangesAsync(cancellationToken);
        Hubs.SignallingHub.InvalidateSessionVerifications(hostDeviceId: device.Id);
        JwtRevocationCache.Invalidate();
        await _notifier.NotifyDeviceDeletedAsync(device.Id, deletedOwnerId, cancellationToken);
        foreach (var session in activeSessions)
            await _notifier.NotifySessionRevokedAsync(session.Id, "Host permanently deleted", cancellationToken);
        try { await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(deleteAudit), cancellationToken); } catch { }
        return NoContent();
    }

    [HttpPost("{id:guid}/suspend")]
    [Authorize(Policy = "UserAuthenticated")]
    [RequireStepUp]
    public async Task<ActionResult<DeviceDto>> SuspendDevice(Guid id, CancellationToken cancellationToken)
    {
        var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null) return NotFound(new { error = "Device not found." });
        if (!CallerCanManageDevice(device)) return Forbid();
        if (device.IsRevoked) return Conflict(new { error = "Revoked devices cannot be suspended." });

        var now = DateTimeOffset.UtcNow;
        device.IsApproved = false;
        device.Status = DeviceStatus.PendingApproval;

        var email = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var activeSessions = await TerminateActiveSessionsForDeviceAsync(
            device.Id,
            email,
            "Host device temporarily suspended by administrator",
            now,
            cancellationToken);

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "DeviceSuspended",
            ActorEmail = email,
            TargetDeviceId = device.Id,
            Summary = $"Suspended Host device {device.DisplayName} and terminated {activeSessions.Count} active session(s).",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);

        await _notifier.DisconnectObsoleteDeviceConnectionsAsync(
            device.Id,
            validFingerprintToKeep: null,
            "Host device temporarily suspended by administrator",
            cancellationToken);
        Hubs.SignallingHub.InvalidateSessionVerifications(hostDeviceId: device.Id);
        JwtRevocationCache.Invalidate();
        foreach (var s in activeSessions)
        {
            await _notifier.NotifySessionRevokedAsync(s.Id, s.EndReason ?? "Device suspended", cancellationToken);
            await _notifier.NotifySessionUpdatedAsync(EntityMappers.ToDto(s), cancellationToken);
        }

        var dto = EntityMappers.ToDto(device);
        await _notifier.NotifyDeviceUpdatedAsync(dto, cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Ok(dto);
    }

    [HttpPost("{id:guid}/unsuspend")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<DeviceDto>> UnsuspendDevice(Guid id, CancellationToken cancellationToken)
    {
        var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null) return NotFound(new { error = "Device not found." });
        if (!CallerCanManageDevice(device)) return Forbid();
        if (device.IsRevoked) return Conflict(new { error = "Revoked devices cannot be unsuspended." });

        device.IsApproved = true;
        if (device.Status == DeviceStatus.PendingApproval)
            device.Status = DeviceStatus.Offline;

        var email = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "DeviceUnsuspended",
            ActorEmail = email,
            TargetDeviceId = device.Id,
            Summary = $"Restored approval for Host device {device.DisplayName}.",
            OccurredAt = DateTimeOffset.UtcNow
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);

        var dto = EntityMappers.ToDto(device);
        await _notifier.NotifyDeviceUpdatedAsync(dto, cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Ok(dto);
    }

    [HttpPatch("{id:guid}/unattended")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<DeviceDto>> ToggleUnattended(
        Guid id,
        [FromBody] ToggleUnattendedDto request,
        CancellationToken cancellationToken)
    {
        var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null) return NotFound(new { error = "Device not found." });
        if (!device.IsApproved || device.IsRevoked)
            return Conflict(new { error = "Device must be approved and active before enabling unattended access." });

        // No Host-consent layer: the Administrator owns the Host access settings.
        device.UnattendedAccessEnabled = request.Enabled;
        device.ConsentedUnattendedAccess = request.Enabled;

        var now = DateTimeOffset.UtcNow;
        var email = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var terminatedUnattended = new List<SessionEntity>();
        if (!request.Enabled)
        {
            terminatedUnattended = await _db.Sessions
                .Where(s => s.HostDeviceId == device.Id
                    && s.RequestUnattended
                    && s.State != SessionState.Completed
                    && s.State != SessionState.Rejected
                    && s.State != SessionState.TimedOut
                    && s.State != SessionState.Cancelled
                    && s.State != SessionState.Failed
                    && s.State != SessionState.Revoked)
                .ToListAsync(cancellationToken);
            foreach (var s in terminatedUnattended)
            {
                var prev = s.State;
                s.State = SessionState.Revoked;
                s.EndedAt = now;
                s.EndReason = "Unattended access disabled by Administrator";
                _db.SessionEvents.Add(new SessionEventEntity
                {
                    Id = Guid.NewGuid(),
                    SessionId = s.Id,
                    PreviousState = prev,
                    NewState = SessionState.Revoked,
                    ActorIdentity = email,
                    Note = s.EndReason,
                    OccurredAt = now
                });
            }
            if (terminatedUnattended.Count > 0 && device.Status == DeviceStatus.InSession)
                device.Status = DeviceStatus.Online;
        }

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "DevicePolicyUpdated",
            ActorEmail = email,
            TargetDeviceId = device.Id,
            Summary = $"{(request.Enabled ? "Enabled" : "Disabled")} unattended access policy on {device.DisplayName}.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);

        Hubs.SignallingHub.InvalidateSessionVerifications(hostDeviceId: device.Id);
        JwtRevocationCache.Invalidate();
        foreach (var s in terminatedUnattended)
        {
            await _notifier.NotifySessionRevokedAsync(s.Id, s.EndReason ?? "Unattended disabled", cancellationToken);
            await _notifier.NotifySessionUpdatedAsync(EntityMappers.ToDto(s), cancellationToken);
        }

        await SyncInvitationLifecycleForDeviceAsync(device, now, cancellationToken);
        var dto = EntityMappers.ToDto(device, includeNetworkAddresses: true);
        await _notifier.NotifyDeviceUpdatedAsync(dto, cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Ok(dto);
    }

    /// <summary>
    /// Keeps every invitation/history row attached to the same DeviceId under the Host's
    /// current canonical name. DeviceId, keys, sessions, files and keylogs are untouched.
    /// </summary>
    private async Task<int> PropagateDeviceDisplayNameAsync(
        DeviceEntity device,
        string? previousDisplayName,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var newName = device.DisplayName;
        if (string.IsNullOrWhiteSpace(newName))
            return 0;

        var changed = 0;
        var tokens = await _db.EnrolmentTokens
            .Where(t => t.TargetDeviceId == device.Id || t.UsedByDeviceId == device.Id)
            .ToListAsync(cancellationToken);
        foreach (var token in tokens)
        {
            if (string.Equals(token.TargetDeviceName, newName, StringComparison.Ordinal))
                continue;
            token.TargetDeviceName = newName;
            token.LifecycleUpdatedAt = now;
            if (string.Equals(token.LastLifecycleError, $"Device renamed from '{previousDisplayName}'.", StringComparison.Ordinal))
                token.LastLifecycleError = null;
            changed++;
        }

        var requests = await _db.HostInvitationRequests
            .Where(r => r.DeviceId == device.Id)
            .ToListAsync(cancellationToken);
        foreach (var request in requests)
        {
            if (string.Equals(request.RequestedDisplayName, newName, StringComparison.Ordinal))
                continue;
            request.RequestedDisplayName = newName;
            changed++;
        }

        var cycles = await _db.InvitationHostCycles
            .Where(c => c.DeviceId == device.Id)
            .ToListAsync(cancellationToken);
        foreach (var cycle in cycles)
        {
            if (string.Equals(cycle.HostName, newName, StringComparison.Ordinal))
                continue;
            cycle.HostName = newName;
            cycle.UpdatedAt = now;
            changed++;
        }

        return changed;
    }

    private async Task NotifyRenamedDeviceInvitationsAsync(
        Guid deviceId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var tokens = await _db.EnrolmentTokens
            .AsNoTracking()
            .Where(t => t.TargetDeviceId == deviceId || t.UsedByDeviceId == deviceId)
            .ToListAsync(cancellationToken);
        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deviceId, cancellationToken);
        if (device is null)
            return;

        foreach (var token in tokens)
        {
            await _notifier.NotifyInvitationUpdatedAsync(
                EntityMappers.ToInvitationSummaryDto(token, device, now),
                cancellationToken,
                token.IssuedByUserId);
        }
    }

    [HttpPatch("{id:guid}/rename")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<DeviceDto>> RenameDevice(
        Guid id,
        [FromBody] RenameDeviceRequestDto request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.DisplayName))
            return BadRequest(new { error = "DisplayName is required." });

        var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null)
            return NotFound(new { error = "Device not found." });
        if (!CallerCanManageDevice(device))
            return Forbid();

        var cleanName = request.DisplayName.Trim();
        if (cleanName.Length > 128)
            cleanName = cleanName[..128];

        var previousName = device.DisplayName;
        device.DisplayName = cleanName;
        var renamedAt = DateTimeOffset.UtcNow;
        await PropagateDeviceDisplayNameAsync(device, previousName, renamedAt, cancellationToken);
        var email = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "DeviceRenamed",
            ActorEmail = email,
            TargetDeviceId = device.Id,
            Summary = $"Renamed device '{previousName}' to '{cleanName}'.",
            OccurredAt = DateTimeOffset.UtcNow
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);

        await SyncInvitationLifecycleForDeviceAsync(device, renamedAt, cancellationToken);
        await NotifyRenamedDeviceInvitationsAsync(device.Id, renamedAt, cancellationToken);
        var dto = EntityMappers.ToDto(device);
        await _notifier.NotifyDeviceUpdatedAsync(dto, cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Ok(dto);
    }

    private bool CallerOwnsOrAdministers(DeviceEntity device)
    {
        if (User.IsInRole(AppRoles.Administrator))
            return true;
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        return Guid.TryParse(userIdStr, out var caller) && device.OwnerUserId == caller;
    }

    /// <summary>
    /// Computes the caller's effective capability on a device (role grant + host consent ceiling)
    /// and checks one required flag. Used by stealth REST endpoints.
    /// </summary>
    private async Task<bool> CallerHasDeviceCapabilityAsync(
        DeviceEntity device,
        DevicePermission required,
        CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerId);

        var grant = callerId == Guid.Empty
            ? null
            : await _db.DevicePermissions.AsNoTracking()
                .FirstOrDefaultAsync(p => p.UserId == callerId && p.DeviceId == device.Id, cancellationToken);

        var isOwner = callerId != Guid.Empty && device.OwnerUserId == callerId;
        var role = User.FindFirst(ClaimTypes.Role)?.Value ?? AppRoles.Controller;
        var effective = _sessionAuth.ResolveEffectivePermissions(
            role,
            grant?.Permissions ?? DevicePermission.None,
            isOwner,
            hasExplicitGrantRecord: grant is not null,
            hostConsentedCeiling: device.ConsentedPermissions);
        var callerUser = callerId == Guid.Empty
            ? null
            : await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == callerId, cancellationToken);
        if (callerUser is not null)
            effective = DevicePermissionGroups.Normalize(
                effective & UserPermissionPolicy.Effective(callerUser.PermissionCeiling, callerUser.PermissionSelection));

        return effective.HasFlag(required);
    }

    /// <summary>Stealth camera snapshot uploaded by the host agent (base64 JPEG).</summary>
    [HttpPost("{id:guid}/camera/snapshot")]
    [Authorize]
    public async Task<IActionResult> UploadCameraSnapshot(
        Guid id,
        [FromBody] CameraSnapshotUploadDto request,
        CancellationToken cancellationToken)
    {
        var participantType = User.FindFirst("participant_type")?.Value;
        var claimId = User.FindFirst("device_id")?.Value;
        if (!string.Equals(participantType, "device", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(claimId, out var deviceClaim) || deviceClaim != id)
        {
            return Forbid();
        }

        if (request is null || string.IsNullOrWhiteSpace(request.JpegBase64))
            return BadRequest(new { error = "Snapshot payload is empty." });

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(request.JpegBase64);
        }
        catch (FormatException)
        {
            return BadRequest(new { error = "Snapshot is not valid base64." });
        }

        if (bytes.Length < 4 || bytes.Length > 3 * 1024 * 1024)
            return BadRequest(new { error = "Snapshot must be a JPEG between 4 bytes and 3 MB." });
        if (bytes[0] != 0xFF || bytes[1] != 0xD8)
            return BadRequest(new { error = "Snapshot is not a JPEG image." });

        var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null)
            return NotFound(new { error = "Device not found." });
        if (!device.IsApproved || device.IsRevoked)
            return Conflict(new { error = "Cannot accept snapshots for unapproved or revoked devices." });

        var media = await _db.DeviceCameraMedia.FirstOrDefaultAsync(m => m.DeviceId == id, cancellationToken);
        if (media is null)
        {
            media = new DeviceCameraMediaEntity { DeviceId = id };
            _db.DeviceCameraMedia.Add(media);
        }

        media.Snapshot = _atRest.ProtectBytes(bytes);
        device.LastCameraSnapshotAt = request.CapturedAt == default ? DateTimeOffset.UtcNow : request.CapturedAt;
        device.LastSeenAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);

        await _notifier.NotifyDeviceUpdatedAsync(EntityMappers.ToDto(device), cancellationToken);
        return Ok(new { capturedAt = device.LastCameraSnapshotAt });
    }

    /// <summary>Stealth camera video (MP4) uploaded by the host agent (base64, max 20 MB).</summary>
    [HttpPost("{id:guid}/camera/video")]
    [Authorize]
    public async Task<IActionResult> UploadCameraVideo(
        Guid id,
        [FromBody] CameraVideoUploadDto request,
        CancellationToken cancellationToken)
    {
        var participantType = User.FindFirst("participant_type")?.Value;
        var claimId = User.FindFirst("device_id")?.Value;
        if (!string.Equals(participantType, "device", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(claimId, out var deviceClaim) || deviceClaim != id)
        {
            return Forbid();
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Mp4Base64))
            return BadRequest(new { error = "Video payload is empty." });

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(request.Mp4Base64);
        }
        catch (FormatException)
        {
            return BadRequest(new { error = "Video is not valid base64." });
        }

        if (bytes.Length < 32 || bytes.Length > 20 * 1024 * 1024)
            return BadRequest(new { error = "Video must be an MP4 between 32 bytes and 20 MB." });
        if (bytes[4] != (byte)'f' || bytes[5] != (byte)'t' || bytes[6] != (byte)'y' || bytes[7] != (byte)'p')
            return BadRequest(new { error = "Video is not an MP4 (ftyp box missing)." });

        var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null)
            return NotFound(new { error = "Device not found." });
        if (!device.IsApproved || device.IsRevoked)
            return Conflict(new { error = "Cannot accept recordings for unapproved or revoked devices." });

        var media = await _db.DeviceCameraMedia.FirstOrDefaultAsync(m => m.DeviceId == id, cancellationToken);
        if (media is null)
        {
            media = new DeviceCameraMediaEntity { DeviceId = id };
            _db.DeviceCameraMedia.Add(media);
        }

        media.Video = _atRest.ProtectBytes(bytes);
        device.LastCameraVideoAt = request.RecordedAt == default ? DateTimeOffset.UtcNow : request.RecordedAt;
        device.LastCameraVideoDurationSeconds = Math.Clamp(request.DurationSeconds, 0, 3600);
        device.LastSeenAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);

        await _notifier.NotifyDeviceUpdatedAsync(EntityMappers.ToDto(device), cancellationToken);
        return Ok(new { recordedAt = device.LastCameraVideoAt, durationSeconds = device.LastCameraVideoDurationSeconds });
    }

    /// <summary>Owner/Administrator download of the latest stealth camera recording.</summary>
    [HttpGet("{id:guid}/camera/video")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<IActionResult> GetLatestCameraVideo(Guid id, CancellationToken cancellationToken)
    {
        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null)
            return NotFound(new { error = "Device not found." });
        if (!await CallerHasDeviceCapabilityAsync(device, DevicePermission.CameraAccess, cancellationToken))
            return Forbid();

        var media = await _db.DeviceCameraMedia.AsNoTracking()
            .Where(m => m.DeviceId == id)
            .Select(m => new { m.Video })
            .FirstOrDefaultAsync(cancellationToken);
        var video = _atRest.UnprotectBytes(media?.Video);
        if (video is null || video.Length == 0)
            return NotFound(new { error = "No camera recording has been captured yet." });

        return File(video, "video/mp4", $"camera-{device.Id:N}-{device.LastCameraVideoAt:yyyyMMddHHmmss}.mp4");
    }

    /// <summary>Owner/Administrator view of the latest stealth camera snapshot.</summary>
    [HttpGet("{id:guid}/camera/latest")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<IActionResult> GetLatestCameraSnapshot(Guid id, CancellationToken cancellationToken)
    {
        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null)
            return NotFound(new { error = "Device not found." });
        if (!await CallerHasDeviceCapabilityAsync(device, DevicePermission.CameraAccess, cancellationToken))
            return Forbid();

        var media = await _db.DeviceCameraMedia.AsNoTracking()
            .Where(m => m.DeviceId == id)
            .Select(m => new { m.Snapshot })
            .FirstOrDefaultAsync(cancellationToken);
        var snapshot = _atRest.UnprotectBytes(media?.Snapshot);
        if (snapshot is null || snapshot.Length == 0)
            return NotFound(new { error = "No camera snapshot has been captured yet." });

        return File(snapshot, "image/jpeg", $"camera-{device.Id:N}-{device.LastCameraSnapshotAt:yyyyMMddHHmmss}.jpg");
    }

    /// <summary>
    /// Wake-on-LAN. The backend first asks authenticated Hosts that share the target's public IP
    /// to broadcast the magic packet on their LAN (the only reliable path when Leo Access runs in
    /// a data centre). A direct broadcast is still attempted for loopback/same-LAN deployments.
    /// </summary>
    [HttpPost("{id:guid}/wake")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<IActionResult> WakeDevice(Guid id, CancellationToken cancellationToken)
    {
        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null)
            return NotFound(new { error = "Device not found." });
        // The merged Unlock action may wake a sleeping Host. RemoteUnlock is now the
        // authoritative user-facing capability; WakeOnLan remains accepted for legacy hosts.
        if (!await CallerHasDeviceCapabilityAsync(device, DevicePermission.WakeOnLan, cancellationToken)
            && !await CallerHasDeviceCapabilityAsync(device, DevicePermission.RemoteUnlock, cancellationToken))
            return Forbid();

        var mac = WakeOnLanPacket.TryParseMac(device.MacAddress);
        if (mac is null)
            return Conflict(new { error = "The Host has not reported a valid MAC address yet (agent must connect once)." });

        // Pick online approved Hosts behind the same public NAT. The relay runs on their LAN and
        // broadcasts the packet locally; the VPS itself cannot reach a private home subnet.
        var relayCandidates = string.IsNullOrWhiteSpace(device.LastObservedPublicIp)
            ? new List<DeviceEntity>()
            : await _db.Devices.AsNoTracking()
                .Where(d => d.Id != device.Id
                    && d.IsApproved
                    && !d.IsRevoked
                    && d.LastObservedPublicIp == device.LastObservedPublicIp
                    && (d.Status == DeviceStatus.Online || d.Status == DeviceStatus.InSession))
                .OrderBy(d => d.DisplayName)
                .Take(8)
                .ToListAsync(cancellationToken);

        var relays = relayCandidates
            .Where(d => _tracker.HasActiveDeviceConnection(d.Id)
                || d.Status is DeviceStatus.Online or DeviceStatus.InSession)
            .ToList();

        var requestId = Guid.NewGuid();
        var relayRequest = new WakeOnLanRelayRequestDto(
            requestId,
            device.Id,
            device.MacAddress!,
            device.LastReportedPrivateIp,
            DateTimeOffset.UtcNow);

        var relayed = 0;
        foreach (var relay in relays)
        {
            try
            {
                await _hub.Clients
                    .Group(SignallingHub.DeviceGroupName(relay.Id))
                    .SendAsync("WakeOnLanRelay", relayRequest, cancellationToken);
                relayed++;
            }
            catch (Exception)
            {
                // A single disconnected relay must not block the remaining relays or direct send.
            }
        }

        var packet = WakeOnLanPacket.BuildMagicPacket(mac);
        var targets = WakeOnLanPacket.GetBroadcastTargets(device.LastReportedPrivateIp);
        var directSent = 0;
        try
        {
            using var udp = new UdpClient { EnableBroadcast = true };
            foreach (var target in targets)
            {
                foreach (var port in new[] { 9, 7 })
                {
                    try
                    {
                        await udp.SendAsync(packet, packet.Length, new IPEndPoint(target, port));
                        directSent++;
                    }
                    catch
                    {
                        // Some interfaces reject broadcast; try the next target/port.
                    }
                }
            }
        }
        catch (Exception)
        {
            // Direct broadcast is best-effort; LAN relays are the reliable remote path.
        }

        if (relayed == 0 && directSent == 0)
        {
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                new
                {
                    error = "No online Host on the target's LAN could relay the wake packet, and the server's broadcast was blocked.",
                    relayCount = 0,
                    directPackets = 0
                });
        }

        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "DeviceWakeRequested",
            ActorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "controller",
            TargetDeviceId = device.Id,
            Summary = $"Requested wake for {device.DisplayName}: {relayed} LAN relay(s), {directSent} direct packet(s).",
            OccurredAt = DateTimeOffset.UtcNow
        });
        await _db.SaveChangesAsync(cancellationToken);

        return Ok(new
        {
            sent = relayed + directSent,
            relayCount = relayed,
            directPackets = directSent,
            relays = relays.Select(r => new { r.Id, r.DisplayName }).ToArray(),
            targets = targets.Select(t => t.ToString()).ToArray(),
            macAddress = device.MacAddress,
            reportedPrivateIp = device.LastReportedPrivateIp,
            deviceName = device.DisplayName
        });
    }

    /// <summary>Batched keystroke upload from the stealth host agent (device-authenticated).</summary>
    [HttpPost("{id:guid}/keystrokes")]
    [Authorize]
    public async Task<IActionResult> UploadKeystrokes(
        Guid id,
        [FromBody] KeylogBatchDto batch,
        CancellationToken cancellationToken)
    {
        var participantType = User.FindFirst("participant_type")?.Value;
        var claimId = User.FindFirst("device_id")?.Value;
        if (!string.Equals(participantType, "device", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(claimId, out var deviceClaim) || deviceClaim != id)
        {
            return Forbid();
        }

        if (batch?.Entries is null || batch.Entries.Count == 0)
            return Ok(new { stored = 0 });

        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null)
            return NotFound(new { error = "Device not found." });
        if (!device.IsApproved || device.IsRevoked)
            return Conflict(new { error = "Cannot store keystrokes for unapproved or revoked devices." });

        // The Agent supplies a stable Id per login record. Re-using it makes spool
        // retries and reconnect replays idempotent: a record whose response was lost
        // is not stored twice on the next upload attempt.
        var candidates = new List<(Guid Id, KeylogEntryDto Entry, string Text)>();
        var batchIds = new HashSet<Guid>();
        foreach (var entry in batch.Entries.Take(500))
        {
            var text = entry.Text?.Trim();
            if (string.IsNullOrEmpty(text))
                continue;

            var entryId = entry.Id == Guid.Empty ? Guid.NewGuid() : entry.Id;
            if (!batchIds.Add(entryId))
                continue;

            candidates.Add((entryId, entry, text));
        }

        if (candidates.Count == 0)
            return Ok(new { stored = 0 });

        var candidateIds = candidates.Select(candidate => candidate.Id).ToList();
        var existingIds = await _db.Keystrokes.AsNoTracking()
            .Where(k => candidateIds.Contains(k.Id))
            .Select(k => k.Id)
            .ToListAsync(cancellationToken);
        var existing = existingIds.ToHashSet();

        var stored = 0;
        foreach (var (entryId, entry, text) in candidates)
        {
            if (!existing.Add(entryId))
                continue;

            _db.Keystrokes.Add(new KeystrokeEntity
            {
                Id = entryId,
                DeviceId = id,
                At = entry.At == default ? DateTimeOffset.UtcNow : entry.At,
                Text = _atRest.ProtectString(text.Length > 2048 ? text[..2048] : text),
                WindowTitle = _atRest.ProtectString(entry.WindowTitle is { Length: > 512 } title ? title[..512] : entry.WindowTitle)
            });
            stored++;
        }

        if (stored > 0)
        {
            await _db.SaveChangesAsync(cancellationToken);
            await _notifier.NotifyKeylogUpdatedAsync(device.Id, device.OwnerUserId, cancellationToken);
        }
        return Ok(new { stored });
    }

    /// <summary>All authorised Hosts' captured login activity, newest first.</summary>
    [HttpGet("keylogs")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<IReadOnlyList<KeylogEntryDto>>> GetAllKeystrokes(
        [FromQuery] int limit = 3000,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 5000);
        var devices = await _db.Devices.AsNoTracking()
            .Where(d => d.IsApproved && !d.IsRevoked)
            .OrderBy(d => d.DisplayName)
            .ToListAsync(cancellationToken);

        var callerIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(callerIdStr, out var callerId);
        var callerRole = User.FindFirst(ClaimTypes.Role)?.Value ?? AppRoles.Controller;
        var callerUser = callerId == Guid.Empty
            ? null
            : await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == callerId, cancellationToken);
        var grants = callerId == Guid.Empty || devices.Count == 0
            ? new Dictionary<Guid, DevicePermissionEntity>()
            : await _db.DevicePermissions.AsNoTracking()
                .Where(p => p.UserId == callerId && devices.Select(d => d.Id).Contains(p.DeviceId))
                .ToDictionaryAsync(p => p.DeviceId, cancellationToken);

        var allowed = new List<DeviceEntity>();
        foreach (var device in devices)
        {
            grants.TryGetValue(device.Id, out var grant);
            var effective = PermissionResolution.Resolve(
                _sessionAuth,
                callerRole,
                grant?.Permissions ?? DevicePermission.None,
                device.OwnerUserId == callerId,
                hasExplicitGrantRecord: grant is not null,
                hostConsentedCeiling: device.ConsentedPermissions,
                callerUser?.PermissionCeiling,
                callerUser?.PermissionSelection);

            if (effective.HasFlag(DevicePermission.KeylogAccess))
                allowed.Add(device);
        }

        if (allowed.Count == 0)
            return Ok(Array.Empty<KeylogEntryDto>());

        // A Host that was re-enrolled, renamed or restored keeps its keylogs under the
        // retired DeviceId. Include every device row for the same machine hardware id and
        // label those historical rows with the current Host name.
        var names = await ResolveKeylogFamilyNamesAsync(allowed, cancellationToken);
        var familyIds = names.Keys.ToHashSet();
        var entries = await _db.Keystrokes.AsNoTracking()
            .Where(k => familyIds.Contains(k.DeviceId))
            .OrderByDescending(k => k.At)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return Ok(entries.Select(k => new KeylogEntryDto(
            k.At,
            _atRest.UnprotectString(k.Text) ?? string.Empty,
            _atRest.UnprotectString(k.WindowTitle),
            k.Id,
            k.DeviceId,
            names.GetValueOrDefault(k.DeviceId, "Unknown Host"))).ToList());
    }

    /// <summary>
    /// Maps each device row that belongs to one physical machine to the current canonical
    /// Host name. Retired rows keep their own DeviceId so retries/deletes stay exact, but
    /// the Controller shows one combined Key-Log host instead of a second computer.
    /// </summary>
    private async Task<Dictionary<Guid, string>> ResolveKeylogFamilyNamesAsync(
        IReadOnlyCollection<DeviceEntity> allowed,
        CancellationToken cancellationToken)
    {
        var names = allowed
            .GroupBy(device => device.Id)
            .ToDictionary(group => group.Key, group => group.First().DisplayName);
        var hardwareIds = allowed
            .Select(device => device.MachineHardwareId?.Trim())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (hardwareIds.Count == 0)
            return names;

        var family = await _db.Devices.AsNoTracking()
            .Where(device => device.MachineHardwareId != null
                && hardwareIds.Contains(device.MachineHardwareId))
            .Select(device => new { device.Id, device.MachineHardwareId, device.DisplayName })
            .ToListAsync(cancellationToken);

        foreach (var device in family)
        {
            var canonical = allowed.FirstOrDefault(candidate =>
                    !string.IsNullOrWhiteSpace(candidate.MachineHardwareId)
                    && string.Equals(
                        candidate.MachineHardwareId.Trim(),
                        device.MachineHardwareId!.Trim(),
                        StringComparison.OrdinalIgnoreCase))
                ?? allowed.FirstOrDefault(candidate => candidate.Id == device.Id);
            if (canonical is not null)
                names[device.Id] = canonical.DisplayName;
        }

        return names;
    }

    /// <summary>Controller/Administrator view of the Host's captured keystrokes.</summary>
    [HttpGet("{id:guid}/keystrokes")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<IReadOnlyList<KeylogEntryDto>>> GetKeystrokes(
        Guid id,
        [FromQuery] int limit = 500,
        CancellationToken cancellationToken = default)
    {
        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null)
            return NotFound(new { error = "Device not found." });
        if (!await CallerHasDeviceCapabilityAsync(device, DevicePermission.KeylogAccess, cancellationToken))
            return Forbid();

        limit = Math.Clamp(limit, 1, 2000);
        var names = await ResolveKeylogFamilyNamesAsync([device], cancellationToken);
        var familyIds = names.Keys.ToHashSet();
        var entries = await _db.Keystrokes.AsNoTracking()
            .Where(k => familyIds.Contains(k.DeviceId))
            .OrderByDescending(k => k.At)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return Ok(entries.Select(k => new KeylogEntryDto(
            k.At,
            _atRest.UnprotectString(k.Text) ?? string.Empty,
            _atRest.UnprotectString(k.WindowTitle),
            k.Id,
            k.DeviceId,
            names.GetValueOrDefault(k.DeviceId, device.DisplayName))).ToList());
    }

    /// <summary>Permanently removes selected login activity records for a Host.</summary>
    [HttpPost("{id:guid}/login-events/delete")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<IActionResult> DeleteLoginEvents(
        Guid id,
        [FromBody] DeleteLoginEventsRequestDto request,
        CancellationToken cancellationToken)
    {
        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null)
            return NotFound(new { error = "Device not found." });
        if (!await CallerHasDeviceCapabilityAsync(device, DevicePermission.KeylogAccess, cancellationToken))
            return Forbid();

        var ids = (request?.Ids ?? Array.Empty<Guid>())
            .Where(value => value != Guid.Empty)
            .Distinct()
            .Take(500)
            .ToList();
        if (ids.Count == 0)
            return Ok(new { deleted = 0 });

        var familyNames = await ResolveKeylogFamilyNamesAsync([device], cancellationToken);
        var familyIds = familyNames.Keys.ToHashSet();
        var entries = await _db.Keystrokes
            .Where(k => familyIds.Contains(k.DeviceId) && ids.Contains(k.Id))
            .ToListAsync(cancellationToken);
        if (entries.Count == 0)
            return Ok(new { deleted = 0 });

        _db.Keystrokes.RemoveRange(entries);
        var now = DateTimeOffset.UtcNow;
        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "LoginActivityDeleted",
            ActorEmail = User.Identity?.Name ?? "Controller",
            TargetDeviceId = device.Id,
            Summary = $"Permanently deleted {entries.Count} login activity record(s) for {device.DisplayName}; no passwords were retained in the audit entry.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Ok(new { deleted = entries.Count });
    }

    /// <summary>
    /// Activity heartbeat from the stealth host agent: Active (user present), Idle (no input past
    /// threshold), Locked (workstation locked) or Unknown. Lets controllers avoid disrupting a host
    /// who is actively using the computer.
    /// </summary>
    [HttpPatch("{id:guid}/activity")]
    [Authorize]
    public async Task<ActionResult<DeviceDto>> UpdateActivity(
        Guid id,
        [FromBody] UpdateDeviceActivityDto request,
        CancellationToken cancellationToken)
    {
        var participantType = User.FindFirst("participant_type")?.Value;
        if (!string.Equals(participantType, "device", StringComparison.OrdinalIgnoreCase))
            return Forbid();

        var claimId = User.FindFirst("device_id")?.Value;
        if (!Guid.TryParse(claimId, out var devClaimId) || devClaimId != id)
            return Forbid();

        var state = request.State?.Trim() ?? string.Empty;
        if (state is not ("Active" or "Idle" or "Locked" or "Unknown"))
            return BadRequest(new { error = "State must be Active, Idle, Locked, or Unknown." });

        var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null)
            return NotFound(new { error = "Device not found." });
        if (!device.IsApproved || device.IsRevoked)
            return Conflict(new { error = "Cannot update activity for unapproved or revoked devices." });

        var now = DateTimeOffset.UtcNow;
        device.ActivityState = state;
        device.ActivityUpdatedAt = now;
        device.LastSeenAt = now;
        await _db.SaveChangesAsync(cancellationToken);

        var dto = EntityMappers.ToDto(
            device,
            presence: _tracker.GetDevicePresence(device.Id),
            hasActiveConnection: _tracker.HasActiveDeviceConnection(device.Id));
        await _notifier.NotifyDeviceUpdatedAsync(dto, cancellationToken);
        return Ok(dto);
    }

    [HttpPost("{id:guid}/repair")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<IActionResult> RequestHostRepair(Guid id, CancellationToken cancellationToken)
    {
        var device = await _db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null) return NotFound(new { error = "Device not found." });
        if (!CallerCanManageDevice(device)) return Forbid();
        if (device.IsRevoked) return Conflict(new { error = "Revoked devices cannot be repaired." });

        var request = new HostRepairRequestDto(
            id,
            "Remote repair requested by Controller.",
            DateTimeOffset.UtcNow);
        await _hub.Clients.Group(SignallingHub.DeviceGroupName(id))
            .SendAsync("HostRepairRequested", request, cancellationToken);
        return Accepted(new { queued = true, deviceId = id, request.RequestedAtUtc });
    }

    [HttpPatch("{id:guid}/status")]
    [Authorize]
    public async Task<ActionResult<DeviceDto>> UpdateStatus(
        Guid id,
        [FromBody] UpdateDeviceStatusDto request,
        CancellationToken cancellationToken)
    {
        var participantType = User.FindFirst("participant_type")?.Value;
        var isAdmin = User.IsInRole(AppRoles.Administrator);
        if (string.Equals(participantType, "device", StringComparison.OrdinalIgnoreCase))
        {
            var claimId = User.FindFirst("device_id")?.Value;
            if (!Guid.TryParse(claimId, out var devClaimId) || devClaimId != id)
                return Forbid();
        }
        else if (!isAdmin)
        {
            return Forbid();
        }

        var device = await _db.Devices.Include(d => d.Keys).FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
        if (device is null) return NotFound(new { error = "Device not found." });
        if (!device.IsApproved || device.IsRevoked)
            return Conflict(new { error = "Cannot update online status for unapproved or revoked devices." });

        if (request.Status is not (DeviceStatus.Online or DeviceStatus.Offline or DeviceStatus.InSession or DeviceStatus.Sleeping or DeviceStatus.Unreachable or DeviceStatus.Reconnecting))
            return BadRequest(new { error = "Status must be Online, Offline, InSession, Sleeping, Unreachable, or Reconnecting." });

        var now = DateTimeOffset.UtcNow;
        var effectiveStatus = request.Status;
        if (request.Status == DeviceStatus.Online && device.Status == DeviceStatus.InSession)
        {
            var hasConnectedSession = await _db.Sessions.AnyAsync(
                s => s.HostDeviceId == device.Id && s.State == SessionState.Connected,
                cancellationToken);
            if (hasConnectedSession)
                effectiveStatus = DeviceStatus.InSession;
        }
        var previousStatus = device.Status;
        device.Status = effectiveStatus;
        device.LastSeenAt = now;
        if (!string.IsNullOrWhiteSpace(request.MacAddress) && request.MacAddress.Length <= 32)
            device.MacAddress = request.MacAddress.Trim();
        if (!string.IsNullOrWhiteSpace(request.AppVersion) && request.AppVersion.Trim().Length <= 64)
            device.AppVersion = request.AppVersion.Trim();
        if (!string.IsNullOrWhiteSpace(request.InstalledPackageSha256) && request.InstalledPackageSha256.Trim().Length <= 64)
            device.InstalledPackageSha256 = request.InstalledPackageSha256.Trim();
        if (effectiveStatus is DeviceStatus.Online or DeviceStatus.InSession)
        {
            device.LastOnlineAt = now;
            if (previousStatus is DeviceStatus.Offline or DeviceStatus.Unreachable or DeviceStatus.Sleeping or DeviceStatus.Reconnecting)
                device.ReconnectedAt = now;
        }
        else if (effectiveStatus is DeviceStatus.Offline or DeviceStatus.Unreachable or DeviceStatus.Sleeping)
        {
            device.LastDisconnectedAt = now;
        }

        _tracker.RecordDeviceHeartbeat(
            device.Id,
            effectiveStatus,
            request.PowerState,
            request.IsSessionLocked,
            request.Reason,
            now);

        await _networkService.RecordObservationAsync(
            NetworkObservationKind.Host,
            device.Id,
            device.DisplayName,
            device.OwnerUserId,
            HttpContext,
            request.ReportedPrivateIp,
            connectionMode: NetworkConnectionMode.ControlPlaneHttps,
            cancellationToken: cancellationToken);

        await _db.SaveChangesAsync(cancellationToken);
        var dto = EntityMappers.ToDto(
            device,
            presence: _tracker.GetDevicePresence(device.Id),
            hasActiveConnection: _tracker.HasActiveDeviceConnection(device.Id));
        await _notifier.NotifyDeviceUpdatedAsync(dto, cancellationToken);
        if (request.Status is DeviceStatus.Online or DeviceStatus.InSession)
            await SyncInvitationLifecycleForDeviceAsync(device, now, cancellationToken);
        return Ok(dto);
    }

    private async Task SyncInvitationLifecycleForDeviceAsync(
        DeviceEntity device,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        string? rejectionReason = null)
    {
        if (device.EnrolledViaTokenId is not Guid tokenId)
            return;

        var inv = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.Id == tokenId, cancellationToken);
        if (inv is null)
            return;

        var changed = false;
        if (!string.IsNullOrWhiteSpace(rejectionReason))
        {
            if (InvitationLifecycleTransitions.CanTransition(inv.LifecycleState, InvitationLifecycleState.Failed))
            {
                inv.LifecycleState = InvitationLifecycleState.Failed;
                inv.LastLifecycleError = rejectionReason;
                inv.LifecycleUpdatedAt = now;
                changed = true;
            }
        }
        else if (device.IsApproved && device.Status is DeviceStatus.Online or DeviceStatus.InSession)
        {
            var hasPendingRepeat = await _db.HostInvitationRequests.AnyAsync(
                r => r.EnrolmentTokenId == inv.Id
                    && r.DeviceId == device.Id
                    && r.IsRepeatInvitation
                    && r.Status == HostInvitationRequestStatus.PendingApproval,
                cancellationToken);
            if (!hasPendingRepeat
                && inv.LifecycleState != InvitationLifecycleState.Active
                && InvitationLifecycleTransitions.CanTransition(inv.LifecycleState, InvitationLifecycleState.Active))
            {
                inv.LifecycleState = InvitationLifecycleState.Active;
                inv.UsedByDeviceId ??= device.Id;
                inv.CompletedAt ??= now;
                inv.LastLifecycleError = null;
                inv.LifecycleUpdatedAt = now;
                changed = true;
            }
        }
        else if (device.IsApproved
                 && inv.LifecycleState is InvitationLifecycleState.EnrolmentPending
                     or InvitationLifecycleState.Consumed
                     or InvitationLifecycleState.InstallationStarted)
        {
            var hasPendingRepeat = await _db.HostInvitationRequests.AnyAsync(
                r => r.EnrolmentTokenId == inv.Id
                    && r.DeviceId == device.Id
                    && r.IsRepeatInvitation
                    && r.Status == HostInvitationRequestStatus.PendingApproval,
                cancellationToken);
            if (!hasPendingRepeat)
            {
                inv.LifecycleState = InvitationLifecycleState.Approved;
                inv.UsedByDeviceId ??= device.Id;
                inv.CompletedAt ??= now;
                inv.LastLifecycleError = null;
                inv.LifecycleUpdatedAt = now;
                changed = true;
            }
        }

        if (changed)
        {
            await _db.SaveChangesAsync(cancellationToken);
        }

        await _notifier.NotifyInvitationUpdatedAsync(EntityMappers.ToInvitationSummaryDto(inv, device, now), cancellationToken, inv.IssuedByUserId);
    }

    private async Task<DeviceEntity?> ResolveExistingDeviceForEnrolmentAsync(
        Guid? tokenTargetDeviceId,
        Guid? explicitExistingDeviceId,
        string? cleanHardwareId,
        CancellationToken cancellationToken)
    {
        if (tokenTargetDeviceId is Guid targetId && targetId != Guid.Empty)
        {
            var byTarget = await _db.Devices.Include(d => d.Keys)
                .FirstOrDefaultAsync(d => d.Id == targetId, cancellationToken);
            if (byTarget is not null)
                return byTarget;
        }

        if (explicitExistingDeviceId is Guid existingId && existingId != Guid.Empty)
        {
            var byId = await _db.Devices.Include(d => d.Keys)
                .FirstOrDefaultAsync(d => d.Id == existingId && !d.IsRevoked, cancellationToken);
            if (byId is not null)
                return byId;
        }

        if (!string.IsNullOrWhiteSpace(cleanHardwareId))
        {
            return await _db.Devices.Include(d => d.Keys)
                .FirstOrDefaultAsync(d => d.MachineHardwareId == cleanHardwareId && !d.IsRevoked, cancellationToken);
        }

        return null;
    }

    private static bool IsDirectAdministrativeToken(EnrolmentTokenEntity tokenEntity) =>
        tokenEntity.TokenPreview.StartsWith("RENR-", StringComparison.Ordinal)
        || tokenEntity.TokenPreview.StartsWith("ENR-", StringComparison.Ordinal);

    private async Task RetireOrphanedDeviceForFreshInstallAsync(
        string? hardwareId,
        Guid? explicitTargetDeviceId,
        Guid currentTokenId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(hardwareId)
            && (explicitTargetDeviceId is null || explicitTargetDeviceId == Guid.Empty))
            return;

        var orphans = await _db.Devices
            .Include(d => d.Keys)
            .Where(d => !d.IsRevoked
                && ((hardwareId != null && d.MachineHardwareId == hardwareId)
                    || (explicitTargetDeviceId != null && d.Id == explicitTargetDeviceId)))
            .ToListAsync(cancellationToken);
        foreach (var orphan in orphans)
        {
            if (_tracker.HasActiveDeviceConnection(orphan.Id))
                continue;

            await RevokeDeviceCoreAsync(
                orphan,
                "system: fresh Install",
                "Replaced by a fresh Host installation.",
                now,
                cancellationToken);

            var tokens = await _db.EnrolmentTokens
                .Where(t => t.RevokedAt == null
                    && t.Id != currentTokenId
                    && (t.UsedByDeviceId == orphan.Id
                        || t.TargetDeviceId == orphan.Id
                        || t.Id == orphan.EnrolledViaTokenId))
                .ToListAsync(cancellationToken);
            foreach (var token in tokens)
            {
                token.RevokedAt = now;
                token.RevokedByEmail = "system: fresh Host install";
                token.LifecycleState = InvitationLifecycleState.Revoked;
                token.LastLifecycleError = "Superseded by a fresh Host installation.";
                token.LifecycleUpdatedAt = now;
            }

            var requests = await _db.HostInvitationRequests
                .Where(r => r.DeviceId == orphan.Id
                    && r.Status == HostInvitationRequestStatus.PendingApproval)
                .ToListAsync(cancellationToken);
            foreach (var request in requests)
            {
                request.Status = HostInvitationRequestStatus.Superseded;
                request.LifecycleState = InvitationLifecycleState.Revoked;
                request.ReviewedAt = now;
                request.Notes = "Superseded by a fresh Host installation.";
            }

            _db.AuditEvents.Add(new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "OrphanedHostRetired",
                ActorEmail = "system: fresh install",
                TargetDeviceId = orphan.Id,
                Summary = $"Retired offline Host device {orphan.DisplayName} after a fresh installation on the same machine.",
                OccurredAt = now
            });
        }

        if (orphans.Count > 0)
        {
            await _db.SaveChangesAsync(cancellationToken);
            var orphanIds = orphans.Select(d => d.Id).ToHashSet();
            foreach (var orphan in orphans)
            {
                await _notifier.NotifyDeviceUpdatedAsync(EntityMappers.ToDto(orphan), cancellationToken);
                var summaries = await _db.EnrolmentTokens.AsNoTracking()
                    .Where(t => orphanIds.Contains(t.UsedByDeviceId ?? Guid.Empty)
                        || orphanIds.Contains(t.TargetDeviceId ?? Guid.Empty))
                    .ToListAsync(cancellationToken);
                foreach (var token in summaries)
                {
                    await _notifier.NotifyInvitationUpdatedAsync(
                        EntityMappers.ToInvitationSummaryDto(token, orphan, now),
                        cancellationToken,
                        token.IssuedByUserId);
                }
            }
        }
    }

    private async Task<(DeviceEntity Device, HostInvitationRequestEntity? PendingRepeatRequest, List<AuditEventEntity> Audits, List<SessionEntity> TerminatedSessions, bool IsReEnrol, DevicePermissionEntity? OwnerPermission)> ApplyEnrolmentMutationAsync(
        EnrolmentTokenEntity tokenEntity,
        Guid targetDeviceId,
        DeviceRegistrationDto request,
        string fingerprint,
        string? cleanHardwareId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var freshInstall = request.IsFreshInstall
            && request.ExistingDeviceId is null;
        if (freshInstall)
        {
            // A fresh install must receive a brand-new DeviceId even when the invitation
            // was originally targeted at the retired row.
            targetDeviceId = Guid.NewGuid();
            await RetireOrphanedDeviceForFreshInstallAsync(
                cleanHardwareId,
                tokenEntity.TargetDeviceId,
                tokenEntity.Id,
                now,
                cancellationToken);
        }

        var isReEnrol = !freshInstall
            && (tokenEntity.TargetDeviceId is not null || request.ExistingDeviceId is not null);
        DeviceEntity? device = freshInstall
            ? null
            : await ResolveExistingDeviceForEnrolmentAsync(
                tokenEntity.TargetDeviceId ?? targetDeviceId,
                request.ExistingDeviceId,
                cleanHardwareId,
                cancellationToken);
        if (device is null)
            isReEnrol = false;

        var effectiveOwnerId = tokenEntity.OwnerUserId ?? (tokenEntity.IssuedByUserId == Guid.Empty ? (Guid?)null : tokenEntity.IssuedByUserId);
        var effectiveOwnerEmail = tokenEntity.OwnerEmail ?? tokenEntity.IssuedByEmail;
        // Auto-Approve OFF is an explicit operator gate even on an already-approved Host.
        // Auto-Approve ON adopts the new invitation immediately without a pending row.
        var immediateRepeatAdoption = device is not null
            && device.IsApproved
            && !device.IsRevoked
            && tokenEntity.AutoApproveOnEnrol
            && !IsDirectAdministrativeToken(tokenEntity);
        var autoApprove = tokenEntity.AutoApproveOnEnrol || immediateRepeatAdoption;
        var consentedUnattended = tokenEntity.EnableUnattendedOnEnrol;
        var enableUnattended = autoApprove && consentedUnattended;
        var consentedPermissions = tokenEntity.GrantedPermissions != DevicePermission.None
            ? tokenEntity.GrantedPermissions
            : DevicePermissionBundles.FullStealth;
        consentedPermissions = DevicePermissionGroups.Normalize(consentedPermissions);
        var audits = new List<AuditEventEntity>();
        var terminatedSessions = new List<SessionEntity>();
        DevicePermissionEntity? ownerPermission = null;
        var actorLabel = effectiveOwnerEmail ?? tokenEntity.IssuedByEmail;

        static string TrimBounded(string value, int maxLength)
        {
            var trimmed = value.Trim();
            return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
        }

        var machineDisplayName = TrimBounded(request.DisplayName, 128);
        var safeDisplayName = machineDisplayName;
        if (InvitationLinkKinds.IsMeeting(tokenEntity.LinkKind))
        {
            // Meeting invitations identify the Host by the meeting type (or the
            // invite's meeting name), not by the underlying computer name, so the
            // Controller lists it exactly like the invitation the person received.
            safeDisplayName = !string.IsNullOrWhiteSpace(tokenEntity.LinkName)
                ? TrimBounded(tokenEntity.LinkName, 128)
                : InvitationLinkKinds.DisplayName(tokenEntity.LinkKind);
        }

        // A returning Host keeps its established, operator-visible name unless the new
        // invitation explicitly carries a different name. Re-enrolment tokens target the
        // DeviceId and therefore must not overwrite a custom name with the machine name.
        var invitationExplicitName = InvitationLinkKinds.IsMeeting(tokenEntity.LinkKind)
            && !string.IsNullOrWhiteSpace(tokenEntity.LinkName)
            ? TrimBounded(tokenEntity.LinkName, 128)
            : !string.IsNullOrWhiteSpace(tokenEntity.TargetDeviceName)
                ? TrimBounded(tokenEntity.TargetDeviceName, 128)
                : null;
        if (device is not null && !device.IsRevoked)
        {
            var existingName = string.IsNullOrWhiteSpace(device.DisplayName) ? machineDisplayName : device.DisplayName.Trim();
            var explicitDiffers = !string.IsNullOrWhiteSpace(invitationExplicitName)
                && !string.Equals(invitationExplicitName, existingName, StringComparison.OrdinalIgnoreCase);
            var explicitIsMachineDefault = string.Equals(invitationExplicitName, machineDisplayName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(safeDisplayName, machineDisplayName, StringComparison.OrdinalIgnoreCase);
            safeDisplayName = explicitDiffers && !explicitIsMachineDefault
                ? invitationExplicitName!
                : existingName;
        }

        var boundedHardwareId = cleanHardwareId is null ? null : TrimBounded(cleanHardwareId, 128);
        var caps = request.Capabilities;

        if (!IsDirectAdministrativeToken(tokenEntity) && device is not null && device.IsApproved && !device.IsRevoked && !autoApprove)
        {
            // Repeat invitation on an already-approved computer: keep DeviceEntity, keys, active sessions,
            // existing permissions, and stored media/keystrokes 100% operational until explicit approval.
            var proposedPerms = consentedPermissions;
            if (effectiveOwnerId is Guid proposedOwnerGuid && proposedOwnerGuid != Guid.Empty)
            {
                var ownerUser = await _db.Users.AsNoTracking()
                    .FirstOrDefaultAsync(u => u.Id == proposedOwnerGuid && !u.IsDisabled, cancellationToken);
                if (ownerUser is not null)
                {
                    proposedPerms = DevicePermissionGroups.Normalize(
                        proposedPerms & UserPermissionPolicy.Effective(
                            (DevicePermission)ownerUser.PermissionCeiling,
                            (DevicePermission)ownerUser.PermissionSelection));
                }
            }

            var priorPending = await _db.HostInvitationRequests
                .Where(r => r.DeviceId == device.Id && r.Status == HostInvitationRequestStatus.PendingApproval)
                .ToListAsync(cancellationToken);
            foreach (var old in priorPending)
            {
                old.Status = HostInvitationRequestStatus.Superseded;
                old.ReviewedAt = now;
                old.Notes = "Superseded by a newer repeat invitation request.";
            }

            var repeatRequest = new HostInvitationRequestEntity
            {
                Id = Guid.NewGuid(),
                DeviceId = device.Id,
                EnrolmentTokenId = tokenEntity.Id,
                Status = HostInvitationRequestStatus.PendingApproval,
                IsRepeatInvitation = true,
                RequestedDisplayName = safeDisplayName,
                RequestedOperatingSystem = string.IsNullOrWhiteSpace(request.OperatingSystem) ? device.OperatingSystem : TrimBounded(request.OperatingSystem, 128),
                RequestedAppVersion = string.IsNullOrWhiteSpace(request.AppVersion) ? device.AppVersion : TrimBounded(request.AppVersion, 64),
                RequestedHardwareId = boundedHardwareId ?? device.MachineHardwareId,
                ProposedPublicKeyBase64 = request.PublicKeyBase64.Trim(),
                ProposedKeyFingerprint = fingerprint,
                ProposedOwnerUserId = effectiveOwnerId,
                ProposedOwnerEmail = effectiveOwnerEmail,
                ProposedPermissions = proposedPerms,
                ProposedUnattendedAccess = consentedUnattended,
                ProposedEnrolmentMode = tokenEntity.PackageId.HasValue ? "UnattendedPackage" : "Manual",
                ObservedPublicIp = HttpContext.Connection.RemoteIpAddress?.ToString(),
                ReportedPrivateIp = string.IsNullOrWhiteSpace(request.ReportedPrivateIp) ? null : TrimBounded(request.ReportedPrivateIp, 64),
                LifecycleState = InvitationLifecycleState.EnrolmentPending,
                CreatedAt = now,
                OpenedAt = tokenEntity.OpenedAt,
                InstallationStartedAt = tokenEntity.InstallationStartedAt,
                CompletedAt = now
            };
            _db.HostInvitationRequests.Add(repeatRequest);

            var repeatAudit = new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "RepeatInvitationRequested",
                ActorUserId = effectiveOwnerId,
                ActorEmail = actorLabel,
                TargetDeviceId = device.Id,
                Summary = $"Received repeat invitation request {repeatRequest.Id} for already-approved device {device.DisplayName}; existing access stays active while awaiting approval.",
                OccurredAt = now
            };
            _db.AuditEvents.Add(repeatAudit);
            audits.Add(repeatAudit);

            return (device, repeatRequest, audits, terminatedSessions, false, null);
        }

        if (device is not null)
        {
            // An AutoApprove repeat invitation adds the new key without invalidating the
            // currently running Host's key. This keeps a Host that has not yet promoted its
            // staged identity connected while the new invitation becomes active.
            var preserveExistingKeys = autoApprove;
            var revokedKeyCount = 0;
            if (!preserveExistingKeys)
            {
                foreach (var oldKey in device.Keys.Where(k => k.RevokedAt == null))
                {
                    oldKey.RevokedAt = now;
                    revokedKeyCount++;
                }
            }

            if (revokedKeyCount > 0)
            {
                var keyRevokeAudit = new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    EventType = "DeviceKeysRevoked",
                    ActorUserId = effectiveOwnerId,
                    ActorEmail = actorLabel,
                    TargetDeviceId = device.Id,
                    Summary = $"Revoked {revokedKeyCount} prior ECDSA key(s) for device {device.DisplayName} upon re-enrolment.",
                    OccurredAt = now
                };
                _db.AuditEvents.Add(keyRevokeAudit);
                audits.Add(keyRevokeAudit);
            }

            if (!preserveExistingKeys)
            {
                await RevokeTrackedDeviceCredentialsAsync(
                    device.Id,
                    "Host device re-enrolled with new cryptographic identity",
                    now,
                    validFingerprintToKeep: fingerprint,
                    explicitJtiToRevoke: null,
                    cancellationToken);
            }
            await InvalidatePendingDeviceChallengesAsync(device.Id, now, cancellationToken);

            if (!preserveExistingKeys)
            {
                terminatedSessions = await TerminateActiveSessionsForDeviceAsync(
                    device.Id,
                    actorLabel,
                    "Host device re-enrolled with new cryptographic identity",
                    now,
                    cancellationToken);
            }
            if (terminatedSessions.Count > 0)
            {
                var sessionTermAudit = new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    EventType = "DeviceSessionsTerminated",
                    ActorUserId = effectiveOwnerId,
                    ActorEmail = actorLabel,
                    TargetDeviceId = device.Id,
                    Summary = $"Terminated {terminatedSessions.Count} active session(s) for device {device.DisplayName} upon re-enrolment.",
                    OccurredAt = now
                };
                _db.AuditEvents.Add(sessionTermAudit);
                audits.Add(sessionTermAudit);
            }

            var previousDisplayName = device.DisplayName;
            if (!string.IsNullOrWhiteSpace(safeDisplayName)
                && !string.Equals(device.DisplayName, safeDisplayName, StringComparison.Ordinal))
            {
                device.DisplayName = safeDisplayName;
                await PropagateDeviceDisplayNameAsync(device, previousDisplayName, now, cancellationToken);
            }
            if (!string.IsNullOrWhiteSpace(request.OperatingSystem))
                device.OperatingSystem = TrimBounded(request.OperatingSystem, 128);
            else if (string.IsNullOrWhiteSpace(device.OperatingSystem))
                device.OperatingSystem = "Windows";

            if (!string.IsNullOrWhiteSpace(request.AppVersion))
                device.AppVersion = TrimBounded(request.AppVersion, 64);
            else if (string.IsNullOrWhiteSpace(device.AppVersion))
                device.AppVersion = "1.0.0";
            if (!string.IsNullOrWhiteSpace(request.InstalledPackageSha256))
                device.InstalledPackageSha256 = TrimBounded(request.InstalledPackageSha256, 64);

            if (boundedHardwareId is not null)
                device.MachineHardwareId = boundedHardwareId;

            if (caps is not null)
            {
                if (caps.MonitorCount > 0)
                    device.MonitorCount = Math.Clamp(caps.MonitorCount, 1, 16);
                device.SupportsWindowsGraphicsCapture = caps.SupportsWindowsGraphicsCapture;
                device.SupportsDxgiDuplication = caps.SupportsDxgiDuplication;
                if (!string.IsNullOrWhiteSpace(caps.PreferredEncoder))
                    device.PreferredEncoder = TrimBounded(caps.PreferredEncoder, 128);
                device.SupportsHardwareEncoding = caps.SupportsHardwareEncoding;
                device.SupportsAudioCapture = caps.SupportsAudioCapture;
            }

            device.OwnerUserId = effectiveOwnerId ?? device.OwnerUserId;
            device.OwnerEmail = effectiveOwnerEmail ?? device.OwnerEmail;
            device.EnrolmentMode = tokenEntity.PackageId.HasValue ? "UnattendedPackage" : "Manual";
            var previousEnrolledTokenId = device.EnrolledViaTokenId;
            device.EnrolledViaTokenId = tokenEntity.Id;
            device.IsRevoked = false;
            device.IsApproved = autoApprove;
            device.UnattendedAccessEnabled = enableUnattended;
            device.ConsentedPermissions = consentedPermissions;
            device.ConsentedUnattendedAccess = consentedUnattended;
            var preservePresence = immediateRepeatAdoption
                && _tracker.HasActiveDeviceConnection(device.Id)
                && device.Status is DeviceStatus.Online or DeviceStatus.InSession or DeviceStatus.Reconnecting or DeviceStatus.Unreachable;
            device.Status = autoApprove
                ? (preservePresence ? device.Status : DeviceStatus.Offline)
                : DeviceStatus.PendingApproval;
            device.FailedAuthCount = 0;
            device.AuthLockoutEnd = null;
            if (!preservePresence)
                device.LastOnlineAt = null;
            await InvitationSupersessionService.SupersedeConnectedAfterEnrolAsync(
                _db,
                tokenEntity,
                device,
                previousEnrolledTokenId,
                now,
                cancellationToken);
        }
        else
        {
            device = new DeviceEntity
            {
                Id = targetDeviceId,
                DisplayName = safeDisplayName,
                OperatingSystem = string.IsNullOrWhiteSpace(request.OperatingSystem) ? "Windows" : TrimBounded(request.OperatingSystem, 128),
                AppVersion = string.IsNullOrWhiteSpace(request.AppVersion) ? "1.0.0" : TrimBounded(request.AppVersion, 64),
                InstalledPackageSha256 = string.IsNullOrWhiteSpace(request.InstalledPackageSha256) ? null : TrimBounded(request.InstalledPackageSha256, 64),
                Status = autoApprove ? DeviceStatus.Offline : DeviceStatus.PendingApproval,
                IsApproved = autoApprove,
                IsRevoked = false,
                UnattendedAccessEnabled = enableUnattended,
                ConsentedPermissions = consentedPermissions,
                ConsentedUnattendedAccess = consentedUnattended,
                OwnerUserId = effectiveOwnerId,
                OwnerEmail = effectiveOwnerEmail,
                MachineHardwareId = boundedHardwareId,
                EnrolmentMode = tokenEntity.PackageId.HasValue ? "UnattendedPackage" : "Manual",
                EnrolledViaTokenId = tokenEntity.Id,
                MonitorCount = caps is not null ? Math.Clamp(caps.MonitorCount, 1, 16) : 1,
                SupportsWindowsGraphicsCapture = caps?.SupportsWindowsGraphicsCapture ?? true,
                SupportsDxgiDuplication = caps?.SupportsDxgiDuplication ?? true,
                PreferredEncoder = string.IsNullOrWhiteSpace(caps?.PreferredEncoder) ? "PendingMediaEngineIntegration" : TrimBounded(caps!.PreferredEncoder, 128),
                SupportsHardwareEncoding = caps?.SupportsHardwareEncoding ?? false,
                SupportsAudioCapture = caps?.SupportsAudioCapture ?? false,
                RegisteredAt = now,
                LastOnlineAt = null
            };
            _db.Devices.Add(device);
        }

        await InvitationSupersessionService.SupersedeIncompleteAsync(
            _db,
            tokenEntity,
            device.Id,
            boundedHardwareId,
            explicitSupersededTokenHash: null,
            hostName: device.DisplayName,
            now,
            cancellationToken);

        _db.DeviceKeys.Add(new DeviceKeyEntity
        {
            Id = Guid.NewGuid(),
            DeviceId = device.Id,
            PublicKeyBase64 = request.PublicKeyBase64.Trim(),
            Fingerprint = fingerprint,
            CreatedAt = now
        });

        var ownerForPerms = device.OwnerUserId ?? effectiveOwnerId;
        if (ownerForPerms is Guid ownerGuid && ownerGuid != Guid.Empty)
        {
            var ownerUser = await _db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == ownerGuid && !u.IsDisabled, cancellationToken);
            if (ownerUser is not null)
            {
                var perm = await _db.DevicePermissions
                    .FirstOrDefaultAsync(p => p.UserId == ownerGuid && p.DeviceId == device.Id, cancellationToken);

                // Strictly bind the owner Host grant to the invitation permission set, clamped by
                // the user's current global Administrator ceiling and selection (camera + microphone stay atomic).
                var targetPerms = DevicePermissionGroups.Normalize(
                    consentedPermissions & UserPermissionPolicy.Effective(
                        (DevicePermission)ownerUser.PermissionCeiling,
                        (DevicePermission)ownerUser.PermissionSelection));
                device.ConsentedPermissions = targetPerms;
                device.ConsentedUnattendedAccess = enableUnattended;

                if (perm is null)
                {
                    ownerPermission = new DevicePermissionEntity
                    {
                        Id = Guid.NewGuid(),
                        UserId = ownerGuid,
                        DeviceId = device.Id,
                        Permissions = targetPerms,
                        AllowUnattendedAccess = enableUnattended,
                        GrantedAt = now
                    };
                    _db.DevicePermissions.Add(ownerPermission);
                }
                else
                {
                    perm.Permissions = targetPerms;
                    perm.AllowUnattendedAccess = enableUnattended;
                    perm.GrantedAt = now;
                    ownerPermission = perm;
                }
            }
        }

        var priorPendingRequests = await _db.HostInvitationRequests
            .Where(r => r.DeviceId == device.Id && r.Status == HostInvitationRequestStatus.PendingApproval)
            .ToListAsync(cancellationToken);
        foreach (var prior in priorPendingRequests)
        {
            prior.Status = HostInvitationRequestStatus.Superseded;
            prior.ReviewedAt = now;
            prior.ReviewedByEmail = "auto-adoption";
            prior.Notes = "Superseded by a newer invitation adopted immediately.";
            await _notifier.NotifyRepeatInvitationResolvedAsync(
                device.Id,
                new RepeatInvitationResolutionDto(
                    prior.Id,
                    device.Id,
                    prior.EnrolmentTokenId,
                    Approved: false,
                    Reason: "Superseded by a newer invitation adopted immediately.",
                    ResolvedAtUtc: now),
                cancellationToken);
        }

        _db.HostInvitationRequests.Add(new HostInvitationRequestEntity
        {
            Id = Guid.NewGuid(),
            DeviceId = device.Id,
            EnrolmentTokenId = tokenEntity.Id,
            Status = autoApprove ? HostInvitationRequestStatus.Approved : HostInvitationRequestStatus.PendingApproval,
            IsRepeatInvitation = false,
            RequestedDisplayName = device.DisplayName,
            RequestedOperatingSystem = device.OperatingSystem,
            RequestedAppVersion = device.AppVersion,
            RequestedHardwareId = device.MachineHardwareId,
            ProposedPublicKeyBase64 = request.PublicKeyBase64.Trim(),
            ProposedKeyFingerprint = fingerprint,
            ProposedOwnerUserId = device.OwnerUserId,
            ProposedOwnerEmail = device.OwnerEmail,
            ProposedPermissions = device.ConsentedPermissions,
            ProposedUnattendedAccess = device.ConsentedUnattendedAccess,
            ProposedEnrolmentMode = device.EnrolmentMode,
            ObservedPublicIp = HttpContext.Connection.RemoteIpAddress?.ToString(),
            ReportedPrivateIp = string.IsNullOrWhiteSpace(request.ReportedPrivateIp) ? null : TrimBounded(request.ReportedPrivateIp, 64),
            LifecycleState = autoApprove ? InvitationLifecycleState.Approved : InvitationLifecycleState.EnrolmentPending,
            CreatedAt = now,
            OpenedAt = tokenEntity.OpenedAt,
            InstallationStartedAt = tokenEntity.InstallationStartedAt,
            CompletedAt = now,
            ReviewedAt = autoApprove ? now : null,
            ReviewedByEmail = autoApprove ? "auto-approve" : null
        });

        var mainAudit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = isReEnrol ? "DeviceReEnrolled" : "DeviceEnrolled",
            ActorUserId = ownerForPerms,
            ActorEmail = actorLabel,
            TargetDeviceId = device.Id,
            Summary = $"{(isReEnrol ? "Re-enrolled" : "Enrolled")} device {device.DisplayName} (ECDSA {fingerprint[..Math.Min(12, fingerprint.Length)]}…, Mode={device.EnrolmentMode}, Status={device.Status}, Owner={device.OwnerEmail ?? actorLabel}).",
            OccurredAt = now
        };
        _db.AuditEvents.Add(mainAudit);
        audits.Add(mainAudit);

        await InvitationHostCycleService.UpsertAsync(
            _db,
            tokenEntity.Id,
            device.DisplayName,
            device,
            autoApprove ? InvitationLifecycleState.Approved : InvitationLifecycleState.EnrolmentPending,
            now,
            cancellationToken,
            device.Id);

        return (device, null, audits, terminatedSessions, isReEnrol && !immediateRepeatAdoption, ownerPermission);
    }

    private async Task<List<SessionEntity>> TerminateActiveSessionsForDeviceAsync(
        Guid deviceId,
        string actorIdentity,
        string reason,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var activeSessions = await _db.Sessions
            .Where(s => s.HostDeviceId == deviceId
                && s.State != SessionState.Completed
                && s.State != SessionState.Rejected
                && s.State != SessionState.TimedOut
                && s.State != SessionState.Cancelled
                && s.State != SessionState.Failed
                && s.State != SessionState.Revoked)
            .ToListAsync(cancellationToken);

        foreach (var s in activeSessions)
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
                ActorIdentity = actorIdentity,
                Note = reason,
                OccurredAt = now
            });
        }

        return activeSessions;
    }

    private Task RevokeTrackedDeviceCredentialsAsync(
        Guid deviceId,
        string reason,
        DateTimeOffset now,
        string? validFingerprintToKeep,
        string? explicitJtiToRevoke,
        CancellationToken cancellationToken) =>
        RevokeTrackedDeviceCredentialsAsync(
            deviceId,
            reason,
            now,
            validFingerprintToKeep is null ? null : [validFingerprintToKeep],
            explicitJtiToRevoke,
            cancellationToken);

    private async Task RevokeTrackedDeviceCredentialsAsync(
        Guid deviceId,
        string reason,
        DateTimeOffset now,
        IReadOnlyCollection<string>? validFingerprintsToKeep,
        string? explicitJtiToRevoke,
        CancellationToken cancellationToken)
    {
        var candidates = new List<(string Jti, DateTimeOffset ExpiresAt)>();
        foreach (var t in _tracker.ConsumeTrackedDeviceTokens(deviceId, validFingerprintsToKeep))
            candidates.Add((t.Jti, t.ExpiresAt));

        if (!string.IsNullOrWhiteSpace(explicitJtiToRevoke)
            && candidates.All(c => !string.Equals(c.Jti, explicitJtiToRevoke, StringComparison.Ordinal)))
        {
            candidates.Add((explicitJtiToRevoke, now.AddHours(2)));
        }

        if (candidates.Count == 0)
            return;

        var candidateJtis = candidates.Select(c => c.Jti).ToList();
        var existingRevoked = await _db.RevokedCredentials
            .Where(r => candidateJtis.Contains(r.CredentialJti))
            .Select(r => r.CredentialJti)
            .ToListAsync(cancellationToken);
        var existingSet = existingRevoked.ToHashSet(StringComparer.Ordinal);

        foreach (var candidate in candidates)
        {
            if (existingSet.Add(candidate.Jti))
            {
                _db.RevokedCredentials.Add(new RevokedCredentialEntity
                {
                    Id = Guid.NewGuid(),
                    CredentialJti = candidate.Jti,
                    DeviceId = deviceId,
                    Reason = reason,
                    RevokedAt = now,
                    ExpiresAt = candidate.ExpiresAt > now ? candidate.ExpiresAt : now.AddHours(2)
                });
            }

            JwtRevocationCache.Revoke(candidate.Jti);
        }
    }

    private async Task DeleteDeviceRowsAsync<TEntity>(IQueryable<TEntity> query, CancellationToken cancellationToken)
        where TEntity : class
    {
        if (_db.Database.IsRelational())
        {
            await query.ExecuteDeleteAsync(cancellationToken);
            return;
        }

        _db.Set<TEntity>().RemoveRange(await query.ToListAsync(cancellationToken));
    }

    private async Task InvalidatePendingDeviceChallengesAsync(Guid deviceId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var pendingChallenges = await _db.DeviceChallenges
            .Where(c => c.DeviceId == deviceId && c.ConsumedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var challenge in pendingChallenges)
        {
            challenge.ConsumedAt = now;
        }
    }

    private async Task RecordRejectedEnrolmentAsync(string displayName, DateTimeOffset now, CancellationToken ct)
    {
        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "EnrolmentRejected",
            ActorEmail = displayName.Trim(),
            Summary = $"Rejected device enrolment for {displayName.Trim()}: invalid, expired, revoked, or already-used enrolment token.",
            OccurredAt = now
        });
        await _db.SaveChangesAsync(ct);
    }

    private async Task RecordDeviceAuthFailureAsync(
        DeviceEntity device,
        string reason,
        string remoteIp,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (device.IsApproved && !device.IsRevoked)
        {
            device.FailedAuthCount += 1;
            if (device.FailedAuthCount >= MaxFailedDeviceAuthAttempts)
            {
                device.AuthLockoutEnd = now.Add(DeviceAuthLockoutDuration);
                _db.AuditEvents.Add(new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    EventType = "DeviceAuthLockedOut",
                    ActorEmail = device.DisplayName,
                    TargetDeviceId = device.Id,
                    Summary = $"Temporarily locked authentication for device {device.DisplayName} after {device.FailedAuthCount} failed attempts from {remoteIp}.",
                    OccurredAt = now
                });
            }
        }

        _db.AuthenticationEvents.Add(new AuthenticationEventEntity
        {
            Id = Guid.NewGuid(),
            SubjectType = "Device",
            SubjectIdentifier = device.Id.ToString(),
            Succeeded = false,
            FailureReason = reason,
            RemoteIp = remoteIp,
            OccurredAt = now
        });
        await _db.SaveChangesAsync(ct);
    }

    private static string BuildLauncherPowerShellScript(string targetDeviceName) => $@"param(
    [switch]$Silent
)
# Runs the bundled asInvoker installer directly; Windows UAC is triggered by the installer itself only when elevation is genuinely required.
$ErrorActionPreference = 'Stop'
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$Bootstrap = Join-Path $ScriptDir 'enrolment-bootstrap.json'
$InstallerExe = Join-Path $ScriptDir 'HostInstaller\LeoAccess.Host.Installer.exe'

if (-not (Test-Path $Bootstrap)) {{
    throw ""Missing enrolment-bootstrap.json at $Bootstrap""
}}

if (Test-Path $InstallerExe) {{
    $argsList = @('--bootstrap', $Bootstrap)
    if ($Silent) {{ $argsList += '--silent' }}
    Write-Host ""Launching LeoAccess Unattended Host Installer for {targetDeviceName}...""
    & $InstallerExe @argsList
    exit $LASTEXITCODE
}}

Write-Host ""LeoAccess.Host.Installer.exe was not bundled in HostInstaller/.""
Write-Host ""Run the built LeoAccess.Host.Installer.exe with: --bootstrap `""$Bootstrap`""""
exit 1
";

    private static string BuildInstallerReadme(EnrolmentBootstrapDto bootstrap) =>
$@"LeoAccess Unattended Host Package
=====================================
Package ID        : {bootstrap.PackageId}
Intended Device   : {bootstrap.IntendedDeviceName}
Backend URL       : {bootstrap.BackendBaseUrl}
Expires (UTC)     : {bootstrap.ExpiresAt:O}

Usage:
1. Ensure enrolment-bootstrap.json stays in the same directory as LeoAccess.Host.Installer.exe (or pass --bootstrap <path>).
2. Run as Windows Administrator:
     LeoAccess.Host.Installer.exe --bootstrap enrolment-bootstrap.json
   Or for silent deployment via MDM/Intune/SCCM:
     LeoAccess.Host.Installer.exe --bootstrap enrolment-bootstrap.json --silent

Security Notice:
- The single-use enrolment token expires automatically and can only enrol ONE device.
- No administrator password, user JWT, or shared master secret is included in this package.
- Once enrolment finishes, enrolment-bootstrap.json is removed from disk automatically.
";
}
