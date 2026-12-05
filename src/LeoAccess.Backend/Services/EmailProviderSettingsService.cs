using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using LeoAccess.Backend.Configuration;
using LeoAccess.Contracts.EmailNotifications;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;

namespace LeoAccess.Backend.Services;

/// <summary>
/// Holds the effective SMTP provider for the single-process LEO ACCESS backend.
/// Database settings take precedence over environment settings; the password is decrypted
/// only in memory and is never returned to the frontend or written to logs.
/// </summary>
public sealed class EmailRuntimeSettings
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(20);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly EmailOptions _environmentOptions;
    private readonly IDataProtector _protector;
    private readonly ILogger<EmailRuntimeSettings> _logger;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private EmailOptions _current;
    private DateTimeOffset _loadedAt = DateTimeOffset.MinValue;

    public EmailRuntimeSettings(
        IServiceScopeFactory scopeFactory,
        EmailOptions environmentOptions,
        IDataProtectionProvider dataProtectionProvider,
        ILogger<EmailRuntimeSettings> logger)
    {
        _scopeFactory = scopeFactory;
        _environmentOptions = environmentOptions;
        _protector = dataProtectionProvider.CreateProtector("LeoAccess.EmailProviderSettings.v1");
        _logger = logger;
        _current = environmentOptions;
    }

    public EmailOptions Current => _current;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await GetOptionsAsync(force: true, ct);
    }

    public async Task<EmailOptions> GetOptionsAsync(bool force = false, CancellationToken ct = default)
    {
        if (!force && DateTimeOffset.UtcNow - _loadedAt < CacheLifetime)
            return _current;

        await _refreshLock.WaitAsync(ct);
        try
        {
            if (!force && DateTimeOffset.UtcNow - _loadedAt < CacheLifetime)
                return _current;

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var row = await db.EmailProviderSettings.AsNoTracking().FirstOrDefaultAsync(ct);
            var resolved = Resolve(row);
            _current = resolved;
            _loadedAt = DateTimeOffset.UtcNow;
            return resolved;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not load database email settings; using environment SMTP fallback: {Error}", AuditSecretRedactor.Sanitize(ex.Message));
            _current = _environmentOptions;
            _loadedAt = DateTimeOffset.UtcNow;
            return _current;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public void Apply(EmailProviderSettingsEntity row)
    {
        _current = Resolve(row);
        _loadedAt = DateTimeOffset.UtcNow;
    }

    public string ProtectPassword(string password) => _protector.Protect(password);

    public string UnprotectPassword(string protectedPassword)
    {
        try
        {
            return _protector.Unprotect(protectedPassword);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Stored SMTP password could not be decrypted: {Error}", AuditSecretRedactor.Sanitize(ex.Message));
            return string.Empty;
        }
    }

    public async Task<EmailProviderTestResultDto> SendTestAsync(string recipientEmail, CancellationToken ct = default)
    {
        var options = await GetOptionsAsync(force: true, ct);
        if (!options.IsConfigured)
            return new EmailProviderTestResultDto(false, "NotConfigured", recipientEmail, "SMTP host and sender address are not configured.");

        var message = new EmailMessage(
            recipientEmail,
            "LEO ACCESS SMTP configuration test",
            "This is a live SMTP connectivity test from the LEO ACCESS control plane. If you received it, the configured provider is accepting mail.",
            "<p>This is a live SMTP connectivity test from the <strong>LEO ACCESS</strong> control plane. If you received it, the configured provider is accepting mail.</p>",
            "EmailProviderTest");

        var result = await SmtpEmailTransport.SendAsync(options, message, _logger, ct);
        return new EmailProviderTestResultDto(
            result.Sent,
            result.Sent ? "AcceptedBySmtp" : "Failed",
            recipientEmail,
            result.Sent ? null : result.ErrorMessage ?? "SMTP transport error.");
    }

    private EmailOptions Resolve(EmailProviderSettingsEntity? row)
    {
        if (row is null || !row.UseDatabaseSettings)
            return _environmentOptions;

        return new EmailOptions
        {
            DeliveryMode = string.IsNullOrWhiteSpace(row.Host) ? string.Empty : "Smtp",
            SmtpHost = row.Host.Trim(),
            SmtpPort = row.Port,
            SmtpUsername = row.Username.Trim(),
            SmtpPassword = string.IsNullOrWhiteSpace(row.EncryptedPassword) ? string.Empty : UnprotectPassword(row.EncryptedPassword),
            UseSsl = !string.Equals(row.SecurityMode, EmailSecurityModes.None, StringComparison.OrdinalIgnoreCase),
            FromAddress = row.FromAddress.Trim(),
            FromName = string.IsNullOrWhiteSpace(row.FromName) ? "LEO ACCESS" : row.FromName.Trim(),
            TimeoutSeconds = Math.Clamp(row.TimeoutSeconds, 5, 120)
        };
    }
}

public sealed class EmailProviderSettingsService
{
    private readonly ApplicationDbContext _db;
    private readonly EmailRuntimeSettings _runtime;
    private readonly EmailOptions _environmentOptions;
    private readonly ControlPlaneNotifier _notifier;
    private readonly ILogger<EmailProviderSettingsService> _logger;

    public EmailProviderSettingsService(
        ApplicationDbContext db,
        EmailRuntimeSettings runtime,
        EmailOptions environmentOptions,
        ControlPlaneNotifier notifier,
        ILogger<EmailProviderSettingsService> logger)
    {
        _db = db;
        _runtime = runtime;
        _environmentOptions = environmentOptions;
        _notifier = notifier;
        _logger = logger;
    }

    public async Task<EmailProviderSettingsDto> GetAsync(CancellationToken ct = default)
    {
        var row = await _db.EmailProviderSettings.AsNoTracking().FirstOrDefaultAsync(r => r.Id == 1, ct);
        if (row is null)
        {
            return new EmailProviderSettingsDto(
                !string.IsNullOrWhiteSpace(_environmentOptions.SmtpHost) && !string.IsNullOrWhiteSpace(_environmentOptions.EffectiveFromAddress),
                false,
                _environmentOptions.SmtpHost,
                _environmentOptions.SmtpPort,
                _environmentOptions.SmtpUsername,
                !string.IsNullOrWhiteSpace(_environmentOptions.SmtpPassword),
                _environmentOptions.UseSsl ? EmailSecurityModes.StartTls : EmailSecurityModes.None,
                _environmentOptions.EffectiveFromAddress,
                _environmentOptions.FromName,
                _environmentOptions.TimeoutSeconds,
                null,
                null);
        }

        return new EmailProviderSettingsDto(
            !string.IsNullOrWhiteSpace(row.Host) && !string.IsNullOrWhiteSpace(row.FromAddress),
            row.UseDatabaseSettings,
            row.Host,
            row.Port,
            row.Username,
            !string.IsNullOrWhiteSpace(row.EncryptedPassword),
            row.SecurityMode,
            row.FromAddress,
            row.FromName,
            row.TimeoutSeconds,
            row.UpdatedAt,
            row.UpdatedByEmail);
    }

    public async Task<(EmailProviderSettingsDto? Settings, string? Error)> UpdateAsync(
        UpdateEmailProviderSettingsRequestDto request,
        string actorEmail,
        CancellationToken ct = default)
    {
        if (request is null)
            return (null, "Email provider settings payload is required.");
        if (string.IsNullOrWhiteSpace(request.Host))
            return (null, "SMTP host is required.");
        if (request.Port is <= 0 or > 65535)
            return (null, "SMTP port must be between 1 and 65535.");
        if (!string.Equals(request.SecurityMode, EmailSecurityModes.StartTls, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(request.SecurityMode, EmailSecurityModes.None, StringComparison.OrdinalIgnoreCase))
            return (null, "Security mode must be STARTTLS or None.");
        if (!PasswordPolicyValidator.IsValidEmailFormat(request.FromAddress))
            return (null, "Sender email address is invalid.");
        if (string.IsNullOrWhiteSpace(request.Username))
            return (null, "SMTP username is required.");

        var row = await _db.EmailProviderSettings.FirstOrDefaultAsync(r => r.Id == 1, ct);
        var isNewRow = row is null;
        if (row is null)
        {
            row = new EmailProviderSettingsEntity { Id = 1 };
            _db.EmailProviderSettings.Add(row);
        }

        row.UseDatabaseSettings = true;
        row.Host = request.Host.Trim();
        row.Port = request.Port;
        row.Username = request.Username.Trim();
        row.SecurityMode = string.Equals(request.SecurityMode, EmailSecurityModes.None, StringComparison.OrdinalIgnoreCase)
            ? EmailSecurityModes.None
            : EmailSecurityModes.StartTls;
        row.FromAddress = request.FromAddress.Trim().ToLowerInvariant();
        row.FromName = string.IsNullOrWhiteSpace(request.FromName) ? "LEO ACCESS" : request.FromName.Trim();
        row.TimeoutSeconds = Math.Clamp(request.TimeoutSeconds, 5, 120);
        if (!string.IsNullOrWhiteSpace(request.Password))
            row.EncryptedPassword = _runtime.ProtectPassword(request.Password);
        else if (isNewRow && !string.IsNullOrWhiteSpace(_environmentOptions.SmtpPassword))
            row.EncryptedPassword = _runtime.ProtectPassword(_environmentOptions.SmtpPassword);
        row.UpdatedAt = DateTimeOffset.UtcNow;
        row.UpdatedByEmail = string.IsNullOrWhiteSpace(actorEmail) ? "admin" : actorEmail.Trim();

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "EmailProviderSettingsUpdated",
            ActorEmail = row.UpdatedByEmail,
            Summary = $"Updated SMTP provider host '{row.Host}:{row.Port}', security={row.SecurityMode}, sender={row.FromAddress}, passwordChanged={!string.IsNullOrWhiteSpace(request.Password)}.",
            OccurredAt = row.UpdatedAt
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(ct);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), ct);
        _runtime.Apply(row);
        return (await GetAsync(ct), null);
    }
}

public sealed class EmailSettingsWarmupService : IHostedService
{
    private readonly EmailRuntimeSettings _settings;
    private readonly ILogger<EmailSettingsWarmupService> _logger;

    public EmailSettingsWarmupService(EmailRuntimeSettings settings, ILogger<EmailSettingsWarmupService> logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _settings.InitializeAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Email settings warmup failed: {Error}", AuditSecretRedactor.Sanitize(ex.Message));
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
