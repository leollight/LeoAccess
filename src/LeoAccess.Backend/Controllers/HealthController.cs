using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using LeoAccess.Backend.Configuration;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Diagnostics;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;

namespace LeoAccess.Backend.Controllers;

[ApiController]
[Route("api/health")]
public sealed class HealthController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IEffectiveRelayService _relayService;
    private readonly IEmailSender _emailSender;
    private readonly SecurityOptions _securityOptions;
    private readonly IHostEnvironment _environment;
    private readonly IConfiguration _configuration;
    private readonly ILogger<HealthController> _logger;
    private readonly StorageStatusService _storage;
    private readonly PrimaryAdministratorService _primaryAdministrator;

    public HealthController(
        ApplicationDbContext db,
        IEffectiveRelayService relayService,
        IEmailSender emailSender,
        SecurityOptions securityOptions,
        IHostEnvironment environment,
        IConfiguration configuration,
        ILogger<HealthController> logger,
        StorageStatusService storage,
        PrimaryAdministratorService primaryAdministrator)
    {
        _db = db;
        _relayService = relayService;
        _emailSender = emailSender;
        _securityOptions = securityOptions;
        _environment = environment;
        _configuration = configuration;
        _logger = logger;
        _storage = storage;
        _primaryAdministrator = primaryAdministrator;
    }

    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> GetHealth(CancellationToken cancellationToken)
    {
        ApplyNoStoreHeaders();
        var serverTimeUtc = DateTimeOffset.UtcNow;
        try
        {
            var effectiveRelay = await _relayService.GetEffectiveOptionsAsync(cancellationToken);
            var hasAdmin = await _db.Users.AnyAsync(u => u.Role == AppRoles.Administrator && !u.IsDisabled, cancellationToken);
            var allowOptionalTurn = _environment.IsDevelopment()
                && _configuration.GetValue("Development:AllowUnconfiguredTurnForNonMediaStages", true);

            var validation = StartupConfigurationValidator.ToDto(
                _environment.EnvironmentName,
                hasAdmin,
                effectiveRelay,
                allowOptionalTurn);

            return Ok(new
            {
                status = validation.Valid ? "ok" : "degraded",
                ready = validation.Valid && hasAdmin,
                service = "LeoAccess.Backend",
                version = ResolveVersion(),
                environment = validation.Environment,
                serverTimeUtc,
                databaseReady = true,
                relayOnly = effectiveRelay.RelayOnly,
                iceTransportPolicy = effectiveRelay.RelayOnly ? "relay" : "all",
                turnConfigured = validation.TurnConfigured,
                turnStatus = validation.TurnStatus,
                emailDeliveryConfigured = _emailSender.IsConfigured,
                emailDeliveryMode = _emailSender.DeliveryMode,
                twoFactorEnforcedOnLogin = _securityOptions.EnforceTwoFactorOnLogin,
                stepUpEnforced = _configuration.GetValue("Security:RequireStepUpForSensitiveOperations", true),
                warnings = validation.Warnings,
                errors = validation.Errors
            });
        }
        catch (Exception ex) when (DatabaseDiagnosticsHelper.IsDatabaseConnectivityException(ex))
        {
            _logger.LogWarning(
                "Health check database probe failed: {Reason}",
                DatabaseDiagnosticsHelper.SanitizeExceptionMessage(ex));

            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                status = "unhealthy",
                ready = false,
                service = "LeoAccess.Backend",
                version = ResolveVersion(),
                environment = _environment.EnvironmentName,
                serverTimeUtc,
                databaseReady = false,
                relayOnly = false,
                error = "PostgreSQL database is unreachable."
            });
        }
    }

    [HttpGet("storage")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<IActionResult> GetStorage(CancellationToken cancellationToken)
    {
        if (!await IsPrimaryAdministratorAsync(cancellationToken))
            return Forbid();

        ApplyNoStoreHeaders();
        var status = _storage.GetStatus();
        return Ok(new
        {
            status = status.Status,
            root = status.Root,
            totalBytes = status.TotalBytes,
            freeBytes = status.FreeBytes,
            freePercent = Math.Round(status.FreePercent, 2),
            warningFreePercent = status.WarningFreePercent,
            criticalFreePercent = status.CriticalFreePercent,
            serverTimeUtc = DateTimeOffset.UtcNow
        });
    }

    [HttpGet("storage/dashboard")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<ServerStorageDashboardDto>> GetStorageDashboard(
        [FromQuery] bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!await IsPrimaryAdministratorAsync(cancellationToken))
            return Forbid();

        ApplyNoStoreHeaders();
        var dashboard = await _storage.GetDashboardAsync(forceRefresh: refresh, cancellationToken);
        return Ok(dashboard);
    }

    [HttpPost("storage/cleanup")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<ServerStorageCleanupResultDto>> CleanStorageTemporaryFiles(
        [FromBody] ServerStorageCleanupRequestDto? request = null,
        CancellationToken cancellationToken = default)
    {
        if (!await IsPrimaryAdministratorAsync(cancellationToken))
            return Forbid();

        ApplyNoStoreHeaders();
        request ??= new ServerStorageCleanupRequestDto();
        var result = await _storage.ClearStorageAsync(
            request.IncludeTemporaryFiles,
            request.IncludeOldPackages,
            request.IncludePreviousBackups,
            request.IncludeSystemCaches,
            cancellationToken);

        var actorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "primary-administrator";
        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "ServerStorageCleaned",
            ActorEmail = actorEmail,
            Summary = $"Primary administrator cleared server storage (temp={request.IncludeTemporaryFiles}, " +
                      $"packages={request.IncludeOldPackages}, backups={request.IncludePreviousBackups}, " +
                      $"system={request.IncludeSystemCaches}); " +
                      $"removed {result.RemovedFiles} file(s), {result.RemovedDirectories} folder(s), " +
                      $"{result.RemovedBytes} byte(s).",
            OccurredAt = DateTimeOffset.UtcNow
        });
        await _db.SaveChangesAsync(cancellationToken);

        return Ok(new ServerStorageCleanupResultDto(
            result.RemovedBytes,
            result.RemovedFiles,
            result.RemovedDirectories,
            result.Details));
    }

    private Task<bool> IsPrimaryAdministratorAsync(CancellationToken cancellationToken) =>
        _primaryAdministrator.IsPrimaryAsync(User, cancellationToken);

    [HttpGet("admin-check")]
    [Authorize(Policy = "AdminOnly")]
    public Task<IActionResult> AdminCheck(CancellationToken cancellationToken)
        => GetHealth(cancellationToken);

    /// <summary>
    /// Authenticated real-time liveness and controller trust status probe.
    /// Never cached; verifies database connectivity, user status, and controller device trust on every call.
    /// </summary>
    [HttpGet("live-status")]
    [Authorize]
    public async Task<ActionResult<LiveConnectionStatusDto>> GetLiveStatus(
        [FromQuery] Guid? controllerDeviceId,
        CancellationToken cancellationToken)
    {
        ApplyNoStoreHeaders();
        var serverTimeUtc = DateTimeOffset.UtcNow;
        var version = ResolveVersion();

        var userIdStr = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        if (!Guid.TryParse(userIdStr, out var callerId) || callerId == Guid.Empty)
            return Unauthorized();

        try
        {
            var caller = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == callerId, cancellationToken);
            if (caller is null)
                return Unauthorized(new { error = "User account was not found." });

            var warnings = new List<string>();
            var trustStatus = "WebSession";
            var ownershipConflict = false;
            string? revocationReason = null;

            if (controllerDeviceId is Guid devId && devId != Guid.Empty)
            {
                var ctrlDevice = await _db.ControllerDevices
                    .FirstOrDefaultAsync(c => c.Id == devId, cancellationToken);

                if (ctrlDevice is null)
                {
                    trustStatus = "Unregistered";
                }
                else if (ctrlDevice.UserId != callerId && !AppRoles.IsAdministrator(caller.Role))
                {
                    // Another user registered this legacy machine ID — never misreport as revoked.
                    trustStatus = "Unregistered";
                    ownershipConflict = true;
                }
                else
                {
                    trustStatus = ctrlDevice.TrustStatus.ToString();
                    if (ctrlDevice.TrustStatus == ControllerTrustStatus.Revoked)
                    {
                        revocationReason = string.IsNullOrWhiteSpace(ctrlDevice.RevocationReason)
                            ? "Revoked by an administrator."
                            : AuditSecretRedactor.Sanitize(ctrlDevice.RevocationReason);
                    }
                    else
                    {
                        // Authenticated presence heartbeat. The Controller polls this endpoint while
                        // signed in, including when minimised; sign-out or a crash stops the heartbeat.
                        ctrlDevice.LastSeenAt = serverTimeUtc;
                        await _db.SaveChangesAsync(cancellationToken);
                    }
                }
            }

            var activeSessions = await _db.Sessions
                .AsNoTracking()
                .CountAsync(
                    s => s.ControllerUserId == callerId
                        && (s.State == SessionState.Created
                            || s.State == SessionState.AuthorisationPending
                            || s.State == SessionState.Authorised
                            || s.State == SessionState.RelayConnecting
                            || s.State == SessionState.Connected),
                    cancellationToken);

            var effectiveRelay = await _relayService.GetEffectiveOptionsAsync(cancellationToken);
            var allowOptionalTurn = _environment.IsDevelopment()
                && _configuration.GetValue("Development:AllowUnconfiguredTurnForNonMediaStages", true);
            var validation = StartupConfigurationValidator.ToDto(
                _environment.EnvironmentName,
                true,
                effectiveRelay,
                allowOptionalTurn);

            if (validation.Warnings.Count > 0)
                warnings.AddRange(validation.Warnings);

            var status = caller.IsDisabled
                ? "Degraded"
                : validation.Valid ? "Healthy" : "Degraded";

            return Ok(new LiveConnectionStatusDto(
                Status: status,
                Ready: !caller.IsDisabled && validation.Valid,
                DatabaseConnected: true,
                ServerTimeUtc: serverTimeUtc,
                ServiceVersion: version,
                Environment: _environment.EnvironmentName,
                ControllerTrustStatus: trustStatus,
                ControllerOwnershipConflict: ownershipConflict,
                RevocationReason: revocationReason,
                UserDisabled: caller.IsDisabled,
                ActiveSessionsCount: activeSessions,
                Warnings: warnings));
        }
        catch (Exception ex) when (DatabaseDiagnosticsHelper.IsDatabaseConnectivityException(ex))
        {
            _logger.LogWarning(
                "Authenticated live-status probe failed: {Reason}",
                DatabaseDiagnosticsHelper.SanitizeExceptionMessage(ex));

            return StatusCode(StatusCodes.Status503ServiceUnavailable, new LiveConnectionStatusDto(
                Status: "Unhealthy",
                Ready: false,
                DatabaseConnected: false,
                ServerTimeUtc: serverTimeUtc,
                ServiceVersion: version,
                Environment: _environment.EnvironmentName,
                ControllerTrustStatus: "Unknown",
                ControllerOwnershipConflict: false,
                RevocationReason: null,
                UserDisabled: false,
                ActiveSessionsCount: 0,
                Warnings: new[] { "Database connectivity check failed." }));
        }
    }

    private void ApplyNoStoreHeaders()
    {
        Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        Response.Headers.Pragma = "no-cache";
        Response.Headers["Expires"] = "0";
    }

    private static string ResolveVersion() =>
        typeof(HealthController).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(HealthController).Assembly.GetName().Version?.ToString()
        ?? "1.0.0";
}
