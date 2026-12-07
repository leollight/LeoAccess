using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Notifications;

namespace LeoAccess.Backend.Controllers;

[ApiController]
[Route("api/notifications")]
[Authorize(Policy = "UserAuthenticated")]
public sealed class NotificationsController : ControllerBase
{
    private readonly UserNotificationService _notifications;

    public NotificationsController(UserNotificationService notifications)
    {
        _notifications = notifications;
    }

    [HttpGet]
    public async Task<ActionResult<UserNotificationListDto>> List(CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();
        return Ok(await _notifications.ListAsync(userId, cancellationToken));
    }

    [HttpGet("unread-count")]
    public async Task<ActionResult<object>> UnreadCount(CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();
        return Ok(new { unreadCount = await _notifications.UnreadCountAsync(userId, cancellationToken) });
    }

    [HttpPost("{id:guid}/read")]
    public async Task<ActionResult<MarkNotificationsReadResponseDto>> MarkRead(
        Guid id,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();
        return Ok(await _notifications.MarkReadAsync(userId, id, cancellationToken));
    }

    [HttpPost("read-all")]
    public async Task<ActionResult<MarkNotificationsReadResponseDto>> MarkAllRead(
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();
        return Ok(await _notifications.MarkAllReadAsync(userId, cancellationToken));
    }

    [HttpDelete("read")]
    public async Task<ActionResult<object>> ClearRead(CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();
        return Ok(new { cleared = await _notifications.ClearReadAsync(userId, cancellationToken) });
    }

    [HttpPost("software-update")]
    public async Task<ActionResult<UserNotificationDto>> CreateSoftwareUpdate(
        [FromBody] CreateSoftwareUpdateNotificationRequestDto request,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized();
        var version = (request?.Version ?? string.Empty).Trim();
        if (version.Length is 0 or > 64)
            return BadRequest(new { error = "A valid release version is required." });

        var notes = (request?.ReleaseNotes ?? string.Empty).Trim();
        var message = string.IsNullOrWhiteSpace(notes)
            ? $"LEO ACCESS version {version} is available. Open Settings → Software Updates to install it."
            : $"LEO ACCESS version {version} is available. {notes}";

        var notification = await _notifications.CreateAsync(
            userId,
            NotificationEventTypes.SoftwareUpdate,
            "New LEO ACCESS version available",
            message,
            $"software-update:{version}",
            "updates",
            cancellationToken);
        return Ok(notification);
    }

    private bool TryGetUserId(out Guid userId)
    {
        var value = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? User.FindFirst("sub")?.Value;
        return Guid.TryParse(value, out userId) && userId != Guid.Empty;
    }
}
