using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.EmailNotifications;

namespace LeoAccess.Backend.Controllers;

[ApiController]
[Route("api/email-settings")]
[Authorize(Policy = "AdminOnly")]
public sealed class EmailSettingsController : ControllerBase
{
    private readonly EmailProviderSettingsService _settings;
    private readonly EmailRuntimeSettings _runtime;

    public EmailSettingsController(EmailProviderSettingsService settings, EmailRuntimeSettings runtime)
    {
        _settings = settings;
        _runtime = runtime;
    }

    private string ActorEmail =>
        User.FindFirst(ClaimTypes.Email)?.Value ?? "admin";

    [HttpGet]
    public async Task<ActionResult<EmailProviderSettingsDto>> Get(CancellationToken ct)
        => Ok(await _settings.GetAsync(ct));

    [HttpPut]
    public async Task<ActionResult<EmailProviderSettingsDto>> Update(
        [FromBody] UpdateEmailProviderSettingsRequestDto request,
        CancellationToken ct)
    {
        var (settings, error) = await _settings.UpdateAsync(request, ActorEmail, ct);
        return settings is null ? BadRequest(new { error }) : Ok(settings);
    }

    [HttpPost("test")]
    public async Task<ActionResult<EmailProviderTestResultDto>> Test(
        [FromBody] TestEmailProviderRequestDto request,
        CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.RecipientEmail))
            return BadRequest(new { error = "A recipient email address is required." });

        var result = await _runtime.SendTestAsync(request.RecipientEmail.Trim(), ct);
        return Ok(result);
    }
}
