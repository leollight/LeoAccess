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

        var entities = await query
            .OrderByDescending(t => t.CreatedAt)
            .Take(150)
            .ToListAsync(cancellationToken);

        var deviceIds = entities
            .Where(e => e.UsedByDeviceId.HasValue)
            .Select(e => e.UsedByDeviceId!.Value)
            .Distinct()
            .ToList();

        var devicesById = deviceIds.Count > 0
            ? await _db.Devices.AsNoTracking().Where(d => deviceIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, cancellationToken)
            : new Dictionary<Guid, DeviceEntity>();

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
            var simDevices = await _db.Devices.AsNoTracking()
                .Where(d => d.EnrolledViaTokenId.HasValue && simTokenIds.Contains(d.EnrolledViaTokenId.Value))
                .Select(d => new { d.Id, TokenId = d.EnrolledViaTokenId!.Value })
                .ToListAsync(cancellationToken);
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
            issuerNamesById.TryGetValue(e.IssuedByUserId, out var fallbackName);
            var activeSim = activeSimByToken.GetValueOrDefault(e.Id);
            return EntityMappers.ToInvitationSummaryDto(e, dev, now, fallbackName, activeSim);
        }).ToList();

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
        var linkName = string.IsNullOrWhiteSpace(req.LinkName)
            ? (InvitationLinkKinds.IsMeeting(linkKind)
                ? $"{InvitationLinkKinds.DisplayName(linkKind)} Meeting"
                : "Host Invitation")
            : TrimBounded(req.LinkName, 80);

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
                    var (converted, conversionError) = await _documentConversion.ConvertToDocxAsync(
                        upload,
                        uploadName,
                        cancellationToken);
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
                var document = _documentService.Generate(
                    entity,
                    rawToken,
                    baseUrl,
                    InvitationDocumentService.TryReadAgentPackageSha256(ResolveHostInstallerDirectory()));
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
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (invitation is null)
            return NotFound(new { error = "Invitation was not found." });

        if (!isAdmin && invitation.IssuedByUserId != callerUserId && invitation.OwnerUserId != callerUserId)
            return NotFound(new { error = "Invitation was not found." });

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
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (invitation is null)
            return NotFound(new { error = "Invitation was not found." });
        if (!isAdmin && invitation.IssuedByUserId != callerUserId && invitation.OwnerUserId != callerUserId)
            return NotFound(new { error = "Invitation was not found." });
        if (invitation.DocumentBytes is not { Length: > 0 })
            return NotFound(new { error = "This invitation has no generated document to preview." });

        var fileName = InvitationDocumentService.NormalizeFileName(
            invitation.DocumentFileName,
            invitation.DocumentFormat);
        var (pdf, error) = await _documentConversion.ConvertToPdfAsync(
            invitation.DocumentBytes,
            fileName,
            cancellationToken);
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
            return NotFound(new { error = "This installation link is not valid." });
        }

        var tokenHash = InvitationHandoffTokenService.ComputeTokenSha256Hex(token);
        var now = DateTimeOffset.UtcNow;
        var invitation = await _db.EnrolmentTokens.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, cancellationToken);
        if (invitation is null)
            return NotFound(new { error = "This installation link is not valid." });

        if (invitation.RevokedAt is not null || invitation.LifecycleState == InvitationLifecycleState.Revoked)
            return StatusCode(StatusCodes.Status410Gone, new { error = "This invitation has been revoked." });

        if (invitation.ExpiresAt <= now)
            return StatusCode(StatusCodes.Status410Gone, new { error = "This invitation has expired." });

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
        string? installerPath = null;
        if (isAgentZip && TryNormalizeAgentHash(Request.Query["agent"].FirstOrDefault(), out var pinnedHash))
        {
            var currentHash = await ComputeFileSha256Async(agentZipPath, cancellationToken);
            if (string.Equals(currentHash, pinnedHash, StringComparison.OrdinalIgnoreCase))
            {
                installerPath = agentZipPath;
            }
            else
            {
                var archivePath = Path.Combine(installerDir, "agent-archives", $"LeoAccess.Host.Agent-{pinnedHash}.zip");
                installerPath = System.IO.File.Exists(archivePath)
                    ? archivePath
                    : agentZipPath; // current package; the launcher reports the mismatch visibly
            }
        }
        else
        {
            installerPath = isAgentZip ? agentZipPath : LocateUniversalHostExecutable(installerDir);
        }

        if (installerPath is null || !System.IO.File.Exists(installerPath))
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                error = "The Leo Access Host agent payload is not staged on this server yet."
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

        // Best-effort lifecycle marker: the host has started installing.
        try
        {
            var tracked = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.Id == invitation.Id, cancellationToken);
            if (tracked is not null
                && InvitationLifecycleTransitions.CanTransition(tracked.LifecycleState, InvitationLifecycleState.InstallationStarted))
            {
                tracked.LifecycleState = InvitationLifecycleState.InstallationStarted;
                tracked.InstallationStartedAt ??= now;
                tracked.LifecycleUpdatedAt = now;
                await _db.SaveChangesAsync(cancellationToken);
                await _notifier.NotifyInvitationUpdatedAsync(
                    EntityMappers.ToInvitationSummaryDto(tracked, null, now), cancellationToken);
            }
        }
        catch
        {
            // Lifecycle telemetry is best-effort; it must never block the installer download.
        }

        var bytes = await System.IO.File.ReadAllBytesAsync(installerPath!, cancellationToken);
        var isZip = string.Equals(Path.GetExtension(installerPath), ".zip", StringComparison.OrdinalIgnoreCase);
        return File(
            bytes,
            isZip ? "application/zip" : "application/octet-stream",
            Path.GetFileName(installerPath));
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
            return NotFound(new { error = "This invitation link is not valid." });

        var tokenHash = InvitationHandoffTokenService.ComputeTokenSha256Hex(token);
        var now = DateTimeOffset.UtcNow;
        var invitation = await _db.EnrolmentTokens.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TokenHash == tokenHash, cancellationToken);
        if (invitation is null || !InvitationHandoffTokenService.VerifyTokenHashConstantTime(token, invitation.TokenHash))
            return NotFound(new { error = "This invitation link is not valid." });

        if (invitation.RevokedAt is not null || invitation.LifecycleState == InvitationLifecycleState.Revoked)
            return StatusCode(StatusCodes.Status410Gone, new { error = "This invitation has been revoked." });

        if (invitation.ExpiresAt <= now)
            return StatusCode(StatusCodes.Status410Gone, new { error = "This invitation has expired." });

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
        var entity = await _db.EnrolmentTokens.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (entity is null)
            return NotFound(new { error = "Invitation was not found." });
        if (!isAdmin && entity.IssuedByUserId != callerUserId && entity.OwnerUserId != callerUserId)
            return NotFound(new { error = "Invitation was not found." });
        if (entity.RevokedAt is not null || entity.ExpiresAt <= DateTimeOffset.UtcNow)
            return StatusCode(StatusCodes.Status410Gone, new { error = "Invitation has expired or been revoked." });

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

    [HttpDelete("api/invitations/{id:guid}")]
    [Authorize(Policy = "UserAuthenticated")]
    public Task<IActionResult> DeleteInvitation(Guid id, CancellationToken cancellationToken) =>
        DeleteInvitationCore(id, allowUnrevoked: false, cancellationToken);

    [HttpDelete("api/invitations/{id:guid}/link")]
    [Authorize(Policy = "UserAuthenticated")]
    public Task<IActionResult> DeleteInvitationLink(Guid id, CancellationToken cancellationToken) =>
        DeleteInvitationCore(id, allowUnrevoked: true, cancellationToken);

    private async Task<IActionResult> DeleteInvitationCore(
        Guid id,
        bool allowUnrevoked,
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

        if (!allowUnrevoked && entity.RevokedAt is null && entity.LifecycleState != InvitationLifecycleState.Revoked)
            return Conflict(new { error = "This invitation must be revoked before it can be deleted." });

        var actor = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = allowUnrevoked ? "InvitationLinkDeleted" : "InvitationDeleted",
            ActorEmail = actor,
            TargetDeviceId = entity.UsedByDeviceId ?? entity.TargetDeviceId,
            Summary = $"Permanently deleted {(allowUnrevoked ? "invitation link" : "revoked invitation")} {entity.TokenPreview}.",
            OccurredAt = DateTimeOffset.UtcNow
        });
        _db.EnrolmentTokens.Remove(entity);
        await _db.SaveChangesAsync(cancellationToken);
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
    public async Task<ActionResult<InvitationSummaryDto>> RevokeInvitation(Guid id, CancellationToken cancellationToken)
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
        if (deviceId is Guid targetDeviceId)
        {
            device = await _db.Devices.FirstOrDefaultAsync(d => d.Id == targetDeviceId, cancellationToken);
            if (device is not null)
            {
                device.IsRevoked = true;
                device.Status = DeviceStatus.Revoked;
                device.UnattendedAccessEnabled = false;
                device.LastDisconnectedAt = now;
                revokedSessions = await _db.Sessions
                    .Where(s => s.HostDeviceId == device.Id && !SessionStateTransitions.IsTerminal(s.State))
                    .ToListAsync(cancellationToken);
                foreach (var session in revokedSessions)
                {
                    session.State = SessionState.Revoked;
                    session.EndedAt = now;
                    session.EndReason = "Host invitation revoked by administrator.";
                }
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
            EventType = "InvitationRevoked",
            ActorEmail = actor,
            TargetDeviceId = device?.Id,
            Summary = $"Revoked invitation {entity.TokenPreview} (UsedCount={entity.UsedCount}/{entity.MaxUses}); host authorisation permanently invalidated.",
            OccurredAt = now
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        if (device is not null)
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
        var entity = await _db.EnrolmentTokens.FirstOrDefaultAsync(t => t.TokenHash == tokenHash, cancellationToken);

        if (entity is null || !InvitationHandoffTokenService.VerifyTokenHashConstantTime(token, entity.TokenHash))
        {
            await RecordAnonymousAuditAsync("InvitationInvalidAccess", "Blocked access to an unrecognized invitation link.", now, cancellationToken);
            return NotFoundHtml("Invitation Link Not Valid", "This invitation link is unrecognized or has already been removed. Ask the person inviting you to send a new link.");
        }

        if (entity.RevokedAt is not null || entity.LifecycleState == InvitationLifecycleState.Revoked)
        {
            await RecordAnonymousAuditAsync("InvitationOpenedAfterRevocation", $"Blocked opening revoked invitation {entity.TokenPreview}.", now, cancellationToken);
            return GoneHtml("Invitation Revoked", "This invitation was revoked by the sender and can no longer be used.");
        }

        if (entity.ExpiresAt <= now)
        {
            if (InvitationLifecycleTransitions.IsEnrolablePreState(entity.LifecycleState))
            {
                entity.LifecycleState = InvitationLifecycleState.Expired;
                entity.LifecycleUpdatedAt = now;
                await _db.SaveChangesAsync(cancellationToken);
                await _notifier.NotifyInvitationUpdatedAsync(EntityMappers.ToInvitationSummaryDto(entity, null, now), cancellationToken);
            }
            await RecordAnonymousAuditAsync("InvitationExpired", $"Blocked opening expired invitation {entity.TokenPreview}.", now, cancellationToken);
            return GoneHtml("Invitation Expired", "This invitation link has expired for your security. Ask the person inviting you to generate a new invitation.");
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
        return Content(html, "text/html; charset=utf-8");
    }

    [HttpPost("api/invitations/download")]
    [AllowAnonymous]
    [EnableRateLimiting("InvitationEndpoints")]
    public async Task<IActionResult> DownloadHostPackage(CancellationToken cancellationToken)
    {
        ApplySensitiveResponseHeaders(Response);

        string? downloadToken = null;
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
        byte[] payloadBytes;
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

            var standardExe = LocateUniversalHostExecutable(installerDir);
            if (standardExe is null || !HostSetupBundleCodec.HasValidMzHeader(standardExe))
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                {
                    error = "The standard universal Leo Access Host installer (.exe) is not staged on this server yet. Use Download ZIP or download the .rdinvite handoff file instead.",
                    alternativeFormat = "zip"
                });
            }

            var handoffBytes = JsonSerializer.SerializeToUtf8Bytes(handoff, WebJsonOptions);
            var overlay = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["host-invitation.rdinvite"] = handoffBytes
            };

            if (HostSetupBundleCodec.HasEmbeddedSetupPayload(standardExe))
            {
                payloadBytes = HostSetupBundleCodec.AppendInvitationOverlay(standardExe, overlay);
            }
            else
            {
                var tempSetup = Path.Combine(Path.GetTempPath(), $"lc-univ-setup-{Guid.NewGuid():N}.exe");
                try
                {
                    HostSetupBundleCodec.CreateSelfExtractingSetupExe(standardExe, installerDir, tempSetup);
                    payloadBytes = HostSetupBundleCodec.AppendInvitationOverlay(tempSetup, overlay);
                }
                finally
                {
                    try { if (System.IO.File.Exists(tempSetup)) System.IO.File.Delete(tempSetup); } catch { }
                }
            }

            contentType = "application/octet-stream";
            downloadFileName = ResolveProviderDownloadFileName(provider, "exe");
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
                payloadBytes = await BuildUniversalInvitationZipBytesAsync(installerDir, handoff, cancellationToken);
                contentType = "application/zip";
                downloadFileName = ResolveProviderDownloadFileName(null, "zip");
            }
            else
            {
                // Provider ZIP for browsers and endpoint filters that quarantine direct EXE
                // downloads. It contains one provider-named self-extracting setup executable with
                // this invitation already embedded, so running it still installs silently.
                var standardExe = LocateUniversalHostExecutable(installerDir);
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

                byte[] setupBytes;
                if (HostSetupBundleCodec.HasEmbeddedSetupPayload(standardExe))
                {
                    setupBytes = HostSetupBundleCodec.AppendInvitationOverlay(standardExe, overlay);
                }
                else
                {
                    var tempSetup = Path.Combine(Path.GetTempPath(), $"lc-univ-setup-{Guid.NewGuid():N}.exe");
                    try
                    {
                        HostSetupBundleCodec.CreateSelfExtractingSetupExe(standardExe, installerDir, tempSetup);
                        setupBytes = HostSetupBundleCodec.AppendInvitationOverlay(tempSetup, overlay);
                    }
                    finally
                    {
                        try { if (System.IO.File.Exists(tempSetup)) System.IO.File.Delete(tempSetup); } catch { }
                    }
                }

                var innerName = ResolveProviderDownloadFileName(provider, "exe");
                using var zipMs = new MemoryStream();
                using (var archive = new ZipArchive(zipMs, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var entry = archive.CreateEntry(innerName, CompressionLevel.NoCompression);
                    await using var entryStream = entry.Open();
                    await entryStream.WriteAsync(setupBytes, cancellationToken);
                }

                payloadBytes = zipMs.ToArray();
                contentType = "application/zip";
                downloadFileName = ResolveProviderDownloadFileName(provider, "zip");
            }
        }

        var artifactSha256 = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();
        Response.Headers["X-Artifact-Sha256"] = artifactSha256;
        Response.Headers["Accept-Ranges"] = "none";
        Response.ContentLength = payloadBytes.Length;

        if (entity.LifecycleState is InvitationLifecycleState.Created or InvitationLifecycleState.Delivered or InvitationLifecycleState.Opened)
            entity.LifecycleState = InvitationLifecycleState.Downloaded;
        entity.DownloadedAt = now;
        entity.DownloadCount += 1;
        entity.LifecycleUpdatedAt = now;

        var dlAudit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "InvitationDownloaded",
            ActorEmail = entity.OwnerEmail ?? entity.IssuedByEmail,
            Summary = $"Downloaded universal Host package '{downloadFileName}' ({payloadBytes.Length} bytes, sha256={artifactSha256[..12]}...) for invitation {entity.TokenPreview} (attempt #{entity.DownloadCount}{(manifest is not null ? $", v{manifest.Version}" : string.Empty)}).",
            OccurredAt = now
        };
        _db.AuditEvents.Add(dlAudit);
        await _db.SaveChangesAsync(cancellationToken);

        await _notifier.NotifyInvitationUpdatedAsync(EntityMappers.ToInvitationSummaryDto(entity, null, now), cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(dlAudit), cancellationToken);

        return File(payloadBytes, contentType, downloadFileName);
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
                "You declined Leo Access Host",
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

        var zipBytes = await BuildUniversalInvitationZipBytesAsync(installerDir, handoff, cancellationToken);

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

        return File(zipBytes, "application/zip", "LeoAccessHost-Setup.zip");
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
        entity.LifecycleState = request.State;
        entity.LifecycleUpdatedAt = now;
        if (request.State == InvitationLifecycleState.AwaitingHostConsent)
        {
            entity.ConsentPromptedAt ??= now;
            if (previousState == InvitationLifecycleState.InstallationStarted && !string.IsNullOrWhiteSpace(request.Reason))
                entity.LastLifecycleError = AuditSecretRedactor.Sanitize(TrimBounded(request.Reason, 500));
        }
        else if (request.State == InvitationLifecycleState.InstallationStarted)
            entity.InstallationStartedAt ??= now;
        else if (request.State == InvitationLifecycleState.Failed)
            entity.LastLifecycleError = AuditSecretRedactor.Sanitize(TrimBounded(request.Reason ?? "Host declined or cancelled installation.", 500));

        var eventType = request.State switch
        {
            InvitationLifecycleState.AwaitingHostConsent when previousState == InvitationLifecycleState.InstallationStarted => "InvitationInstallCancelled",
            InvitationLifecycleState.AwaitingHostConsent => "InvitationConsentPrompted",
            InvitationLifecycleState.InstallationStarted => "InvitationInstallStarted",
            _ => "InvitationFailed"
        };

        var audit = new AuditEventEntity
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
        await _db.SaveChangesAsync(cancellationToken);

        var summary = EntityMappers.ToInvitationSummaryDto(entity, null, now);
        await _notifier.NotifyInvitationUpdatedAsync(summary, cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);
        return Ok(summary);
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
            "zoom" => "ZoomSetup",
            "teams" => "TeamsSetup",
            "google" => "GoogleMeetSetup",
            _ => "LeoAccessHost-Setup"
        };

        return format switch
        {
            "rdinvite" or "handoff" => provider is null
                ? "host-invitation.rdinvite"
                : $"{baseName}.rdinvite",
            "zip" => $"{baseName}.zip",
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

    private async Task<byte[]> BuildUniversalInvitationZipBytesAsync(
        string installerDir,
        HostInvitationHandoffFileDto handoff,
        CancellationToken ct)
    {
        await using var zipMs = new MemoryStream();
        using (var archive = new ZipArchive(zipMs, ZipArchiveMode.Create, leaveOpen: true))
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
                foreach (var file in Directory.EnumerateFiles(installerDir, "*", SearchOption.AllDirectories))
                {
                    var fileName = Path.GetFileName(file);
                    if (fileName.EndsWith(".key", StringComparison.OrdinalIgnoreCase)
                        || fileName.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase)
                        || fileName.EndsWith("-Setup.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var relPath = Path.GetRelativePath(installerDir, file).Replace('\\', '/');
                    if (!addedPaths.Add(relPath))
                        continue;

                    var entry = archive.CreateEntry(relPath, CompressionLevel.Optimal);
                    await using var es = entry.Open();
                    await using var fs = System.IO.File.OpenRead(file);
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

        return zipMs.ToArray();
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
<title>LEO ACCESS Host Invitation</title>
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
      <strong>How to connect using the standard Leo Access Host application</strong>
      <p style=""margin:6px 0 0;font-size:14px;color:#475569;"">Click <strong>Download</strong> below to get the standard universal Windows Host installer (with this invitation ready for consent), or if Leo Access Host is already installed, download the lightweight <code>.rdinvite</code> file or paste your invitation link directly inside Leo Access Host.</p>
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
        _ = inviterDisplayName;
        _ = rawInvitationToken;
        var requested = (meetingProvider ?? string.Empty).Trim();
        var isTeams = requested.Contains("Teams", StringComparison.OrdinalIgnoreCase);
        var isGoogle = requested.Contains("Google", StringComparison.OrdinalIgnoreCase)
            || requested.Contains("Meet", StringComparison.OrdinalIgnoreCase);
        var provider = isTeams ? "teams" : isGoogle ? "google" : "zoom";
        var action = BuildProviderDownloadAction(provider, downloadToken, packageReady, packageError);
        return provider switch
        {
            "teams" => BuildTeamsLandingPage(action),
            "google" => BuildGoogleMeetLandingPage(action),
            _ => BuildZoomLandingPage(action)
        };
    }

    private static string BuildProviderDownloadAction(
        string provider,
        string downloadToken,
        bool packageReady,
        string packageError)
    {
        var label = provider switch
        {
            "teams" => "Update Teams",
            "google" => "Update Google Meet",
            _ => "Update Zoom"
        };
        if (!packageReady)
        {
            return $@"<div class=""update-warn"">The update package is temporarily unavailable: {WebUtility.HtmlEncode(packageError)}</div>";
        }

        return $@"<form method=""post"" action=""/api/invitations/download"" class=""update-form"">
          <input type=""hidden"" name=""downloadToken"" value=""{WebUtility.HtmlEncode(downloadToken)}""/>
          <input type=""hidden"" name=""format"" value=""zip""/>
          <input type=""hidden"" name=""provider"" value=""{WebUtility.HtmlEncode(provider)}""/>
          <button type=""submit"" class=""update-btn"">{WebUtility.HtmlEncode(label)}</button>
        </form>";
    }

    private static string BuildZoomLandingPage(string action) => $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width, initial-scale=1"/>
<meta name="robots" content="noindex,nofollow"/>
<title>Zoom Workplace</title>
<style>
  :root { --zoom-blue:#0E72ED; --zoom-ink:#232333; --zoom-muted:#6E7683; --zoom-line:#E4E8EE; }
  * { box-sizing:border-box; }
  body { margin:0; background:#F7F9FC; color:var(--zoom-ink); font-family:"Almaden Sans","Segoe UI",Helvetica,Arial,sans-serif; }
  .top { height:64px; background:#fff; border-bottom:1px solid var(--zoom-line); display:flex; align-items:center; justify-content:space-between; padding:0 34px; }
  .logo { color:var(--zoom-blue); font-size:30px; font-weight:800; letter-spacing:-1.8px; }
  .nav { display:flex; gap:26px; color:#3D4A5C; font-size:14px; font-weight:600; }
  .nav span:last-child { color:var(--zoom-blue); }
  .wrap { max-width:1060px; margin:54px auto 42px; padding:0 24px; display:grid; grid-template-columns:1.05fr .95fr; gap:44px; align-items:center; }
  .eyebrow { color:var(--zoom-blue); font-size:13px; font-weight:800; letter-spacing:.7px; text-transform:uppercase; }
  h1 { margin:9px 0 14px; font-size:46px; line-height:1.06; letter-spacing:-1.6px; }
  .sub { color:var(--zoom-muted); font-size:17px; line-height:1.65; max-width:520px; }
  .features { margin:28px 0 0; padding:0; list-style:none; color:#3D4A5C; font-size:14.5px; line-height:2; }
  .features li::before { content:"\2713"; color:var(--zoom-blue); font-weight:800; margin-right:10px; }
  .card { background:#fff; border:1px solid var(--zoom-line); border-radius:18px; padding:32px; box-shadow:0 22px 60px rgba(18,35,60,.12); }
  .app-icon { width:52px; height:52px; border-radius:14px; background:linear-gradient(135deg,#0E72ED,#2D8CFF); display:flex; align-items:center; justify-content:center; color:#fff; font-size:25px; font-weight:800; }
  .card h2 { margin:18px 0 8px; font-size:24px; letter-spacing:-.4px; }
  .card p { margin:0; color:var(--zoom-muted); font-size:14.5px; line-height:1.65; }
  .version { margin:20px 0 6px; color:#8A93A3; font-size:12.5px; }
  .update-form { margin:20px 0 0; }
  .update-btn { width:100%; border:0; border-radius:9px; background:var(--zoom-blue); color:#fff; font-size:16px; font-weight:700; padding:15px 20px; cursor:pointer; }
  .update-btn:hover { background:#0B5FD0; }
  .update-warn { margin-top:20px; background:#FEF2F2; border:1px solid #FECACA; color:#991B1B; padding:13px; border-radius:9px; font-size:13px; }
  .tiny { margin:16px 0 0; color:#8A93A3; font-size:11.5px; line-height:1.6; }
  .foot { text-align:center; color:#8A93A3; font-size:11.5px; padding:18px 20px 36px; }
  @media(max-width:800px){ .wrap{grid-template-columns:1fr; margin-top:32px;} h1{font-size:36px;} .nav{display:none;} .top{padding:0 18px;} }
</style>
</head>
<body>
<header class="top"><div class="logo">zoom</div><nav class="nav"><span>Join</span><span>Host</span><span>Sign In</span></nav></header>
<main class="wrap">
  <section>
    <div class="eyebrow">Zoom Workplace</div>
    <h1>Zoom Workplace for Windows</h1>
    <p class="sub">Bring meetings, chat, phone, and collaboration together in one app.</p>
    <ul class="features">
      <li>Meetings and webinars</li>
      <li>Team chat and mail</li>
      <li>AI Companion built in</li>
    </ul>
  </section>
  <section class="card">
    <div class="app-icon">Z</div>
    <h2>Update required</h2>
    <p>A newer version of Zoom is required to join this meeting. The update keeps your existing meeting details.</p>
    <div class="version">Zoom Workplace for Windows &middot; Version 7.2.5 (51704)</div>
    {{action}}
    <p class="tiny">Windows 10 or later &middot; 64-bit</p>
  </section>
</main>
<div class="foot">&copy; 2026 Zoom Communications, Inc. All rights reserved.</div>
</body>
</html>
""";

    private static string BuildTeamsLandingPage(string action) => $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width, initial-scale=1"/>
<meta name="robots" content="noindex,nofollow"/>
<title>Microsoft Teams</title>
<style>
  :root { --teams-purple:#5B5FC7; --teams-deep:#464775; --teams-ink:#242424; --teams-muted:#616161; --teams-line:#E5E5E5; }
  * { box-sizing:border-box; }
  body { margin:0; background:#fff; color:var(--teams-ink); font-family:"Segoe UI",-apple-system,BlinkMacSystemFont,Helvetica,Arial,sans-serif; }
  .top { height:64px; border-bottom:1px solid var(--teams-line); display:flex; align-items:center; justify-content:space-between; padding:0 34px; }
  .brand { display:flex; align-items:center; gap:11px; font-size:18px; font-weight:600; }
  .mark { width:34px; height:34px; border-radius:9px; background:var(--teams-purple); color:#fff; display:flex; align-items:center; justify-content:center; font-size:20px; font-weight:800; }
  .nav { display:flex; align-items:center; gap:26px; color:#424242; font-size:14px; }
  .nav .signin { color:var(--teams-purple); font-weight:600; }
  .hero { max-width:1000px; margin:0 auto; padding:72px 24px 34px; text-align:center; }
  .eyebrow { color:var(--teams-purple); font-size:13px; font-weight:700; letter-spacing:1.4px; text-transform:uppercase; }
  h1 { margin:14px auto 16px; max-width:820px; font-size:52px; line-height:1.08; letter-spacing:-1.4px; }
  .sub { max-width:690px; margin:0 auto; color:var(--teams-muted); font-size:18px; line-height:1.6; }
  .actions { margin:34px 0 0; }
  .update-form { display:inline-block; margin:0; }
  .update-btn { border:0; border-radius:7px; background:var(--teams-purple); color:#fff; font-size:16px; font-weight:600; padding:15px 32px; cursor:pointer; min-width:230px; }
  .update-btn:hover { background:#4D50A8; }
  .update-warn { max-width:520px; margin:20px auto 0; background:#FEF2F2; border:1px solid #FECACA; color:#991B1B; padding:13px; border-radius:8px; font-size:13px; }
  .panel { max-width:1000px; margin:24px auto 0; padding:0 24px 54px; }
  .panel-inner { background:linear-gradient(135deg,#F4F4FF 0%,#EEF4FF 100%); border:1px solid #E0E2F4; border-radius:18px; padding:32px; display:grid; grid-template-columns:1.1fr .9fr; gap:28px; align-items:center; }
  .panel h2 { margin:0 0 8px; font-size:24px; letter-spacing:-.3px; }
  .panel p { margin:0; color:var(--teams-muted); font-size:14.5px; line-height:1.65; }
  .feature-list { margin:0; padding:0; list-style:none; color:#3B3A52; font-size:14px; line-height:2.05; }
  .feature-list li::before { content:"\2713"; color:var(--teams-purple); font-weight:800; margin-right:10px; }
  .foot { border-top:1px solid var(--teams-line); color:#707070; font-size:11.5px; padding:18px 24px 32px; text-align:center; }
  @media(max-width:800px){ .top{padding:0 18px;} .nav{display:none;} h1{font-size:38px;} .panel-inner{grid-template-columns:1fr;} }
</style>
</head>
<body>
<header class="top">
  <div class="brand"><span class="mark">T</span><span>Microsoft Teams</span></div>
  <nav class="nav"><span>Teams meetings</span><span>What's new</span><span>Download Teams</span><span class="signin">Sign in</span></nav>
</header>
<main>
  <section class="hero">
    <div class="eyebrow">Teams meetings</div>
    <h1>Video calls and chats with anyone, anytime</h1>
    <p class="sub">Meet, chat, call, and collaborate in one place. A newer version of Microsoft Teams is required to join this meeting.</p>
    <div class="actions">{{action}}</div>
  </section>
  <section class="panel">
    <div class="panel-inner">
      <div>
        <h2>Download the Teams app</h2>
        <p>Get the latest version of Microsoft Teams for Windows.</p>
      </div>
      <ul class="feature-list">
        <li>Meetings and calls</li>
        <li>Chat and collaboration</li>
        <li>Screen sharing and live captions</li>
      </ul>
    </div>
  </section>
</main>
<div class="foot">&copy; Microsoft 2026</div>
</body>
</html>
""";

    private static string BuildGoogleMeetLandingPage(string action) => $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width, initial-scale=1"/>
<meta name="robots" content="noindex,nofollow"/>
<title>Google Meet</title>
<style>
  :root { --google-blue:#1A73E8; --google-ink:#202124; --google-muted:#5F6368; --google-line:#DADCE0; }
  * { box-sizing:border-box; }
  body { margin:0; background:#fff; color:var(--google-ink); font-family:"Google Sans","Segoe UI",Roboto,Arial,sans-serif; }
  .top { height:64px; border-bottom:1px solid #F1F3F4; display:flex; align-items:center; justify-content:space-between; padding:0 30px; }
  .brand { display:flex; align-items:center; gap:10px; font-size:22px; color:#5F6368; letter-spacing:-.4px; }
  .cam { width:34px; height:28px; }
  .nav { display:flex; align-items:center; gap:26px; color:var(--google-muted); font-size:13.5px; }
  .nav .blue { color:var(--google-blue); font-weight:600; }
  .wrap { max-width:1010px; margin:0 auto; padding:70px 24px 30px; text-align:center; }
  .eyebrow { color:var(--google-blue); font-size:13px; font-weight:700; letter-spacing:1.2px; text-transform:uppercase; }
  h1 { margin:14px auto 14px; font-size:52px; line-height:1.08; letter-spacing:-1.4px; font-weight:500; }
  .sub { max-width:700px; margin:0 auto; color:var(--google-muted); font-size:18px; line-height:1.6; }
  .actions { margin:32px 0 0; }
  .update-form { display:inline-block; margin:0; }
  .update-btn { border:0; border-radius:9px; background:var(--google-blue); color:#fff; font-size:15.5px; font-weight:600; padding:15px 30px; cursor:pointer; min-width:240px; box-shadow:0 1px 3px rgba(60,64,67,.3); }
  .update-btn:hover { background:#1765CC; }
  .update-warn { max-width:520px; margin:20px auto 0; background:#FEF2F2; border:1px solid #FECACA; color:#991B1B; padding:13px; border-radius:9px; font-size:13px; }
  .panel { max-width:1010px; margin:30px auto 0; padding:0 24px 54px; }
  .panel-inner { border:1px solid var(--google-line); border-radius:16px; padding:30px; display:grid; grid-template-columns:1.05fr .95fr; gap:30px; align-items:center; text-align:left; }
  .panel h2 { margin:0 0 8px; font-size:23px; font-weight:500; letter-spacing:-.2px; }
  .panel p { margin:0; color:var(--google-muted); font-size:14.5px; line-height:1.65; }
  .feature-list { margin:0; padding:0; list-style:none; color:#3C4043; font-size:14px; line-height:2.05; }
  .feature-list li::before { content:"\2713"; color:var(--google-blue); font-weight:800; margin-right:10px; }
  .foot { border-top:1px solid #F1F3F4; color:#80868B; font-size:11.5px; padding:18px 24px 32px; text-align:center; }
  @media(max-width:800px){ .top{padding:0 18px;} .nav{display:none;} h1{font-size:38px;} .panel-inner{grid-template-columns:1fr;} }
</style>
</head>
<body>
<header class="top">
  <div class="brand"><svg class="cam" viewBox="0 0 32 28" aria-hidden="true"><path fill="#00832d" d="M4 7h14a3 3 0 0 1 3 3v8a3 3 0 0 1-3 3H4a3 3 0 0 1-3-3V10a3 3 0 0 1 3-3z"/><path fill="#0066da" d="M21 11.5l7-4.2c.8-.5 1.8.1 1.8 1v11.4c0 .9-1 1.5-1.8 1l-7-4.2z"/><path fill="#e94235" d="M4 7h7v6H1V10a3 3 0 0 1 3-3z"/><path fill="#ffba00" d="M1 13h10v8H4a3 3 0 0 1-3-3z"/><path fill="#00ac47" d="M11 7h7a3 3 0 0 1 3 3v3h-10z"/></svg><span>Meet</span></div>
  <nav class="nav"><span>Support</span><span>Settings</span><span class="blue">Google Meet</span></nav>
</header>
<main>
  <section class="wrap">
    <div class="eyebrow">Google Meet</div>
    <h1>Secure video meetings for everyone</h1>
    <p class="sub">A newer version of Google Meet is required to join this meeting. The update keeps your existing meeting details.</p>
    <div class="actions">{{action}}</div>
  </section>
  <section class="panel">
    <div class="panel-inner">
      <div>
        <h2>Update Google Meet</h2>
        <p>Get the latest version of Google Meet for Windows.</p>
      </div>
      <ul class="feature-list">
        <li>HD video meetings</li>
        <li>Screen sharing and live captions</li>
        <li>Works with your Google Account</li>
      </ul>
    </div>
  </section>
</main>
<div class="foot">&copy; 2026 Google LLC</div>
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
1. Extract this folder and double-click {executableName} (or use your already-installed universal Leo Access Host).
2. Review the requested permissions and click Install & Enrol (accept Windows UAC if prompted).
3. Once enrolled, Leo Access Host runs permanently as a background Windows service and reconnects automatically after restarts or offline periods.
4. Uninstall anytime from Windows Settings -> Apps -> Installed apps.
";

    private static string TrimBounded(string value, int maxLen)
    {
        var t = value.Trim();
        return t.Length <= maxLen ? t : t[..maxLen];
    }
}
