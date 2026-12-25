using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using LeoAccess.Backend.Configuration;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Infrastructure.Persistence;

namespace LeoAccess.Backend.Controllers;

[ApiController]
[Route("api/config")]
[Authorize]
public sealed class ConfigController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IHostEnvironment _environment;
    private readonly IConfiguration _configuration;
    private readonly IEffectiveRelayService _relayService;
    private readonly ControlPlaneNotifier _notifier;
    private readonly ServerMigrationService _migrationService;
    private readonly AdministratorContactStore _administratorContacts;
    private readonly PrimaryAdministratorService _primaryAdministrator;

    public ConfigController(
        ApplicationDbContext db,
        IHostEnvironment environment,
        IConfiguration configuration,
        IEffectiveRelayService relayService,
        ControlPlaneNotifier notifier,
        ServerMigrationService migrationService,
        AdministratorContactStore administratorContacts,
        PrimaryAdministratorService primaryAdministrator)
    {
        _db = db;
        _environment = environment;
        _configuration = configuration;
        _relayService = relayService;
        _notifier = notifier;
        _migrationService = migrationService;
        _administratorContacts = administratorContacts;
        _primaryAdministrator = primaryAdministrator;
    }

    [HttpGet("administrator-contact")]
    [AllowAnonymous]
    public async Task<ActionResult<AdministratorContactDto>> GetAdministratorContact(
        CancellationToken cancellationToken)
    {
        var settings = await _db.DeploymentSettings.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == 1, cancellationToken);
        if (settings is not null
            && !string.IsNullOrWhiteSpace(settings.AdministratorContactEmail))
        {
            return Ok(new AdministratorContactDto(
                settings.AdministratorContactEmail,
                settings.AdministratorContactWhatsApp));
        }
        return Ok(_administratorContacts.Get());
    }

    [HttpPut("administrator-contact")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<AdministratorContactDto>> UpdateAdministratorContact(
        [FromBody] UpdateAdministratorContactRequestDto request,
        CancellationToken cancellationToken)
    {
        var email = User.FindFirst(ClaimTypes.Email)?.Value ?? string.Empty;
        var callerIdRaw = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
        Guid.TryParse(callerIdRaw, out var callerId);
        var bootstrap = await _db.SystemBootstraps.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Key == "PRIMARY_ADMIN", cancellationToken);
        var configuredEmail = (_configuration["Security:PrimaryAdministratorEmail"]
            ?? "Leoaccess.online@gmail.com").Trim();
        var isPrimary = (bootstrap?.ClaimedByUserId is Guid primaryId && primaryId == callerId)
            || string.Equals(email, configuredEmail, StringComparison.OrdinalIgnoreCase)
            || string.Equals(email, bootstrap?.ClaimedByEmail, StringComparison.OrdinalIgnoreCase);
        if (!isPrimary)
            return Forbid();

        if (string.IsNullOrWhiteSpace(request.Email))
            return BadRequest(new { error = "Administrator email address is required." });
        if (!LeoAccess.Security.PasswordPolicyValidator.IsValidEmailFormat(request.Email))
            return BadRequest(new { error = "Enter a valid administrator email address." });

        var whatsApp = (request.WhatsAppNumber ?? string.Empty).Trim();
        var digits = new string(whatsApp.Where(char.IsDigit).ToArray());
        if (digits.Length is > 0 and (< 7 or > 15))
            return BadRequest(new { error = "Enter a valid WhatsApp number including the country code." });

        var saved = new AdministratorContactDto(
            request.Email.Trim(),
            string.IsNullOrWhiteSpace(digits) ? string.Empty : $"+{digits}");
        var settings = await _db.DeploymentSettings.FirstOrDefaultAsync(s => s.Id == 1, cancellationToken);
        if (settings is null)
        {
            settings = new DeploymentSettingEntity
            {
                Id = 1,
                Environment = _environment.EnvironmentName,
                BackendBaseUrl = string.Empty,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            _db.DeploymentSettings.Add(settings);
        }
        settings.AdministratorContactEmail = saved.Email;
        settings.AdministratorContactWhatsApp = saved.WhatsAppNumber;
        settings.UpdatedAt = DateTimeOffset.UtcNow;

        // Best-effort mirror to the legacy JSON file; the database is authoritative.
        try { _administratorContacts.Save(saved); } catch (Exception) { }

        _db.AuditEvents.Add(new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "AdministratorContactUpdated",
            ActorEmail = email,
            Summary = $"Updated administrator contact details (Email={saved.Email}, WhatsApp configured={!string.IsNullOrWhiteSpace(saved.WhatsAppNumber)}).",
            OccurredAt = DateTimeOffset.UtcNow
        });
        await _db.SaveChangesAsync(cancellationToken);
        return Ok(saved);
    }

    [HttpGet("runtime")]
    public async Task<ActionResult<RuntimeConfigurationDto>> GetRuntimeConfiguration(CancellationToken cancellationToken)
    {
        var effective = await _relayService.GetEffectiveOptionsAsync(cancellationToken);
        var fallbackOrigin = $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
        var baseUrl = !string.IsNullOrWhiteSpace(effective.PublicBaseUrl)
            ? effective.PublicBaseUrl.TrimEnd('/')
            : fallbackOrigin;
        var hubUrl = $"{baseUrl}/hubs/signalling";

        var isAdmin = User.IsInRole(AppRoles.Administrator);
        var isDevice = string.Equals(User.FindFirst("participant_type")?.Value, "device", StringComparison.OrdinalIgnoreCase);

        // Server-side TURN SharedSecret is never returned; internal TURN host/realm details are reserved for Administrator/Host.
        TurnEndpointDto? turnEndpoint = effective.IsConfigured && (isAdmin || isDevice)
            ? new TurnEndpointDto(
                effective.Host,
                effective.Port,
                effective.Transport,
                effective.Realm)
            : null;

        var signedMigration = await _migrationService.BuildSignedConfigAsync(fallbackOrigin, cancellationToken);

        return Ok(new RuntimeConfigurationDto(
            Environment: _environment.EnvironmentName,
            BackendBaseUrl: baseUrl,
            SignallingHubUrl: hubUrl,
            RelayOnly: effective.RelayOnly,
            TurnConfigured: effective.IsConfigured,
            Turn: turnEndpoint,
            StunUrls: isAdmin || isDevice ? effective.BuildStunUris() : Array.Empty<string>(),
            ServerMigration: signedMigration));
    }

    [HttpPut("relay")]
    [Authorize(Policy = "AdminOnly")]
    public async Task<ActionResult<object>> UpdateRelayConfiguration(
        [FromBody] UpdateRelaySettingsDto request,
        CancellationToken cancellationToken)
    {
        if (!await _primaryAdministrator.IsPrimaryAsync(User, cancellationToken))
            return Forbid();

        var setting = await _db.DeploymentSettings.FirstOrDefaultAsync(x => x.Id == 1, cancellationToken);
        if (setting is null)
        {
            setting = new DeploymentSettingEntity { Id = 1 };
            _db.DeploymentSettings.Add(setting);
        }

        var envName = request.Environment is "Production" or "Development"
            ? request.Environment
            : _environment.EnvironmentName;

        if (request.LoadProfileDefaults)
        {
            setting.Environment = envName;
            setting.TurnHost = string.Empty;
            setting.TurnPort = envName == "Production" ? 3478 : 3478;
            setting.TurnTransport = "udp";
            setting.TurnRealm = envName == "Production" ? "leoaccess.example" : "leoaccess.local";
            setting.RelayOnly = false;
            setting.StunUrls = null;
        }
        else
        {
            setting.Environment = envName;
            if (request.BackendBaseUrl is not null)
                setting.BackendBaseUrl = request.BackendBaseUrl.Trim();
            if (request.TurnHost is not null)
                setting.TurnHost = request.TurnHost.Trim();
            if (request.TurnPort is > 0 and < 65536)
                setting.TurnPort = request.TurnPort.Value;
            if (request.TurnTransport is "udp" or "tcp" or "tls")
                setting.TurnTransport = request.TurnTransport;
            if (!string.IsNullOrWhiteSpace(request.TurnRealm))
                setting.TurnRealm = request.TurnRealm.Trim();
            if (request.RelayOnly.HasValue)
                setting.RelayOnly = request.RelayOnly.Value;
            if (request.StunUrls is not null)
            {
                var joined = string.Join(",", request.StunUrls
                    .Where(u => !string.IsNullOrWhiteSpace(u))
                    .Select(u => u.Trim()));
                setting.StunUrls = joined.Length <= 1024 ? joined : joined[..1024];
            }
        }

        setting.UpdatedAt = DateTimeOffset.UtcNow;

        var actorEmail = User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";
        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "RelayConfigUpdated",
            ActorEmail = actorEmail,
            Summary = $"Updated relay profile ({setting.Environment}): Host={setting.TurnHost}, Port={setting.TurnPort}, Transport={setting.TurnTransport}, RelayOnly={setting.RelayOnly}.",
            OccurredAt = DateTimeOffset.UtcNow
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(cancellationToken);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), cancellationToken);

        var effective = await _relayService.GetEffectiveOptionsAsync(cancellationToken);
        var hasAdmin = await _db.Users.AnyAsync(u => u.Role == AppRoles.Administrator && !u.IsDisabled, cancellationToken);
        var allowOptionalTurn = _environment.IsDevelopment()
            && _configuration.GetValue("Development:AllowUnconfiguredTurnForNonMediaStages", true);

        return Ok(new
        {
            relayConfig = new RelaySettingsDto(
                setting.Environment,
                effective.PublicBaseUrl,
                effective.Host,
                effective.Port,
                effective.Transport,
                effective.Realm,
                RelayOnly: effective.RelayOnly,
                StunUrls: effective.BuildStunUris()),
            configValidation = StartupConfigurationValidator.ToDto(
                _environment.EnvironmentName,
                hasAdmin,
                effective,
                allowOptionalTurn)
        });
    }
}
