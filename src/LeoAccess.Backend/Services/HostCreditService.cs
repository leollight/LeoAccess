using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Credits;
using LeoAccess.Contracts.EmailNotifications;
using LeoAccess.Contracts.Notifications;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Infrastructure.Persistence;
using LeoAccess.Security;

namespace LeoAccess.Backend.Services;

public enum SessionChargeOutcome
{
    Charged = 0,
    ExemptOrAlreadyCharged = 1,
    InsufficientCredits = 2
}

public sealed class HostCreditService
{
    private sealed class WalletLockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int ReferenceCount;
    }

    private sealed class WalletLockLease : IDisposable
    {
        private readonly Guid _userId;
        private WalletLockEntry? _entry;
        private int _disposed;

        public WalletLockLease(Guid userId, WalletLockEntry entry)
        {
            _userId = userId;
            _entry = entry;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            var entry = _entry;
            _entry = null;
            if (entry is null)
                return;

            try { entry.Semaphore.Release(); } catch (ObjectDisposedException) { }
            ReleaseWalletLockEntry(_userId, entry);
        }
    }

    private static readonly ConcurrentDictionary<Guid, WalletLockEntry> WalletLocks = new();
    private static readonly object WalletLocksGate = new();

    private static async Task<WalletLockLease> AcquireWalletLockAsync(Guid userId, CancellationToken ct)
    {
        WalletLockEntry entry;
        lock (WalletLocksGate)
        {
            PruneWalletLocksLocked();
            entry = WalletLocks.GetOrAdd(userId, _ => new WalletLockEntry());
            entry.ReferenceCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            ReleaseWalletLockEntry(userId, entry);
            throw;
        }

        return new WalletLockLease(userId, entry);
    }

    private static void ReleaseWalletLockEntry(Guid userId, WalletLockEntry entry)
    {
        lock (WalletLocksGate)
        {
            if (entry.ReferenceCount > 0)
                entry.ReferenceCount--;

            if (entry.ReferenceCount == 0
                && WalletLocks.TryGetValue(userId, out var current)
                && ReferenceEquals(current, entry))
            {
                WalletLocks.TryRemove(new KeyValuePair<Guid, WalletLockEntry>(userId, entry));
            }
        }
    }

    private static void PruneWalletLocksLocked()
    {
        if (WalletLocks.Count <= 1024)
            return;

        foreach (var pair in WalletLocks)
        {
            if (pair.Value.ReferenceCount != 0)
                continue;

            WalletLocks.TryRemove(pair);
            if (WalletLocks.Count <= 1024)
                break;
        }
    }

    private readonly ApplicationDbContext _db;
    private readonly EmailTemplateService _emailTemplates;
    private readonly EmailNotificationService _emailNotifications;
    private readonly ControlPlaneNotifier _notifier;
    private readonly UserNotificationService _userNotifications;

    public HostCreditService(
        ApplicationDbContext db,
        EmailTemplateService emailTemplates,
        EmailNotificationService emailNotifications,
        ControlPlaneNotifier notifier,
        UserNotificationService userNotifications)
    {
        _db = db;
        _emailTemplates = emailTemplates;
        _emailNotifications = emailNotifications;
        _notifier = notifier;
        _userNotifications = userNotifications;
    }

    public static HostCreditTransactionDto ToDto(
        HostCreditTransactionEntity t,
        string? actorUsername = null,
        string? hostDisplayName = null,
        bool isQueried = false) =>
        new(
            t.Id,
            t.UserId,
            t.Delta,
            t.BalanceAfter,
            t.TransactionType,
            t.Reason,
            t.ActorEmail,
            t.SessionId,
            t.HostDeviceId,
            t.CreditCodeId,
            t.CreatedAt,
            string.IsNullOrWhiteSpace(actorUsername) ? null : actorUsername,
            string.IsNullOrWhiteSpace(t.Reference) ? CreditReferencePolicy.Create(t.Id) : t.Reference,
            hostDisplayName,
            isQueried);

    public async Task<HostCreditWalletDto> GetWalletAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        var balance = user?.HostCreditBalance ?? 0;

        var transactions = await _db.HostCreditTransactions
            .AsNoTracking()
            .Where(t => t.UserId == userId)
            .OrderByDescending(t => t.CreatedAt)
            .Take(100)
            .ToListAsync(ct);

        var actorEmails = transactions
            .Select(t => t.ActorEmail)
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var actorNames = actorEmails.Count == 0
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : await _db.Users.AsNoTracking()
                .Where(u => actorEmails.Contains(u.Email))
                .ToDictionaryAsync(u => u.Email, u => u.Username, StringComparer.OrdinalIgnoreCase, ct);

        var hostIds = transactions
            .Where(t => t.HostDeviceId.HasValue)
            .Select(t => t.HostDeviceId!.Value)
            .Distinct()
            .ToList();
        var hostNames = hostIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _db.Devices.AsNoTracking()
                .Where(d => hostIds.Contains(d.Id))
                .ToDictionaryAsync(d => d.Id, d => d.DisplayName, ct);

        var queriedReferences = await _db.HostCreditTransactions.AsNoTracking()
            .Where(t => t.UserId == userId
                        && t.TransactionType == HostCreditTransactionType.AdminReversal)
            .Select(t => t.Reference)
            .ToListAsync(ct);
        var queried = queriedReferences
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return new HostCreditWalletDto(
            userId,
            balance,
            transactions.Select(t =>
            {
                var reference = string.IsNullOrWhiteSpace(t.Reference)
                    ? CreditReferencePolicy.Create(t.Id)
                    : t.Reference;
                return ToDto(
                    t,
                    actorNames.GetValueOrDefault(t.ActorEmail) ?? t.ActorEmail,
                    t.HostDeviceId is Guid hostId ? hostNames.GetValueOrDefault(hostId) : null,
                    queried.Contains(reference));
            }).ToList());
    }

    public HostCreditTransactionEntity? PrepareInitialAllocation(
        UserEntity user,
        int initialCredits,
        string reason,
        string actorEmail,
        Guid? actorUserId,
        DateTimeOffset now)
    {
        var clamped = Math.Clamp(initialCredits, 0, 100_000);
        user.HostCreditBalance += clamped;
        if (clamped <= 0)
            return null;

        var tx = new HostCreditTransactionEntity
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Delta = clamped,
            BalanceAfter = user.HostCreditBalance,
            TransactionType = HostCreditTransactionType.ActivationAllocation,
            IdempotencyKey = $"activation:{user.Id}",
            Reason = string.IsNullOrWhiteSpace(reason) ? "Initial Leon allocated on account activation." : reason.Trim(),
            ActorUserId = actorUserId,
            ActorEmail = actorEmail,
            CreatedAt = now
        };
        _db.HostCreditTransactions.Add(tx);
        return tx;
    }

    public async Task<(int StatusCode, string? Error, IssueHostCreditsResponseDto? Result)> IssueCreditsByAdminAsync(
        Guid targetUserId,
        int credits,
        string reason,
        Guid adminUserId,
        string adminEmail,
        string? idempotencyKey = null,
        CancellationToken ct = default)
    {
        if (credits is < 5 or > 100 || credits % 5 != 0)
            return (StatusCodes.Status400BadRequest, "Leon amount must be in increments of 5, from 5 to 100.", null);

        var cleanReason = string.IsNullOrWhiteSpace(reason) ? "Administrator Leon allocation" : reason.Trim();
        if (cleanReason.Length > 512)
            cleanReason = cleanReason[..512];

        UserEntity? targetUser;
        HostCreditTransactionEntity tx;
        AuditEventEntity audit;
        var now = DateTimeOffset.UtcNow;

        using (var walletLock = await AcquireWalletLockAsync(targetUserId, ct))
        {
            targetUser = await _db.Users.FirstOrDefaultAsync(u => u.Id == targetUserId, ct);
            if (targetUser is null)
                return (StatusCodes.Status404NotFound, "User account was not found.", null);

            if (!AppRoles.IsController(targetUser.Role))
                return (StatusCodes.Status400BadRequest, "Leon applies only to User accounts.", null);

            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                var dedupe = $"admin-issue:{idempotencyKey.Trim()}";
                var existing = await _db.HostCreditTransactions
                    .AsNoTracking()
                    .FirstOrDefaultAsync(t => t.IdempotencyKey == dedupe, ct);
                if (existing is not null)
                {
                    if (existing.UserId != targetUserId)
                        return (StatusCodes.Status409Conflict, "Idempotency key belongs to a different account.", null);
                    return (StatusCodes.Status200OK, null, new IssueHostCreditsResponseDto(
                        targetUser.Id,
                        existing.Delta,
                        targetUser.HostCreditBalance,
                        true,
                        ToDto(existing)));
                }
            }

            targetUser.HostCreditBalance += credits;
            var txId = Guid.NewGuid();
            tx = new HostCreditTransactionEntity
            {
                Id = txId,
                UserId = targetUser.Id,
                Delta = credits,
                BalanceAfter = targetUser.HostCreditBalance,
                TransactionType = HostCreditTransactionType.AdminIssuance,
                IdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey)
                    ? $"admin-issue:{txId}"
                    : $"admin-issue:{idempotencyKey.Trim()}",
                Reason = cleanReason,
                ActorUserId = adminUserId == Guid.Empty ? null : adminUserId,
                ActorEmail = adminEmail,
                CreatedAt = now
            };
            audit = new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "HostCreditsIssued",
                ActorUserId = adminUserId == Guid.Empty ? null : adminUserId,
                ActorEmail = adminEmail,
                Summary = $"Issued {credits} Leon to {targetUser.Email} (NewBalance={targetUser.HostCreditBalance}). Reason: {cleanReason}",
                OccurredAt = now
            };

            _db.HostCreditTransactions.Add(tx);
            _db.AuditEvents.Add(audit);
            await _db.SaveChangesAsync(ct);
        }

        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), ct);

        var notification = await SendAccountFundedNotificationAsync(
            targetUser,
            credits,
            targetUser.HostCreditBalance,
            targetUser.HostCreditBalance - credits,
            tx.Id,
            cleanReason,
            ct);

        return (StatusCodes.Status200OK, null, new IssueHostCreditsResponseDto(
            targetUser.Id,
            credits,
            targetUser.HostCreditBalance,
            notification,
            ToDto(tx)));
    }

    public async Task<(int StatusCode, string? Error, HostCreditTransactionDto? Result)> ReverseAdminFundingAsync(
        Guid originalTransactionId,
        Guid adminUserId,
        string adminEmail,
        CancellationToken ct = default)
    {
        var targetUserId = await _db.HostCreditTransactions
            .AsNoTracking()
            .Where(t => t.Id == originalTransactionId
                && t.TransactionType == HostCreditTransactionType.AdminIssuance)
            .Select(t => (Guid?)t.UserId)
            .FirstOrDefaultAsync(ct);
        if (!targetUserId.HasValue)
            return (StatusCodes.Status404NotFound, "Funding transaction was not found.", null);

        using (var walletLock = await AcquireWalletLockAsync(targetUserId.Value, ct))
        {
            var original = await _db.HostCreditTransactions
                .FirstOrDefaultAsync(t => t.Id == originalTransactionId
                    && t.TransactionType == HostCreditTransactionType.AdminIssuance, ct);
            if (original is null)
                return (StatusCodes.Status404NotFound, "Funding transaction was not found.", null);

            var reversalKey = $"admin-reversal:{original.Id}";
            var existingReversal = await _db.HostCreditTransactions
                .AsNoTracking()
                .FirstOrDefaultAsync(t => t.IdempotencyKey == reversalKey, ct);
            if (existingReversal is not null)
                return (StatusCodes.Status409Conflict, "This funding transaction has already been reversed.", null);

            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == original.UserId, ct);
            if (user is null)
                return (StatusCodes.Status404NotFound, "Recipient account was not found.", null);

            var now = DateTimeOffset.UtcNow;
            // Reversals are allowed to take the wallet negative; the original transaction remains intact.
            user.HostCreditBalance -= original.Delta;
            var reversal = new HostCreditTransactionEntity
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                Delta = -original.Delta,
                BalanceAfter = user.HostCreditBalance,
                TransactionType = HostCreditTransactionType.AdminReversal,
                IdempotencyKey = reversalKey,
                Reason = $"Reversed funding transaction {original.Id}. Original amount: {original.Delta} Leon.",
                ActorUserId = adminUserId == Guid.Empty ? null : adminUserId,
                ActorEmail = adminEmail,
                Reference = string.IsNullOrWhiteSpace(original.Reference)
                    ? CreditReferencePolicy.Create(original.Id)
                    : original.Reference,
                CreatedAt = now
            };
            _db.HostCreditTransactions.Add(reversal);
            _db.AuditEvents.Add(new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "HostCreditsReversed",
                ActorUserId = adminUserId == Guid.Empty ? null : adminUserId,
                ActorEmail = adminEmail,
                Summary = $"Reversed {original.Delta} Leon for {user.Email} (NewBalance={user.HostCreditBalance}, OriginalTransaction={original.Id}).",
                OccurredAt = now
            });
            await _db.SaveChangesAsync(ct);
            return (StatusCodes.Status200OK, null, ToDto(reversal));
        }
    }

    public async Task<bool> SendAccountFundedNotificationAsync(
        UserEntity user,
        int credits,
        int newBalance,
        int previousBalance,
        Guid transactionId,
        string reason,
        CancellationToken ct = default)
    {
        var baseUrl = await _emailTemplates.ResolveBaseUrlAsync(null, ct);
        var now = DateTimeOffset.UtcNow;
        await _userNotifications.CreateAsync(
            user.Id,
            NotificationEventTypes.LeonCredit,
            "Leon credited",
            $"{credits} Leon was credited to your account. New balance: {newBalance} Leon. {reason}",
            $"leon:{transactionId:N}",
            "wallet",
            ct);
        var variables = EmailTemplateCatalog.BuildUserVariables(
            user.DisplayName,
            user.Username,
            user.Email,
            user.Id,
            baseUrl,
            _emailTemplates.SupportEmail,
            now,
            user.AccountCode);
        variables["amount"] = credits.ToString();
        variables["currency"] = "Leon";
        variables["balance"] = newBalance.ToString();
        variables["previous_balance"] = previousBalance.ToString();
        variables["transaction_reference"] = transactionId.ToString();
        variables["reason"] = string.IsNullOrWhiteSpace(reason) ? "Leon allocation" : reason.Trim();

        var result = await _emailNotifications.SendAsync(
            new EmailNotificationEvent(
                EmailTemplateKeys.AccountFunded,
                $"account-funded:{transactionId:N}",
                user.Email,
                user.Id,
                variables),
            ct);

        return result.Sent;
    }

    /// <summary>
    /// Reserves exactly 1 Leon before a billable User session starts. Administrators are unlimited.
    /// The reservation is converted into the final charge only when the session reaches Connected.
    /// </summary>
    public async Task<(bool Success, int Balance)> TryReserveLeonForSessionAsync(
        Guid userId,
        Guid sessionId,
        Guid hostDeviceId,
        ConnectionAccessLevel accessLevel,
        CancellationToken ct = default)
    {
        var reservationKey = $"session-reserve:{sessionId}";
        var price = ConnectionAccessPolicy.Cost(accessLevel);
        using (var walletLock = await AcquireWalletLockAsync(userId, ct))
        {
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
            if (user is null)
                return (false, 0);
            if (AppRoles.IsAdministrator(user.Role))
                return (true, user.HostCreditBalance);

            if (await _db.HostCreditTransactions.AnyAsync(t => t.IdempotencyKey == reservationKey, ct))
                return (true, user.HostCreditBalance);

            // Other live reservations hold capacity without moving money, so two concurrent
            // connections cannot both spend the same balance.
            var otherReservations = await _db.HostCreditTransactions
                .AsNoTracking()
                .Where(t => t.UserId == userId
                            && t.TransactionType == HostCreditTransactionType.ConnectionReservation
                            && t.SessionId != null
                            && t.SessionId != sessionId)
                .Join(
                    _db.Sessions.AsNoTracking(),
                    t => t.SessionId,
                    s => (Guid?)s.Id,
                    (t, s) => new { s.AccessLevel, s.State })
                .ToListAsync(ct);
            var reservedCapacity = otherReservations
                .Where(r => !SessionStateTransitions.IsTerminal(r.State) && r.State != SessionState.Disconnected)
                .Sum(r => ConnectionAccessPolicy.Cost(r.AccessLevel));
            if (price <= 0 || user.HostCreditBalance < price + reservedCapacity)
                return (false, user.HostCreditBalance);

            // No balance deduction yet: a failed connection must never create a completed debit.
            var tx = new HostCreditTransactionEntity
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                Delta = 0,
                BalanceAfter = user.HostCreditBalance,
                TransactionType = HostCreditTransactionType.ConnectionReservation,
                IdempotencyKey = reservationKey,
                Reason = $"Reserved {price} Leon for pending {ConnectionAccessPolicy.DisplayName(accessLevel)} session {sessionId}.",
                ActorUserId = user.Id,
                ActorEmail = user.Email,
                SessionId = sessionId,
                HostDeviceId = hostDeviceId,
                Reference = CreditReferencePolicy.Create(sessionId),
                CreatedAt = DateTimeOffset.UtcNow
            };
            _db.HostCreditTransactions.Add(tx);
            await _db.SaveChangesAsync(ct);
            return (true, user.HostCreditBalance);
        }
    }

    /// <summary>
    /// Releases a session reservation when the connection fails, is cancelled, or times out.
    /// Idempotent and never releases a reservation that has already become a charge.
    /// </summary>
    public async Task<bool> ReleaseLeonReservationAsync(Guid sessionId, string reason, CancellationToken ct = default)
    {
        var reservationKey = $"session-reserve:{sessionId}";
        var releaseKey = $"session-release:{sessionId}";
        var reservationUserId = await _db.HostCreditTransactions
            .AsNoTracking()
            .Where(t => t.IdempotencyKey == reservationKey)
            .Select(t => (Guid?)t.UserId)
            .FirstOrDefaultAsync(ct);
        if (!reservationUserId.HasValue)
        {
            // The reservation row may not be visible yet when a failed connect races
            // the reservation write; fall back to the session owner inside the lock.
            reservationUserId = await _db.Sessions
                .AsNoTracking()
                .Where(s => s.Id == sessionId)
                .Select(s => (Guid?)s.ControllerUserId)
                .FirstOrDefaultAsync(ct);
        }
        if (!reservationUserId.HasValue)
            return false;

        var refunded = false;
        using (var walletLock = await AcquireWalletLockAsync(reservationUserId.Value, ct))
        {
            if (await _db.HostCreditTransactions.AnyAsync(t => t.IdempotencyKey == releaseKey, ct))
                return false;

            var reservation = await _db.HostCreditTransactions
                .FirstOrDefaultAsync(t => t.IdempotencyKey == reservationKey, ct);
            if (reservation is null || reservation.TransactionType != HostCreditTransactionType.ConnectionReservation)
                return false;

            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == reservation.UserId, ct);
            if (user is null)
                return false;

            var tx = new HostCreditTransactionEntity
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                Delta = 0,
                BalanceAfter = user.HostCreditBalance,
                TransactionType = HostCreditTransactionType.ConnectionReservationReleased,
                IdempotencyKey = releaseKey,
                Reason = string.IsNullOrWhiteSpace(reason) ? $"Released reservation for session {sessionId}." : reason,
                ActorUserId = user.Id,
                ActorEmail = user.Email,
                SessionId = sessionId,
                HostDeviceId = reservation.HostDeviceId,
                Reference = reservation.Reference,
                CreatedAt = DateTimeOffset.UtcNow
            };
            _db.HostCreditTransactions.Add(tx);
            await _db.SaveChangesAsync(ct);
            refunded = true;
        }
        return refunded;
    }

    /// <summary>
    /// Charges every successful connection and reconnection. The first connection consumes the
    /// pending reservation; later reconnections within the same session add a fresh debit with a
    /// new reference. Re-checks the latest balance and lowers the access tier when necessary.
    /// </summary>
    public async Task<SessionChargeOutcome> ChargeConnectedSessionAsync(SessionEntity session, CancellationToken ct = default)
    {
        using (var walletLock = await AcquireWalletLockAsync(session.ControllerUserId, ct))
        {
            var controller = await _db.Users.FirstOrDefaultAsync(u => u.Id == session.ControllerUserId, ct);
            if (controller is null)
                return SessionChargeOutcome.ExemptOrAlreadyCharged;
            if (session.IsLocalTest || AppRoles.IsAdministrator(controller.Role))
                return SessionChargeOutcome.ExemptOrAlreadyCharged;

            // Re-check the latest balance at connect time. Other live reservations still hold
            // capacity, so the tier is capped to what this session can actually cover.
            var otherReservations = await _db.HostCreditTransactions
                .AsNoTracking()
                .Where(t => t.UserId == controller.Id
                            && t.TransactionType == HostCreditTransactionType.ConnectionReservation
                            && t.SessionId != null
                            && t.SessionId != session.Id)
                .Join(
                    _db.Sessions.AsNoTracking(),
                    t => t.SessionId,
                    s => (Guid?)s.Id,
                    (t, s) => new { s.AccessLevel, s.State })
                .ToListAsync(ct);
            var spendable = Math.Max(
                0,
                controller.HostCreditBalance - otherReservations
                    .Where(r => !SessionStateTransitions.IsTerminal(r.State) && r.State != SessionState.Disconnected)
                    .Sum(r => ConnectionAccessPolicy.Cost(r.AccessLevel)));
            var affordable = ConnectionAccessPolicy.AffordableLevel(spendable);
            if (affordable < session.AccessLevel)
                session.AccessLevel = affordable;
            else if (spendable < ConnectionAccessPolicy.ViewOnlyCost)
                session.AccessLevel = ConnectionAccessLevel.None;

            var price = Math.Max(0, ConnectionAccessPolicy.Cost(session.AccessLevel));
            var connectionNumber = await _db.HostCreditTransactions
                .CountAsync(t => t.SessionId == session.Id
                                 && t.TransactionType == HostCreditTransactionType.ConnectionConsumption, ct);
            if (connectionNumber == 0)
            {
                // Preserve the original reference allocated for the session reservation.
                var reservation = await _db.HostCreditTransactions
                    .FirstOrDefaultAsync(t => t.IdempotencyKey == $"session-reserve:{session.Id}", ct);
                var reference = session.LeonReference
                    ?? reservation?.Reference
                    ?? CreditReferencePolicy.Create(session.Id);
                if (price <= 0 || spendable < price)
                    return SessionChargeOutcome.InsufficientCredits;
                var charged = price;
                controller.HostCreditBalance -= charged;

                if (reservation is not null
                    && reservation.TransactionType == HostCreditTransactionType.ConnectionReservation)
                {
                    reservation.TransactionType = HostCreditTransactionType.ConnectionConsumption;
                    reservation.Delta = -charged;
                    reservation.BalanceAfter = controller.HostCreditBalance;
                    reservation.Reference = reference;
                    reservation.Reason = BuildConsumptionReason(session, charged);
                }
                else
                {
                    _db.HostCreditTransactions.Add(BuildConsumptionTransaction(
                        session,
                        controller,
                        charged,
                        reference,
                        $"session-connect:{session.Id}"));
                }

                session.LeonCharged = charged;
                session.LeonReference = reference;
                _db.AuditEvents.Add(BuildConsumptionAudit(session, controller, charged));
                await _db.SaveChangesAsync(ct);
                return SessionChargeOutcome.Charged;
            }

            // Reconnection: every successful re-establishment is charged immediately with its
            // own debit reference. The ordinal keeps the operation idempotent.
            if (price <= 0 || spendable < price)
                return SessionChargeOutcome.InsufficientCredits;
            var nextNumber = connectionNumber + 1;
            var reconnectKey = $"session-connect:{session.Id}:{nextNumber}";
            if (await _db.HostCreditTransactions.AnyAsync(t => t.IdempotencyKey == reconnectKey, ct))
                return SessionChargeOutcome.ExemptOrAlreadyCharged;

            var reconnectCharge = price;
            controller.HostCreditBalance -= reconnectCharge;
            var reconnectReference = CreditReferencePolicy.Create($"{session.Id}:{nextNumber}");
            _db.HostCreditTransactions.Add(BuildConsumptionTransaction(
                session,
                controller,
                reconnectCharge,
                reconnectReference,
                reconnectKey));
            session.LeonCharged = reconnectCharge;
            session.LeonReference = reconnectReference;
            _db.AuditEvents.Add(BuildConsumptionAudit(session, controller, reconnectCharge));
            await _db.SaveChangesAsync(ct);
            return SessionChargeOutcome.Charged;
        }
    }

    private static string BuildConsumptionReason(SessionEntity session, int charged) =>
        $"Consumed {charged} Leon ({ConnectionAccessPolicy.DisplayName(session.AccessLevel)}) on successful connection to {session.HostDevice?.DisplayName ?? session.HostDeviceId.ToString()}.";

    private static HostCreditTransactionEntity BuildConsumptionTransaction(
        SessionEntity session,
        UserEntity controller,
        int charged,
        string reference,
        string idempotencyKey) =>
        new()
        {
            Id = Guid.NewGuid(),
            UserId = controller.Id,
            Delta = -charged,
            BalanceAfter = controller.HostCreditBalance,
            TransactionType = HostCreditTransactionType.ConnectionConsumption,
            IdempotencyKey = idempotencyKey,
            Reason = BuildConsumptionReason(session, charged),
            ActorUserId = controller.Id,
            ActorEmail = controller.Email,
            SessionId = session.Id,
            HostDeviceId = session.HostDeviceId,
            Reference = reference,
            CreatedAt = DateTimeOffset.UtcNow
        };

    private static AuditEventEntity BuildConsumptionAudit(
        SessionEntity session,
        UserEntity controller,
        int charged) =>
        new()
        {
            Id = Guid.NewGuid(),
            EventType = "LeonConsumed",
            ActorUserId = controller.Id,
            ActorEmail = controller.Email,
            TargetDeviceId = session.HostDeviceId,
            SessionId = session.Id,
            Summary = $"Consumed {charged} Leon for User {controller.Email} on session {session.Id} (Remaining={controller.HostCreditBalance}).",
            OccurredAt = DateTimeOffset.UtcNow
        };

    /// <summary>
    /// Deducts exactly 1 Host credit once a Controller's remote session achieves a qualifying Connected state.
    /// Idempotent per SessionId: duplicate transitions or reconnects never cause duplicate deductions.
    /// Never terminates an already-established connection if balance reaches 0.
    /// </summary>
    public async Task<bool> TryConsumeCreditForConnectedSessionAsync(SessionEntity session, CancellationToken ct = default)
    {
        var idempotencyKey = $"session-connect:{session.Id}";

        AuditEventEntity? audit = null;
        using (var walletLock = await AcquireWalletLockAsync(session.ControllerUserId, ct))
        {
            if (await _db.HostCreditTransactions.AnyAsync(
                    t => t.IdempotencyKey == idempotencyKey
                         || (t.SessionId == session.Id
                             && (t.TransactionType == HostCreditTransactionType.ConnectionConsumption
                                 || t.TransactionType == HostCreditTransactionType.ConnectionReservation)),
                    ct))
            {
                return false;
            }

            var controller = await _db.Users.FirstOrDefaultAsync(u => u.Id == session.ControllerUserId, ct);
            if (controller is null || !AppRoles.IsController(controller.Role))
                return false;

            var now = DateTimeOffset.UtcNow;
            var price = Math.Max(0, session.LeonCharged > 0
                ? session.LeonCharged
                : ConnectionAccessPolicy.Cost(session.AccessLevel));
            var charged = Math.Min(price, Math.Max(0, controller.HostCreditBalance));
            controller.HostCreditBalance -= charged;
            var reference = string.IsNullOrWhiteSpace(session.LeonReference)
                ? CreditReferencePolicy.Create(session.Id)
                : session.LeonReference;
            session.LeonCharged = charged;
            session.LeonReference = reference;

            var tx = new HostCreditTransactionEntity
            {
                Id = Guid.NewGuid(),
                UserId = controller.Id,
                Delta = -charged,
                BalanceAfter = controller.HostCreditBalance,
                TransactionType = HostCreditTransactionType.ConnectionConsumption,
                IdempotencyKey = idempotencyKey,
                Reason = $"Consumed {charged} Leon ({ConnectionAccessPolicy.DisplayName(session.AccessLevel)}) on successful connection to {session.HostDevice?.DisplayName ?? session.HostDeviceId.ToString()}.",
                ActorUserId = controller.Id,
                ActorEmail = controller.Email,
                SessionId = session.Id,
                HostDeviceId = session.HostDeviceId,
                Reference = reference,
                CreatedAt = now
            };
            audit = new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "HostCreditConsumed",
                ActorUserId = controller.Id,
                ActorEmail = controller.Email,
                TargetDeviceId = session.HostDeviceId,
                SessionId = session.Id,
                Summary = $"Consumed {charged} Leon for User {controller.Email} on session {session.Id} (Remaining={controller.HostCreditBalance}).",
                OccurredAt = now
            };

            _db.HostCreditTransactions.Add(tx);
            _db.AuditEvents.Add(audit);
            await _db.SaveChangesAsync(ct);
        }

        if (audit is not null)
        {
            try { await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), ct); } catch { }
        }
        return true;
    }

}
