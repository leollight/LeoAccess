using System.Net.Mail;
using Microsoft.EntityFrameworkCore;
using LeoAccess.Backend.Configuration;
using LeoAccess.Contracts.EmailNotifications;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;

namespace LeoAccess.Backend.Services;

public sealed class EmailTemplateService
{
    private static readonly SemaphoreSlim SeedLock = new(1, 1);

    private readonly ApplicationDbContext _db;
    private readonly IConfiguration _configuration;
    private readonly RelayOptions _relayOptions;
    private readonly IHostEnvironment _environment;

    public EmailTemplateService(
        ApplicationDbContext db,
        IConfiguration configuration,
        RelayOptions relayOptions,
        IHostEnvironment environment)
    {
        _db = db;
        _configuration = configuration;
        _relayOptions = relayOptions;
        _environment = environment;
    }

    public string SupportEmail =>
        _configuration["Branding:SupportEmail"]
        ?? Environment.GetEnvironmentVariable("SUPPORT_EMAIL")
        ?? "Leoaccess.online@gmail.com";

    public async Task<string?> ResolveBaseUrlAsync(HttpRequest? request, CancellationToken ct = default) =>
        await AccountEmailComposer.ResolveTrustedPublicBaseUrlAsync(
            _db,
            _relayOptions,
            request,
            _environment.IsDevelopment(),
            ct);

    public async Task EnsureSeededAsync(CancellationToken ct = default)
    {
        await SeedLock.WaitAsync(ct);
        try
        {
            var existingKeys = await _db.EmailTemplates
                .AsNoTracking()
                .Select(t => t.TemplateKey)
                .ToListAsync(ct);
            var existing = existingKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var now = DateTimeOffset.UtcNow;
            var added = false;

            foreach (var definition in EmailTemplateCatalog.All)
            {
                if (existing.Contains(definition.Key))
                    continue;

                _db.EmailTemplates.Add(new EmailTemplateEntity
                {
                    Id = Guid.NewGuid(),
                    TemplateKey = definition.Key,
                    Subject = definition.DefaultSubject,
                    HtmlBody = definition.DefaultHtmlBody,
                    IsEnabled = true,
                    IsMandatory = definition.IsMandatory,
                    UpdatedAt = now,
                    UpdatedByEmail = "system"
                });
                added = true;
            }

            if (added)
            {
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException)
                {
                    // A concurrent instance/request seeded the same keys first; the unique index wins.
                    foreach (var entry in _db.ChangeTracker.Entries<EmailTemplateEntity>().ToList())
                        entry.State = EntityState.Detached;
                }
            }
        }
        finally
        {
            SeedLock.Release();
        }
    }

    public async Task<IReadOnlyList<EmailTemplateSummaryDto>> GetAllAsync(CancellationToken ct = default)
    {
        await EnsureSeededAsync(ct);
        var rows = await _db.EmailTemplates.AsNoTracking().ToListAsync(ct);
        var order = EmailTemplateKeys.All
            .Select((key, index) => (key, index))
            .ToDictionary(x => x.key, x => x.index, StringComparer.OrdinalIgnoreCase);

        return rows
            .OrderBy(r => order.TryGetValue(r.TemplateKey, out var i) ? i : int.MaxValue)
            .Select(r =>
            {
                var definition = EmailTemplateCatalog.Find(r.TemplateKey);
                return new EmailTemplateSummaryDto(
                    r.TemplateKey,
                    definition?.Name ?? r.TemplateKey,
                    definition?.Description ?? string.Empty,
                    r.IsMandatory,
                    r.IsEnabled,
                    r.Subject,
                    r.UpdatedAt,
                    r.UpdatedByEmail);
            })
            .ToList();
    }

    public async Task<EmailTemplateDto?> GetAsync(string key, HttpRequest? request = null, CancellationToken ct = default)
    {
        await EnsureSeededAsync(ct);
        var definition = EmailTemplateCatalog.Find(key);
        if (definition is null)
            return null;

        var row = await _db.EmailTemplates.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TemplateKey == definition.Key, ct);
        if (row is null)
            return null;

        var baseUrl = await ResolveBaseUrlAsync(request, ct);
        return new EmailTemplateDto(
            row.TemplateKey,
            definition.Name,
            definition.Description,
            row.IsMandatory,
            row.IsEnabled,
            row.Subject,
            row.HtmlBody,
            row.UpdatedAt,
            row.UpdatedByEmail,
            EmailTemplateCatalog.BuildVariableDtos(row.TemplateKey, baseUrl ?? string.Empty, SupportEmail),
            row.DesignJson);
    }

    public async Task<(EmailTemplateDto? Template, string? Error)> UpdateAsync(
        string key,
        UpdateEmailTemplateRequestDto request,
        string actorEmail,
        HttpRequest? httpRequest,
        CancellationToken ct = default)
    {
        var definition = EmailTemplateCatalog.Find(key);
        if (definition is null)
            return (null, "Unknown email template.");

        var validation = EmailTemplateCatalog.Validate(definition, request.Subject, request.HtmlBody);
        if (!validation.IsValid)
            return (null, validation.ErrorText);

        await EnsureSeededAsync(ct);
        var row = await _db.EmailTemplates.FirstOrDefaultAsync(t => t.TemplateKey == definition.Key, ct);
        if (row is null)
            return (null, "Email template is not available.");

        row.Subject = request.Subject.Trim();
        row.HtmlBody = request.HtmlBody;
        row.DesignJson = string.IsNullOrWhiteSpace(request.DesignJson) ? row.DesignJson : request.DesignJson;
        row.IsMandatory = definition.IsMandatory;
        row.IsEnabled = definition.IsMandatory || request.IsEnabled;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        row.UpdatedByEmail = string.IsNullOrWhiteSpace(actorEmail) ? "admin" : actorEmail.Trim();
        await _db.SaveChangesAsync(ct);

        return (await GetAsync(definition.Key, httpRequest, ct), null);
    }

    public async Task<(EmailTemplateDto? Template, string? Error)> RestoreDefaultAsync(
        string key,
        string actorEmail,
        HttpRequest? request,
        CancellationToken ct = default)
    {
        var definition = EmailTemplateCatalog.Find(key);
        if (definition is null)
            return (null, "Unknown email template.");

        await EnsureSeededAsync(ct);
        var row = await _db.EmailTemplates.FirstOrDefaultAsync(t => t.TemplateKey == definition.Key, ct);
        if (row is null)
            return (null, "Email template is not available.");

        row.Subject = definition.DefaultSubject;
        row.HtmlBody = definition.DefaultHtmlBody;
        row.DesignJson = null;
        row.IsMandatory = definition.IsMandatory;
        row.IsEnabled = true;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        row.UpdatedByEmail = string.IsNullOrWhiteSpace(actorEmail) ? "admin" : actorEmail.Trim();
        await _db.SaveChangesAsync(ct);

        return (await GetAsync(definition.Key, request, ct), null);
    }

    public async Task<(string Subject, string HtmlBody, string PlainTextBody)?> RenderStoredAsync(
        string key,
        IReadOnlyDictionary<string, string> variables,
        CancellationToken ct = default)
    {
        await EnsureSeededAsync(ct);
        var definition = EmailTemplateCatalog.Find(key);
        if (definition is null)
            return null;

        var row = await _db.EmailTemplates.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TemplateKey == definition.Key, ct);
        if (row is null)
            return null;

        return Render(definition, row.Subject, row.HtmlBody, variables);
    }

    public RenderedEmailPreviewDto RenderPreview(
        string key,
        string subject,
        string htmlBody,
        IReadOnlyDictionary<string, string> variables)
    {
        var definition = EmailTemplateCatalog.Find(key);
        if (definition is null)
            return new RenderedEmailPreviewDto(string.Empty, string.Empty, string.Empty);

        var rendered = Render(definition, subject, htmlBody, variables);
        return new RenderedEmailPreviewDto(rendered.Subject, rendered.HtmlBody, rendered.PlainTextBody);
    }

    public (string Subject, string HtmlBody, string PlainTextBody) Render(
        EmailTemplateDefinition definition,
        string subjectTemplate,
        string htmlTemplate,
        IReadOnlyDictionary<string, string> variables)
    {
        var renderedSubject = EmailTemplateCatalog.RenderSubject(subjectTemplate, variables);
        var renderedHtml = EmailTemplateCatalog.SanitizeHtml(
            EmailTemplateCatalog.RenderHtml(htmlTemplate, variables));
        var plain = EmailTemplateCatalog.RenderPlainTextFromHtml(renderedHtml);
        if (string.IsNullOrWhiteSpace(plain))
            plain = EmailTemplateCatalog.RenderPlain(subjectTemplate, variables);
        return (renderedSubject, renderedHtml, plain);
    }

    public async Task<EmailTemplateDto?> GetByKeyForSendAsync(string key, CancellationToken ct = default)
    {
        await EnsureSeededAsync(ct);
        var definition = EmailTemplateCatalog.Find(key);
        if (definition is null)
            return null;

        var row = await _db.EmailTemplates.AsNoTracking()
            .FirstOrDefaultAsync(t => t.TemplateKey == definition.Key, ct);
        return row is null
            ? null
            : new EmailTemplateDto(
                row.TemplateKey,
                definition.Name,
                definition.Description,
                row.IsMandatory,
                row.IsEnabled,
                row.Subject,
                row.HtmlBody,
                row.UpdatedAt,
                row.UpdatedByEmail,
                [],
                row.DesignJson);
    }
}

public sealed record EmailNotificationEvent(
    string TemplateKey,
    string DedupeKey,
    string RecipientEmail,
    Guid? UserId,
    IReadOnlyDictionary<string, string> Variables);

public sealed record EmailNotificationDispatchResult(
    bool Sent,
    string Status,
    string? ErrorMessage = null);

public sealed class EmailNotificationService
{
    private static readonly SemaphoreSlim DedupeLock = new(1, 1);

    private readonly ApplicationDbContext _db;
    private readonly EmailTemplateService _templates;
    private readonly IEmailSender _emailSender;
    private readonly ILogger<EmailNotificationService> _logger;

    public EmailNotificationService(
        ApplicationDbContext db,
        EmailTemplateService templates,
        IEmailSender emailSender,
        ILogger<EmailNotificationService> logger)
    {
        _db = db;
        _templates = templates;
        _emailSender = emailSender;
        _logger = logger;
    }

    public async Task<EmailNotificationDispatchResult> SendAsync(
        EmailNotificationEvent notification,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(notification);

        if (string.IsNullOrWhiteSpace(notification.RecipientEmail)
            || !IsValidEmail(notification.RecipientEmail))
        {
            return new EmailNotificationDispatchResult(false, "InvalidRecipient", "Recipient email address is invalid.");
        }

        var template = await _templates.GetByKeyForSendAsync(notification.TemplateKey, ct);
        if (template is null)
            return new EmailNotificationDispatchResult(false, "TemplateMissing", "Email template was not found.");

        // Account suspension is the final account-related email. Skip any later security,
        // funding, username or profile notifications for suspended/deleted accounts.
        if (!string.Equals(template.Key, EmailTemplateKeys.AccountSuspended, StringComparison.Ordinal)
            && notification.UserId is Guid accountId
            && await _db.Users.AsNoTracking().AnyAsync(u => u.Id == accountId && (u.IsDisabled || u.IsDeleted), ct))
        {
            return new EmailNotificationDispatchResult(false, "AccountSuspended", "Account-related email suppressed after suspension.");
        }

        EmailDeliveryLogEntity? log = null;
        var isDuplicate = false;

        await DedupeLock.WaitAsync(ct);
        try
        {
            if (await _db.EmailDeliveryLogs.AsNoTracking()
                .AnyAsync(l => l.DedupeKey == notification.DedupeKey, ct))
            {
                isDuplicate = true;
            }
            else
            {
                var now = DateTimeOffset.UtcNow;
                log = new EmailDeliveryLogEntity
                {
                    Id = Guid.NewGuid(),
                    DedupeKey = notification.DedupeKey,
                    TemplateKey = template.Key,
                    UserId = notification.UserId,
                    RecipientEmail = notification.RecipientEmail.Trim(),
                    Status = "Pending",
                    AttemptCount = 0,
                    IsTest = false,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                _db.EmailDeliveryLogs.Add(log);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException)
                {
                    _db.Entry(log).State = EntityState.Detached;
                    log = null;
                    isDuplicate = true;
                }
            }
        }
        finally
        {
            DedupeLock.Release();
        }

        if (isDuplicate)
            return new EmailNotificationDispatchResult(false, "DuplicateSuppressed");

        if (!template.IsEnabled && !template.IsMandatory)
        {
            if (log is not null)
                await MarkAsync(log, "Skipped", null, DateTimeOffset.UtcNow, ct);
            return new EmailNotificationDispatchResult(false, "Disabled");
        }

        if (!_emailSender.IsConfigured)
        {
            if (log is not null)
                await MarkAsync(log, "NotConfigured", "Email delivery is not configured on this server.", DateTimeOffset.UtcNow, ct);
            return new EmailNotificationDispatchResult(false, "NotConfigured", "Email delivery is not configured on this server.");
        }

        var rendered = await _templates.RenderStoredAsync(template.Key, notification.Variables, ct);
        if (rendered is null)
        {
            if (log is not null)
                await MarkAsync(log, "TemplateMissing", "Email template could not be rendered.", DateTimeOffset.UtcNow, ct);
            return new EmailNotificationDispatchResult(false, "TemplateMissing", "Email template could not be rendered.");
        }

        var message = new EmailMessage(
            notification.RecipientEmail.Trim(),
            rendered.Value.Subject,
            rendered.Value.PlainTextBody,
            rendered.Value.HtmlBody,
            template.Key);

        var result = await _emailSender.SendAsync(message, ct);
        var finishedAt = DateTimeOffset.UtcNow;

        if (log is not null)
        {
            await MarkAsync(
                log,
                result.Sent ? "AcceptedBySmtp" : "Failed",
                result.Sent ? null : result.ErrorMessage ?? "SMTP transport error.",
                finishedAt,
                ct);
        }

        if (result.Sent)
        {
            _logger.LogInformation(
                "Notification ({TemplateKey}) accepted by SMTP for recipient '{Recipient}' (dedupe '{DedupeKey}').",
                template.Key,
                MaskEmail(notification.RecipientEmail),
                notification.DedupeKey);
        }
        else
        {
            _logger.LogWarning(
                "Notification ({TemplateKey}) failed for recipient '{Recipient}': {Error}",
                template.Key,
                MaskEmail(notification.RecipientEmail),
                AuditSecretRedactor.Sanitize(result.ErrorMessage ?? "SMTP transport error."));
        }

        return new EmailNotificationDispatchResult(result.Sent, result.Sent ? "AcceptedBySmtp" : "Failed", result.ErrorMessage);
    }

    public async Task<SendTemplateTestEmailResponseDto> SendTestAsync(
        string templateKey,
        string recipientEmail,
        string? subject,
        string? htmlBody,
        string actorEmail,
        HttpRequest? request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(recipientEmail) || !IsValidEmail(recipientEmail))
            return new SendTemplateTestEmailResponseDto(false, "InvalidRecipient", recipientEmail, "Enter a valid recipient email address.");

        var template = await _templates.GetAsync(templateKey, request, ct);
        if (template is null)
            return new SendTemplateTestEmailResponseDto(false, "TemplateMissing", recipientEmail, "Unknown email template.");

        var definition = EmailTemplateCatalog.Find(template.Key);
        if (definition is null)
            return new SendTemplateTestEmailResponseDto(false, "TemplateMissing", recipientEmail, "Unknown email template.");

        var baseUrl = await _templates.ResolveBaseUrlAsync(request, ct);
        var variables = EmailTemplateCatalog.BuildSampleVariables(template.Key, baseUrl ?? string.Empty, _templates.SupportEmail);
        var useSubject = string.IsNullOrWhiteSpace(subject) ? template.Subject : subject;
        var useBody = string.IsNullOrWhiteSpace(htmlBody) ? template.HtmlBody : htmlBody;
        var validation = EmailTemplateCatalog.Validate(definition, useSubject, useBody);
        if (!validation.IsValid)
            return new SendTemplateTestEmailResponseDto(false, "InvalidTemplate", recipientEmail, validation.ErrorText);

        var rendered = _templates.Render(definition, useSubject, useBody, variables);
        var now = DateTimeOffset.UtcNow;
        var log = new EmailDeliveryLogEntity
        {
            Id = Guid.NewGuid(),
            DedupeKey = $"test:{Guid.NewGuid():N}",
            TemplateKey = template.Key,
            UserId = null,
            RecipientEmail = recipientEmail.Trim(),
            Status = "Pending",
            AttemptCount = 0,
            IsTest = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.EmailDeliveryLogs.Add(log);
        await _db.SaveChangesAsync(ct);

        if (!_emailSender.IsConfigured)
        {
            await MarkAsync(log, "NotConfigured", "Email delivery is not configured on this server.", now, ct);
            return new SendTemplateTestEmailResponseDto(false, "NotConfigured", recipientEmail, "Email delivery is not configured on this server.");
        }

        var testSubject = rendered.Subject.StartsWith("[TEST]", StringComparison.OrdinalIgnoreCase)
            ? rendered.Subject
            : $"[TEST] {rendered.Subject}";
        var message = new EmailMessage(recipientEmail.Trim(), testSubject, rendered.PlainTextBody, rendered.HtmlBody, "EmailTemplateTest");
        var result = await _emailSender.SendAsync(message, ct);
        await MarkAsync(
            log,
            result.Sent ? "AcceptedBySmtp" : "Failed",
            result.Sent ? null : result.ErrorMessage ?? "SMTP transport error.",
            DateTimeOffset.UtcNow,
            ct);

        _logger.LogInformation(
            "Template test ({TemplateKey}) requested by '{Actor}' for '{Recipient}' with status {Status}.",
            template.Key,
            MaskEmail(actorEmail),
            MaskEmail(recipientEmail),
            result.Sent ? "AcceptedBySmtp" : "Failed");

        return new SendTemplateTestEmailResponseDto(
            result.Sent,
            result.Sent ? "AcceptedBySmtp" : "Failed",
            recipientEmail,
            result.Sent ? null : result.ErrorMessage ?? "SMTP transport error.");
    }

    public async Task<IReadOnlyList<EmailDeliveryLogDto>> ListLogsAsync(
        string? templateKey,
        int take,
        CancellationToken ct = default)
    {
        var query = _db.EmailDeliveryLogs.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(templateKey))
        {
            var normalized = templateKey.Trim();
            query = query.Where(l => l.TemplateKey == normalized);
        }

        var rows = await query
            .OrderByDescending(l => l.CreatedAt)
            .Take(Math.Clamp(take, 1, 200))
            .ToListAsync(ct);

        return rows.Select(l => new EmailDeliveryLogDto(
                l.Id,
                l.TemplateKey,
                EmailTemplateCatalog.Find(l.TemplateKey)?.Name ?? l.TemplateKey,
                l.RecipientEmail,
                l.Status,
                l.AttemptCount,
                l.ErrorMessage,
                l.IsTest,
                l.CreatedAt,
                l.SentAt))
            .ToList();
    }

    private async Task MarkAsync(
        EmailDeliveryLogEntity log,
        string status,
        string? error,
        DateTimeOffset now,
        CancellationToken ct)
    {
        log.Status = status;
        log.AttemptCount += 1;
        log.ErrorMessage = string.IsNullOrWhiteSpace(error) ? null : Truncate(AuditSecretRedactor.Sanitize(error), 1024);
        log.UpdatedAt = now;
        if (string.Equals(status, "AcceptedBySmtp", StringComparison.Ordinal))
            log.SentAt = now;
        await _db.SaveChangesAsync(ct);
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    private static bool IsValidEmail(string email)
    {
        try
        {
            var address = new MailAddress(email.Trim());
            return string.Equals(address.Address, email.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string MaskEmail(string email)
    {
        var at = email.IndexOf('@');
        if (at <= 1)
            return "***";
        return $"{email[0]}***{email[at..]}";
    }
}
