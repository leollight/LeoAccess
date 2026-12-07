using Microsoft.EntityFrameworkCore;
using LeoAccess.Contracts.Notifications;
using LeoAccess.Infrastructure.Persistence;

namespace LeoAccess.Backend.Services;

/// <summary>
/// Persistent, per-account notification history. Dedupe keys make event notification creation
/// idempotent even when a business action is retried.
/// </summary>
public sealed class UserNotificationService
{
    private readonly ApplicationDbContext _db;
    private readonly ControlPlaneNotifier _notifier;

    public UserNotificationService(ApplicationDbContext db, ControlPlaneNotifier notifier)
    {
        _db = db;
        _notifier = notifier;
    }

    public async Task<UserNotificationDto> CreateAsync(
        Guid userId,
        string eventType,
        string title,
        string message,
        string dedupeKey,
        string? actionKey,
        CancellationToken cancellationToken = default)
    {
        var existing = await _db.UserNotifications.AsNoTracking()
            .FirstOrDefaultAsync(n => n.UserId == userId && n.DedupeKey == dedupeKey, cancellationToken);
        if (existing is not null)
            return ToDto(existing);

        var entity = new UserNotificationEntity
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            EventType = Trim(eventType, 48),
            Title = Trim(title, 160),
            Message = Trim(message, 1000),
            ActionKey = string.IsNullOrWhiteSpace(actionKey) ? null : Trim(actionKey, 64),
            DedupeKey = Trim(dedupeKey, 256),
            CreatedAt = DateTimeOffset.UtcNow
        };

        _db.UserNotifications.Add(entity);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // A concurrent request may have inserted the same dedupe key first.
            var winner = await _db.UserNotifications.AsNoTracking()
                .FirstOrDefaultAsync(n => n.UserId == userId && n.DedupeKey == dedupeKey, cancellationToken);
            if (winner is null)
                throw;
            return ToDto(winner);
        }

        var dto = ToDto(entity);
        try
        {
            await _notifier.NotifyUserNotificationAsync(userId, dto, cancellationToken);
        }
        catch
        {
            // The notification is already persisted; live delivery is best-effort.
        }
        return dto;
    }

    public async Task<UserNotificationListDto> ListAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var rows = await _db.UserNotifications.AsNoTracking()
            .Where(n => n.UserId == userId)
            .OrderByDescending(n => n.CreatedAt)
            .Take(100)
            .ToListAsync(cancellationToken);
        var unread = await _db.UserNotifications.AsNoTracking()
            .CountAsync(n => n.UserId == userId && n.ReadAt == null, cancellationToken);
        return new UserNotificationListDto(rows.Select(ToDto).ToList(), unread);
    }

    public async Task<int> UnreadCountAsync(Guid userId, CancellationToken cancellationToken = default) =>
        await _db.UserNotifications.AsNoTracking()
            .CountAsync(n => n.UserId == userId && n.ReadAt == null, cancellationToken);

    public async Task<MarkNotificationsReadResponseDto> MarkReadAsync(
        Guid userId,
        Guid notificationId,
        CancellationToken cancellationToken = default)
    {
        var marked = 0;
        var entity = await _db.UserNotifications
            .FirstOrDefaultAsync(n => n.Id == notificationId && n.UserId == userId, cancellationToken);
        if (entity is not null && entity.ReadAt is null)
        {
            entity.ReadAt = DateTimeOffset.UtcNow;
            marked = 1;
            await _db.SaveChangesAsync(cancellationToken);
        }
        return new MarkNotificationsReadResponseDto(await UnreadCountAsync(userId, cancellationToken), marked);
    }

    public async Task<MarkNotificationsReadResponseDto> MarkAllReadAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var rows = await _db.UserNotifications
            .Where(n => n.UserId == userId && n.ReadAt == null)
            .ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        foreach (var row in rows)
            row.ReadAt = now;
        if (rows.Count > 0)
            await _db.SaveChangesAsync(cancellationToken);
        return new MarkNotificationsReadResponseDto(0, rows.Count);
    }

    public async Task<int> ClearReadAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var rows = await _db.UserNotifications
            .Where(n => n.UserId == userId && n.ReadAt != null)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
            return 0;
        _db.UserNotifications.RemoveRange(rows);
        await _db.SaveChangesAsync(cancellationToken);
        return rows.Count;
    }

    public static UserNotificationDto ToDto(UserNotificationEntity n) =>
        new(n.Id, n.EventType, n.Title, n.Message, n.ActionKey, n.CreatedAt, n.ReadAt);

    private static string Trim(string value, int maxLength)
    {
        var clean = (value ?? string.Empty).Trim();
        return clean.Length <= maxLength ? clean : clean[..maxLength];
    }
}
