using Microsoft.EntityFrameworkCore;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;

namespace LeoAccess.Backend.Services;

public interface IStaleSessionCleanupService
{
    Task<int> RunSweepAsync(DateTimeOffset? nowOverride = null, CancellationToken cancellationToken = default);
}

public sealed class StaleSessionCleanupService : BackgroundService, IStaleSessionCleanupService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<StaleSessionCleanupService> _logger;
    private readonly SignallingConnectionTracker _tracker;
    private readonly TimeSpan _cleanupInterval;
    private readonly TimeSpan _pendingAuthorisationTimeout;
    private readonly TimeSpan _signallingConnectTimeout;
    private readonly TimeSpan _offlineActiveTimeout;
    private readonly TimeSpan _hostHeartbeatTimeout;
    private readonly TimeSpan _controllerDisconnectTimeout;
    private readonly TimeSpan _keystrokeRetention;
    private readonly TimeSpan _invitationStallTimeout;
    private DateTimeOffset _lastKeystrokeCleanupUtc = DateTimeOffset.MinValue;

    // Compatibility constructor for tests/older callers that do not have a tracker.
    public StaleSessionCleanupService(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<StaleSessionCleanupService> logger)
        : this(scopeFactory, new SignallingConnectionTracker(), configuration, logger)
    {
    }

    public StaleSessionCleanupService(
        IServiceScopeFactory scopeFactory,
        SignallingConnectionTracker tracker,
        IConfiguration configuration,
        ILogger<StaleSessionCleanupService> logger)
    {
        _scopeFactory = scopeFactory;
        _tracker = tracker;
        _logger = logger;

        _cleanupInterval = TimeSpan.FromSeconds(Math.Max(5, configuration.GetValue("Sessions:CleanupIntervalSeconds", 30)));
        _pendingAuthorisationTimeout = TimeSpan.FromSeconds(Math.Max(1, configuration.GetValue("Sessions:PendingAuthorisationTimeoutSeconds", 300)));
        _signallingConnectTimeout = TimeSpan.FromSeconds(Math.Max(1, configuration.GetValue("Sessions:SignallingConnectTimeoutSeconds", 300)));
        _offlineActiveTimeout = TimeSpan.FromSeconds(Math.Max(1, configuration.GetValue("Sessions:OfflineActiveTimeoutSeconds", 300)));
        _hostHeartbeatTimeout = TimeSpan.FromSeconds(Math.Max(15, configuration.GetValue("Hosts:HeartbeatTimeoutSeconds", 90)));
        _controllerDisconnectTimeout = TimeSpan.FromSeconds(Math.Max(15, configuration.GetValue("Sessions:ControllerDisconnectTimeoutSeconds", 120)));
        _invitationStallTimeout = TimeSpan.FromSeconds(Math.Max(30, configuration.GetValue("Invitations:InstallationStallTimeoutSeconds", 1800)));
        var retentionDays = Math.Clamp(configuration.GetValue("Keystrokes:RetentionDays", 30), 0, 3650);
        _keystrokeRetention = retentionDays == 0 ? TimeSpan.Zero : TimeSpan.FromDays(retentionDays);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Run an initial sweep quickly after startup so stale Online records never linger.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            await RunSweepAsync(nowOverride: null, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Initial stale session/device cleanup sweep encountered an error.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_cleanupInterval, stoppingToken);
                var swept = await RunSweepAsync(nowOverride: null, stoppingToken);
                if (swept > 0)
                    _logger.LogInformation("Stale session cleanup closed {Count} stale session(s).", swept);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Stale session cleanup sweep encountered an error.");
            }
        }
    }

    public async Task<int> RunSweepAsync(DateTimeOffset? nowOverride = null, CancellationToken cancellationToken = default)
    {
        var now = nowOverride ?? DateTimeOffset.UtcNow;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var notifier = scope.ServiceProvider.GetRequiredService<ControlPlaneNotifier>();
        var creditService = scope.ServiceProvider.GetRequiredService<HostCreditService>();
        var tracker = scope.ServiceProvider.GetService<SignallingConnectionTracker>();

        // 1. Mark hosts with no active SignalR connection and stale/missing heartbeats as Offline (or Sleeping).
        // Never skip devices whose in-memory tracker presence is null (e.g. after a server restart or clean disconnect).
        if (tracker is not null)
        {
            var candidateDevices = await db.Devices
                .Include(d => d.Keys)
                .Where(d => !d.IsRevoked && d.IsApproved
                    && (d.Status == DeviceStatus.Online
                        || d.Status == DeviceStatus.InSession
                        || d.Status == DeviceStatus.Reconnecting
                        || d.Status == DeviceStatus.Unreachable))
                .ToListAsync(cancellationToken);

            var staleDevices = new List<DeviceEntity>();
            foreach (var dev in candidateDevices)
            {
                if (tracker.HasActiveDeviceConnection(dev.Id))
                    continue;
                var presence = tracker.GetDevicePresence(dev.Id);
                var lastBeat = presence?.LastHeartbeatUtc ?? dev.LastSeenAt ?? dev.LastOnlineAt;
                if (lastBeat is null || now - lastBeat.Value >= _hostHeartbeatTimeout)
                {
                    dev.Status = string.Equals(presence?.PowerState, "Suspend", StringComparison.OrdinalIgnoreCase)
                        ? DeviceStatus.Sleeping
                        : DeviceStatus.Offline;
                    dev.LastDisconnectedAt = dev.LastDisconnectedAt is null || (lastBeat is not null && dev.LastDisconnectedAt < lastBeat)
                        ? now
                        : dev.LastDisconnectedAt;
                    if (lastBeat is not null)
                        dev.LastSeenAt = lastBeat;
                    staleDevices.Add(dev);
                }
            }

            if (staleDevices.Count > 0)
            {
                await db.SaveChangesAsync(cancellationToken);
                foreach (var dev in staleDevices)
                {
                    try
                    {
                        await notifier.NotifyDeviceUpdatedAsync(
                            EntityMappers.ToDto(dev, presence: tracker.GetDevicePresence(dev.Id), hasActiveConnection: false),
                            cancellationToken);
                    }
                    catch { }
                }
            }
        }

        var openSessions = await db.Sessions
            .Include(s => s.HostDevice)
            .Include(s => s.Events)
            .Where(s => s.State != SessionState.Completed
                && s.State != SessionState.Rejected
                && s.State != SessionState.TimedOut
                && s.State != SessionState.Cancelled
                && s.State != SessionState.Failed
                && s.State != SessionState.Revoked)
            .ToListAsync(cancellationToken);

        var cleaned = new List<(SessionEntity Session, AuditEventEntity Audit)>();

        foreach (var session in openSessions)
        {
            var presence = tracker?.GetDevicePresence(session.HostDeviceId);
            var evaluation = EvaluateSession(session, now, presence);
            if (!evaluation.ShouldClose)
                continue;

            var previousState = session.State;
            session.State = evaluation.TargetState;
            session.EndedAt = now;
            session.EndReason = evaluation.Reason;

            db.SessionEvents.Add(new SessionEventEntity
            {
                Id = Guid.NewGuid(),
                SessionId = session.Id,
                PreviousState = previousState,
                NewState = evaluation.TargetState,
                ActorIdentity = "system:stale-session-cleanup",
                Note = evaluation.Reason,
                OccurredAt = now
            });

            var audit = new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "session.stale_cleaned",
                ActorUserId = null,
                ActorEmail = "system@leoaccess.local",
                TargetDeviceId = session.HostDeviceId,
                SessionId = session.Id,
                Summary = AuditSecretRedactor.Sanitize(
                    $"Stale session transitioned from {previousState} to {evaluation.TargetState}: {evaluation.Reason}"),
                OccurredAt = now
            };
            db.AuditEvents.Add(audit);
            cleaned.Add((session, audit));
        }

        if (cleaned.Count == 0)
        {
            await ReconcileInvitationsAsync(db, notifier, tracker, now, cancellationToken);
            await CleanupOldKeystrokesAsync(db, now, cancellationToken);
            return 0;
        }

        await db.SaveChangesAsync(cancellationToken);

        foreach (var item in cleaned)
        {
            try
            {
                await creditService.ReleaseLeonReservationAsync(
                    item.Session.Id,
                    $"Reservation released by stale-session cleanup ({item.Session.State}).",
                    cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not release the Leon reservation for stale session {SessionId}.", item.Session.Id);
            }
        }

        foreach (var item in cleaned)
        {
            try
            {
                // Every terminal state (Revoked, TimedOut, Failed, Cancelled, Completed) must reach the Host and
                // Controller so they stop screen capture, clear the capture indicator and return to Online. Without
                // this the Host stayed InSession with the capture border running after a signalling timeout.
                await notifier.NotifySessionRevokedAsync(item.Session.Id, item.Session.EndReason ?? "Session closed", cancellationToken);

                await notifier.NotifySessionUpdatedAsync(EntityMappers.ToDto(item.Session), cancellationToken);
                await notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(item.Audit), cancellationToken);
            }
            catch
            {
                // Best-effort control-plane broadcast after DB state commit.
            }
        }

        await ReconcileInvitationsAsync(db, notifier, tracker, now, cancellationToken);
        await CleanupOldKeystrokesAsync(db, now, cancellationToken);
        return cleaned.Count;
    }

    /// <summary>
    /// Reconciles in-flight invitations with actual Host device state and flags installations
    /// that stopped reporting progress past <see cref="_invitationStallTimeout"/> without ever
    /// deleting records or falsely marking an unconfirmed communication drop as completed or cancelled.
    /// </summary>
    private async Task ReconcileInvitationsAsync(
        ApplicationDbContext db,
        ControlPlaneNotifier notifier,
        SignallingConnectionTracker? tracker,
        DateTimeOffset now,
        CancellationToken ct)
    {
        try
        {
            var candidates = await db.EnrolmentTokens
                .Where(t => t.RevokedAt == null
                    && (t.LifecycleState == InvitationLifecycleState.InstallationStarted
                        || t.LifecycleState == InvitationLifecycleState.EnrolmentPending
                        || t.LifecycleState == InvitationLifecycleState.Approved
                        || t.LifecycleState == InvitationLifecycleState.Consumed))
                .ToListAsync(ct);

            if (candidates.Count == 0)
                return;

            var tokenIds = candidates.Select(c => c.Id).ToList();
            var usedDeviceIds = candidates
                .Where(c => c.UsedByDeviceId.HasValue)
                .Select(c => c.UsedByDeviceId!.Value)
                .Distinct()
                .ToList();

            var devices = await db.Devices
                .Where(d => (usedDeviceIds.Contains(d.Id))
                    || (d.EnrolledViaTokenId.HasValue && tokenIds.Contains(d.EnrolledViaTokenId.Value)))
                .ToListAsync(ct);

            var pendingRepeatPairs = (await db.HostInvitationRequests.AsNoTracking()
                .Where(r => tokenIds.Contains(r.EnrolmentTokenId)
                    && r.IsRepeatInvitation
                    && r.Status == HostInvitationRequestStatus.PendingApproval)
                .Select(r => new { r.EnrolmentTokenId, r.DeviceId })
                .ToListAsync(ct))
                .Select(x => (x.EnrolmentTokenId, x.DeviceId))
                .ToHashSet();

            var updated = new List<(EnrolmentTokenEntity Token, DeviceEntity? Device)>();

            foreach (var inv in candidates)
            {
                DeviceEntity? dev = inv.UsedByDeviceId is Guid devId
                    ? devices.FirstOrDefault(d => d.Id == devId)
                    : null;
                dev ??= devices
                    .Where(d => d.EnrolledViaTokenId == inv.Id)
                    .OrderByDescending(d => d.LastSeenAt ?? d.RegisteredAt)
                    .FirstOrDefault();

                if (dev is not null && dev.IsApproved && !dev.IsRevoked && !pendingRepeatPairs.Contains((inv.Id, dev.Id)))
                {
                    var isOnline = dev.Status is DeviceStatus.Online or DeviceStatus.InSession
                        || (tracker is not null && tracker.HasActiveDeviceConnection(dev.Id));
                    if (isOnline
                        && inv.LifecycleState != InvitationLifecycleState.Active
                        && (!dev.EnrolledViaTokenId.HasValue || dev.EnrolledViaTokenId.Value == inv.Id)
                        && InvitationLifecycleTransitions.CanTransition(inv.LifecycleState, InvitationLifecycleState.Active))
                    {
                        inv.LifecycleState = InvitationLifecycleState.Active;
                        inv.UsedByDeviceId ??= dev.Id;
                        inv.CompletedAt ??= now;
                        inv.LastLifecycleError = null;
                        inv.LifecycleUpdatedAt = now;
                        updated.Add((inv, dev));
                        continue;
                    }

                    if (!isOnline
                        && inv.LifecycleState == InvitationLifecycleState.InstallationStarted
                        && dev.EnrolledViaTokenId == inv.Id)
                    {
                        inv.LifecycleState = InvitationLifecycleState.Approved;
                        inv.UsedByDeviceId ??= dev.Id;
                        inv.CompletedAt ??= now;
                        inv.LastLifecycleError = null;
                        inv.LifecycleUpdatedAt = now;
                        updated.Add((inv, dev));
                        continue;
                    }
                }

                if (inv.LifecycleState != InvitationLifecycleState.InstallationStarted || inv.UsedByDeviceId.HasValue)
                    continue;

                if (inv.ExpiresAt <= now)
                {
                    inv.LifecycleState = InvitationLifecycleState.Expired;
                    inv.LastLifecycleError = "Invitation expired before Host installation completed.";
                    inv.LifecycleUpdatedAt = now;
                    updated.Add((inv, null));
                    continue;
                }

                var lastUpdate = inv.LifecycleUpdatedAt != default
                    ? inv.LifecycleUpdatedAt
                    : (inv.InstallationStartedAt ?? inv.CreatedAt);
                if (now - lastUpdate >= _invitationStallTimeout
                    && (inv.LastLifecycleError is null
                        || !inv.LastLifecycleError.StartsWith(InvitationLifecycleTransitions.ConnectionLostReasonPrefix, StringComparison.OrdinalIgnoreCase)))
                {
                    // Preserve LifecycleUpdatedAt so the UI and diagnostics retain the true last-contact time.
                    inv.LastLifecycleError = $"{InvitationLifecycleTransitions.ConnectionLostReasonPrefix} No installation progress update received from Host. Waiting for Host to reconnect or complete.";
                    updated.Add((inv, null));
                }
            }

            if (updated.Count == 0)
                return;

            await db.SaveChangesAsync(ct);

            foreach (var (token, dev) in updated)
            {
                try
                {
                    await notifier.NotifyInvitationUpdatedAsync(
                        EntityMappers.ToInvitationSummaryDto(token, dev, now),
                        ct,
                        token.IssuedByUserId);
                }
                catch
                {
                    // Best-effort control-plane broadcast after DB commit.
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Invitation lifecycle reconciliation sweep encountered an error.");
        }
    }

    /// <summary>
    /// Bounded retention for captured keystrokes (default 30 days, configurable). Runs at most
    /// every six hours in small batches so long-lived installations do not grow without bound.
    /// </summary>
    private async Task CleanupOldKeystrokesAsync(ApplicationDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        if (_keystrokeRetention <= TimeSpan.Zero || now - _lastKeystrokeCleanupUtc < TimeSpan.FromHours(6))
            return;

        var cutoff = now - _keystrokeRetention;
        var deleted = 0;
        try
        {
            if (db.Database.IsRelational())
            {
                while (true)
                {
                    var removed = await db.Keystrokes
                        .Where(k => k.At < cutoff)
                        .OrderBy(k => k.At)
                        .Take(5000)
                        .ExecuteDeleteAsync(ct);
                    deleted += removed;
                    if (removed < 5000)
                        break;
                }
            }
            else
            {
                // In-memory/test providers do not support ExecuteDelete.
                while (true)
                {
                    var batch = await db.Keystrokes
                        .Where(k => k.At < cutoff)
                        .OrderBy(k => k.At)
                        .Take(5000)
                        .ToListAsync(ct);
                    if (batch.Count == 0)
                        break;

                    db.Keystrokes.RemoveRange(batch);
                    await db.SaveChangesAsync(ct);
                    deleted += batch.Count;
                    if (batch.Count < 5000)
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Keystroke retention cleanup failed after deleting {Count} row(s).", deleted);
        }
        finally
        {
            _lastKeystrokeCleanupUtc = now;
        }

        if (deleted > 0)
            _logger.LogInformation("Keystroke retention removed {Count} row(s) older than {Cutoff:u}.", deleted, cutoff);
    }

    private (bool ShouldClose, SessionState TargetState, string Reason) EvaluateSession(
        SessionEntity session,
        DateTimeOffset now,
        SignallingConnectionTracker.HostPresenceSnapshot? presence)
    {
        if (session.HostDevice is not null && session.HostDevice.IsRevoked)
            return (true, SessionState.Revoked, "Host device was revoked while session remained open.");

        switch (session.State)
        {
            case SessionState.Created:
            case SessionState.AuthorisationPending:
                if (now - session.CreatedAt >= _pendingAuthorisationTimeout)
                    return (true, SessionState.TimedOut, "Session expired before host authorisation completed.");
                break;

            case SessionState.Authorised:
            case SessionState.RelayConnecting:
                if (now - session.CreatedAt >= _signallingConnectTimeout)
                    return (true, SessionState.TimedOut, "Session signalling timed out before establishing media connection.");
                break;

            case SessionState.Connected:
            case SessionState.Disconnected:
                // A Controller crash/close must not leave the Host InSession forever. The
                // session survives a short network blip (default 120 s), then closes.
                var lastControllerDisconnect = session.Events
                    .Where(e => string.Equals(e.ActorIdentity, "controller:disconnect", StringComparison.Ordinal))
                    .OrderByDescending(e => e.OccurredAt)
                    .Select(e => (DateTimeOffset?)e.OccurredAt)
                    .FirstOrDefault();
                var graceStart = lastControllerDisconnect
                    ?? session.ConnectedAt
                    ?? session.CreatedAt;
                if (session.ControllerUserId != Guid.Empty
                    && !_tracker.HasActiveUserConnection(session.ControllerUserId)
                    && now - graceStart >= _controllerDisconnectTimeout)
                {
                    return (true, SessionState.TimedOut, "Controller disconnected; session grace period expired.");
                }

                if (session.HostDevice is not null && session.HostDevice.Status is not (DeviceStatus.Online or DeviceStatus.InSession))
                {
                    var lastSeen = presence?.HubDisconnectedAtUtc
                        ?? presence?.LastHeartbeatUtc
                        ?? session.HostDevice.LastOnlineAt
                        ?? session.ConnectedAt
                        ?? session.CreatedAt;
                    if (now - lastSeen >= _offlineActiveTimeout)
                    {
                        var reason = session.HostDevice.Status == DeviceStatus.Sleeping
                            ? "Session grace period expired while host laptop remained asleep."
                            : "Session grace period expired because host device remained unreachable past timeout.";
                        return (true, SessionState.TimedOut, reason);
                    }
                }
                break;
        }

        return (false, session.State, string.Empty);
    }
}
