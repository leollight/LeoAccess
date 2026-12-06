using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.EmailNotifications;
using LeoAccess.Infrastructure.Persistence;

namespace LeoAccess.Backend.Controllers;

[ApiController]
[Route("api/email-notifications")]
[Authorize(Policy = "AdminOnly")]
public sealed class EmailNotificationsController : ControllerBase
{
    private readonly EmailTemplateService _templates;
    private readonly EmailNotificationService _notifications;
    private readonly ApplicationDbContext _db;
    private readonly ControlPlaneNotifier _notifier;

    public EmailNotificationsController(
        EmailTemplateService templates,
        EmailNotificationService notifications,
        ApplicationDbContext db,
        ControlPlaneNotifier notifier)
    {
        _templates = templates;
        _notifications = notifications;
        _db = db;
        _notifier = notifier;
    }

    private string ActorEmail =>
        User.FindFirst(ClaimTypes.Email)?.Value
        ?? User.FindFirst("email")?.Value
        ?? "admin";

    [HttpGet("templates")]
    public async Task<ActionResult<IReadOnlyList<EmailTemplateSummaryDto>>> ListTemplates(CancellationToken ct)
        => Ok(await _templates.GetAllAsync(ct));

    [HttpGet("templates/{key}")]
    public async Task<ActionResult<EmailTemplateDto>> GetTemplate(string key, CancellationToken ct)
    {
        var template = await _templates.GetAsync(key, Request, ct);
        return template is null
            ? NotFound(new { error = "Email template not found." })
            : Ok(template);
    }

    [HttpPut("templates/{key}")]
    public async Task<ActionResult<EmailTemplateDto>> UpdateTemplate(
        string key,
        [FromBody] UpdateEmailTemplateRequestDto request,
        CancellationToken ct)
    {
        if (request is null)
            return BadRequest(new { error = "Template payload is required." });

        var (template, error) = await _templates.UpdateAsync(key, request, ActorEmail, Request, ct);
        if (template is null)
            return BadRequest(new { error });

        await RecordAuditAsync(
            "EmailTemplateUpdated",
            $"Updated email template '{template.Key}' (Enabled={template.IsEnabled}, Mandatory={template.IsMandatory}).",
            ct);
        return Ok(template);
    }

    [HttpPost("templates/{key}/preview")]
    public async Task<ActionResult<RenderedEmailPreviewDto>> PreviewTemplate(
        string key,
        [FromBody] PreviewEmailTemplateRequestDto? request,
        CancellationToken ct)
    {
        var template = await _templates.GetAsync(key, Request, ct);
        if (template is null)
            return NotFound(new { error = "Email template not found." });

        var subject = string.IsNullOrWhiteSpace(request?.Subject) ? template.Subject : request!.Subject;
        var body = string.IsNullOrWhiteSpace(request?.HtmlBody) ? template.HtmlBody : request!.HtmlBody;
        var definition = EmailTemplateCatalog.Find(template.Key);
        if (definition is null)
            return NotFound(new { error = "Email template definition not found." });

        var validation = EmailTemplateCatalog.Validate(definition, subject, body);
        if (!validation.IsValid)
            return BadRequest(new { error = validation.ErrorText });

        var baseUrl = await _templates.ResolveBaseUrlAsync(Request, ct);
        var variables = EmailTemplateCatalog.BuildSampleVariables(template.Key, baseUrl ?? string.Empty, _templates.SupportEmail);
        return Ok(_templates.RenderPreview(template.Key, subject, body, variables));
    }

    [HttpPost("templates/{key}/test")]
    public async Task<ActionResult<SendTemplateTestEmailResponseDto>> SendTest(
        string key,
        [FromBody] SendTemplateTestEmailRequestDto request,
        CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.RecipientEmail))
            return BadRequest(new { error = "A recipient email address is required." });

        var result = await _notifications.SendTestAsync(
            key,
            request.RecipientEmail,
            request.Subject,
            request.HtmlBody,
            ActorEmail,
            Request,
            ct);

        if (result.Accepted)
        {
            await RecordAuditAsync(
                "EmailTemplateTestSent",
                $"Sent test email for template '{key}' to '{MaskEmail(result.RecipientEmail)}'.",
                ct);
        }

        return result.Accepted
            ? Ok(result)
            : BadRequest(result);
    }

    [HttpPost("templates/{key}/assets")]
    [RequestSizeLimit(3 * 1024 * 1024)]
    public async Task<ActionResult<EmailAssetUploadResponseDto>> UploadAsset(
        string key,
        IFormFile file,
        CancellationToken ct)
    {
        var definition = EmailTemplateCatalog.Find(key);
        if (definition is null)
            return NotFound(new { error = "Email template not found." });
        if (file is null || file.Length == 0)
            return BadRequest(new { error = "Choose an image file." });
        if (file.Length > 3 * 1024 * 1024)
            return BadRequest(new { error = "Email images must be 3 MB or smaller." });

        var contentType = (file.ContentType ?? string.Empty).ToLowerInvariant();
        if (contentType is not ("image/png" or "image/jpeg" or "image/webp"))
            return BadRequest(new { error = "Use a PNG, JPEG, or WebP image." });

        await using var stream = file.OpenReadStream();
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();
        if (bytes.Length == 0)
            return BadRequest(new { error = "The image file is empty." });

        var hasValidMagic = contentType switch
        {
            "image/png" => bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47,
            "image/jpeg" => bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF,
            "image/webp" => bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50,
            _ => false
        };
        if (!hasValidMagic)
            return BadRequest(new { error = "The image content does not match its file type." });

        var asset = new EmailTemplateAssetEntity
        {
            Id = Guid.NewGuid(),
            TemplateKey = definition.Key,
            FileName = Path.GetFileName(file.FileName ?? "email-image"),
            ContentType = contentType,
            Content = bytes,
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedByEmail = ActorEmail
        };
        _db.EmailTemplateAssets.Add(asset);
        await _db.SaveChangesAsync(ct);

        var baseUrl = await _templates.ResolveBaseUrlAsync(Request, ct) ?? $"{Request.Scheme}://{Request.Host}";
        var url = $"{baseUrl.TrimEnd('/')}/api/email-notifications/assets/{asset.Id}";
        return Ok(new EmailAssetUploadResponseDto(url, asset.FileName, asset.Content.Length));
    }

    [HttpGet("assets/{id:guid}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetAsset(Guid id, CancellationToken ct)
    {
        var asset = await _db.EmailTemplateAssets.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);
        if (asset is null)
            return NotFound();
        Response.Headers.CacheControl = "public,max-age=86400";
        return File(asset.Content, asset.ContentType, asset.FileName);
    }

    [HttpPost("templates/{key}/restore-default")]
    public async Task<ActionResult<EmailTemplateDto>> RestoreDefault(string key, CancellationToken ct)
    {
        var (template, error) = await _templates.RestoreDefaultAsync(key, ActorEmail, Request, ct);
        if (template is null)
            return BadRequest(new { error });

        await RecordAuditAsync(
            "EmailTemplateRestored",
            $"Restored default email template '{template.Key}'.",
            ct);
        return Ok(template);
    }

    [HttpGet("deliveries")]
    public async Task<ActionResult<IReadOnlyList<EmailDeliveryLogDto>>> ListDeliveries(
        [FromQuery] string? templateKey,
        [FromQuery] int take = 50,
        CancellationToken ct = default)
        => Ok(await _notifications.ListLogsAsync(templateKey, take, ct));

    private async Task RecordAuditAsync(string eventType, string summary, CancellationToken ct)
    {
        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = eventType,
            ActorEmail = ActorEmail,
            Summary = summary,
            OccurredAt = DateTimeOffset.UtcNow
        };
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(ct);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), ct);
    }

    private static string MaskEmail(string email)
    {
        var at = email.IndexOf('@');
        if (at <= 1)
            return "***";
        return $"{email[0]}***{email[at..]}";
    }
}
