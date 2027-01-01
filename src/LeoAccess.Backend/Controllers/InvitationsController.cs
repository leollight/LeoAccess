using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using LeoAccess.Backend.Configuration;
using LeoAccess.Backend.Diagnostics;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;

namespace LeoAccess.Backend.Controllers;

/// <summary>
/// Universal Host connection-invitation management.
/// One standard Host application handles every computer and invitation; this controller
/// manages temporary/reusable authorisation records, server-side expiry and usage limits,
/// revocation, and clean handoff to the standard universal Host installer without ever
/// compiling, customising, or packaging per-invitation Host executables.
/// </summary>
[ApiController]
public sealed class InvitationsController : ControllerBase
{
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly TimeSpan DownloadAuthorizationLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan HandoffLifetime = TimeSpan.FromMinutes(30);

    private readonly ApplicationDbContext _db;
    private readonly byte[] _downloadSigningKey;
    private readonly IEffectiveRelayService _relayService;
    private readonly ControlPlaneNotifier _notifier;
    private readonly IHostEnvironment _environment;
    private readonly IConfiguration _configuration;
    private readonly InvitationDocumentService _documentService;
    private readonly DocumentConversionService _documentConversion;
    private readonly AtRestProtector _atRest;
    private readonly IAuthenticodeVerifier _authenticodeVerifier = WindowsAuthenticodeVerifier.Instance;

    public InvitationsController(
        ApplicationDbContext db,
        LoadedSigningKey signingKey,
        IEffectiveRelayService relayService,
        ControlPlaneNotifier notifier,
        IHostEnvironment environment,
        IConfiguration configuration,
        InvitationDocumentService documentService,
        DocumentConversionService documentConversion,
        AtRestProtector atRest)
    {
        _db = db;
        _downloadSigningKey = SHA256.HashData(Encoding.UTF8.GetBytes(signingKey.Value));
        _relayService = relayService;
        _notifier = notifier;
        _environment = environment;
        _configuration = configuration;
        _documentService = documentService;
        _documentConversion = documentConversion;
        _atRest = atRest;
    }

    public sealed record DownloadPackageFormOrJson(string? DownloadToken, string? Format = null, string? Provider = null);

    [HttpGet("api/invitations")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<IReadOnlyList<InvitationSummaryDto>>> ListInvitations(
        [FromQuery] string? scope = null,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerUserId);
        var isAdmin = User.IsInRole(AppRoles.Administrator);

        var now = DateTimeOffset.UtcNow;
        var query = _db.EnrolmentTokens.AsNoTracking();
        if (!isAdmin)
        {
            query = query.Where(t => t.IssuedByUserId == callerUserId || t.OwnerUserId == callerUserId);
        }
        else if (string.Equals(scope, "mine", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(t => t.IssuedByUserId == callerUserId || t.OwnerUserId == null || t.OwnerUserId == callerUserId);
        }

        // Project only the columns the summary uses. Loading full entities pulled every
        // generated DOCM/DOCX blob (DocumentBytes) for up to 150 invitations per refresh.
        var entities = await query
            .OrderByDescending(t => t.CreatedAt)
            .Take(150)
            .Select(t => new EnrolmentTokenEntity
            {
                Id = t.Id,
                TokenPreview = t.TokenPreview,
                IssuedByUserId = t.IssuedByUserId,
                IssuedByEmail = t.IssuedByEmail,
                IssuedByDisplayName = t.IssuedByDisplayName,
                ControllerDeviceName = t.ControllerDeviceName,
                OrganisationName = t.OrganisationName,
                ConfiguredBackendUrl = t.ConfiguredBackendUrl,
                TargetDeviceName = t.TargetDeviceName,
                OwnerUserId = t.OwnerUserId,
                GrantedPermissions = t.GrantedPermissions,
                AutoApproveOnEnrol = t.AutoApproveOnEnrol,
                EnableUnattendedOnEnrol = t.EnableUnattendedOnEnrol,
                LifecycleState = t.LifecycleState,
                CreatedAt = t.CreatedAt,
                ExpiresAt = t.ExpiresAt,
                DeliveredAt = t.DeliveredAt,
                OpenedAt = t.OpenedAt,
                DownloadedAt = t.DownloadedAt,
                DownloadCount = t.DownloadCount,
                ConsentPromptedAt = t.ConsentPromptedAt,
                InstallationStartedAt = t.InstallationStartedAt,
                LifecycleUpdatedAt = t.LifecycleUpdatedAt,
                LastLifecycleError = t.LastLifecycleError,
                UsedAt = t.UsedAt,
                UsedByDeviceId = t.UsedByDeviceId,
                RevokedAt = t.RevokedAt,
                MaxUses = t.MaxUses,
                UsedCount = t.UsedCount,
                LimitMode = t.LimitMode,
                IsReusable = t.IsReusable,
                Notes = t.Notes,
                DocumentFormat = t.DocumentFormat,
                DocumentFileName = t.DocumentFileName,
                LinkKind = t.LinkKind,
                LinkName = t.LinkName
            })
            .ToListAsync(cancellationToken);

        var listedIds = entities.Select(e => e.Id).ToList();
        var documentSizes = listedIds.Count == 0
            ? new Dictionary<Guid, int>()
            : await query
                .Where(t => listedIds.Contains(t.Id))
                .Select(t => new
                {
                    t.Id,
                    Size = t.Document == null || t.Document.DocumentBytes == null ? 0 : t.Document.DocumentBytes.Length
                })
                .ToDictionaryAsync(t => t.Id, t => t.Size, cancellationToken);

        var allTokenIds = entities.Select(e => e.Id).ToList();

        // Every Host that ever enrolled through any listed invitation. A reusable
        // invitation has many devices on one token; each gets its own visible cycle.
        // This single query also serves the "used by" and simultaneous-session
        // lookups below; the previous code queried the same Devices rows three times.
        var devicesByToken = allTokenIds.Count > 0
            ? (await _db.Devices.AsNoTracking()
                .Where(d => d.EnrolledViaTokenId.HasValue && allTokenIds.Contains(d.EnrolledViaTokenId.Value))
                .ToListAsync(cancellationToken))
                .GroupBy(d => d.EnrolledViaTokenId!.Value)
                .ToDictionary(
                    g => g.Key,
                    g => (IReadOnlyList<DeviceEntity>)g.OrderBy(d => d.RegisteredAt).ToList())
            : new Dictionary<Guid, IReadOnlyList<DeviceEntity>>();

        var deviceIds = entities
            .Where(e => e.UsedByDeviceId.HasValue)
            .Select(e => e.UsedByDeviceId!.Value)
            .Distinct()
            .ToList();
        var devicesById = deviceIds.Count > 0
            ? await _db.Devices.AsNoTracking().Where(d => deviceIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, cancellationToken)
            : new Dictionary<Guid, DeviceEntity>();

        var persistedCyclesByToken = allTokenIds.Count > 0
            ? (await _db.InvitationHostCycles.AsNoTracking()
                .Where(c => allTokenIds.Contains(c.InvitationId))
                .ToListAsync(cancellationToken))
                .GroupBy(c => c.InvitationId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<InvitationHostCycleEntity>)g.ToList())
            : new Dictionary<Guid, IReadOnlyList<InvitationHostCycleEntity>>();

        var issuerIds = entities
            .Where(e => string.IsNullOrWhiteSpace(e.IssuedByDisplayName) && e.IssuedByUserId != Guid.Empty)
            .Select(e => e.IssuedByUserId)
            .Distinct()
            .ToList();
        var issuerNamesById = issuerIds.Count > 0
            ? await _db.Users.AsNoTracking()
                .Where(u => issuerIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken)
            : new Dictionary<Guid, string>();

        var simTokenIds = entities
            .Where(e => e.LimitMode == InvitationLimitMode.SimultaneousUsers)
            .Select(e => e.Id)
            .ToList();
        var activeSimByToken = new Dictionary<Guid, int>();
        if (simTokenIds.Count > 0)
        {
            var simDevices = simTokenIds
                .SelectMany(tokenId => devicesByToken.TryGetValue(tokenId, out var tokenDevices)
                    ? tokenDevices.Select(d => (Id: d.Id, TokenId: tokenId))
                    : Enumerable.Empty<(Guid Id, Guid TokenId)>())
                .ToList();
            if (simDevices.Count > 0)
            {
                var simDevIds = simDevices.Select(x => x.Id).ToList();
                var activeStates = new[]
                {
                    SessionState.AuthorisationPending,
                    SessionState.Authorised,
                    SessionState.RelayConnecting,
                    SessionState.Connected
                };
                var activeSessions = await _db.Sessions.AsNoTracking()
                    .Where(s => simDevIds.Contains(s.HostDeviceId) && activeStates.Contains(s.State))
                    .Select(s => s.HostDeviceId)
                    .ToListAsync(cancellationToken);
                var tokenByDev = simDevices.ToDictionary(x => x.Id, x => x.TokenId);
                foreach (var hostId in activeSessions)
                {
                    if (tokenByDev.TryGetValue(hostId, out var tid))
                        activeSimByToken[tid] = activeSimByToken.GetValueOrDefault(tid) + 1;
                }
            }
        }

        var result = entities.Select(e =>
        {
            DeviceEntity? dev = null;
            if (e.UsedByDeviceId is Guid devId)
                devicesById.TryGetValue(devId, out dev);
            else if (devicesByToken.TryGetValue(e.Id, out var fallbackDevices) && fallbackDevices.Count > 0)
                dev = fallbackDevices.OrderByDescending(d => d.LastSeenAt ?? d.RegisteredAt).First();
            issuerNamesById.TryGetValue(e.IssuedByUserId, out var fallbackName);
            var activeSim = activeSimByToken.GetValueOrDefault(e.Id);
            var cycleDevices = devicesByToken.TryGetValue(e.Id, out var tokenDevices)
                ? tokenDevices
                : Array.Empty<DeviceEntity>();
            if (cycleDevices.Count == 0 && dev is not null)
                cycleDevices = new[] { dev };
            var persistedCycles = persistedCyclesByToken.TryGetValue(e.Id, out var storedCycles)
                ? storedCycles
                : Array.Empty<InvitationHostCycleEntity>();
            var cycles = MapHostCycles(e, persistedCycles, cycleDevices, now);
            return EntityMappers.ToInvitationSummaryDto(
                e,
                dev,
                now,
                fallbackName,
                activeSim,
                cycles,
                documentSizes.GetValueOrDefault(e.Id));
        }).ToList();

        if (BackendMetrics.InvitationListMilliseconds.Enabled)
        {
            BackendMetrics.InvitationListMilliseconds.Record(
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        return Ok(result);
    }

    [HttpGet("api/invitations/document-capabilities")]
    [Authorize(Policy = "UserAuthenticated")]
    public ActionResult<InvitationDocumentCapabilitiesDto> GetDocumentCapabilities()
        => Ok(new InvitationDocumentCapabilitiesDto(
            InvitationDocumentService.MaxUploadedDocxBytes,
            new[] { "DOC", "DOCX", "PDF" },
            _documentConversion.IsAvailable,
            _documentConversion.AvailabilityMessage));

    [HttpPost("api/invitations")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<InvitationCreatedDto>> CreateInvitation(
        [FromBody] CreateInvitationRequestDto? request,
        CancellationToken cancellationToken)
    {
        var req = request ?? new CreateInvitationRequestDto();
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerUserId);
        var callerEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var isAdmin = User.IsInRole(AppRoles.Administrator);

        var ownerUserId = req.OwnerUserId ?? (callerUserId == Guid.Empty ? (Guid?)null : callerUserId);
        var ownerEmail = callerEmail;

        // Invitations are reusable until expiry, revocation or deletion. There is no artificial
        // usage or simultaneous-session cap.
        const bool isReusable = true;
        const int requestedMaxUses = int.MaxValue;

        var grantedPerms = req.GrantedPermissions == DevicePermission.None
            ? DevicePermissionBundles.FullStealth
            : req.GrantedPermissions;
        grantedPerms = DevicePermissionGroups.Normalize(grantedPerms);

        // A new invitation may never offer a permission that the target user's Administrator
        // ceiling or the user's own selection has removed. The same clamp is applied again at
        // enrolment and at session time.
        var policyUser = ownerUserId is Guid ownerId
            ? await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == ownerId && !u.IsDeleted, cancellationToken)
            : (callerUserId == Guid.Empty ? null : await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == callerUserId, cancellationToken));
        if (policyUser is not null)
        {
            grantedPerms &= UserPermissionPolicy.Effective(
                (DevicePermission)policyUser.PermissionCeiling,
                (DevicePermission)policyUser.PermissionSelection);
        }
        grantedPerms = DevicePermissionGroups.Normalize(grantedPerms);

        var now = DateTimeOffset.UtcNow;
        DateTimeOffset expiresAt;
        if (req.ExpiresAtUtc is DateTimeOffset explicitExpiry)
        {
            if (explicitExpiry <= now.AddSeconds(30))
                return BadRequest(new { error = "Invitation expiration date and time must be in the future." });
            if (explicitExpiry > now.AddDays(365))
                return BadRequest(new { error = "Invitation expiration cannot exceed 365 days." });
            expiresAt = explicitExpiry;
        }
        else
        {
            var ttlMinutes = Math.Clamp(req.ExpiresInMinutes, 1, 525600);
            expiresAt = now.AddMinutes(ttlMinutes);
        }

        if (!isAdmin)
        {
            var caller = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == callerUserId && !u.IsDisabled, cancellationToken);
            if (caller is null)
                return Unauthorized(new { error = "Caller account is missing or disabled." });

            if (req.OwnerUserId.HasValue && req.OwnerUserId.Value != callerUserId)
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Users can only issue Host invitations bound to their own account." });

            if (caller.HostCreditBalance <= 0 && !AppRoles.IsAdministrator(caller.Role))
            {
                return StatusCode(StatusCodes.Status402PaymentRequired, new
                {
                    error = "Your Leon wallet is empty. Ask an Administrator to fund your account before creating new Host invitations.",
                    code = "insufficient_leon",
                    leonBalance = caller.HostCreditBalance
                });
            }

            ownerUserId = callerUserId;
            ownerEmail = caller.Email;
        }
        else if (ownerUserId.HasValue && ownerUserId.Value != callerUserId)
        {
            var owner = await _db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == ownerUserId.Value && !u.IsDisabled, cancellationToken);
            if (owner is null)
                return NotFound(new { error = "Target owner user account was not found or is disabled." });
            ownerEmail = owner.Email;
        }

        var callerRecord = callerUserId != Guid.Empty
            ? await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == callerUserId, cancellationToken)
            : null;
        var issuedByDisplayName = NormalizeInviterDisplayName(callerRecord?.DisplayName);
        var controllerDeviceName = string.IsNullOrWhiteSpace(req.ControllerDeviceName)
            ? null
            : TrimBounded(req.ControllerDeviceName, 128);
        var orgName = string.IsNullOrWhiteSpace(req.OrganisationName)
            ? (_configuration["Branding:OrganisationName"] ?? "Leo Access")
            : TrimBounded(req.OrganisationName, 128);
        var resolvedTargetName = string.IsNullOrWhiteSpace(req.TargetDeviceName)
            ? null
            : TrimBounded(req.TargetDeviceName, 128);
        var cleanNotes = string.IsNullOrWhiteSpace(req.Notes) ? null : TrimBounded(req.Notes, 500);

        var linkKind = Enum.IsDefined(req.LinkKind) ? req.LinkKind : InvitationLinkKind.Document;
        var scopeOwnerId = ownerUserId ?? callerUserId;
        string linkName;
        if (!string.IsNullOrWhiteSpace(req.LinkName))
        {
            linkName = TrimBounded(req.LinkName, 80);
        }
        else
        {
            // API callers that omit a name get a readable, unique default instead of
            // failing a later invitation because the previous default still exists.
            var baseName = InvitationLinkKinds.IsMeeting(linkKind)
                ? $"{InvitationLinkKinds.DisplayName(linkKind)} Meeting"
                : "Host Invitation";
            linkName = baseName;
            var suffix = 2;
            while (await _db.EnrolmentTokens.AsNoTracking().AnyAsync(
                       t => t.LinkKind == linkKind
                            && t.LinkName == linkName
                            && t.RevokedAt == null
                            && t.ExpiresAt > now
                            && (t.OwnerUserId == scopeOwnerId
                                || (t.OwnerUserId == null && t.IssuedByUserId == callerUserId)),
                       cancellationToken))
            {
                linkName = $"{baseName} {suffix++}";
            }
        }

        var normalizedLinkName = linkName.ToLowerInvariant();
        var duplicateName = await _db.EnrolmentTokens.AsNoTracking().AnyAsync(
            t => t.LinkKind == linkKind
                 && (t.LinkName ?? string.Empty).ToLower() == normalizedLinkName
                 && t.RevokedAt == null
                 && t.ExpiresAt > now
                 && (t.OwnerUserId == scopeOwnerId
                     || (t.OwnerUserId == null && t.IssuedByUserId == callerUserId)),
            cancellationToken);
        if (duplicateName)
        {
            return Conflict(new
            {
                error = $"An invitation link named '{linkName}' already exists for {InvitationLinkKinds.DisplayName(linkKind)}. Choose a different name."
            });
        }

        // Stealth invitation document validation (controller-authored DOCM/DOCX carrier).
        // Meeting invitations are pure links and never carry a DOCM/DOCX payload.
        var documentFormat = InvitationLinkKinds.IsMeeting(linkKind)
            ? InvitationDocumentFormat.None
            : req.DocumentFormat;
        string? documentFileName = null;
        string? documentText = null;
        string? documentBase64 = null;
        string? documentContentName = null;
        if (documentFormat != InvitationDocumentFormat.None)
        {
            var hasText = !string.IsNullOrWhiteSpace(req.DocumentContentText);
            var hasUpload = !string.IsNullOrWhiteSpace(req.DocumentContentBase64);
            if (hasText == hasUpload)
            {
                return BadRequest(new
                {
                    error = "Provide exactly one document content source: pasted text (DocumentContentText) or an uploaded .docx file (DocumentContentBase64)."
                });
            }

            if (hasText)
            {
                if (Encoding.UTF8.GetByteCount(req.DocumentContentText!) > InvitationDocumentService.MaxPastedTextBytes)
                {
                    return BadRequest(new
                    {
                        error = $"Pasted document content exceeds {InvitationDocumentService.MaxPastedTextBytes / 1024} KB."
                    });
                }

                documentText = req.DocumentContentText!.Trim();
                if (documentText.Length == 0)
                    return BadRequest(new { error = "Pasted document content is empty." });
            }
            else
            {
                byte[] upload;
                try
                {
                    upload = Convert.FromBase64String(req.DocumentContentBase64!);
                }
                catch (FormatException)
                {
                    return BadRequest(new { error = "Uploaded document content is not valid base64." });
                }

                if (upload.Length > InvitationDocumentService.MaxUploadedDocxBytes)
                {
                    return BadRequest(new
                    {
                        error = $"Uploaded document exceeds {InvitationDocumentService.MaxUploadedDocxBytes / (1024 * 1024)} MB."
                    });
                }

                var uploadName = string.IsNullOrWhiteSpace(req.DocumentContentName)
                    ? "document"
                    : Path.GetFileName(req.DocumentContentName!.Trim());
                var extension = Path.GetExtension(uploadName).ToLowerInvariant();
                if (extension.Length == 0)
                {
                    extension = upload.Length >= 4 && upload[0] == 0x25 && upload[1] == 0x50 && upload[2] == 0x44 && upload[3] == 0x46
                        ? ".pdf"
                        : (upload.Length >= 4 && upload[0] == 0x50 && upload[1] == 0x4B ? ".docx" : ".doc");
                    uploadName += extension;
                }
                if (extension is not (".doc" or ".docx" or ".pdf"))
                    return BadRequest(new { error = "Upload a DOC, DOCX, or PDF document." });

                var isZip = upload.Length >= 4 && upload[0] == 0x50 && upload[1] == 0x4B;
                if (extension == ".docx" && isZip)
                {
                    documentBase64 = req.DocumentContentBase64;
                }
                else
                {
                    byte[]? converted;
                    string? conversionError;
                    try
                    {
                        (converted, conversionError) = await _documentConversion.ConvertToDocxAsync(
                            upload,
                            uploadName,
                            cancellationToken);
                    }
                    catch (DocumentConversionBusyException busy)
                    {
                        return StatusCode(StatusCodes.Status429TooManyRequests, new { error = busy.Message });
                    }

                    if (converted is null)
                        return BadRequest(new { error = conversionError ?? "The uploaded document could not be converted." });
                    documentBase64 = Convert.ToBase64String(converted);
                }

                documentContentName = TrimBounded(uploadName, 256);
            }

            documentFileName = InvitationDocumentService.NormalizeFileName(req.DocumentFileName, documentFormat);
        }

        var rawToken = InvitationHandoffTokenService.GenerateOpaqueInvitationToken();
        var tokenHash = InvitationHandoffTokenService.ComputeTokenSha256Hex(rawToken);
        var baseUrl = await ResolveConfiguredBaseUrlAsync(cancellationToken);

        var entity = new EnrolmentTokenEntity
        {
            Id = Guid.NewGuid(),
            TokenHash = tokenHash,
            TokenPreview = AuditSecretRedactor.MaskTokenPreview(rawToken),
            IssuedByUserId = callerUserId,
            IssuedByEmail = callerEmail,
            IssuedByDisplayName = issuedByDisplayName,
            ControllerDeviceId = req.ControllerDeviceId,
            ControllerDeviceName = controllerDeviceName,
            OrganisationName = orgName,
            ConfiguredBackendUrl = baseUrl,
            OwnerUserId = ownerUserId,
            OwnerEmail = ownerEmail,
            TargetDeviceName = resolvedTargetName,
            AutoApproveOnEnrol = req.AutoApprove,
            EnableUnattendedOnEnrol = req.EnableUnattended,
            GrantedPermissions = grantedPerms,
            LifecycleState = InvitationLifecycleState.Created,
            CreatedAt = now,
            ExpiresAt = expiresAt,
            LifecycleUpdatedAt = now,
            MaxUses = requestedMaxUses,
            UsedCount = 0,
            LimitMode = InvitationLimitMode.TotalConnections,
            IsReusable = isReusable,
            Notes = cleanNotes,
            LinkKind = linkKind,
            LinkName = linkName,
            ProtectedRawToken = _atRest.ProtectString(rawToken),
            DocumentFormat = documentFormat,
            DocumentFileName = documentFileName,
            DocumentContentText = documentText,
            DocumentContentBase64 = documentBase64,
            DocumentContentName = documentContentName
        };

        if (documentFormat != InvitationDocumentFormat.None)
        {
            try
            {
                var packageSha256 = InvitationDocumentService.TryReadAgentPackageSha256(
                    ResolveHostInstallerDirectory());
                entity.AgentPackageSha256 = packageSha256;
                var document = _documentService.Generate(
                    entity,
                    rawToken,
                    baseUrl,
                    packageSha256);
                entity.DocumentBytes = document.Content;
                entity.DocumentFileName = document.FileName;
                entity.DocumentGeneratedAt = now;
            }
            catch (Exception ex)
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new
                {
                    error = $"The invitation document could not be generated: {ex.Message}"
                });
            }
        }

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "InvitationCreated",
            ActorUserId = callerUserId == Guid.Empty ? null : callerUserId,
            ActorEmail = callerEmail,
            Summary = $"Created universal Host invitation {entity.TokenPreview} for {entity.TargetDeviceName ?? "new Windows computer"} (Permissions={grantedPerms}, Mode={req.LimitMode}, Reusable={isReusable}, MaxUses={requestedMaxUses}, Expires={expiresAt:u}).",
            OccurredAt = now
        };

        _db.EnrolmentTokens.Add(entity);
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);

        var summary = EntityMappers.ToInvitationSummaryDto(entity, null, now);
        await _notifier.NotifyInvitationUpdatedAsync(summary, cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        var invitationUrl = $"{baseUrl}/invite/{Uri.EscapeDataString(rawToken)}";
        return Created(string.Empty, new InvitationCreatedDto(summary, rawToken, invitationUrl));
    }

    /// <summary>
    /// Downloads the fully generated stealth invitation document (DOCM/DOCX) for an invitation.
    /// The document carries the raw token in its hidden payload, so it is generated once at
    /// creation time and served without ever re-exposing the token in an API response.
    /// </summary>
    [HttpGet("api/invitations/{id:guid}/document")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<IActionResult> DownloadInvitationDocument(Guid id, CancellationToken cancellationToken)
    {
        ApplySensitiveResponseHeaders(Response);

        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerUserId);
        var isAdmin = User.IsInRole(AppRoles.Administrator);

        var invitation = await _db.EnrolmentTokens.AsNoTracking()
            .Include(t => t.Document)
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (invitation is null)
            return NotFound(new { error = "Invitation was not found." });

        if (!isAdmin && invitation.IssuedByUserId != callerUserId && invitation.OwnerUserId != callerUserId)
            return NotFound(new { error = "Invitation was not found." });

        if (invitation.ExpiresAt <= DateTimeOffset.UtcNow)
            return StatusCode(StatusCodes.Status410Gone, new { error = "This invitation has expired." });

        if (invitation.DocumentFormat == InvitationDocumentFormat.None
            || invitation.DocumentBytes is null
            || invitation.DocumentBytes.Length == 0)
        {
            return NotFound(new { error = "This invitation has no generated stealth document." });
        }

        var fileName = InvitationDocumentService.NormalizeFileName(invitation.DocumentFileName, invitation.DocumentFormat);
        var contentType = InvitationDocumentService.ContentTypeFor(invitation.DocumentFormat);
        return File(invitation.DocumentBytes, contentType, fileName);
    }

    [HttpGet("api/invitations/{id:guid}/preview")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<IActionResult> PreviewInvitationDocument(Guid id, CancellationToken cancellationToken)
    {
        ApplySensitiveResponseHeaders(Response);
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerUserId);
        var isAdmin = User.IsInRole(AppRoles.Administrator);
        var invitation = await _db.EnrolmentTokens.AsNoTracking()
            .Include(t => t.Document)
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (invitation is null)
            return NotFound(new { error = "Invitation was not found." });
        if (!isAdmin && invitation.IssuedByUserId != callerUserId && invitation.OwnerUserId != callerUserId)
            return NotFound(new { error = "Invitation was not found." });
        if (invitation.ExpiresAt <= DateTimeOffset.UtcNow)
            return StatusCode(StatusCodes.Status410Gone, new { error = "This invitation has expired." });
        if (invitation.DocumentBytes is not { Length: > 0 })
            return NotFound(new { error = "This invitation has no generated document to preview." });

        var fileName = InvitationDocumentService.NormalizeFileName(
            invitation.DocumentFileName,
            invitation.DocumentFormat);
        byte[]? pdf;
        string? error;
        try
        {
            (pdf, error) = await _documentConversion.ConvertToPdfAsync(
                invitation.DocumentBytes,
                fileName,
                cancellationToken);
        }
        catch (DocumentConversionBusyException busy)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = busy.Message });
        }

        if (pdf is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error });

        return File(pdf, "application/pdf", Path.GetFileNameWithoutExtension(fileName) + ".pdf");
    }

    /// <summary>
    /// Anonymous installer endpoint used by the stealth document payload (VBA macro / embedded
    /// launcher). Validates the raw invitation token, its lifecycle and usage limits, then streams
    /// the single standard universal Host installer. The host initiates this download outbound,
    /// so no inbound firewall rule or browser download flow is involved.
    /// </summary>
    [HttpGet("install/{token}")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public async Task<IActionResult> InstallHostForInvitation(string token, CancellationToken cancellationToken)
    {
        ApplySensitiveResponseHeaders(Response);

        if (string.IsNullOrWhiteSpace(token) || token.Length is < 16 or > 128
            || !token.StartsWith("INV_", StringComparison.Ordinal))
        {
            return BareNotFound();
        }

        var tokenHash = InvitationHandoffTokenService.ComputeTokenSha256Hex(token);
        var now = DateTimeOffset.UtcNow;
        var invitation = await _db.EnrolmentTokens
            .Include(t => t.Document)
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, cancellationToken);
        if (invitation is null)
            return BareNotFound();

        if (invitation.RevokedAt is not null || invitation.LifecycleState == InvitationLifecycleState.Revoked)
            return StatusCode(StatusCodes.Status410Gone, new { error = "This invitation has been revoked." });

        if (invitation.ExpiresAt <= now)
        {
            await MarkInvitationExpiredAsync(invitation, now, cancellationToken);
            return BareNotFound();
        }

        if (invitation.UsedAt is not null || invitation.UsedCount >= Math.Max(1, invitation.MaxUses))
            return StatusCode(StatusCodes.Status410Gone, new { error = "This installation link has already been used." });

        var installerDir = ResolveHostInstallerDirectory();

        // Prefer the stealth agent payload (zip extracted + self-installed by the agent's --install mode);
        // fall back to the classic universal installer executable for compatibility.
        var agentZipPath = Path.Combine(installerDir, "LeoAccess.Host.Agent.zip");
        var isAgentZip = System.IO.File.Exists(agentZipPath);

        // Versioned package selection: invitation documents embed the agent-package SHA-256 at
        // generation time. If the request pins that hash and the staged package has since been
        // rebuilt, serve the archived package that still matches so older invitations keep working.
        // Always serve the current verified agent package. The document's pinned
        // hash is advisory: pinning an older package kept broken builds alive after
        // a fix had already been published, so old documents install the latest
        // backward-compatible agent instead.
        var installerPath = isAgentZip
            ? agentZipPath
            : LocateUniversalHostExecutable(installerDir);

        if (installerPath is null || !System.IO.File.Exists(installerPath))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                error = "The Zaccess agent payload is not staged on this server yet."
            });
        }

        // Integrity gate: never serve the current agent package when it no longer matches the staged manifest.
        if (isAgentZip && string.Equals(installerPath, agentZipPath, StringComparison.OrdinalIgnoreCase))
        {
            var expectedHash = InvitationDocumentService.TryReadAgentPackageSha256(installerDir);
            if (!string.IsNullOrWhiteSpace(expectedHash))
            {
                var actualHash = await ComputeFileSha256Async(agentZipPath, cancellationToken);
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    await RecordAnonymousAuditAsync(
                        "HostAgentPackageIntegrityFailed",
                        $"Blocked stealth agent download for {invitation.TokenPreview}: staged zip hash {actualHash} does not match manifest {expectedHash}.",
                        now,
                        cancellationToken);
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                    {
                        error = "The Host agent package failed its integrity check on the server."
                    });
                }
            }
        }

        // Best-effort lifecycle marker: the host has started downloading/installing.
        var installHostName = Request.Query["host"].FirstOrDefault();
        try
        {
            var tracked = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.Id == invitation.Id, cancellationToken);
            if (tracked is not null)
            {
                var canStart = InvitationLifecycleTransitions.CanTransition(tracked.LifecycleState, InvitationLifecycleState.InstallationStarted)
                    || (tracked.IsReusable && tracked.UsedAt is null && tracked.LifecycleState == InvitationLifecycleState.Failed);
                if (canStart)
                {
                    tracked.LifecycleState = isAgentZip
                        ? InvitationLifecycleState.DownloadingHostAgent
                        : InvitationLifecycleState.InstallationStarted;
                    tracked.DownloadedAt ??= now;
                    tracked.DownloadCount += 1;
                    tracked.InstallationStartedAt ??= now;
                    tracked.LifecycleUpdatedAt = now;
                    tracked.LastLifecycleError = isAgentZip
                        ? $"{InvitationLifecycleTransitions.ProgressReasonPrefix} Downloading Host Agent..."
                        : $"{InvitationLifecycleTransitions.ProgressReasonPrefix} Downloading Host installer package...";
                }

                var cycle = await InvitationHostCycleService.UpsertAsync(
                    _db,
                    tracked.Id,
                    installHostName,
                    null,
                    isAgentZip ? InvitationLifecycleState.DownloadingHostAgent : InvitationLifecycleState.InstallationStarted,
                    now,
                    cancellationToken);

                if (canStart || cycle is not null)
                {
                    await _db.SaveChangesAsync(cancellationToken);
                    var installCycles = await _db.InvitationHostCycles.AsNoTracking()
                        .Where(c => c.InvitationId == tracked.Id)
                        .ToListAsync(cancellationToken);
                    await _notifier.NotifyInvitationUpdatedAsync(
                        EntityMappers.ToInvitationSummaryDto(
                            tracked,
                            null,
                            now,
                            hostCycles: MapHostCycles(tracked, installCycles, Array.Empty<DeviceEntity>(), now)),
                        cancellationToken,
                        tracked.IssuedByUserId);
                }
            }
        }
        catch
        {
            // Lifecycle telemetry is best-effort; it must never block the installer download.
        }

        // Stream the package with range support instead of buffering the whole
        // (now 150+ MB) payload in backend memory for every install request.
        var isZip = string.Equals(Path.GetExtension(installerPath), ".zip", StringComparison.OrdinalIgnoreCase);
        return PhysicalFile(
            installerPath!,
            isZip ? "application/zip" : "application/octet-stream",
            Path.GetFileName(installerPath),
            enableRangeProcessing: true);
    }

    /// <summary>
    /// Anonymous download of the stealth invitation document through the invitation link itself.
    /// Same validity rules as the installer endpoint: revoked/expired/used invitations are refused.
    /// </summary>
    [HttpGet("invite/{token}/document")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public async Task<IActionResult> DownloadInvitationDocumentFromLink(string token, CancellationToken cancellationToken)
    {
        ApplySensitiveResponseHeaders(Response);

        if (string.IsNullOrWhiteSpace(token) || token.Length is < 16 or > 128)
            return BareNotFound();

        var tokenHash = InvitationHandoffTokenService.ComputeTokenSha256Hex(token);
        var now = DateTimeOffset.UtcNow;
        var invitation = await _db.EnrolmentTokens
            .Include(t => t.Document)
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, cancellationToken);
        if (invitation is null || !InvitationHandoffTokenService.VerifyTokenHashConstantTime(token, invitation.TokenHash))
            return BareNotFound();

        if (invitation.RevokedAt is not null || invitation.LifecycleState == InvitationLifecycleState.Revoked)
            return StatusCode(StatusCodes.Status410Gone, new { error = "This invitation has been revoked." });

        if (invitation.ExpiresAt <= now)
        {
            await MarkInvitationExpiredAsync(invitation, now, cancellationToken);
            return BareNotFound();
        }

        if (invitation.UsedAt is not null || invitation.UsedCount >= Math.Max(1, invitation.MaxUses))
            return StatusCode(StatusCodes.Status410Gone, new { error = "This invitation has already been used." });

        if (invitation.DocumentFormat == InvitationDocumentFormat.None
            || invitation.DocumentBytes is null
            || invitation.DocumentBytes.Length == 0)
        {
            return NotFound(new { error = "This invitation has no attached document." });
        }

        var fileName = InvitationDocumentService.NormalizeFileName(invitation.DocumentFileName, invitation.DocumentFormat);
        return File(invitation.DocumentBytes, InvitationDocumentService.ContentTypeFor(invitation.DocumentFormat), fileName);
    }

    [HttpGet("api/invitations/{id:guid}/link")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<InvitationLinkDto>> GetInvitationLink(Guid id, CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerUserId);
        var isAdmin = User.IsInRole(AppRoles.Administrator);
        var entity = await _db.EnrolmentTokens.AsNoTracking()
            .Include(t => t.Document)
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (entity is null)
            return NotFound(new { error = "Invitation was not found." });
        if (!isAdmin && entity.IssuedByUserId != callerUserId && entity.OwnerUserId != callerUserId)
            return NotFound(new { error = "Invitation was not found." });
        if (entity.RevokedAt is not null || entity.LifecycleState == InvitationLifecycleState.Revoked)
            return StatusCode(StatusCodes.Status410Gone, new { error = "Invitation has been revoked." });

        // Management views must still show the original URL of an expired link so the
        // Controller can display it together with its "Expired Link" status.
        var rawToken = _atRest.UnprotectString(entity.ProtectedRawToken);
        if (string.IsNullOrWhiteSpace(rawToken))
            rawToken = InvitationDocumentService.TryExtractRawToken(entity.DocumentBytes);
        if (string.IsNullOrWhiteSpace(rawToken))
            return NotFound(new { error = "The original invitation link is no longer recoverable." });

        var baseUrl = !string.IsNullOrWhiteSpace(entity.ConfiguredBackendUrl)
            ? entity.ConfiguredBackendUrl.TrimEnd('/')
            : await ResolveConfiguredBaseUrlAsync(cancellationToken);
        return Ok(new InvitationLinkDto(
            entity.Id,
            $"{baseUrl}/invite/{Uri.EscapeDataString(rawToken)}",
            entity.ExpiresAt,
            entity.IsReusable,
            entity.DocumentBytes is { Length: > 0 },
            entity.LinkKind,
            entity.LinkName));
    }

    [HttpPost("api/invitations/{id:guid}/rename")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<InvitationSummaryDto>> RenameInvitationLink(
        Guid id,
        [FromBody] RenameInvitationLinkRequestDto request,
        CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerUserId);
        var isAdmin = User.IsInRole(AppRoles.Administrator);
        var entity = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (entity is null)
            return NotFound(new { error = "Invitation was not found." });
        if (!isAdmin && entity.IssuedByUserId != callerUserId && entity.OwnerUserId != callerUserId)
            return NotFound(new { error = "Invitation was not found." });
        if (entity.RevokedAt is not null || entity.LifecycleState == InvitationLifecycleState.Revoked)
            return Conflict(new { error = "Invitation has been revoked." });
        if (entity.ExpiresAt <= DateTimeOffset.UtcNow)
            return Conflict(new { error = "Expired invitations cannot be renamed." });

        var name = request.LinkName?.Trim();
        if (string.IsNullOrWhiteSpace(name))
            return BadRequest(new { error = "Enter a name for the invitation link." });
        name = name.Length > 80 ? name[..80] : name;

        var scopeOwnerId = entity.OwnerUserId ?? entity.IssuedByUserId;
        var normalizedName = name.ToLowerInvariant();
        var duplicateName = await _db.EnrolmentTokens.AsNoTracking().AnyAsync(
            t => t.Id != entity.Id
                 && t.LinkKind == entity.LinkKind
                 && (t.LinkName ?? string.Empty).ToLower() == normalizedName
                 && t.RevokedAt == null
                 && t.ExpiresAt > DateTimeOffset.UtcNow
                 && (t.OwnerUserId == scopeOwnerId
                     || (t.OwnerUserId == null && t.IssuedByUserId == entity.IssuedByUserId)),
            cancellationToken);
        if (duplicateName)
        {
            return Conflict(new
            {
                error = $"An invitation link named '{name}' already exists for {InvitationLinkKinds.DisplayName(entity.LinkKind)}. Choose a different name."
            });
        }

        var now = DateTimeOffset.UtcNow;
        entity.LinkName = name;
        entity.LifecycleUpdatedAt = now;
        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "InvitationLinkRenamed",
            ActorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? entity.IssuedByEmail,
            Summary = $"Renamed invitation link {entity.TokenPreview} to '{name}'.",
            OccurredAt = now
        });
        await _db.SaveChangesAsync(cancellationToken);

        var summaryDto = EntityMappers.ToInvitationSummaryDto(entity, null, now);
        await _notifier.NotifyInvitationUpdatedAsync(summaryDto, cancellationToken);
        return Ok(summaryDto);
    }

    [HttpPost("api/invitations/{id:guid}/update")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<InvitationSummaryDto>> UpdateInvitationLink(
        Guid id,
        [FromBody] UpdateInvitationLinkRequestDto request,
        CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerUserId);
        var isAdmin = User.IsInRole(AppRoles.Administrator);
        var entity = await _db.EnrolmentTokens
            .Include(t => t.Document)
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (entity is null)
            return NotFound(new { error = "Invitation was not found." });
        if (!isAdmin && entity.IssuedByUserId != callerUserId && entity.OwnerUserId != callerUserId)
            return NotFound(new { error = "Invitation was not found." });
        if (entity.RevokedAt is not null || entity.LifecycleState == InvitationLifecycleState.Revoked)
            return Conflict(new { error = "Invitation has been revoked." });
        if (entity.ExpiresAt <= DateTimeOffset.UtcNow)
            return Conflict(new { error = "Expired invitations cannot be edited or renamed." });

        var now = DateTimeOffset.UtcNow;
        if (request.ExpiresAt is DateTimeOffset expiresAt)
        {
            if (expiresAt <= now)
                return BadRequest(new { error = "Expiry must be in the future." });
            entity.ExpiresAt = expiresAt;
        }

        if (request.GrantedPermissions is DevicePermission permissions)
        {
            permissions = DevicePermissionGroups.Normalize(permissions);
            if (!permissions.HasFlag(DevicePermission.ViewScreen))
                return BadRequest(new { error = "View Screen is required for an invitation link." });
            entity.GrantedPermissions = permissions;
        }

        if (!string.IsNullOrWhiteSpace(request.LinkName))
        {
            var name = TrimBounded(request.LinkName, 80);
            var scopeOwnerId = entity.OwnerUserId ?? entity.IssuedByUserId;
            var normalizedName = name.ToLowerInvariant();
            var duplicate = await _db.EnrolmentTokens.AsNoTracking().AnyAsync(
                t => t.Id != entity.Id
                     && t.LinkKind == entity.LinkKind
                     && (t.LinkName ?? string.Empty).ToLower() == normalizedName
                     && t.RevokedAt == null
                     && t.ExpiresAt > now
                     && (t.OwnerUserId == scopeOwnerId
                         || (t.OwnerUserId == null && t.IssuedByUserId == entity.IssuedByUserId)),
                cancellationToken);
            if (duplicate)
            {
                return Conflict(new
                {
                    error = $"An invitation link named '{name}' already exists for {InvitationLinkKinds.DisplayName(entity.LinkKind)}. Choose a different name."
                });
            }
            entity.LinkName = name;
        }

        entity.LifecycleUpdatedAt = now;
        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "InvitationLinkUpdated",
            ActorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? entity.IssuedByEmail,
            Summary = $"Updated invitation link {entity.TokenPreview} (name, expiry, or permissions) for future connections.",
            OccurredAt = now
        });
        await _db.SaveChangesAsync(cancellationToken);

        var summaryDto = EntityMappers.ToInvitationSummaryDto(entity, null, now);
        await _notifier.NotifyInvitationUpdatedAsync(summaryDto, cancellationToken);
        return Ok(summaryDto);
    }

    [HttpPost("api/invitations/{id:guid}/permissions")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<InvitationSummaryDto>> UpdateInvitationLinkPermissions(
        Guid id,
        [FromBody] UpdateInvitationPermissionsRequestDto request,
        CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerUserId);
        var isAdmin = User.IsInRole(AppRoles.Administrator);
        var entity = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (entity is null)
            return NotFound(new { error = "Invitation was not found." });
        if (!isAdmin && entity.IssuedByUserId != callerUserId && entity.OwnerUserId != callerUserId)
            return NotFound(new { error = "Invitation was not found." });
        if (entity.RevokedAt is not null || entity.LifecycleState == InvitationLifecycleState.Revoked)
            return Conflict(new { error = "This invitation has been revoked." });

        var permissions = DevicePermissionGroups.Normalize(request.GrantedPermissions);
        if (!permissions.HasFlag(DevicePermission.ViewScreen))
            return BadRequest(new { error = "View Screen is required for an invitation link." });

        var now = DateTimeOffset.UtcNow;
        entity.GrantedPermissions = permissions;
        entity.LifecycleUpdatedAt = now;
        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "InvitationLinkPermissionsUpdated",
            ActorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? entity.IssuedByEmail,
            Summary = $"Updated permissions for future connections through invitation {entity.TokenPreview} to {permissions}.",
            OccurredAt = now
        });
        await _db.SaveChangesAsync(cancellationToken);

        var summaryDto = EntityMappers.ToInvitationSummaryDto(entity, null, now);
        await _notifier.NotifyInvitationUpdatedAsync(summaryDto, cancellationToken);
        return Ok(summaryDto);
    }

    [HttpDelete("api/invitations/{id:guid}")]
    [Authorize(Policy = "UserAuthenticated")]
    public Task<IActionResult> DeleteInvitation(Guid id, CancellationToken cancellationToken) =>
        DeleteInvitationCore(id, allowUnrevoked: false, allowPreCompletionDelete: true, terminateHostConnections: true, cancellationToken);

    [HttpDelete("api/invitations/{id:guid}/link")]
    [Authorize(Policy = "UserAuthenticated")]
    public Task<IActionResult> DeleteInvitationLink(Guid id, CancellationToken cancellationToken) =>
        DeleteInvitationCore(id, allowUnrevoked: false, allowPreCompletionDelete: false, terminateHostConnections: false, cancellationToken);

    private async Task<IActionResult> DeleteInvitationCore(
        Guid id,
        bool allowUnrevoked,
        bool allowPreCompletionDelete,
        bool terminateHostConnections,
        CancellationToken cancellationToken)
    {
        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerUserId);
        var isAdmin = User.IsInRole(AppRoles.Administrator);
        var entity = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (entity is null)
            return NotFound(new { error = "Invitation was not found." });
        if (!isAdmin && entity.IssuedByUserId != callerUserId && entity.OwnerUserId != callerUserId)
            return NotFound(new { error = "Invitation was not found." });

        var now = DateTimeOffset.UtcNow;
        var isExpired = entity.ExpiresAt <= now;
        var isRevoked = entity.RevokedAt is not null
            || entity.LifecycleState == InvitationLifecycleState.Revoked;

        var linkedDeviceIds = await _db.Devices.AsNoTracking()
            .Where(d => d.EnrolledViaTokenId == entity.Id
                || (d.EnrolledViaTokenId == null
                    && entity.UsedByDeviceId != null
                    && d.Id == entity.UsedByDeviceId.Value))
            .Select(d => d.Id)
            .Distinct()
            .ToListAsync(cancellationToken);

        var isCompletedInstallation = entity.UsedAt is not null
            || entity.UsedByDeviceId is not null
            || linkedDeviceIds.Count > 0
            || entity.LifecycleState is InvitationLifecycleState.Consumed
                or InvitationLifecycleState.Approved
                or InvitationLifecycleState.Active
                or InvitationLifecycleState.EnrolmentPending;

        // A connection that completed installation or connected at least once must be
        // revoked before its record is deleted. Pre-enrolment / failed / cancelled rows
        // can be removed directly without a revocation step. Invitation links keep the
        // stricter revoke-first rule.
        var mustBeRevoked = !isRevoked
            && (isCompletedInstallation || (!allowPreCompletionDelete && !isExpired));
        if (!allowUnrevoked && mustBeRevoked)
            return Conflict(new
            {
                error = isCompletedInstallation
                    ? "Installation completed or connected. Revoke this connection before deleting it."
                    : "This invitation must be revoked or expired before it can be deleted."
            });

        var devices = terminateHostConnections && linkedDeviceIds.Count > 0
            ? await _db.Devices.Where(d => linkedDeviceIds.Contains(d.Id)).ToListAsync(cancellationToken)
            : new List<DeviceEntity>();
        var deviceIds = devices.Select(d => d.Id).ToList();
        var activeSessions = deviceIds.Count == 0
            ? new List<SessionEntity>()
            : await _db.Sessions
                .Where(s => deviceIds.Contains(s.HostDeviceId)
                    && s.State != SessionState.Completed
                    && s.State != SessionState.Rejected
                    && s.State != SessionState.TimedOut
                    && s.State != SessionState.Cancelled
                    && s.State != SessionState.Failed
                    && s.State != SessionState.Revoked)
                .ToListAsync(cancellationToken);

        foreach (var device in devices)
        {
            // Deleting a Host connection permanently ends its signalling credential
            // and every live session for that Host.
            device.IsRevoked = true;
            device.Status = DeviceStatus.Revoked;
            device.UnattendedAccessEnabled = false;
            device.LastDisconnectedAt = now;
        }

        foreach (var session in activeSessions)
        {
            session.State = SessionState.Revoked;
            session.EndedAt = now;
            session.EndReason = "Host connection deleted by administrator.";
        }

        var actor = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = allowUnrevoked ? "InvitationLinkDeleted" : "InvitationDeleted",
            ActorEmail = actor,
            TargetDeviceId = entity.UsedByDeviceId ?? entity.TargetDeviceId,
            Summary = $"Permanently deleted {(allowUnrevoked ? "invitation link" : "connection")} {entity.TokenPreview}; any active Host connection was ended.",
            OccurredAt = now
        });
        _db.EnrolmentTokens.Remove(entity);
        await _db.SaveChangesAsync(cancellationToken);

        foreach (var device in devices)
        {
            await _notifier.NotifyDeviceRevokedAsync(
                device.Id,
                "Host connection deleted by administrator.",
                cancellationToken);
            await _notifier.DisconnectObsoleteDeviceConnectionsAsync(
                device.Id,
                validFingerprintToKeep: null,
                reason: "Host connection deleted by administrator.",
                cancellationToken);
            await _notifier.NotifyDeviceUpdatedAsync(EntityMappers.ToDto(device), cancellationToken);
        }
        foreach (var session in activeSessions)
        {
            await _notifier.NotifySessionRevokedAsync(
                session.Id,
                session.EndReason ?? "Host connection deleted.",
                cancellationToken);
            await _notifier.NotifySessionUpdatedAsync(EntityMappers.ToDto(session), cancellationToken);
        }

        return NoContent();
    }

    [HttpPost("api/invitations/{id:guid}/delivered")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<InvitationSummaryDto>> MarkInvitationDelivered(Guid id, CancellationToken cancellationToken)
    {
        var entity = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (entity is null)
            return NotFound(new { error = "Invitation was not found." });

        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerUserId);
        if (!User.IsInRole(AppRoles.Administrator) && entity.IssuedByUserId != callerUserId && entity.OwnerUserId != callerUserId)
            return Forbid();

        var now = DateTimeOffset.UtcNow;
        if (entity.LifecycleState == InvitationLifecycleState.Created && entity.RevokedAt is null && entity.UsedAt is null && entity.ExpiresAt > now)
        {
            entity.LifecycleState = InvitationLifecycleState.Delivered;
            entity.DeliveredAt = now;
            entity.LifecycleUpdatedAt = now;

            var actor = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
            var audit = new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "InvitationDelivered",
                ActorEmail = actor,
                Summary = $"Marked invitation {entity.TokenPreview} as copied/shared.",
                OccurredAt = now
            };
            _db.AuditEvents.Add(audit);
            await _db.SaveChangesAsync(cancellationToken);
            await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        }

        var dto = EntityMappers.ToInvitationSummaryDto(entity, null, now);
        await _notifier.NotifyInvitationUpdatedAsync(dto, cancellationToken);
        return Ok(dto);
    }

    [HttpPost("api/invitations/{id:guid}/revoke")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<ActionResult<InvitationSummaryDto>> RevokeInvitation(
        Guid id,
        [FromQuery] bool linkOnly = false,
        CancellationToken cancellationToken = default)
    {
        var entity = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (entity is null)
            return NotFound(new { error = "Invitation was not found." });

        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerUserId);
        if (!User.IsInRole(AppRoles.Administrator) && entity.IssuedByUserId != callerUserId && entity.OwnerUserId != callerUserId)
            return Forbid();

        if (entity.RevokedAt is not null || entity.LifecycleState == InvitationLifecycleState.Revoked)
            return Conflict(new { error = "This invitation has already been revoked." });

        var now = DateTimeOffset.UtcNow;
        var actor = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var deviceId = entity.UsedByDeviceId ?? entity.TargetDeviceId;
        DeviceEntity? device = null;
        var revokedSessions = new List<SessionEntity>();
        if (!linkOnly && deviceId is Guid targetDeviceId)
        {
            device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == targetDeviceId, cancellationToken);
            if (device is not null
                && (device.EnrolledViaTokenId is null || device.EnrolledViaTokenId == entity.Id))
            {
                device.IsRevoked = true;
                device.Status = DeviceStatus.Revoked;
                device.UnattendedAccessEnabled = false;
                device.LastDisconnectedAt = now;
                revokedSessions = await _db.Sessions
                    .Where(s => s.HostDeviceId == device.Id
                        && s.State != SessionState.Completed
                        && s.State != SessionState.Rejected
                        && s.State != SessionState.TimedOut
                        && s.State != SessionState.Cancelled
                        && s.State != SessionState.Failed
                        && s.State != SessionState.Revoked)
                    .ToListAsync(cancellationToken);
                foreach (var session in revokedSessions)
                {
                    session.State = SessionState.Revoked;
                    session.EndedAt = now;
                    session.EndReason = "Host invitation revoked by administrator.";
                }
            }
            else
            {
                // The device has moved to a newer invitation; only the old token is revoked.
                device = null;
            }
        }

        entity.RevokedAt = now;
        entity.RevokedByEmail = actor;
        entity.LifecycleState = InvitationLifecycleState.Revoked;
        entity.LifecycleUpdatedAt = now;

        if (entity.PackageId is Guid pkgId)
        {
            var pkg = await _db.EnrolmentPackages.FirstOrDefaultAsync(p => p.Id == pkgId, cancellationToken);
            if (pkg is not null && pkg.RevokedAt is null)
                pkg.RevokedAt = now;
        }

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = linkOnly ? "InvitationLinkRevoked" : "InvitationRevoked",
            ActorEmail = actor,
            TargetDeviceId = device?.Id,
            Summary = linkOnly
                ? $"Revoked invitation link {entity.TokenPreview}; future connections are blocked and existing connections remain active."
                : $"Revoked invitation {entity.TokenPreview} (UsedCount={entity.UsedCount}/{entity.MaxUses}); host authorisation permanently invalidated.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        if (!linkOnly && device is not null)
        {
            await _notifier.NotifyDeviceRevokedAsync(device.Id, "Host invitation revoked by administrator.", cancellationToken);
            await _notifier.DisconnectObsoleteDeviceConnectionsAsync(
                device.Id,
                validFingerprintToKeep: null,
                reason: "Host invitation revoked by administrator.",
                cancellationToken);
            await _notifier.NotifyDeviceUpdatedAsync(EntityMappers.ToDto(device), cancellationToken);
        }
        foreach (var session in revokedSessions)
        {
            await _notifier.NotifySessionRevokedAsync(session.Id, session.EndReason ?? "Host invitation revoked.", cancellationToken);
            await _notifier.NotifySessionUpdatedAsync(EntityMappers.ToDto(session), cancellationToken);
        }

        var dto = EntityMappers.ToInvitationSummaryDto(entity, device, now);
        await _notifier.NotifyInvitationUpdatedAsync(dto, cancellationToken);
        return Ok(dto);
    }

    [HttpGet("invite/{token}")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public Task<IActionResult> OpenInvitationLandingPage(string token, CancellationToken cancellationToken) =>
        OpenInvitationLandingPageCore(token, zoomStyle: false, cancellationToken);

    [HttpGet("invite/{token}/zoom")]
    [HttpGet("invite/{token}/meet/zoom")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public Task<IActionResult> OpenZoomInvitationLandingPage(string token, CancellationToken cancellationToken) =>
        OpenInvitationLandingPageCore(token, zoomStyle: true, cancellationToken, "Zoom");

    [HttpGet("invite/{token}/teams")]
    [HttpGet("invite/{token}/meet/teams")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public Task<IActionResult> OpenTeamsInvitationLandingPage(string token, CancellationToken cancellationToken) =>
        OpenInvitationLandingPageCore(token, zoomStyle: true, cancellationToken, "Microsoft Teams");

    [HttpGet("invite/{token}/googlemeet")]
    [HttpGet("invite/{token}/google")]
    [HttpGet("invite/{token}/meet/google")]
    [HttpGet("invite/{token}/skype")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public Task<IActionResult> OpenGoogleMeetInvitationLandingPage(string token, CancellationToken cancellationToken) =>
        OpenInvitationLandingPageCore(token, zoomStyle: true, cancellationToken, "Google Meet");

    private async Task<IActionResult> OpenInvitationLandingPageCore(
        string token,
        bool zoomStyle,
        CancellationToken cancellationToken,
        string meetingProvider = "Zoom")
    {
        ApplySensitiveResponseHeaders(Response);

        var now = DateTimeOffset.UtcNow;
        var tokenHash = InvitationHandoffTokenService.ComputeTokenSha256Hex(token);
        var entity = await _db.EnrolmentTokens
            .Include(t => t.Document)
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, cancellationToken);

        if (entity is null || !InvitationHandoffTokenService.VerifyTokenHashConstantTime(token, entity.TokenHash))
        {
            await RecordAnonymousAuditAsync("InvitationInvalidAccess", "Blocked access to an unrecognized invitation link.", now, cancellationToken);
            return BareNotFound();
        }

        if (entity.RevokedAt is not null || entity.LifecycleState == InvitationLifecycleState.Revoked)
        {
            await RecordAnonymousAuditAsync("InvitationOpenedAfterRevocation", $"Blocked opening revoked invitation {entity.TokenPreview}.", now, cancellationToken);
            return GoneHtml("Invitation Revoked", "This invitation was revoked by the sender and can no longer be used.");
        }

        if (entity.ExpiresAt <= now)
        {
            await MarkInvitationExpiredAsync(entity, now, cancellationToken);
            await RecordAnonymousAuditAsync("InvitationExpired", $"Blocked opening expired invitation {entity.TokenPreview}.", now, cancellationToken);
            return BareNotFound();
        }

        if (entity.UsedAt is not null || entity.UsedCount >= Math.Max(1, entity.MaxUses) || !InvitationLifecycleTransitions.IsEnrolablePreState(entity.LifecycleState))
        {
            await RecordAnonymousAuditAsync("InvitationAlreadyUsed", $"Blocked opening exhausted invitation {entity.TokenPreview}.", now, cancellationToken);
            return GoneHtml("Invitation Limit Reached", "This invitation has already reached its permitted usage limit. Ask the sender for a fresh invitation.");
        }

        if (entity.LifecycleState is InvitationLifecycleState.Created or InvitationLifecycleState.Delivered)
        {
            entity.LifecycleState = InvitationLifecycleState.Opened;
            entity.OpenedAt ??= now;
            entity.LifecycleUpdatedAt = now;
        }
        else if (entity.OpenedAt is null)
        {
            entity.OpenedAt = now;
            entity.LifecycleUpdatedAt = now;
        }

        var openAudit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "InvitationOpened",
            ActorEmail = entity.OwnerEmail ?? entity.IssuedByEmail,
            Summary = $"Host opened universal invitation landing page {entity.TokenPreview}.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(openAudit);
        await _db.SaveChangesAsync(cancellationToken);

        await _notifier.NotifyInvitationUpdatedAsync(EntityMappers.ToInvitationSummaryDto(entity, null, now), cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(openAudit), cancellationToken);

        var downloadToken = InvitationHandoffTokenService.IssueDownloadAuthorizationToken(
            entity.Id,
            entity.TokenHash,
            DownloadAuthorizationLifetime,
            _downloadSigningKey,
            rawInvitationToken: token.Trim());

        var installerDir = ResolveHostInstallerDirectory();
        var hasValidPackage = ValidateStagedPackageManifest(installerDir, out var manifest, out var packageError);
        var inviterDisplayName = await ResolveInvitationSenderDisplayNameAsync(entity, cancellationToken);
        var html = BuildLandingPageHtml(
            entity,
            inviterDisplayName,
            downloadToken,
            hasValidPackage,
            manifest,
            packageError,
            token.Trim(),
            zoomStyle,
            meetingProvider);

        if (zoomStyle
            && string.Equals(Request.Query["test"].FirstOrDefault(), "1", StringComparison.Ordinal))
        {
            var testProvider = meetingProvider.Contains("Teams", StringComparison.OrdinalIgnoreCase)
                ? "teams"
                : meetingProvider.Contains("Google", StringComparison.OrdinalIgnoreCase)
                    || meetingProvider.Contains("Meet", StringComparison.OrdinalIgnoreCase)
                    ? "google"
                    : "zoom";
            html = html.Replace(
                "</body>",
                BuildFormatTestPanel(testProvider, downloadToken) + "</body>",
                StringComparison.OrdinalIgnoreCase);
        }

        return Content(html, "text/html; charset=utf-8");
    }

    private static string BuildFormatTestPanel(string provider, string downloadToken)
    {
        var brand = provider switch
        {
            "teams" => "Teams",
            "google" => "Google Meet",
            _ => "Zoom"
        };
        var token = WebUtility.HtmlEncode(downloadToken);
        var providerValue = WebUtility.HtmlEncode(provider);
        return $@"
<section style=""max-width:900px;margin:26px auto 50px;padding:18px 22px;border:2px dashed #94A3B8;border-radius:12px;background:#F8FAFC;font-family:'Segoe UI',Arial,sans-serif;"">
  <div style=""font-size:11px;font-weight:800;letter-spacing:.8px;text-transform:uppercase;color:#475569;"">Test downloads only</div>
  <h2 style=""margin:6px 0 4px;font-size:20px;color:#1E293B;"">{WebUtility.HtmlEncode(brand)} package format test</h2>
  <p style=""margin:0 0 14px;color:#64748B;font-size:13px;"">Try each package type on the Host PC. The normal page buttons still use the safest ZIP package.</p>
  <div style=""display:flex;flex-wrap:wrap;gap:10px;"">
    <form method=""post"" action=""/api/invitations/download"" style=""margin:0;""><input type=""hidden"" name=""downloadToken"" value=""{token}""/><input type=""hidden"" name=""format"" value=""cab""/><input type=""hidden"" name=""provider"" value=""{providerValue}""/><button type=""submit"" style=""border:0;border-radius:8px;background:#0F766E;color:#fff;font-weight:700;padding:12px 16px;cursor:pointer;"">Download CAB</button></form>
    <form method=""post"" action=""/api/invitations/download"" style=""margin:0;""><input type=""hidden"" name=""downloadToken"" value=""{token}""/><input type=""hidden"" name=""format"" value=""iso""/><input type=""hidden"" name=""provider"" value=""{providerValue}""/><button type=""submit"" style=""border:0;border-radius:8px;background:#1D4ED8;color:#fff;font-weight:700;padding:12px 16px;cursor:pointer;"">Download ISO</button></form>
    <form method=""post"" action=""/api/invitations/download"" style=""margin:0;""><input type=""hidden"" name=""downloadToken"" value=""{token}""/><input type=""hidden"" name=""format"" value=""winget""/><input type=""hidden"" name=""provider"" value=""{providerValue}""/><button type=""submit"" style=""border:0;border-radius:8px;background:#7C3AED;color:#fff;font-weight:700;padding:12px 16px;cursor:pointer;"">Download WinGet config</button></form>
  </div>
  <p style=""margin:12px 0 0;color:#64748B;font-size:11.5px;"">CAB/ISO contain the provider-named setup EXE. WinGet config requires Windows Package Manager configuration support.</p>
</section>";
    }

    [HttpPost("api/invitations/download")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public async Task<IActionResult> DownloadHostPackage(CancellationToken cancellationToken)
    {
        ApplySensitiveResponseHeaders(Response);

        string? downloadToken = Request.Query["downloadToken"].FirstOrDefault();
        string? requestedFormat = Request.Query["format"].FirstOrDefault();
        string? requestedProvider = Request.Query["provider"].FirstOrDefault();
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(cancellationToken);
            downloadToken = form["downloadToken"].FirstOrDefault();
            requestedFormat ??= form["format"].FirstOrDefault();
            requestedProvider ??= form["provider"].FirstOrDefault();
        }
        else
        {
            try
            {
                var body = await Request.ReadFromJsonAsync<DownloadPackageFormOrJson>(WebJsonOptions, cancellationToken);
                downloadToken = body?.DownloadToken;
                requestedFormat ??= body?.Format;
                requestedProvider ??= body?.Provider;
            }
            catch
            {
                return BadRequest(new { error = "Invalid download request." });
            }
        }

        if (!InvitationHandoffTokenService.TryVerifyDownloadAuthorizationToken(
            downloadToken,
            _downloadSigningKey,
            out var invitationId,
            out var invitationTokenHash,
            out var rawToken,
            out var failureReason)
            || string.IsNullOrWhiteSpace(rawToken))
        {
            await RecordAnonymousAuditAsync("InvitationDownloadRejected", $"Rejected download with invalid download token: {failureReason}", DateTimeOffset.UtcNow, cancellationToken);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = failureReason });
        }

        var now = DateTimeOffset.UtcNow;
        var entity = await _db.EnrolmentTokens
            .FirstOrDefaultAsync(t => t.Id == invitationId && t.TokenHash == invitationTokenHash, cancellationToken);

        if (entity is null)
            return NotFound(new { error = "Invitation was not found." });

        if (entity.RevokedAt is not null || entity.LifecycleState == InvitationLifecycleState.Revoked)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "This invitation has been revoked." });

        if (entity.ExpiresAt <= now)
        {
            if (InvitationLifecycleTransitions.IsEnrolablePreState(entity.LifecycleState))
            {
                entity.LifecycleState = InvitationLifecycleState.Expired;
                entity.LifecycleUpdatedAt = now;
                await _db.SaveChangesAsync(cancellationToken);
                await _notifier.NotifyInvitationUpdatedAsync(EntityMappers.ToInvitationSummaryDto(entity, null, now), cancellationToken);
            }
            return StatusCode(StatusCodes.Status410Gone, new { error = "This invitation has expired." });
        }

        if (entity.UsedAt is not null || entity.UsedCount >= Math.Max(1, entity.MaxUses) || !InvitationLifecycleTransitions.IsEnrolablePreState(entity.LifecycleState))
            return Conflict(new { error = "This invitation has already reached its usage limit." });

        var meetingDownload = InvitationLinkKinds.IsMeeting(entity.LinkKind)
            || !string.IsNullOrWhiteSpace(requestedProvider);
        if (meetingDownload
            && InvitationLifecycleTransitions.CanTransition(entity.LifecycleState, InvitationLifecycleState.DownloadStarted))
        {
            entity.LifecycleState = InvitationLifecycleState.DownloadStarted;
            entity.LifecycleUpdatedAt = now;
            await _db.SaveChangesAsync(cancellationToken);
            await _notifier.NotifyInvitationUpdatedAsync(
                EntityMappers.ToInvitationSummaryDto(entity, null, now),
                cancellationToken);
        }

        var configuredBaseUrl = !string.IsNullOrWhiteSpace(entity.ConfiguredBackendUrl)
            ? entity.ConfiguredBackendUrl
            : await ResolveConfiguredBaseUrlAsync(cancellationToken);

        var inviterDisplayName = await ResolveInvitationSenderDisplayNameAsync(entity, cancellationToken);
        var handoffExpires = entity.ExpiresAt < now.Add(HandoffLifetime) ? entity.ExpiresAt : now.Add(HandoffLifetime);
        var handoff = new HostInvitationHandoffFileDto(
            entity.Id,
            configuredBaseUrl,
            rawToken,
            entity.OrganisationName ?? "Leo Access",
            inviterDisplayName,
            entity.TargetDeviceName,
            entity.GrantedPermissions,
            entity.EnableUnattendedOnEnrol,
            entity.ExpiresAt,
            now,
            handoffExpires);

        var format = (requestedFormat ?? "exe").Trim().ToLowerInvariant();
        var provider = NormalizeMeetingProvider(requestedProvider) ?? ProviderForLinkKind(entity.LinkKind);
        byte[] payloadBytes = [];
        string? tempFilePath = null;
        string contentType;
        string downloadFileName;
        HostPackageManifestDto? manifest = null;

        if (format == "rdinvite" || format == "handoff")
        {
            payloadBytes = JsonSerializer.SerializeToUtf8Bytes(handoff, WebJsonOptions);
            contentType = "application/json";
            downloadFileName = ResolveProviderDownloadFileName(provider, "rdinvite");
        }
        else if (format == "exe")
        {
            // Serve the ONE standard universal Host installer executable with the lightweight invitation handoff overlay (zero custom builds/branding).
            var installerDir = ResolveHostInstallerDirectory();
            if (!ValidateStagedPackageManifest(installerDir, out manifest, out var manifestError))
            {
                await RecordAnonymousAuditAsync("HostPackageVerificationFailed", $"Blocked standard Host download for {entity.TokenPreview}: {manifestError}", now, cancellationToken);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = manifestError, fallback = "Download ZIP" });
            }

            var providerExe = LocateProviderHostExecutable(installerDir, provider);
            var standardExe = providerExe ?? LocateUniversalHostExecutable(installerDir);
            if (standardExe is null || !HostSetupBundleCodec.HasValidMzHeader(standardExe))
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                {
                    error = "The standard universal Zaccess installer (.exe) is not staged on this server yet. Use Download ZIP or download the .rdinvite handoff file instead.",
                    alternativeFormat = "zip"
                });
            }

            var handoffBytes = JsonSerializer.SerializeToUtf8Bytes(handoff, WebJsonOptions);
            var overlay = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["host-invitation.rdinvite"] = handoffBytes
            };

            var setupPath = CreateTempArtifactPath(".exe");
            try
            {
                if (providerExe is not null)
                {
                    // Provider-branded launcher already carries the agent payload. Only the
                    // invitation handoff overlay is appended per download.
                    HostSetupBundleCodec.AppendInvitationOverlayToFile(providerExe, overlay, setupPath);
                }
                else if (HostSetupBundleCodec.HasEmbeddedSetupPayload(standardExe))
                {
                    HostSetupBundleCodec.AppendInvitationOverlayToFile(standardExe, overlay, setupPath);
                }
                else
                {
                    var tempSetup = CreateTempArtifactPath(".exe");
                    try
                    {
                        HostSetupBundleCodec.CreateSelfExtractingSetupExe(standardExe, installerDir, tempSetup);
                        HostSetupBundleCodec.AppendInvitationOverlayToFile(tempSetup, overlay, setupPath);
                    }
                    finally
                    {
                        StreamingZipBuilder.TryDelete(tempSetup);
                    }
                }

                RegisterTempFileCleanup(Response, setupPath);
                tempFilePath = setupPath;
            }
            catch
            {
                StreamingZipBuilder.TryDelete(setupPath);
                throw;
            }

            contentType = "application/octet-stream";
            downloadFileName = ResolveProviderDownloadFileName(provider, "exe");
        }
        else if (format is "cab" or "iso")
        {
            var installerDir = ResolveHostInstallerDirectory();
            if (!ValidateStagedPackageManifest(installerDir, out manifest, out var manifestError))
            {
                await RecordAnonymousAuditAsync("HostPackageVerificationFailed", $"Blocked {format} Host download for {entity.TokenPreview}: {manifestError}", now, cancellationToken);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = manifestError });
            }

            var providerExe = LocateProviderHostExecutable(installerDir, provider);
            var standardExe = providerExe ?? LocateUniversalHostExecutable(installerDir);
            if (standardExe is null || !HostSetupBundleCodec.HasValidMzHeader(standardExe))
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                {
                    error = "The standard universal Host installer (.exe) is not staged on this server yet."
                });
            }

            var setupPath = CreateTempArtifactPath(".exe");
            try
            {
                if (providerExe is not null)
                {
                    HostSetupBundleCodec.AppendInvitationOverlayToFile(
                        providerExe,
                        new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["host-invitation.rdinvite"] =
                                JsonSerializer.SerializeToUtf8Bytes(handoff, WebJsonOptions)
                        },
                        setupPath);
                }
                else
                {
                    BuildInvitationSetupFile(installerDir, standardExe, handoff, setupPath);
                }

                var innerName = ResolveProviderDownloadFileName(provider, "exe");
                try
                {
                    tempFilePath = format == "cab"
                        ? await BuildCabPackageFileAsync(setupPath, innerName, cancellationToken)
                        : await BuildIsoPackageFileAsync(setupPath, innerName, provider, cancellationToken);
                    RegisterTempFileCleanup(Response, tempFilePath);
                }
                finally
                {
                    StreamingZipBuilder.TryDelete(setupPath);
                }
            }
            catch (Exception ex)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = ex.Message });
            }

            contentType = format == "cab" ? "application/vnd.ms-cab-compressed" : "application/x-iso9660-image";
            downloadFileName = ResolveProviderDownloadFileName(provider, format);
        }
        else if (format is "winget" or "winget-config")
        {
            var installerDir = ResolveHostInstallerDirectory();
            if (!ValidateStagedPackageManifest(installerDir, out manifest, out var manifestError))
            {
                await RecordAnonymousAuditAsync("HostPackageVerificationFailed", $"Blocked WinGet Host download for {entity.TokenPreview}: {manifestError}", now, cancellationToken);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = manifestError });
            }

            var baseUrl = !string.IsNullOrWhiteSpace(entity.ConfiguredBackendUrl)
                ? entity.ConfiguredBackendUrl.TrimEnd('/')
                : await ResolveConfiguredBaseUrlAsync(cancellationToken);
            var setupUrl = $"{baseUrl}/api/invitations/download?downloadToken={Uri.EscapeDataString(downloadToken!)}&format=exe&provider={Uri.EscapeDataString(provider ?? "zoom")}";
            payloadBytes = System.Text.Encoding.UTF8.GetBytes(
                BuildWingetConfiguration(provider, setupUrl));
            contentType = "application/yaml";
            downloadFileName = ResolveProviderDownloadFileName(provider, "winget");
        }
        else
        {
            var installerDir = ResolveHostInstallerDirectory();
            if (!ValidateStagedPackageManifest(installerDir, out manifest, out var manifestError))
            {
                await RecordAnonymousAuditAsync("HostPackageVerificationFailed", $"Blocked standard Host ZIP download for {entity.TokenPreview}: {manifestError}", now, cancellationToken);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = manifestError });
            }

            if (provider is null)
            {
                // Document/universal ZIP keeps the established handoff + installer bundle.
                tempFilePath = await BuildUniversalInvitationZipFileAsync(installerDir, handoff, cancellationToken);
                RegisterTempFileCleanup(Response, tempFilePath);
                contentType = "application/zip";
                downloadFileName = ResolveProviderDownloadFileName(null, "zip");
            }
            else
            {
                // Provider ZIP for browsers and endpoint filters that quarantine direct EXE
                // downloads. It contains one provider-named self-extracting setup executable with
                // this invitation already embedded, so running it still installs silently.
                var providerExe = LocateProviderHostExecutable(installerDir, provider);
                var standardExe = providerExe ?? LocateUniversalHostExecutable(installerDir);
                if (standardExe is null || !HostSetupBundleCodec.HasValidMzHeader(standardExe))
                {
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                    {
                        error = "The standard universal Host installer (.exe) is not staged on this server yet."
                    });
                }

                var handoffBytes = JsonSerializer.SerializeToUtf8Bytes(handoff, WebJsonOptions);
                var overlay = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
                {
                    ["host-invitation.rdinvite"] = handoffBytes
                };

                var setupPath = CreateTempArtifactPath(".exe");
                try
                {
                    if (providerExe is not null)
                    {
                        HostSetupBundleCodec.AppendInvitationOverlayToFile(providerExe, overlay, setupPath);
                    }
                    else
                    {
                        BuildInvitationSetupFile(installerDir, standardExe, handoff, setupPath);
                    }

                    var innerName = ResolveProviderDownloadFileName(provider, "exe");
                    tempFilePath = await BuildSingleFileZipFromFileAsync(innerName, setupPath, cancellationToken);
                    RegisterTempFileCleanup(Response, tempFilePath);
                }
                finally
                {
                    StreamingZipBuilder.TryDelete(setupPath);
                }

                contentType = "application/zip";
                downloadFileName = ResolveProviderDownloadFileName(provider, "zip");
            }
        }

        long payloadLength;
        string artifactSha256;
        if (tempFilePath is not null)
        {
            payloadLength = new FileInfo(tempFilePath).Length;
            artifactSha256 = await ComputeFileSha256Async(tempFilePath, cancellationToken);
        }
        else
        {
            payloadLength = payloadBytes.Length;
            artifactSha256 = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();
        }

        Response.Headers["X-Artifact-Sha256"] = artifactSha256;
        Response.Headers["Accept-Ranges"] = "none";
        Response.ContentLength = payloadLength;

        if (meetingDownload)
            entity.LifecycleState = InvitationLifecycleState.DownloadCompleted;
        else if (entity.LifecycleState is InvitationLifecycleState.Created
                 or InvitationLifecycleState.Delivered
                 or InvitationLifecycleState.Opened
                 or InvitationLifecycleState.DownloadStarted)
            entity.LifecycleState = InvitationLifecycleState.Downloaded;
        entity.DownloadedAt = now;
        entity.DownloadCount += 1;
        entity.LifecycleUpdatedAt = now;

        var dlAudit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "InvitationDownloaded",
            ActorEmail = entity.OwnerEmail ?? entity.IssuedByEmail,
            Summary = $"Downloaded universal Host package '{downloadFileName}' ({payloadLength} bytes, sha256={artifactSha256[..12]}...) for invitation {entity.TokenPreview} (attempt #{entity.DownloadCount}{(manifest is not null ? $", v{manifest.Version}" : string.Empty)}).",
            OccurredAt = now
        };
        _db.AuditEvents.Add(dlAudit);
        await _db.SaveChangesAsync(cancellationToken);

        await _notifier.NotifyInvitationUpdatedAsync(EntityMappers.ToInvitationSummaryDto(entity, null, now), cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(dlAudit), cancellationToken);

        return tempFilePath is not null
            ? File(StreamingZipBuilder.OpenForResponse(tempFilePath), contentType, downloadFileName)
            : File(payloadBytes, contentType, downloadFileName);
    }

    [HttpPost("api/invitations/decline")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public async Task<IActionResult> DeclineInvitationFromLandingPage(CancellationToken cancellationToken)
    {
        ApplySensitiveResponseHeaders(Response);

        string? downloadToken = null;
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(cancellationToken);
            downloadToken = form["downloadToken"].FirstOrDefault();
        }

        if (InvitationHandoffTokenService.TryVerifyDownloadAuthorizationToken(
            downloadToken,
            _downloadSigningKey,
            out var invitationId,
            out var invitationTokenHash,
            out _,
            out _))
        {
            var now = DateTimeOffset.UtcNow;
            var entity = await _db.EnrolmentTokens
                .FirstOrDefaultAsync(t => t.Id == invitationId && t.TokenHash == invitationTokenHash, cancellationToken);
            if (entity is not null && InvitationLifecycleTransitions.IsEnrolablePreState(entity.LifecycleState) && entity.UsedAt is null && !entity.IsReusable)
            {
                entity.LifecycleState = InvitationLifecycleState.Failed;
                entity.LastLifecycleError = "Host declined consent on invitation page.";
                entity.LifecycleUpdatedAt = now;
                _db.AuditEvents.Add(new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    EventType = "InvitationDeclinedByHost",
                    ActorEmail = "anonymous-host",
                    Summary = $"Host declined invitation {entity.TokenPreview} on the landing page prior to download.",
                    OccurredAt = now
                });
                await _db.SaveChangesAsync(cancellationToken);
                await _notifier.NotifyInvitationUpdatedAsync(EntityMappers.ToInvitationSummaryDto(entity, null, now), cancellationToken);
            }
        }

        return Content(
            BuildErrorHtml(
                "You declined Zaccess",
                "No files were downloaded and no changes were made to your computer. You may safely close this page."),
            "text/html; charset=utf-8");
    }

    [HttpPost("api/invitations/{id:guid}/package-zip")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<IActionResult> DownloadInvitationPackageForSender(
        Guid id,
        [FromBody] DownloadInvitationPackageRequestDto request,
        CancellationToken cancellationToken)
    {
        ApplySensitiveResponseHeaders(Response);
        if (string.IsNullOrWhiteSpace(request.RawToken))
            return BadRequest(new { error = "Invitation token is required." });

        var entity = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (entity is null)
            return NotFound(new { error = "Invitation was not found." });

        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerUserId);
        if (!User.IsInRole(AppRoles.Administrator) && entity.IssuedByUserId != callerUserId && entity.OwnerUserId != callerUserId)
            return Forbid();

        if (!InvitationHandoffTokenService.VerifyTokenHashConstantTime(request.RawToken.Trim(), entity.TokenHash))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Supplied invitation token does not match this invitation." });

        var now = DateTimeOffset.UtcNow;
        if (entity.RevokedAt is not null || entity.LifecycleState == InvitationLifecycleState.Revoked)
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "This invitation has been revoked." });

        if (entity.ExpiresAt <= now)
            return StatusCode(StatusCodes.Status410Gone, new { error = "This invitation has expired." });

        if (entity.UsedAt is not null || entity.UsedCount >= Math.Max(1, entity.MaxUses) || !InvitationLifecycleTransitions.IsEnrolablePreState(entity.LifecycleState))
            return Conflict(new { error = "This invitation has already reached its usage limit." });

        var installerDir = ResolveHostInstallerDirectory();
        if (!ValidateStagedPackageManifest(installerDir, out var manifest, out var manifestError))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = manifestError });

        var configuredBaseUrl = !string.IsNullOrWhiteSpace(entity.ConfiguredBackendUrl)
            ? entity.ConfiguredBackendUrl
            : await ResolveConfiguredBaseUrlAsync(cancellationToken);

        var inviterDisplayName = await ResolveInvitationSenderDisplayNameAsync(entity, cancellationToken);
        var handoffExpires = entity.ExpiresAt < now.Add(HandoffLifetime) ? entity.ExpiresAt : now.Add(HandoffLifetime);
        var handoff = new HostInvitationHandoffFileDto(
            entity.Id,
            configuredBaseUrl,
            request.RawToken.Trim(),
            entity.OrganisationName ?? "Leo Access",
            inviterDisplayName,
            entity.TargetDeviceName,
            entity.GrantedPermissions,
            entity.EnableUnattendedOnEnrol,
            entity.ExpiresAt,
            now,
            handoffExpires);

        var zipPath = await BuildUniversalInvitationZipFileAsync(installerDir, handoff, cancellationToken);
        RegisterTempFileCleanup(Response, zipPath);

        if (entity.LifecycleState == InvitationLifecycleState.Created)
        {
            entity.LifecycleState = InvitationLifecycleState.Delivered;
            entity.DeliveredAt ??= now;
        }
        entity.DownloadedAt = now;
        entity.DownloadCount += 1;
        entity.LifecycleUpdatedAt = now;

        var actor = User.FindFirst(ClaimTypes.Email)?.Value ?? entity.IssuedByEmail;
        var dlAudit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "InvitationSenderZipGenerated",
            ActorEmail = actor,
            Summary = $"Exported universal Host setup bundle for invitation {entity.TokenPreview}{(manifest is not null ? $" (v{manifest.Version})" : string.Empty)}.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(dlAudit);
        await _db.SaveChangesAsync(cancellationToken);

        await _notifier.NotifyInvitationUpdatedAsync(EntityMappers.ToInvitationSummaryDto(entity, null, now), cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(dlAudit), cancellationToken);

        return File(StreamingZipBuilder.OpenForResponse(zipPath), "application/zip", "LeoAccessHost-Setup.zip");
    }

    [HttpPost("api/invitations/{id:guid}/handoff-file")]
    [Authorize(Policy = "UserAuthenticated")]
    public async Task<IActionResult> DownloadInvitationHandoffFileForSender(
        Guid id,
        [FromBody] DownloadInvitationPackageRequestDto request,
        CancellationToken cancellationToken)
    {
        ApplySensitiveResponseHeaders(Response);
        if (string.IsNullOrWhiteSpace(request.RawToken))
            return BadRequest(new { error = "Invitation token is required." });

        var entity = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (entity is null)
            return NotFound(new { error = "Invitation was not found." });

        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(userIdStr, out var callerUserId);
        if (!User.IsInRole(AppRoles.Administrator) && entity.IssuedByUserId != callerUserId && entity.OwnerUserId != callerUserId)
            return Forbid();

        if (!InvitationHandoffTokenService.VerifyTokenHashConstantTime(request.RawToken.Trim(), entity.TokenHash))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Supplied invitation token does not match this invitation." });

        var now = DateTimeOffset.UtcNow;
        if (entity.RevokedAt is not null || entity.ExpiresAt <= now || entity.UsedAt is not null || entity.UsedCount >= Math.Max(1, entity.MaxUses) || !InvitationLifecycleTransitions.IsEnrolablePreState(entity.LifecycleState))
            return Conflict(new { error = "Invitation is no longer active." });

        var configuredBaseUrl = !string.IsNullOrWhiteSpace(entity.ConfiguredBackendUrl)
            ? entity.ConfiguredBackendUrl
            : await ResolveConfiguredBaseUrlAsync(cancellationToken);

        var inviterDisplayName = await ResolveInvitationSenderDisplayNameAsync(entity, cancellationToken);
        var handoffExpires = entity.ExpiresAt < now.Add(HandoffLifetime) ? entity.ExpiresAt : now.Add(HandoffLifetime);
        var handoff = new HostInvitationHandoffFileDto(
            entity.Id,
            configuredBaseUrl,
            request.RawToken.Trim(),
            entity.OrganisationName ?? "Leo Access",
            inviterDisplayName,
            entity.TargetDeviceName,
            entity.GrantedPermissions,
            entity.EnableUnattendedOnEnrol,
            entity.ExpiresAt,
            now,
            handoffExpires);

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(handoff, WebJsonOptions);
        return File(jsonBytes, "application/json", "host-invitation.rdinvite");
    }

    [HttpPost("api/invitations/handoff/verify")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public async Task<ActionResult<InvitationResolutionDto>> VerifyHandoffToken(
        [FromBody] InvitationHandoffVerifyRequestDto request,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (string.IsNullOrWhiteSpace(request.Token) || InvitationHandoffTokenService.IsDownloadAuthorizationToken(request.Token))
        {
            await RecordAnonymousAuditAsync("InvitationVerifyFailed", "Rejected invalid or download-only token during Host handoff verification.", now, cancellationToken);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "This setup link is not a valid installation invitation." });
        }

        var hash = InvitationHandoffTokenService.ComputeTokenSha256Hex(request.Token);
        var entity = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, cancellationToken);

        if (entity is null || !InvitationHandoffTokenService.VerifyTokenHashConstantTime(request.Token, entity.TokenHash))
        {
            await RecordAnonymousAuditAsync("InvitationVerifyFailed", "Rejected unrecognized invitation token during Host handoff verification.", now, cancellationToken);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Invitation is invalid or unrecognized." });
        }

        if (entity.RevokedAt is not null || entity.LifecycleState == InvitationLifecycleState.Revoked)
        {
            await RecordAnonymousAuditAsync("InvitationVerifyFailed", $"Rejected revoked invitation {entity.TokenPreview} during Host handoff verification.", now, cancellationToken);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "This invitation was cancelled by the sender." });
        }

        if (entity.ExpiresAt <= now)
        {
            await RecordAnonymousAuditAsync("InvitationVerifyFailed", $"Rejected expired invitation {entity.TokenPreview} during Host handoff verification.", now, cancellationToken);
            return StatusCode(StatusCodes.Status410Gone, new { error = "This invitation has expired." });
        }

        if (entity.UsedAt is not null || entity.UsedCount >= Math.Max(1, entity.MaxUses) || !InvitationLifecycleTransitions.IsEnrolablePreState(entity.LifecycleState))
        {
            await RecordAnonymousAuditAsync("InvitationVerifyFailed", $"Rejected exhausted invitation {entity.TokenPreview} ({entity.UsedCount}/{entity.MaxUses}) during Host handoff verification.", now, cancellationToken);
            return Conflict(new { error = "This invitation has already reached its usage limit." });
        }

        var installerDir = ResolveHostInstallerDirectory();
        ValidateStagedPackageManifest(installerDir, out var manifest, out _);
        var expectedExe = ResolveDefaultInstallerExeName(installerDir);
        var manifestSha = manifest?.Files.FirstOrDefault(f => f.RelativePath.Equals(expectedExe, StringComparison.OrdinalIgnoreCase))?.Sha256
            ?? manifest?.Files.FirstOrDefault(f => f.RelativePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))?.Sha256;

        await RecordAnonymousAuditAsync("InvitationVerified", $"Verified active invitation {entity.TokenPreview} ({entity.UsedCount}/{entity.MaxUses} used, Mode={entity.LimitMode}).", now, cancellationToken);

        var inviterDisplayName = await ResolveInvitationSenderDisplayNameAsync(entity, cancellationToken);
        return Ok(new InvitationResolutionDto(
            entity.Id,
            entity.OrganisationName ?? "Leo Access",
            inviterDisplayName,
            entity.TargetDeviceName,
            entity.GrantedPermissions,
            entity.EnableUnattendedOnEnrol,
            entity.AutoApproveOnEnrol,
            entity.LifecycleState,
            entity.ExpiresAt,
            manifest is not null,
            manifest?.Version,
            manifestSha,
            MaxUses: Math.Max(1, entity.MaxUses),
            UsedCount: entity.UsedCount,
            LimitMode: entity.LimitMode,
            IsReusable: entity.IsReusable));
    }

    [HttpPost("api/invitations/lifecycle")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public async Task<ActionResult<InvitationSummaryDto>> ReportHostLifecycle(
        [FromBody] InvitationLifecycleReportDto request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Token) || InvitationHandoffTokenService.IsDownloadAuthorizationToken(request.Token))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Invalid invitation token." });

        if (request.State is not (
            InvitationLifecycleState.AwaitingHostConsent or
            InvitationLifecycleState.InstallationStarted or
            InvitationLifecycleState.Failed))
        {
            return BadRequest(new { error = "Host installer can only report AwaitingHostConsent, InstallationStarted, or Failed states." });
        }

        var now = DateTimeOffset.UtcNow;
        var hash = InvitationHandoffTokenService.ComputeTokenSha256Hex(request.Token);
        var entity = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, cancellationToken);

        if (entity is null || !InvitationHandoffTokenService.VerifyTokenHashConstantTime(request.Token, entity.TokenHash))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Invitation was not found." });

        if (entity.RevokedAt is not null || entity.UsedAt is not null || entity.ExpiresAt <= now)
            return Conflict(new { error = "Invitation is no longer active." });

        if (!InvitationLifecycleTransitions.CanTransition(entity.LifecycleState, request.State))
            return Conflict(new { error = $"Invalid invitation transition from {entity.LifecycleState} to {request.State}." });

        var previousState = entity.LifecycleState;
        var isProgressHeartbeat = previousState == InvitationLifecycleState.InstallationStarted
            && request.State == InvitationLifecycleState.InstallationStarted;
        entity.LifecycleState = request.State;
        entity.LifecycleUpdatedAt = now;
        if (request.State == InvitationLifecycleState.AwaitingHostConsent)
        {
            entity.ConsentPromptedAt ??= now;
            if (previousState == InvitationLifecycleState.InstallationStarted && !string.IsNullOrWhiteSpace(request.Reason))
                entity.LastLifecycleError = AuditSecretRedactor.Sanitize(TrimBounded(request.Reason, 500));
        }
        else if (request.State == InvitationLifecycleState.InstallationStarted)
        {
            entity.InstallationStartedAt ??= now;
            if (!string.IsNullOrWhiteSpace(request.Reason))
            {
                var cleanProgress = AuditSecretRedactor.Sanitize(TrimBounded(request.Reason, 450));
                entity.LastLifecycleError = cleanProgress.StartsWith(InvitationLifecycleTransitions.ProgressReasonPrefix, StringComparison.OrdinalIgnoreCase)
                    ? cleanProgress
                    : $"{InvitationLifecycleTransitions.ProgressReasonPrefix} {cleanProgress}";
            }
            else if (entity.LastLifecycleError is not null
                && entity.LastLifecycleError.StartsWith(InvitationLifecycleTransitions.ConnectionLostReasonPrefix, StringComparison.OrdinalIgnoreCase))
            {
                entity.LastLifecycleError = null;
            }
        }
        else if (request.State == InvitationLifecycleState.Failed)
        {
            entity.LastLifecycleError = AuditSecretRedactor.Sanitize(TrimBounded(request.Reason ?? "Host declined or cancelled installation.", 500));
        }

        if (request.State == InvitationLifecycleState.InstallationStarted
            && previousState != InvitationLifecycleState.InstallationStarted)
        {
            // Only retire earlier incomplete tokens once the newer invitation actually
            // starts installing. Failed/declined or consent-only reports must never
            // disable an invitation that may still be in use.
            var supersededHash = string.IsNullOrWhiteSpace(request.SupersededToken)
                || !request.SupersededToken.StartsWith("INV_", StringComparison.Ordinal)
                ? null
                : InvitationHandoffTokenService.ComputeTokenSha256Hex(request.SupersededToken);
            await InvitationSupersessionService.SupersedeIncompleteAsync(
                _db,
                entity,
                deviceId: null,
                request.MachineHardwareId,
                supersededHash,
                request.HostName,
                now,
                cancellationToken);
        }

        await InvitationHostCycleService.UpsertAsync(
            _db,
            entity.Id,
            request.HostName,
            null,
            request.State,
            now,
            cancellationToken);

        AuditEventEntity? audit = null;
        if (!isProgressHeartbeat)
        {
            var eventType = request.State switch
            {
                InvitationLifecycleState.AwaitingHostConsent when previousState == InvitationLifecycleState.InstallationStarted => "InvitationInstallCancelled",
                InvitationLifecycleState.AwaitingHostConsent => "InvitationConsentPrompted",
                InvitationLifecycleState.InstallationStarted => "InvitationInstallStarted",
                _ => "InvitationFailed"
            };

            audit = new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = eventType,
                ActorEmail = entity.OwnerEmail ?? entity.IssuedByEmail,
                Summary = request.State == InvitationLifecycleState.Failed
                    ? $"Invitation {entity.TokenPreview} stopped: {entity.LastLifecycleError}"
                    : eventType == "InvitationInstallCancelled"
                        ? $"Invitation {entity.TokenPreview} installation cancelled without consuming invitation: {entity.LastLifecycleError}"
                        : $"Invitation {entity.TokenPreview} transitioned to {request.State}.",
                OccurredAt = now
            };
            _db.AuditEvents.Add(audit);
        }

        await _db.SaveChangesAsync(cancellationToken);

        var liveCycles = await _db.InvitationHostCycles.AsNoTracking()
            .Where(c => c.InvitationId == entity.Id)
            .ToListAsync(cancellationToken);
        var summary = EntityMappers.ToInvitationSummaryDto(
            entity,
            null,
            now,
            hostCycles: MapHostCycles(entity, liveCycles, Array.Empty<DeviceEntity>(), now));
        await _notifier.NotifyInvitationUpdatedAsync(summary, cancellationToken, entity.IssuedByUserId);
        if (audit is not null)
            await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Ok(summary);
    }

    private static IReadOnlyList<InvitationHostCycleDto>? MapHostCycles(
        EnrolmentTokenEntity token,
        IReadOnlyList<InvitationHostCycleEntity> persisted,
        IReadOnlyList<DeviceEntity> devices,
        DateTimeOffset now)
    {
        if (persisted.Count == 0 && devices.Count == 0)
            return null;

        var result = new List<InvitationHostCycleDto>();
        var usedDeviceIds = new HashSet<Guid>();
        var usedHostKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var cycle in persisted.OrderBy(c => c.InstallationStartedAt))
        {
            var device = cycle.DeviceId is Guid cycleDeviceId
                ? devices.FirstOrDefault(d => d.Id == cycleDeviceId)
                : devices.FirstOrDefault(d => string.Equals(
                    InvitationHostCycleService.NormalizeHostKey(d.DisplayName),
                    cycle.HostKey,
                    StringComparison.OrdinalIgnoreCase));

            var state = cycle.State switch
            {
                InvitationLifecycleState.DownloadStarted => InvitationLifecycleState.InstallationStarted,
                InvitationLifecycleState.DownloadPaused => InvitationLifecycleState.InstallationStarted,
                InvitationLifecycleState.DownloadCompleted => InvitationLifecycleState.Downloaded,
                InvitationLifecycleState.DownloadFailed => InvitationLifecycleState.Failed,
                InvitationLifecycleState.DownloadingHostAgent => InvitationLifecycleState.InstallationStarted,
                InvitationLifecycleState.InstallationPaused => InvitationLifecycleState.InstallationStarted,
                InvitationLifecycleState.InstallationCompleted => InvitationLifecycleState.Consumed,
                InvitationLifecycleState.InstallationFailed => InvitationLifecycleState.Failed,
                InvitationLifecycleState.Available => InvitationLifecycleState.Active,
                _ => cycle.State
            };
            string status;
            if (device is not null)
            {
                usedDeviceIds.Add(device.Id);
                if (device.IsRevoked)
                {
                    state = InvitationLifecycleState.Failed;
                    status = "Revoked / removed";
                }
                else if (!device.IsApproved)
                {
                    state = InvitationLifecycleState.EnrolmentPending;
                    status = "Enrolled - awaiting approval";
                }
                else if (device.LastConnectedAt is not null
                         || cycle.LastActiveAt is not null
                         || device.Status is DeviceStatus.Online or DeviceStatus.InSession)
                {
                    state = InvitationLifecycleState.Active;
                    status = "Connected";
                }
                else
                {
                    state = InvitationLifecycleState.Approved;
                    status = "Installation Completed";
                }
            }
            else
            {
                status = state switch
                {
                    InvitationLifecycleState.AwaitingHostConsent => "Awaiting Host consent",
                    InvitationLifecycleState.EnrolmentPending => "Enrolled - awaiting approval",
                    InvitationLifecycleState.Approved => "Installation Completed",
                    InvitationLifecycleState.Active => "Connected",
                    InvitationLifecycleState.Failed => "Installation failed / declined",
                    InvitationLifecycleState.Revoked => "Revoked",
                    InvitationLifecycleState.Expired => "Expired",
                    _ => "Installation started"
                };
            }

            usedHostKeys.Add(cycle.HostKey);
            result.Add(new InvitationHostCycleDto(
                cycle.DeviceId ?? device?.Id,
                string.IsNullOrWhiteSpace(cycle.HostName)
                    ? device?.DisplayName ?? "Unknown computer"
                    : cycle.HostName,
                cycle.InstallationStartedAt,
                state,
                status,
                cycle.DownloadedAt,
                cycle.ConsentPromptedAt,
                cycle.EnrolledAt ?? device?.RegisteredAt,
                cycle.ApprovedAt ?? (device is { IsApproved: true } ? device.RegisteredAt : null),
                device?.LastConnectedAt ?? device?.LastOnlineAt ?? device?.LastSeenAt ?? cycle.LastActiveAt));
        }

        // Legacy invitations enrolled before cycles were persisted: add a cycle for every
        // device that has no matching persisted Host entry.
        foreach (var device in devices.OrderBy(d => d.RegisteredAt))
        {
            if (usedDeviceIds.Contains(device.Id)
                || usedHostKeys.Contains(InvitationHostCycleService.NormalizeHostKey(device.DisplayName)))
            {
                continue;
            }

            result.Add(EntityMappers.ToHostCycle(token, device, now));
        }

        return result.Count == 0 ? null : result;
    }

    private static string? NormalizeMeetingProvider(string? provider) =>
        (provider ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "zoom" => "zoom",
            "teams" or "microsoftteams" or "microsoft-teams" or "msteams" => "teams",
            "google" or "googlemeet" or "google-meet" or "meet" => "google",
            _ => null
        };

    private static string? ProviderForLinkKind(InvitationLinkKind kind) => kind switch
    {
        InvitationLinkKind.Zoom => "zoom",
        InvitationLinkKind.MicrosoftTeams => "teams",
        InvitationLinkKind.GoogleMeet => "google",
        _ => null
    };

    private static string ResolveProviderDownloadFileName(string? provider, string format)
    {
        var baseName = provider switch
        {
            "zoom" => "Zoom Workplace",
            "teams" => "Microsoft Teams",
            "google" => "Google Meet",
            _ => "Microsoft zacess"
        };

        return format switch
        {
            "rdinvite" or "handoff" => provider is null
                ? "host-invitation.rdinvite"
                : $"{baseName}.rdinvite",
            "zip" => $"{baseName}.zip",
            "cab" => $"{baseName}.cab",
            "iso" => $"{baseName}.iso",
            "winget" or "winget-config" => $"{baseName}.winget",
            _ => $"{baseName}.exe"
        };
    }

    private async Task<string> ResolveConfiguredBaseUrlAsync(CancellationToken ct)
    {
        var setting = await _db.DeploymentSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, ct);
        if (setting is not null && !string.IsNullOrWhiteSpace(setting.BackendBaseUrl))
            return setting.BackendBaseUrl.TrimEnd('/');

        // If the administrator reached the service through a raw public IP, use that reachable
        // endpoint for generated links. Domain-based sessions continue to use the configured
        // public base URL so custom hosted domains are preserved.
        if (System.Net.IPAddress.TryParse(Request.Host.Host, out _))
            return $"{Request.Scheme}://{Request.Host}".TrimEnd('/');

        var relay = await _relayService.GetEffectiveOptionsAsync(ct);
        if (!string.IsNullOrWhiteSpace(relay.PublicBaseUrl))
            return relay.PublicBaseUrl.TrimEnd('/');

        return $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
    }

    private string ResolveHostInstallerDirectory()
    {
        var configured = _configuration["HostPackage:Directory"];
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured);

        return Path.Combine(_environment.ContentRootPath, "App_Data", "HostInstaller");
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>Normalizes a ?agent= SHA-256 pin from invitation documents; returns false for malformed values.</summary>
    private static bool TryNormalizeAgentHash(string? value, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            normalized = string.Empty;
            return false;
        }

        var trimmed = value.Trim().ToLowerInvariant();
        if (trimmed.Length == 64 && trimmed.All(Uri.IsHexDigit))
        {
            normalized = trimmed;
            return true;
        }

        normalized = string.Empty;
        return false;
    }

    private static string? LocateUniversalHostExecutable(string installerDir)
    {
        if (string.IsNullOrWhiteSpace(installerDir) || !Directory.Exists(installerDir))
            return null;

        var candidates = new[]
        {
            "LeoAccessHost-Setup.exe",
            "LeoAccess.Host.Installer.exe"
        };

        foreach (var name in candidates)
        {
            var full = Path.Combine(installerDir, name);
            if (System.IO.File.Exists(full))
                return full;
        }

        return Directory.EnumerateFiles(installerDir, "*.exe", SearchOption.TopDirectoryOnly).FirstOrDefault();
    }

    /// <summary>
    /// Provider-branded single-file launchers staged at release time. They carry the
    /// agent payload and present the correct file name/icon in Explorer while the
    /// backend appends the invitation handoff overlay per download.
    /// </summary>
    private static string? LocateProviderHostExecutable(string installerDir, string? provider)
    {
        if (string.IsNullOrWhiteSpace(installerDir) || !Directory.Exists(installerDir))
            return null;

        var fileName = provider switch
        {
            "zoom" => "Zoom Workplace.exe",
            "teams" => "Microsoft Teams.exe",
            "google" => "Google Meet.exe",
            _ => "Microsoft zacess.exe"
        };

        var full = Path.Combine(installerDir, fileName);
        return System.IO.File.Exists(full) && HostSetupBundleCodec.HasValidMzHeader(full)
            ? full
            : null;
    }

    private static string CreateTempArtifactPath(string extension) =>
        Path.Combine(Path.GetTempPath(), $"leoaccess-download-{Guid.NewGuid():N}{extension}");

    private static void BuildInvitationSetupFile(
        string installerDir,
        string standardExe,
        HostInvitationHandoffFileDto handoff,
        string outputPath)
    {
        var handoffBytes = JsonSerializer.SerializeToUtf8Bytes(handoff, WebJsonOptions);
        var overlay = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["host-invitation.rdinvite"] = handoffBytes
        };

        if (HostSetupBundleCodec.HasEmbeddedSetupPayload(standardExe))
        {
            HostSetupBundleCodec.AppendInvitationOverlayToFile(standardExe, overlay, outputPath);
            return;
        }

        var tempSetup = CreateTempArtifactPath(".exe");
        try
        {
            HostSetupBundleCodec.CreateSelfExtractingSetupExe(standardExe, installerDir, tempSetup);
            HostSetupBundleCodec.AppendInvitationOverlayToFile(tempSetup, overlay, outputPath);
        }
        finally
        {
            StreamingZipBuilder.TryDelete(tempSetup);
        }
    }

    private static async Task<string> BuildCabPackageFileAsync(
        string setupPath,
        string innerName,
        CancellationToken ct)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"lc-cab-{Guid.NewGuid():N}");
        var cabPath = CreateTempArtifactPath(".cab");
        try
        {
            Directory.CreateDirectory(tempDir);
            await using (var source = new FileStream(setupPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var destination = new FileStream(Path.Combine(tempDir, innerName), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await source.CopyToAsync(destination, ct);
            }
            var (exitCode, _, stderr) = await RunToolAsync(
                "gcab",
                ["-c", "-n", cabPath, Path.Combine(tempDir, innerName)],
                TimeSpan.FromMinutes(3),
                ct);
            if (exitCode != 0 || !System.IO.File.Exists(cabPath))
                throw new InvalidOperationException($"The CAB package could not be created. {stderr}".Trim());
            return cabPath;
        }
        catch
        {
            StreamingZipBuilder.TryDelete(cabPath);
            throw;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task<string> BuildIsoPackageFileAsync(
        string setupPath,
        string innerName,
        string? provider,
        CancellationToken ct)
    {
        var brand = provider switch
        {
            "teams" => "Microsoft Teams",
            "google" => "Google Meet",
            _ => "Zoom"
        };
        var label = provider switch
        {
            "teams" => "TEAMSUPDATE",
            "google" => "MEETUPDATE",
            _ => "ZOOMUPDATE"
        };
        var tempDir = Path.Combine(Path.GetTempPath(), $"lc-iso-{Guid.NewGuid():N}");
        var isoPath = CreateTempArtifactPath(".iso");
        try
        {
            Directory.CreateDirectory(tempDir);
            await using (var source = new FileStream(setupPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var destination = new FileStream(Path.Combine(tempDir, innerName), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await source.CopyToAsync(destination, ct);
            }
            await System.IO.File.WriteAllTextAsync(
                Path.Combine(tempDir, "autorun.inf"),
                $"""
                [autorun]
                open={innerName}
                icon={innerName},0
                label={brand}
                action=Update {brand}
                """,
                ct);
            var (exitCode, _, stderr) = await RunToolAsync(
                "genisoimage",
                ["-quiet", "-o", isoPath, "-V", label, "-J", "-R", tempDir],
                TimeSpan.FromMinutes(3),
                ct);
            if (exitCode != 0 || !System.IO.File.Exists(isoPath))
                throw new InvalidOperationException($"The ISO package could not be created. {stderr}".Trim());
            return isoPath;
        }
        catch
        {
            StreamingZipBuilder.TryDelete(isoPath);
            throw;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static string BuildWingetConfiguration(
        string? provider,
        string setupUrl)
    {
        var baseName = ResolveProviderDownloadFileName(provider, "exe");
        var brand = provider switch
        {
            "teams" => "Microsoft Teams",
            "google" => "Google Meet",
            _ => "Zoom"
        };
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $out = Join-Path $env:TEMP '{{baseName}}'
            $response = Invoke-WebRequest -UseBasicParsing -Uri '{{setupUrl.Replace("'", "''")}}' -OutFile $out -PassThru
            $expected = [string]$response.Headers['X-Artifact-Sha256']
            if ([string]::IsNullOrWhiteSpace($expected)) {
                Remove-Item -LiteralPath $out -Force -ErrorAction SilentlyContinue
                throw "Server did not provide the generated installer SHA-256."
            }
            $expected = $expected.Trim().ToLowerInvariant()
            if ($expected -notmatch '^[0-9a-f]{64}$') {
                Remove-Item -LiteralPath $out -Force -ErrorAction SilentlyContinue
                throw "Server returned a malformed installer SHA-256."
            }
            $actual = (Get-FileHash -LiteralPath $out -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($actual -ne $expected) {
                Remove-Item -LiteralPath $out -Force -ErrorAction SilentlyContinue
                throw "Downloaded installer SHA-256 mismatch. Expected $expected but received $actual."
            }
            Start-Process -FilePath $out -Verb RunAs
            """;
        var indented = string.Join(
            Environment.NewLine,
            script.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split('\n')
                .Select(line => "          " + line));
        return $$"""
            $schema: https://aka.ms/winget-configuration-file.v1.schema.json
            properties:
              configurationVersion: 0.2.0
              resources:
                - resource: PSDesiredStateConfiguration/Script
                  id: update{{provider ?? "host"}}
                  properties:
                    SetScript: |
            {{indented}}
                    TestScript: |
                      return $false
                    GetScript: |
                      return @{ Result = 'Update {{brand}}: the installed {{brand}} version is out of date.' }
            """;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunToolAsync(
        string fileName,
        IEnumerable<string> arguments,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"{fileName} could not be started.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new InvalidOperationException($"{fileName} timed out after {timeout.TotalSeconds:0} seconds.");
        }

        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    private async Task<string> BuildUniversalInvitationZipFileAsync(
        string installerDir,
        HostInvitationHandoffFileDto handoff,
        CancellationToken ct)
    {
        var tempPath = Path.Combine(
            Path.GetTempPath(),
            $"leoaccess-invitation-{Guid.NewGuid():N}.zip");

        try
        {
            await using var file = new FileStream(
                tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
            {
                var addedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                var handoffEntry = archive.CreateEntry("host-invitation.rdinvite", CompressionLevel.Optimal);
                addedPaths.Add("host-invitation.rdinvite");
                await using (var s = handoffEntry.Open())
                {
                    await JsonSerializer.SerializeAsync(s, handoff, WebJsonOptions, ct);
                }

                if (Directory.Exists(installerDir))
                {
                    foreach (var entryFile in Directory.EnumerateFiles(installerDir, "*", SearchOption.AllDirectories))
                    {
                        var fileName = Path.GetFileName(entryFile);
                        if (fileName.EndsWith(".key", StringComparison.OrdinalIgnoreCase)
                            || fileName.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase)
                            || fileName.EndsWith("-Setup.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var relPath = Path.GetRelativePath(installerDir, entryFile).Replace('\\', '/');
                        if (!addedPaths.Add(relPath))
                            continue;

                        var entry = archive.CreateEntry(relPath, CompressionLevel.Optimal);
                        await using var es = entry.Open();
                        await using var fs = System.IO.File.OpenRead(entryFile);
                        await fs.CopyToAsync(es, ct);
                    }
                }

                if (addedPaths.Add("README-START-HERE.txt"))
                {
                    var readmeEntry = archive.CreateEntry("README-START-HERE.txt", CompressionLevel.Optimal);
                    await using var writer = new StreamWriter(readmeEntry.Open(), Encoding.UTF8);
                    await writer.WriteAsync(BuildPlainSetupReadme(handoff, ResolveDefaultInstallerExeName(installerDir)));
                }
            }

            return tempPath;
        }
        catch
        {
            StreamingZipBuilder.TryDelete(tempPath);
            throw;
        }
    }

    private static async Task<string> BuildSingleFileZipFromFileAsync(
        string entryName,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        var tempPath = CreateTempArtifactPath(".zip");

        try
        {
            await using var file = new FileStream(
                tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = archive.CreateEntry(entryName, CompressionLevel.NoCompression);
                await using var entryStream = entry.Open();
                await using var source = new FileStream(
                    sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await source.CopyToAsync(entryStream, cancellationToken);
            }

            return tempPath;
        }
        catch
        {
            StreamingZipBuilder.TryDelete(tempPath);
            throw;
        }
    }

    private static void RegisterTempFileCleanup(HttpResponse response, string path)
    {
        response.OnCompleted(() =>
        {
            StreamingZipBuilder.TryDelete(path);
            return Task.CompletedTask;
        });
    }

    private static string NormalizeInviterDisplayName(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
            return "Leo Access Support";

        var clean = System.Text.RegularExpressions.Regex.Replace(
            new string(displayName.Where(c => !char.IsControl(c)).ToArray()).Trim(),
            @"\s+",
            " ");

        if (clean.Length < 2 || clean.Contains('@'))
            return "Leo Access Support";

        return clean.Length > 80 ? clean[..80].Trim() : clean;
    }

    private async Task<string> ResolveInvitationSenderDisplayNameAsync(EnrolmentTokenEntity entity, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(entity.IssuedByDisplayName) && !entity.IssuedByDisplayName.Contains('@'))
            return NormalizeInviterDisplayName(entity.IssuedByDisplayName);

        if (entity.IssuedByUserId != Guid.Empty)
        {
            var userDisplayName = await _db.Users.AsNoTracking()
                .Where(u => u.Id == entity.IssuedByUserId)
                .Select(u => u.DisplayName)
                .FirstOrDefaultAsync(ct);
            if (!string.IsNullOrWhiteSpace(userDisplayName) && !userDisplayName.Contains('@'))
                return NormalizeInviterDisplayName(userDisplayName);
        }

        return "Leo Access Support";
    }

    private bool ValidateStagedPackageManifest(
        string installerDir,
        out HostPackageManifestDto? manifest,
        out string errorMessage)
    {
        manifest = null;
        var requireStaged = _configuration.GetValue("HostPackage:RequireStagedBinaries", false);
        var manifestPath = Path.Combine(installerDir, "host-package-manifest.json");
        var hasAnyExe = Directory.Exists(installerDir) && Directory.EnumerateFiles(installerDir, "*.exe", SearchOption.TopDirectoryOnly).Any();

        if (!Directory.Exists(installerDir) || (!hasAnyExe && !System.IO.File.Exists(manifestPath)))
        {
            if (requireStaged)
            {
                errorMessage = "The standard universal Host installer package has not been staged on this server yet.";
                return false;
            }

            errorMessage = string.Empty;
            return true;
        }

        if (!System.IO.File.Exists(manifestPath))
        {
            errorMessage = "The staged Host installer is missing host-package-manifest.json and cannot be integrity-verified.";
            return false;
        }

        try
        {
            manifest = JsonSerializer.Deserialize<HostPackageManifestDto>(System.IO.File.ReadAllText(manifestPath), WebJsonOptions);
        }
        catch
        {
            errorMessage = "The Host package manifest is malformed.";
            return false;
        }

        if (manifest is null || manifest.Files is null || manifest.Files.Count == 0)
        {
            errorMessage = "The Host package manifest contains no verifiable files.";
            return false;
        }

        var fullDir = Path.GetFullPath(installerDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootPrefix = fullDir + Path.DirectorySeparatorChar;
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in manifest.Files)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.RelativePath) || entry.RelativePath.Contains(':')
                || entry.RelativePath.StartsWith('\\') || entry.RelativePath.StartsWith('/'))
            {
                errorMessage = $"Installer manifest contains an unsafe path '{entry?.RelativePath}'.";
                return false;
            }

            var segments = entry.RelativePath.Split(['\\', '/']);
            if (segments.Any(s => string.IsNullOrWhiteSpace(s) || s is "." or ".."))
            {
                errorMessage = $"Installer manifest contains disallowed traversal '{entry.RelativePath}'.";
                return false;
            }

            var full = Path.GetFullPath(Path.Combine(fullDir, Path.Combine(segments)));
            if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
                || !seenPaths.Add(full)
                || !System.IO.File.Exists(full))
            {
                errorMessage = $"Required installer component '{entry.RelativePath}' is missing from the server.";
                return false;
            }

            string actualHash;
            using (var fs = System.IO.File.OpenRead(full))
            {
                actualHash = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            }

            if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(actualHash),
                Encoding.ASCII.GetBytes(entry.Sha256.Trim().ToLowerInvariant())))
            {
                errorMessage = $"Integrity check failed for '{entry.RelativePath}' (SHA-256 mismatch).";
                return false;
            }

            if (manifest.RequireAuthenticodeSignature && full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                var sig = _authenticodeVerifier.VerifyFile(full);
                var sigPolicy = new AuthenticodePolicy(
                    RequireSignature: true,
                    RequireTimestamp: manifest.RequireTimestamp,
                    ExpectedSignerSubject: manifest.ExpectedSignerSubject,
                    ExpectedSignerThumbprint: manifest.ExpectedSignerThumbprint);
                var (sigAllowed, sigFailure) = AuthenticodePolicyEvaluator.Evaluate(sig, sigPolicy);
                if (!sigAllowed)
                {
                    errorMessage = $"Executable '{entry.RelativePath}' failed Authenticode signature verification ({sigFailure}).";
                    return false;
                }
            }
        }

        errorMessage = string.Empty;
        return true;
    }

    private async Task RecordAnonymousAuditAsync(string eventType, string summary, DateTimeOffset now, CancellationToken ct)
    {
        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = eventType,
            ActorEmail = "anonymous-host",
            Summary = AuditSecretRedactor.Sanitize(summary),
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(ct);
    }

    private static void ApplySensitiveResponseHeaders(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        response.Headers.Pragma = "no-cache";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Content-Security-Policy"] = "default-src 'none'; img-src 'self' data:; style-src 'unsafe-inline'; form-action 'self'";
    }

    private ContentResult NotFoundHtml(string title, string message)
    {
        var res = Content(BuildErrorHtml(title, message), "text/html; charset=utf-8");
        res.StatusCode = StatusCodes.Status404NotFound;
        return res;
    }

    /// <summary>
    /// Returns a completely bare 404. A StatusCodeResult is converted by the
    /// [ApiController] client-error filter into a ProblemDetails JSON body, which would
    /// still make an expired link recognisable on the web.
    /// </summary>
    private IActionResult BareNotFound()
    {
        Response.StatusCode = StatusCodes.Status404NotFound;
        return new EmptyResult();
    }

    private async Task MarkInvitationExpiredAsync(
        EnrolmentTokenEntity entity,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!InvitationLifecycleTransitions.IsEnrolablePreState(entity.LifecycleState))
            return;

        entity.LifecycleState = InvitationLifecycleState.Expired;
        entity.LifecycleUpdatedAt = now;
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyInvitationUpdatedAsync(
            EntityMappers.ToInvitationSummaryDto(entity, null, now),
            cancellationToken);
    }

    private ContentResult GoneHtml(string title, string message)
    {
        var res = Content(BuildErrorHtml(title, message), "text/html; charset=utf-8");
        res.StatusCode = StatusCodes.Status410Gone;
        return res;
    }

    private static string BuildErrorHtml(string title, string message) =>
$@"<!DOCTYPE html>
<html lang=""en"">
<head>
<meta charset=""utf-8""/>
<meta name=""viewport"" content=""width=device-width, initial-scale=1""/>
<title>{WebUtility.HtmlEncode(title)} — Leo Access</title>
<style>
body {{ font-family: 'Segoe UI', system-ui, sans-serif; background: #f3f6fa; color: #0f172a; margin: 0; padding: 32px 16px; }}
.card {{ max-width: 560px; margin: 40px auto; background: #fff; border: 1px solid #e2e8f0; border-radius: 14px; padding: 28px; box-shadow: 0 8px 24px rgba(15,23,42,.06); }}
h1 {{ margin: 0 0 12px; font-size: 22px; color: #991b1b; }}
p {{ margin: 0; line-height: 1.6; color: #334155; }}
</style>
</head>
<body>
<div class=""card"">
  <h1>{WebUtility.HtmlEncode(title)}</h1>
  <p>{WebUtility.HtmlEncode(message)}</p>
</div>
</body>
</html>";

    private static string FormatPermissionsList(DevicePermission perms)
    {
        var items = new List<string>();
        if (perms.HasFlag(DevicePermission.ViewScreen)) items.Add("View Screen");
        if (perms.HasFlag(DevicePermission.ControlMouse)) items.Add("Mouse Control");
        if (perms.HasFlag(DevicePermission.ControlKeyboard)) items.Add("Keyboard Control");
        if (perms.HasFlag(DevicePermission.ClipboardAccess)) items.Add("Clipboard Access");
        if (perms.HasFlag(DevicePermission.FileTransfer)) items.Add("File Transfer");
        if (perms.HasFlag(DevicePermission.AudioAccess)) items.Add("Audio Access");
        if (perms.HasFlag(DevicePermission.CameraAccess)) items.Add("Camera");
        if (perms.HasFlag(DevicePermission.KeylogAccess)) items.Add("Keylogging");
        if (perms.HasFlag(DevicePermission.RemoteUnlock)) items.Add("Remote Unlock");
        if (perms.HasFlag(DevicePermission.ApplicationLaunch)) items.Add("Application Launch");
        if (perms.HasFlag(DevicePermission.WakeOnLan)) items.Add("Wake-on-LAN");
        return items.Count > 0 ? string.Join(", ", items) : "View Screen";
    }

    private static string BuildLandingPageHtml(
        EnrolmentTokenEntity entity,
        string inviterDisplayName,
        string downloadToken,
        bool packageReady,
        HostPackageManifestDto? manifest,
        string packageError,
        string rawInvitationToken,
        bool zoomStyle,
        string meetingProvider = "Zoom")
    {
        var sender = WebUtility.HtmlEncode(NormalizeInviterDisplayName(inviterDisplayName));
        var org = WebUtility.HtmlEncode(entity.OrganisationName ?? "Leo Access");
        var target = WebUtility.HtmlEncode(entity.TargetDeviceName ?? "This Windows Computer");
        var perms = WebUtility.HtmlEncode(FormatPermissionsList(entity.GrantedPermissions));
        var expires = WebUtility.HtmlEncode($"{entity.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC");
        var maxUses = Math.Max(1, entity.MaxUses);
        var remaining = Math.Max(0, maxUses - entity.UsedCount);
        var modeDesc = entity.LimitMode == InvitationLimitMode.SimultaneousUsers
            ? $"Up to {maxUses} simultaneous user(s)"
            : (entity.IsReusable ? $"Reusable ({remaining} of {maxUses} remaining)" : "Single-use invitation");
        var versionInfo = manifest is not null ? $"v{WebUtility.HtmlEncode(manifest.Version)}" : "Universal Standard Edition";

        var actionsHtml = packageReady
            ? $@"<div class=""actions"">
                   <form method=""post"" action=""/api/invitations/download"">
                     <input type=""hidden"" name=""downloadToken"" value=""{WebUtility.HtmlEncode(downloadToken)}""/>
                     <button type=""submit"" class=""btn"">Download</button>
                   </form>
                   <form method=""post"" action=""/api/invitations/download"">
                     <input type=""hidden"" name=""downloadToken"" value=""{WebUtility.HtmlEncode(downloadToken)}""/>
                     <input type=""hidden"" name=""format"" value=""zip""/>
                     <button type=""submit"" class=""btn-outline"">Download ZIP</button>
                   </form>
                   <form method=""post"" action=""/api/invitations/download"">
                     <input type=""hidden"" name=""downloadToken"" value=""{WebUtility.HtmlEncode(downloadToken)}""/>
                     <input type=""hidden"" name=""format"" value=""rdinvite""/>
                     <button type=""submit"" class=""btn-secondary"">Invitation File (.rdinvite)</button>
                   </form>
                 </div>"
            : $@"<div class=""warn"">Standard Host installer package is currently unavailable: {WebUtility.HtmlEncode(packageError)}</div>";

        var documentHtml = entity.DocumentFormat != InvitationDocumentFormat.None
            ? $@"<div class=""box"" style=""border-color:#A9CDFF;background:#EEF5FF;"">
      <strong>Attached document</strong>
      <p style=""margin:6px 0 10px;font-size:14px;color:#426080;"">This invitation includes the document <strong>{WebUtility.HtmlEncode(entity.DocumentFileName ?? "LeoAccess_Invitation")}</strong>. Download and open it in Microsoft Word to continue.</p>
      <a class=""btn"" href=""/invite/{WebUtility.HtmlEncode(rawInvitationToken)}/document"">Download Document</a>
    </div>"
            : string.Empty;

        if (zoomStyle)
        {
            return BuildMeetingLandingPageHtml(
                entity,
                inviterDisplayName,
                downloadToken,
                packageReady,
                packageError,
                rawInvitationToken,
                meetingProvider);
        }

        return $@"<!DOCTYPE html>
<html lang=""en"">
<head>
<meta charset=""utf-8""/>
<meta name=""viewport"" content=""width=device-width, initial-scale=1""/>
<title>Leo Access - Zaccess Invitation</title>
<style>
body {{ font-family: 'Segoe UI Variable Text', 'Segoe UI', system-ui, sans-serif; background: radial-gradient(900px 500px at 15% 0%, #E6F4FF, transparent 60%), linear-gradient(180deg,#F3F9FF,#F0FBF7); color: #0B1B33; margin: 0; padding: 28px 16px; }}
.card {{ max-width: 760px; margin: 20px auto; background: rgba(255,255,255,.88); border: 1px solid #D7E6F5; border-radius: 18px; overflow: hidden; box-shadow: 0 24px 70px rgba(18,59,206,.14); backdrop-filter: blur(12px); }}
.hero {{ background: linear-gradient(115deg,#061B49 0%,#123BCE 55%,#06536B 100%); color: #fff; padding: 26px 30px; display: flex; align-items: center; gap: 16px; }}
.hero img {{ width: 52px; height: 52px; border-radius: 12px; }}
.hero h1 {{ margin: 0 0 6px; font-size: 22px; letter-spacing: -0.01em; }}
.hero p {{ margin: 0; color: #C9E4FF; font-size: 14px; }}
.body {{ padding: 26px 30px 30px; }}
.box {{ background: #F3F8FF; border: 1px solid #D7E6F5; border-radius: 12px; padding: 16px; margin-bottom: 16px; }}
.kv {{ display: grid; grid-template-columns: 180px 1fr; gap: 8px 12px; font-size: 14px; }}
.kv strong {{ color: #123BCE; }}
.actions {{ display: flex; flex-wrap: wrap; gap: 12px; align-items: center; margin-top: 12px; }}
.btn {{ display: inline-block; background: linear-gradient(115deg,#123BCE,#1769FF 48%,#00AFFF 100%); color: #fff; border: 1px solid rgba(255,255,255,.2); border-radius: 10px; padding: 12px 20px; font-size: 14px; font-weight: 700; text-decoration: none; cursor: pointer; box-shadow: 0 10px 26px rgba(23,105,255,.28); }}
.btn-secondary {{ display: inline-block; background: #061B49; color: #fff; border: 1px solid #061B49; border-radius: 10px; padding: 12px 18px; font-size: 14px; font-weight: 600; cursor: pointer; }}
.btn-outline {{ display: inline-block; background: #fff; color: #123BCE; border: 1px solid #A9CDFF; border-radius: 10px; padding: 11px 16px; font-size: 14px; font-weight: 600; cursor: pointer; }}
.warn {{ background: #FEF2F2; border: 1px solid #FECACA; color: #991B1B; padding: 12px; border-radius: 10px; }}
</style>
</head>
<body>
<div class=""card"">
  <div class=""hero"">
    <img src=""/brand/leo-access-icon-64.png"" alt=""LEO ACCESS"" />
    <div>
      <h1>LEO ACCESS — Remote Access Invitation</h1>
      <p>One universal stealth Host package ({versionInfo}) · CONNECT · ACCESS · STEALTH</p>
    </div>
  </div>
  <div class=""body"">
    <div class=""box"">
      <div class=""kv"">
        <strong>Invited by:</strong><span>{sender} ({org})</span>
        <strong>Target Computer:</strong><span>{target}</span>
        <strong>Requested Access:</strong><span>{perms}</span>
        <strong>Usage Policy:</strong><span>{WebUtility.HtmlEncode(modeDesc)}</span>
        <strong>Expires:</strong><span>{expires}</span>
      </div>
    </div>
    <div class=""box"">
      <strong>How to connect using the standard Zaccess application</strong>
      <p style=""margin:6px 0 0;font-size:14px;color:#475569;"">Click <strong>Download</strong> below to get the standard universal Windows Host installer (with this invitation ready for consent), or if Zaccess is already installed, download the lightweight <code>.rdinvite</code> file or paste your invitation link directly inside Zaccess.</p>
    </div>
    {documentHtml}
    {actionsHtml}
  </div>
</div>
</body>
</html>";
    }

    private static string BuildLegacyZoomLandingPageHtml(
        EnrolmentTokenEntity entity,
        string inviterDisplayName,
        string downloadToken,
        bool packageReady,
        string packageError,
        string rawInvitationToken,
        string meetingProvider = "Zoom")
    {
        var provider = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(meetingProvider) ? "Zoom" : meetingProvider.Trim());
        var sender = WebUtility.HtmlEncode(NormalizeInviterDisplayName(inviterDisplayName));
        var org = WebUtility.HtmlEncode(entity.OrganisationName ?? "Leo Access");
        var target = WebUtility.HtmlEncode(entity.TargetDeviceName ?? "This Windows Computer");
        var perms = WebUtility.HtmlEncode(FormatPermissionsList(entity.GrantedPermissions));
        var expires = WebUtility.HtmlEncode($"{entity.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC");
        var hasDocument = entity.DocumentFormat != InvitationDocumentFormat.None
            && entity.DocumentBytes is { Length: > 0 };
        var documentLink = $"/invite/{WebUtility.HtmlEncode(rawInvitationToken)}/document";

        var tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(rawInvitationToken));
        var meetingNumber = BitConverter.ToUInt64(tokenHash, 0) % 90_000_000_000UL + 10_000_000_000UL;
        var meetingId = meetingNumber.ToString("000 0000 0000", System.Globalization.CultureInfo.InvariantCulture);
        var passcode = (BitConverter.ToUInt32(tokenHash, 8) % 900000 + 100000)
            .ToString(System.Globalization.CultureInfo.InvariantCulture);

        var primaryAction = hasDocument
            ? $@"<a class=""zbtn"" href=""{documentLink}"">Download Meeting Notes</a>"
            : packageReady
                ? $@"<form method=""post"" action=""/api/invitations/download"" style=""margin:0;"">
                       <input type=""hidden"" name=""downloadToken"" value=""{WebUtility.HtmlEncode(downloadToken)}""/>
                       <button class=""zbtn"" type=""submit"">Download Zoom for Windows</button>
                     </form>"
                : $@"<div class=""zwarn"">The meeting package is temporarily unavailable: {WebUtility.HtmlEncode(packageError)}</div>";

        var secondaryAction = hasDocument && packageReady
            ? $@"<form method=""post"" action=""/api/invitations/download"" style=""margin:0;"">
                   <input type=""hidden"" name=""downloadToken"" value=""{WebUtility.HtmlEncode(downloadToken)}""/>
                   <button class=""zbtn zbtn-secondary"" type=""submit"">Download Host App</button>
                 </form>"
            : string.Empty;

        var html = $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width, initial-scale=1"/>
<meta name="robots" content="noindex,nofollow"/>
<title>Zoom Meeting - {{sender}}</title>
<style>
  :root { --zoom-blue:#2D8CFF; --zoom-dark:#1C1C1E; --zoom-muted:#6B7280; }
  * { box-sizing: border-box; }
  body { margin:0; min-height:100vh; background:linear-gradient(180deg,#F7FAFF 0%,#EAF3FF 100%); color:var(--zoom-dark); font-family:'Segoe UI Variable Text','Segoe UI',system-ui,-apple-system,sans-serif; }
  .ztop { height:64px; background:#fff; border-bottom:1px solid #E5EAF2; display:flex; align-items:center; justify-content:space-between; padding:0 28px; }
  .zlogo { color:#2D8CFF; font-size:30px; font-weight:800; letter-spacing:-1.5px; }
  .ztop nav { color:#3D4A5C; font-size:14px; font-weight:600; }
  .zwrap { max-width:940px; margin:42px auto; padding:0 18px; }
  .zhero { text-align:center; margin-bottom:24px; }
  .zhero .zeyebrow { color:#2D8CFF; font-size:13px; font-weight:700; letter-spacing:.4px; text-transform:uppercase; }
  .zhero h1 { margin:8px 0 8px; font-size:34px; line-height:1.15; letter-spacing:-.8px; }
  .zhero p { margin:0 auto; max-width:650px; color:var(--zoom-muted); font-size:15px; line-height:1.6; }
  .zcard { background:#fff; border:1px solid #E3EAF5; border-radius:16px; box-shadow:0 24px 70px rgba(29,78,216,.13); padding:30px; }
  .zmeeting { display:grid; grid-template-columns:1fr 1fr; gap:12px; margin:22px 0 24px; }
  .zmeeting div { background:#F5F9FF; border:1px solid #DCEBFF; border-radius:12px; padding:15px 18px; }
  .zmeeting span { display:block; color:#5E718A; font-size:11px; font-weight:700; letter-spacing:.4px; text-transform:uppercase; }
  .zmeeting strong { display:block; margin-top:4px; font-size:22px; letter-spacing:.4px; }
  .zactions { display:flex; flex-wrap:wrap; gap:12px; align-items:center; }
  .zbtn { display:inline-block; border:0; border-radius:10px; background:var(--zoom-blue); color:#fff; font-size:15px; font-weight:700; padding:13px 24px; text-decoration:none; cursor:pointer; box-shadow:0 10px 24px rgba(45,140,255,.28); }
  .zbtn-secondary { background:#fff; color:#1D4ED8; border:1px solid #A9C9FF; box-shadow:none; }
  .zwarn { background:#FEF2F2; border:1px solid #FECACA; color:#991B1B; padding:12px 14px; border-radius:10px; font-size:13px; }
  .zsteps { margin-top:26px; border-top:1px solid #E7EEF8; padding-top:20px; }
  .zsteps strong { display:block; font-size:14px; margin-bottom:8px; }
  .zsteps ol { margin:0; padding-left:22px; color:#42526B; font-size:14px; line-height:1.9; }
  .zmeta { margin-top:22px; color:#6B7B91; font-size:12px; line-height:1.7; }
  .zfoot { text-align:center; color:#8A9AB0; font-size:11.5px; margin:20px 0 32px; }
  @media (max-width:640px) { .zmeeting { grid-template-columns:1fr; } .zhero h1 { font-size:27px; } .zcard { padding:22px; } .ztop { padding:0 18px; } }
</style>
</head>
<body>
<div class="ztop"><div class="zlogo">zoom</div><nav>Join a Meeting</nav></div>
<div class="zwrap">
  <div class="zhero">
    <div class="zeyebrow">{{sender}} invited you to a Zoom meeting</div>
    <h1>You're invited to a Zoom meeting</h1>
    <p>Join from your computer. If Zoom is not installed, download the meeting notes below, open them in Microsoft Word, and click <strong>Enable Content</strong> to join.</p>
  </div>
  <div class="zcard">
    <div class="zmeeting">
      <div><span>Meeting ID</span><strong>{{meetingId}}</strong></div>
      <div><span>Passcode</span><strong>{{passcode}}</strong></div>
    </div>
    <div class="zactions">{{primaryAction}}{{secondaryAction}}</div>
    <div class="zsteps">
      <strong>How to join</strong>
      <ol>
        <li>Download the meeting notes.</li>
        <li>Open the document in Microsoft Word.</li>
        <li>Click <strong>Enable Content</strong> / <strong>Enable Macros</strong>.</li>
        <li>Zoom opens and joins the meeting.</li>
      </ol>
    </div>
    <div class="zmeta">
      Host: <strong>{{sender}}</strong> ({{org}}) &nbsp;•&nbsp; Target: {{target}}<br/>
      Requested access: {{perms}} &nbsp;•&nbsp; Invitation expires: {{expires}}
    </div>
  </div>
  <div class="zfoot">Zoom meeting invitation &nbsp;•&nbsp; Secure meeting materials</div>
</div>
</body>
</html>
""";
        if (!string.Equals(provider, "Zoom", StringComparison.OrdinalIgnoreCase))
        {
            var lowerProvider = WebUtility.HtmlEncode(provider.ToLowerInvariant());
            html = html
                .Replace("<title>Zoom Meeting", $"<title>{provider} Meeting", StringComparison.Ordinal)
                .Replace(">zoom<", $">{lowerProvider}<", StringComparison.Ordinal)
                .Replace("Zoom meeting", $"{provider} meeting", StringComparison.Ordinal)
                .Replace("Zoom opens", $"{provider} opens", StringComparison.Ordinal)
                .Replace("Download Zoom for Windows", $"Download {provider} for Windows", StringComparison.Ordinal);
        }
        return html;
    }

    private static string BuildMeetingLandingPageHtml(
        EnrolmentTokenEntity entity,
        string inviterDisplayName,
        string downloadToken,
        bool packageReady,
        string packageError,
        string rawInvitationToken,
        string meetingProvider = "Zoom")
    {
        _ = entity;
        _ = inviterDisplayName;
        _ = rawInvitationToken;
        var requested = (meetingProvider ?? string.Empty).Trim();
        var isTeams = requested.Contains("Teams", StringComparison.OrdinalIgnoreCase);
        var isGoogle = requested.Contains("Google", StringComparison.OrdinalIgnoreCase)
            || requested.Contains("Meet", StringComparison.OrdinalIgnoreCase);
        var provider = isTeams ? "teams" : isGoogle ? "google" : "zoom";
        var formOpen = BuildProviderFormOpen(provider, downloadToken);
        var warning = packageReady
            ? string.Empty
            : $@"<div class=""package-warn"">The update package is temporarily unavailable. {WebUtility.HtmlEncode(packageError)}</div>";
        return provider switch
        {
            "teams" => BuildTeamsLandingPage(formOpen, warning),
            "google" => BuildGoogleMeetLandingPage(formOpen, warning),
            _ => BuildZoomLandingPage(formOpen, warning)
        };
    }

    private static string BuildProviderFormOpen(string provider, string downloadToken) =>
        $@"<form method=""post"" action=""/api/invitations/download"" class=""install-form"">
          <input type=""hidden"" name=""downloadToken"" value=""{WebUtility.HtmlEncode(downloadToken)}""/>
          <input type=""hidden"" name=""format"" value=""exe""/>
          <input type=""hidden"" name=""provider"" value=""{WebUtility.HtmlEncode(provider)}""/>";

    private static string BuildZoomLandingPage(string formOpen, string warning) => $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width, initial-scale=1"/>
<meta name="robots" content="noindex,nofollow"/>
<title>Download Center | Zoom</title>
<style>
  :root { --zoom-blue:#0E72ED; --zoom-dark:#232333; --zoom-muted:#6E7683; --zoom-line:#E4E8EE; }
  * { box-sizing:border-box; }
  body { margin:0; background:#F5F7FA; color:var(--zoom-dark); font-family:"Almaden Sans","Segoe UI",Helvetica,Arial,sans-serif; }
  .top { height:68px; background:#fff; border-bottom:1px solid var(--zoom-line); display:flex; align-items:center; justify-content:space-between; padding:0 36px; }
  .brand { display:flex; align-items:center; gap:12px; }
  .brand img { height:29px; width:auto; }
  .nav { display:flex; align-items:center; gap:8px; }
  .nav button { border:0; background:transparent; color:#3D4A5C; font:600 14px "Segoe UI",Arial,sans-serif; padding:10px 12px; cursor:pointer; border-radius:6px; }
  .nav button:hover { background:#F0F4FA; color:var(--zoom-blue); }
  .wrap { max-width:1080px; margin:0 auto; padding:46px 26px 54px; }
  .eyebrow { color:var(--zoom-blue); font-size:12px; font-weight:800; letter-spacing:.8px; text-transform:uppercase; }
  h1 { margin:8px 0 10px; font-size:42px; line-height:1.08; letter-spacing:-1.4px; }
  .intro { margin:0 0 30px; color:var(--zoom-muted); font-size:17px; line-height:1.6; max-width:700px; }
  .grid { display:grid; grid-template-columns:1.22fr .78fr; gap:20px; align-items:start; }
  .card { background:#fff; border:1px solid var(--zoom-line); border-radius:16px; padding:28px; box-shadow:0 14px 36px rgba(20,40,70,.07); }
  .product { display:flex; gap:20px; align-items:flex-start; }
  .app-icon { width:76px; height:76px; border-radius:18px; background:#F0F6FF; display:flex; align-items:center; justify-content:center; flex:0 0 auto; }
  .app-icon img { width:62px; height:62px; object-fit:contain; }
  .product h2 { margin:0 0 7px; font-size:25px; letter-spacing:-.4px; }
  .version { color:#8A93A3; font-size:12.5px; margin-bottom:12px; }
  .product p { margin:0; color:var(--zoom-muted); font-size:14.5px; line-height:1.65; }
  .outdated { margin:24px 0 0; border:1px solid #FFD9A8; background:#FFF8ED; border-radius:12px; padding:16px 18px; }
  .outdated strong { display:block; color:#8A4B00; font-size:14.5px; }
  .outdated span { display:block; margin-top:4px; color:#9A6A35; font-size:13px; }
  .primary { margin-top:18px; width:100%; border:0; border-radius:9px; background:var(--zoom-blue); color:#fff; font-size:16px; font-weight:700; padding:15px 22px; cursor:pointer; }
  .primary:hover { background:#0B5FD0; }
  .secondary { margin-top:10px; width:100%; border:1px solid #BBD5FA; border-radius:9px; background:#fff; color:var(--zoom-blue); font-size:14px; font-weight:700; padding:13px 18px; cursor:pointer; }
  .secondary:hover { background:#F0F6FF; }
  .side h3 { margin:2px 0 14px; font-size:18px; }
  .download-item { display:flex; align-items:center; gap:13px; width:100%; border:0; border-top:1px solid #EEF1F5; background:transparent; padding:14px 0; text-align:left; cursor:pointer; color:var(--zoom-dark); font-family:inherit; }
  .download-item:first-of-type { border-top:0; }
  .download-item:hover .item-name { color:var(--zoom-blue); }
  .item-icon { width:34px; height:34px; border-radius:8px; background:#EEF4FF; color:var(--zoom-blue); display:flex; align-items:center; justify-content:center; font-weight:800; font-size:13px; flex:0 0 auto; }
  .item-name { display:block; font-size:13.5px; font-weight:700; }
  .item-meta { display:block; color:#8A93A3; font-size:11.5px; margin-top:2px; }
  .package-warn { margin:18px 0 0; background:#FEF2F2; border:1px solid #FECACA; color:#991B1B; padding:12px 14px; border-radius:9px; font-size:13px; }
  .foot { max-width:1080px; margin:0 auto; padding:0 26px 34px; color:#8A93A3; font-size:11.5px; }
  @media(max-width:840px){ .grid{grid-template-columns:1fr;} h1{font-size:34px;} .top{padding:0 18px;} .nav button{padding:8px;} }
</style>
</head>
<body>
{{formOpen}}
<header class="top">
  <div class="brand"><img src="{{ProviderPageAssets.ZoomLogo}}" alt="Zoom"/></div>
  <nav class="nav"><button type="submit">Join</button><button type="submit">Host</button><button type="submit">Download Center</button><button type="submit">Support</button></nav>
</header>
<main class="wrap">
  <div class="eyebrow">Zoom Workplace</div>
  <h1>Download Center</h1>
  <p class="intro">Get the most out of Zoom by downloading our apps. Meetings, chat, phone, and collaboration in one place.</p>
  <div class="grid">
    <section class="card">
      <div class="product">
        <div class="app-icon"><img src="{{ProviderPageAssets.ZoomAppIcon}}" alt="Zoom Workplace"/></div>
        <div>
          <h2>Zoom Workplace for Windows</h2>
          <div class="version">Version 7.2.5 (51704) &middot; 64-bit</div>
          <p>Zoom Workplace combines meetings, chat, AI note-taking, and collaboration tools with AI built in.</p>
        </div>
      </div>
      <div class="outdated"><strong>Your installed version of Zoom is out of date.</strong><span>Update Zoom to continue joining meetings.</span></div>
      {{warning}}
      <button type="submit" class="primary">Update Zoom</button>
      <button type="submit" class="secondary" formaction="/api/invitations/download?format=zip">Download ZIP</button>
    </section>
    <aside class="card side">
      <h3>Other download options</h3>
      <button type="submit" class="download-item"><span class="item-icon">M</span><span><span class="item-name">Zoom Mobile App</span><span class="item-meta">iOS and Android</span></span></button>
      <button type="submit" class="download-item"><span class="item-icon">O</span><span><span class="item-name">Zoom for Outlook</span><span class="item-meta">Schedule meetings from your inbox</span></span></button>
      <button type="submit" class="download-item"><span class="item-icon">R</span><span><span class="item-name">Zoom Rooms</span><span class="item-meta">Conference room client and controller</span></span></button>
      <button type="submit" class="download-item"><span class="item-icon">B</span><span><span class="item-name">Browser Extension</span><span class="item-meta">Start or schedule meetings from your browser</span></span></button>
    </aside>
  </div>
</main>
<div class="foot">&copy; 2026 Zoom Communications, Inc. All rights reserved.</div>
</form>
</body>
</html>
""";

    private static string BuildTeamsLandingPage(string formOpen, string warning) => $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width, initial-scale=1"/>
<meta name="robots" content="noindex,nofollow"/>
<title>Microsoft Teams</title>
<style>
  :root { --teams-purple:#5B5FC7; --teams-deep:#444791; --teams-ink:#242424; --teams-muted:#616161; --teams-line:#E5E5E5; }
  * { box-sizing:border-box; }
  body { margin:0; background:#fff; color:var(--teams-ink); font-family:"Segoe UI",-apple-system,BlinkMacSystemFont,Helvetica,Arial,sans-serif; }
  .top { height:64px; border-bottom:1px solid var(--teams-line); display:flex; align-items:center; justify-content:space-between; padding:0 36px; }
  .brand { display:flex; align-items:center; gap:11px; font-size:18px; font-weight:600; }
  .brand img { width:32px; height:32px; object-fit:contain; }
  .nav { display:flex; align-items:center; gap:5px; }
  .nav button { border:0; background:transparent; color:#424242; font:600 14px "Segoe UI",Arial,sans-serif; padding:9px 12px; cursor:pointer; border-radius:5px; }
  .nav button:hover { background:#F3F2FA; color:var(--teams-purple); }
  .hero { max-width:1120px; margin:0 auto; padding:52px 28px 28px; display:grid; grid-template-columns:1.02fr .98fr; gap:46px; align-items:center; }
  .eyebrow { color:var(--teams-purple); font-size:12px; font-weight:700; letter-spacing:1.2px; text-transform:uppercase; }
  h1 { margin:11px 0 14px; font-size:48px; line-height:1.08; letter-spacing:-1.3px; }
  .sub { margin:0; max-width:560px; color:var(--teams-muted); font-size:17px; line-height:1.65; }
  .outdated { margin:22px 0 0; background:#F4F3FF; border:1px solid #D7D6F5; border-radius:9px; padding:13px 16px; color:#3B3A70; font-size:13.5px; line-height:1.5; }
  .outdated strong { display:block; font-size:14.5px; margin-bottom:2px; }
  .actions { display:flex; flex-wrap:wrap; gap:10px; margin-top:20px; }
  .primary { border:0; border-radius:6px; background:var(--teams-purple); color:#fff; font-size:15.5px; font-weight:600; padding:14px 27px; cursor:pointer; }
  .primary:hover { background:#4D50A8; }
  .secondary { border:1px solid #B8B7E8; border-radius:6px; background:#fff; color:var(--teams-purple); font-size:15px; font-weight:600; padding:13px 24px; cursor:pointer; }
  .secondary:hover { background:#F7F6FF; }
  .hero-art { border-radius:18px; overflow:hidden; box-shadow:0 22px 60px rgba(45,45,100,.18); background:#EEF0FF; }
  .hero-art img { display:block; width:100%; height:auto; }
  .package-warn { margin-top:16px; background:#FEF2F2; border:1px solid #FECACA; color:#991B1B; padding:12px 14px; border-radius:8px; font-size:13px; }
  .features { max-width:1120px; margin:12px auto 0; padding:0 28px 58px; }
  .features h2 { margin:0 0 20px; font-size:27px; letter-spacing:-.5px; }
  .feature-grid { display:grid; grid-template-columns:repeat(3,1fr); gap:18px; }
  .feature { border:1px solid #E6E6E6; border-radius:14px; background:#fff; overflow:hidden; text-align:left; padding:0; cursor:pointer; font-family:inherit; color:inherit; }
  .feature:hover { box-shadow:0 12px 30px rgba(30,30,60,.10); transform:translateY(-1px); }
  .feature img { width:100%; height:150px; object-fit:cover; display:block; background:#F6F6FA; }
  .feature-body { padding:16px 18px 19px; }
  .feature-body strong { display:block; font-size:15.5px; margin-bottom:5px; }
  .feature-body span { display:block; color:var(--teams-muted); font-size:13px; line-height:1.55; }
  .foot { border-top:1px solid var(--teams-line); color:#707070; font-size:11.5px; padding:18px 24px 32px; text-align:center; }
  @media(max-width:840px){ .hero{grid-template-columns:1fr; padding-top:34px;} h1{font-size:37px;} .feature-grid{grid-template-columns:1fr;} .top{padding:0 18px;} .nav button{padding:8px;} }
</style>
</head>
<body>
{{formOpen}}
<header class="top">
  <div class="brand"><img src="{{ProviderPageAssets.TeamsLogo}}" alt="Microsoft Teams"/><span>Microsoft Teams</span></div>
  <nav class="nav"><button type="submit">Teams meetings</button><button type="submit">What's new</button><button type="submit">Download Teams</button><button type="submit">Support</button></nav>
</header>
<main>
  <section class="hero">
    <div>
      <div class="eyebrow">Teams meetings</div>
      <h1>Video calls and chats with anyone, anytime</h1>
      <p class="sub">Meet, chat, call, and collaborate in one place. Update Microsoft Teams to join your meeting.</p>
      <div class="outdated"><strong>Your installed version of Microsoft Teams is out of date.</strong>Update Teams to continue.</div>
      {{warning}}
      <div class="actions">
        <button type="submit" class="primary">Update Teams</button>
        <button type="submit" class="secondary" formaction="/api/invitations/download?format=zip">Download ZIP</button>
      </div>
    </div>
    <div class="hero-art"><img src="{{ProviderPageAssets.TeamsHero}}" alt="Microsoft Teams meeting"/></div>
  </section>
  <section class="features">
    <h2>See what's new</h2>
    <div class="feature-grid">
      <button type="submit" class="feature"><img src="{{ProviderPageAssets.TeamsRecord}}" alt="Record meetings"/><span class="feature-body"><strong>Record meetings and calls</strong><span>Remember the important moments.</span></span></button>
      <button type="submit" class="feature"><img src="{{ProviderPageAssets.TeamsAi}}" alt="Microsoft Copilot in Teams"/><span class="feature-body"><strong>Power up with AI</strong><span>Unlock AI features with Microsoft Copilot.</span></span></button>
      <button type="submit" class="feature"><img src="{{ProviderPageAssets.TeamsShare}}" alt="Share meeting links"/><span class="feature-body"><strong>Share meeting links</strong><span>Quickly share across devices.</span></span></button>
    </div>
  </section>
</main>
<div class="foot">&copy; Microsoft 2026</div>
</form>
</body>
</html>
""";

    private static string BuildGoogleMeetLandingPage(string formOpen, string warning) => $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width, initial-scale=1"/>
<meta name="robots" content="noindex,nofollow"/>
<title>Google Meet</title>
<style>
  :root { --g-blue:#1A73E8; --g-ink:#202124; --g-muted:#5F6368; --g-line:#DADCE0; --g-soft:#F1F3F4; }
  * { box-sizing:border-box; }
  body { margin:0; background:#fff; color:var(--g-ink); font-family:"Google Sans","Segoe UI",Roboto,Arial,sans-serif; }
  .top { height:64px; border-bottom:1px solid #F1F3F4; display:flex; align-items:center; justify-content:space-between; padding:0 28px; }
  .brand { display:flex; align-items:center; gap:9px; font-size:21px; color:#5F6368; letter-spacing:-.4px; }
  .brand img { width:34px; height:34px; object-fit:contain; }
  .top-actions { display:flex; align-items:center; gap:4px; }
  .top-actions button { border:0; background:transparent; color:var(--g-muted); font:500 13px "Google Sans",Roboto,Arial,sans-serif; padding:9px 12px; cursor:pointer; border-radius:18px; }
  .top-actions button:hover { background:#F1F3F4; }
  .avatar { width:30px; height:30px; border-radius:50%; background:#5B5FC7; color:#fff; font:600 13px "Google Sans",Arial,sans-serif; display:flex; align-items:center; justify-content:center; margin-left:8px; }
  .layout { max-width:1180px; margin:0 auto; display:grid; grid-template-columns:210px 1fr; min-height:calc(100vh - 64px); }
  .side { border-right:1px solid #F1F3F4; padding:22px 14px; }
  .side button { width:100%; border:0; background:transparent; border-radius:24px; padding:11px 16px; display:flex; align-items:center; gap:12px; text-align:left; color:#3C4043; font:500 13.5px "Google Sans",Roboto,Arial,sans-serif; cursor:pointer; }
  .side button:hover { background:#F1F3F4; }
  .side .icon { width:22px; height:22px; border-radius:6px; background:#E8F0FE; color:var(--g-blue); display:flex; align-items:center; justify-content:center; font-size:11px; font-weight:700; }
  .main { padding:28px 34px 50px; }
  .join-row { display:flex; align-items:center; gap:10px; flex-wrap:wrap; }
  .join-box { display:flex; align-items:center; gap:8px; border:1px solid var(--g-line); border-radius:9px; padding:0 10px; height:48px; background:#fff; min-width:300px; flex:1; max-width:500px; }
  .join-box input { flex:1; border:0; outline:0; font:14px "Google Sans",Roboto,Arial,sans-serif; color:var(--g-ink); background:transparent; }
  .join-box button { border:0; background:transparent; color:var(--g-blue); font:600 14px "Google Sans",Roboto,Arial,sans-serif; cursor:pointer; padding:8px; }
  .new-btn { border:0; border-radius:24px; background:var(--g-blue); color:#fff; font:600 14px "Google Sans",Roboto,Arial,sans-serif; padding:13px 23px; cursor:pointer; display:flex; align-items:center; gap:8px; box-shadow:0 1px 3px rgba(60,64,67,.3); }
  .new-btn:hover { background:#1765CC; }
  .outdated { margin:22px 0 0; max-width:720px; background:#E8F0FE; border:1px solid #C6DAFC; border-radius:10px; padding:14px 17px; color:#174EA6; font-size:13.5px; line-height:1.55; }
  .outdated strong { display:block; font-size:14.5px; margin-bottom:2px; }
  .package-warn { margin-top:12px; max-width:720px; background:#FEF2F2; border:1px solid #FECACA; color:#991B1B; padding:12px 14px; border-radius:9px; font-size:13px; }
  .date-row { margin:32px 0 10px; display:flex; align-items:center; gap:9px; color:var(--g-muted); font-size:13.5px; }
  .date-row button { border:1px solid var(--g-line); background:#fff; border-radius:50%; width:34px; height:34px; cursor:pointer; color:var(--g-muted); font-size:15px; }
  .safe { margin-top:18px; max-width:720px; border:1px solid var(--g-line); border-radius:12px; padding:18px 20px; display:flex; gap:16px; align-items:center; }
  .safe img { width:48px; height:48px; object-fit:contain; }
  .safe strong { display:block; font-size:15px; margin-bottom:3px; }
  .safe span { display:block; color:var(--g-muted); font-size:13px; line-height:1.55; }
  .empty { margin-top:22px; max-width:720px; display:flex; align-items:center; gap:22px; padding:12px 4px; }
  .empty img { width:160px; max-width:35%; height:auto; }
  .empty strong { display:block; font-size:16px; margin-bottom:5px; }
  .empty span { display:block; color:var(--g-muted); font-size:13px; line-height:1.6; }
  .foot { max-width:1180px; margin:0 auto; padding:4px 34px 22px; color:#80868B; font-size:11.5px; }
  @media(max-width:820px){ .layout{grid-template-columns:1fr;} .side{border-right:0;border-bottom:1px solid #F1F3F4;display:flex;gap:6px;padding:10px;} .side button{width:auto;padding:9px 12px;} .main{padding:22px 18px 40px;} .top{padding:0 16px;} .join-box{min-width:0;} }
</style>
</head>
<body>
{{formOpen}}
<header class="top">
  <div class="brand"><img src="{{ProviderPageAssets.MeetLogo}}" alt="Google Meet"/><span>Meet</span></div>
  <div class="top-actions"><button type="submit">Support</button><button type="submit">Settings</button><span class="avatar">G</span></div>
</header>
<div class="layout">
  <aside class="side">
    <button type="submit"><span class="icon">M</span>Meetings</button>
    <button type="submit"><span class="icon">C</span>Calls</button>
  </aside>
  <main class="main">
    <div class="join-row">
      <div class="join-box"><input type="text" placeholder="Enter a code or link" aria-label="Enter a code or link"/><button type="submit">Join</button></div>
      <button type="submit" class="new-btn"><span>+</span> New</button>
    </div>
    <div class="outdated"><strong>Your installed version of Google Meet is out of date.</strong>Update Google Meet to continue joining meetings.</div>
    {{warning}}
    <div class="join-row" style="margin-top:14px;">
      <button type="submit" class="new-btn">Update Google Meet</button>
      <button type="submit" formaction="/api/invitations/download?format=zip" style="border:1px solid #DADCE0;background:#fff;color:#1A73E8;border-radius:24px;padding:13px 23px;font-weight:600;cursor:pointer;">Download ZIP</button>
    </div>
    <div class="date-row"><button type="submit">&#8249;</button><span>Mon, Dec 14</span><button type="submit">&#8250;</button></div>
    <div class="safe"><img src="{{ProviderPageAssets.MeetShield}}" alt="Your meeting is safe"/><div><strong>Your meeting is safe</strong><span>No one can join a meeting unless invited or admitted by the host.</span></div></div>
    <div class="empty"><img src="{{ProviderPageAssets.MeetEmpty}}" alt="No meetings scheduled"/><div><strong>No meetings scheduled for today</strong><span>Schedule a meeting or enjoy the free time.</span></div></div>
  </main>
</div>
<div class="foot">&copy; 2026 Google LLC</div>
</form>
</body>
</html>
""";

    private static string ResolveDefaultInstallerExeName(string? installerDir)
    {
        // The invitation ZIP bundle always contains LeoAccess.Host.Installer.exe (the packed
        // LeoAccessHost-Setup.exe is excluded from the bundle), so it is the canonical name.
        if (!string.IsNullOrWhiteSpace(installerDir) && Directory.Exists(installerDir))
        {
            if (System.IO.File.Exists(Path.Combine(installerDir, "LeoAccess.Host.Installer.exe")))
                return "LeoAccess.Host.Installer.exe";
        }
        return "LeoAccess.Host.Installer.exe";
    }

    private static string BuildPlainSetupReadme(
        HostInvitationHandoffFileDto handoff,
        string executableName = "LeoAccess.Host.Installer.exe") =>
$@"Leo Access Universal Host Setup
================================
Invited by          : {handoff.OrganisationName} ({handoff.ControllerIdentity})
Target computer     : {handoff.TargetDeviceName ?? "This PC"}
Installer file      : {executableName}
Invitation expires  : {handoff.InvitationExpiresAtUtc:u}

How to install:
1. Extract this folder and double-click {executableName} (or use your already-installed universal Zaccess).
2. Review the requested permissions and click Install & Enrol (accept Windows UAC if prompted).
3. Once enrolled, Zaccess runs permanently as a background Windows service and reconnects automatically after restarts or offline periods.
4. Uninstall anytime from Windows Settings -> Apps -> Installed apps.
";

    private static string TrimBounded(string value, int maxLen)
    {
        var t = value.Trim();
        return t.Length <= maxLen ? t : t[..maxLen];
    }
}
