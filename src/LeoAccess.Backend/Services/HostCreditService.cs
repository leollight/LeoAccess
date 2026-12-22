using System.Security.Cryptography;
using System.Text;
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

public sealed class HostCreditService
{
    private static readonly SemaphoreSlim WalletLock = new(1, 1);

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

    public static CreditCodeSummaryDto ToCodeSummaryDto(CreditRedemptionCodeEntity c, DateTimeOffset now) =>
        new(
            c.Id,
            c.CodePreview,
            c.Credits,
            c.IssuedByEmail,
            c.Note,
            c.CreatedAt,
            c.ExpiresAt,
            c.RevokedAt,
            c.RedeemedAt,
            c.RedeemedByEmail,
            IsActive: c.RevokedAt is null && c.RedeemedAt is null && c.ExpiresAt > now);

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

    public async Task<IReadOnlyList<CreditCodeSummaryDto>> ListCodesAsync(CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var rows = await _db.CreditRedemptionCodes
            .AsNoTracking()
            .OrderByDescending(c => c.CreatedAt)
            .Take(200)
            .ToListAsync(ct);
        return rows.Select(c => ToCodeSummaryDto(c, now)).ToList();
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

        await WalletLock.WaitAsync(ct);
        try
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
        finally
        {
            WalletLock.Release();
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
        await WalletLock.WaitAsync(ct);
        try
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
        finally
        {
            WalletLock.Release();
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
        await WalletLock.WaitAsync(ct);
        try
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
        finally
        {
            WalletLock.Release();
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
        var refunded = false;
        await WalletLock.WaitAsync(ct);
        try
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
        finally
        {
            WalletLock.Release();
        }
        return refunded;
    }

    /// <summary>
    /// Charges every successful connection and reconnection. The first connection consumes the
    /// pending reservation; later reconnections within the same session add a fresh debit with a
    /// new reference. Re-checks the latest balance and lowers the access tier when necessary.
    /// </summary>
    public async Task<bool> ChargeConnectedSessionAsync(SessionEntity session, CancellationToken ct = default)
    {
        await WalletLock.WaitAsync(ct);
        try
        {
            var controller = await _db.Users.FirstOrDefaultAsync(u => u.Id == session.ControllerUserId, ct);
            if (controller is null)
                return false;
            if (session.IsLocalTest || AppRoles.IsAdministrator(controller.Role))
                return true;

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
            if (affordable != ConnectionAccessLevel.None && affordable < session.AccessLevel)
                session.AccessLevel = affordable;
            else if (spendable < ConnectionAccessPolicy.ViewOnlyCost)
                session.AccessLevel = ConnectionAccessLevel.ViewOnly;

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
                var charged = Math.Min(price, spendable);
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
                return true;
            }

            // Reconnection: every successful re-establishment is charged immediately with its
            // own debit reference. The ordinal keeps the operation idempotent.
            if (price <= 0)
                return true;
            var nextNumber = connectionNumber + 1;
            var reconnectKey = $"session-connect:{session.Id}:{nextNumber}";
            if (await _db.HostCreditTransactions.AnyAsync(t => t.IdempotencyKey == reconnectKey, ct))
                return false;

            var reconnectCharge = Math.Min(price, spendable);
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
            return true;
        }
        finally
        {
            WalletLock.Release();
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
    /// Converts an existing reservation into the final connection charge exactly once.
    /// Falls back to a direct atomic charge for sessions created before reservations existed.
    /// </summary>
    public async Task<bool> ConsumeLeonForConnectedSessionAsync(SessionEntity session, CancellationToken ct = default)
    {
        var reservationKey = $"session-reserve:{session.Id}";
        var lockHeld = true;
        await WalletLock.WaitAsync(ct);
        try
        {
            var controller = await _db.Users.FirstOrDefaultAsync(u => u.Id == session.ControllerUserId, ct);
            if (controller is null)
                return false;
            if (AppRoles.IsAdministrator(controller.Role))
                return true;

            var reservation = await _db.HostCreditTransactions
                .FirstOrDefaultAsync(t => t.IdempotencyKey == reservationKey, ct);
            if (reservation is not null)
            {
                if (reservation.TransactionType == HostCreditTransactionType.ConnectionConsumption)
                    return false;
                if (reservation.TransactionType != HostCreditTransactionType.ConnectionReservation)
                    return false;

                var price = Math.Max(0, session.LeonCharged > 0
                    ? session.LeonCharged
                    : ConnectionAccessPolicy.Cost(session.AccessLevel));
                var charged = Math.Min(price, Math.Max(0, controller.HostCreditBalance));
                controller.HostCreditBalance -= charged;
                var reference = string.IsNullOrWhiteSpace(reservation.Reference)
                    ? CreditReferencePolicy.Create(reservation.Id)
                    : reservation.Reference;
                reservation.TransactionType = HostCreditTransactionType.ConnectionConsumption;
                reservation.Delta = -charged;
                reservation.BalanceAfter = controller.HostCreditBalance;
                reservation.Reference = reference;
                reservation.Reason = $"Consumed {charged} Leon ({ConnectionAccessPolicy.DisplayName(session.AccessLevel)}) on successful connection to {session.HostDevice?.DisplayName ?? session.HostDeviceId.ToString()}.";
                session.LeonCharged = charged;
                session.LeonReference = reference;
                _db.AuditEvents.Add(new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    EventType = "LeonConsumed",
                    ActorUserId = controller.Id,
                    ActorEmail = controller.Email,
                    TargetDeviceId = session.HostDeviceId,
                    SessionId = session.Id,
                    Summary = $"Consumed {charged} Leon for User {controller.Email} on session {session.Id} (Remaining={controller.HostCreditBalance}).",
                    OccurredAt = DateTimeOffset.UtcNow
                });
                await _db.SaveChangesAsync(ct);
                return true;
            }

            // Sessions created before the reservation ledger existed fall back to the original
            // idempotent charge path. Release the lock first because that path takes it itself.
            WalletLock.Release();
            lockHeld = false;
            return await TryConsumeCreditForConnectedSessionAsync(session, ct);
        }
        finally
        {
            if (lockHeld)
                WalletLock.Release();
        }
    }

    /// <summary>
    /// Deducts exactly 1 Host credit once a Controller's remote session achieves a qualifying Connected state.
    /// Idempotent per SessionId: duplicate transitions or reconnects never cause duplicate deductions.
    /// Never terminates an already-established connection if balance reaches 0.
    /// </summary>
    public async Task<bool> TryConsumeCreditForConnectedSessionAsync(SessionEntity session, CancellationToken ct = default)
    {
        var idempotencyKey = $"session-connect:{session.Id}";

        AuditEventEntity? audit = null;
        await WalletLock.WaitAsync(ct);
        try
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
        finally
        {
            WalletLock.Release();
        }

        if (audit is not null)
        {
            try { await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), ct); } catch { }
        }
        return true;
    }

    public async Task<CreditCodeCreatedDto> CreateRedemptionCodeAsync(
        CreateCreditCodeRequestDto request,
        Guid adminUserId,
        string adminEmail,
        CancellationToken ct = default)
    {
        var credits = Math.Clamp(request.Credits, 1, 30);
        var hours = Math.Clamp(request.ExpiresInHours, 1, 24 * 365);
        var note = string.IsNullOrWhiteSpace(request.Note)
            ? null
            : (request.Note.Trim().Length <= 512 ? request.Note.Trim() : request.Note.Trim()[..512]);

        var rawBytes = RandomNumberGenerator.GetBytes(24);
        var rawCode = $"CRD_{Convert.ToBase64String(rawBytes).Replace('+', '-').Replace('/', '_').TrimEnd('=')}";
        var codeHash = EntityMappers.HashToken(rawCode);
        var preview = AuditSecretRedactor.MaskTokenPreview(rawCode);
        var now = DateTimeOffset.UtcNow;

        var entity = new CreditRedemptionCodeEntity
        {
            Id = Guid.NewGuid(),
            CodeHash = codeHash,
            CodePreview = preview,
            Credits = credits,
            IssuedByUserId = adminUserId,
            IssuedByEmail = adminEmail,
            Note = note,
            CreatedAt = now,
            ExpiresAt = now.AddHours(hours)
        };

        var audit = new AuditEventEntity
        {
            Id = Guid.NewGuid(),
            EventType = "CreditCodeCreated",
            ActorUserId = adminUserId == Guid.Empty ? null : adminUserId,
            ActorEmail = adminEmail,
            Summary = $"Generated single-use credit redemption code {preview} worth {credits} Leon (Expires {entity.ExpiresAt:u}).",
            OccurredAt = now
        };

        _db.CreditRedemptionCodes.Add(entity);
        _db.AuditEvents.Add(audit);
        await _db.SaveChangesAsync(ct);
        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), ct);

        return new CreditCodeCreatedDto(ToCodeSummaryDto(entity, now), rawCode);
    }

    public async Task<(int StatusCode, string? Error, CreditCodeSummaryDto? Summary)> RevokeRedemptionCodeAsync(
        Guid codeId,
        string adminEmail,
        CancellationToken ct = default)
    {
        var entity = await _db.CreditRedemptionCodes.FirstOrDefaultAsync(c => c.Id == codeId, ct);
        if (entity is null)
            return (StatusCodes.Status404NotFound, "Credit redemption code was not found.", null);

        if (entity.RedeemedAt is not null)
            return (StatusCodes.Status409Conflict, "This credit code has already been redeemed and cannot be revoked.", null);

        var now = DateTimeOffset.UtcNow;
        if (entity.RevokedAt is null)
        {
            entity.RevokedAt = now;
            entity.RevokedByEmail = adminEmail;
            var audit = new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "CreditCodeRevoked",
                ActorEmail = adminEmail,
                Summary = $"Revoked unused credit redemption code {entity.CodePreview}.",
                OccurredAt = now
            };
            _db.AuditEvents.Add(audit);
            await _db.SaveChangesAsync(ct);
            await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), ct);
        }

        return (StatusCodes.Status200OK, null, ToCodeSummaryDto(entity, now));
    }

    public async Task<(int StatusCode, string? Error, RedeemCreditCodeResponseDto? Result)> RedeemCodeAsync(
        Guid userId,
        string rawCode,
        CancellationToken ct = default)
    {
        var trimmed = rawCode.Trim();
        var suppliedHash = EntityMappers.HashToken(trimmed);
        var now = DateTimeOffset.UtcNow;

        HostCreditTransactionEntity tx;
        AuditEventEntity audit;
        UserEntity redeemedUser;
        int creditsAdded;
        int newBalance;

        await WalletLock.WaitAsync(ct);
        try
        {
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
            if (user is null || user.IsDisabled)
                return (StatusCodes.Status401Unauthorized, "User account is unavailable.", null);

            if (!AppRoles.IsController(user.Role))
                return (StatusCodes.Status403Forbidden, "Only User accounts redeem Leon codes.", null);

            redeemedUser = user;

            var codeEntity = await _db.CreditRedemptionCodes
                .FirstOrDefaultAsync(c => c.CodeHash == suppliedHash, ct);

            if (codeEntity is null
                || !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(suppliedHash),
                    Encoding.UTF8.GetBytes(codeEntity.CodeHash)))
            {
                _db.AuditEvents.Add(new AuditEventEntity
                {
                    Id = Guid.NewGuid(),
                    EventType = "CreditCodeRedemptionFailed",
                    ActorUserId = user.Id,
                    ActorEmail = user.Email,
                    Summary = $"Rejected invalid credit redemption code attempt by {user.Email}.",
                    OccurredAt = now
                });
                await _db.SaveChangesAsync(ct);
                return (StatusCodes.Status403Forbidden, "Credit code is invalid.", null);
            }

            if (codeEntity.RevokedAt is not null)
                return (StatusCodes.Status403Forbidden, "This credit code has been revoked by an Administrator.", null);

            if (codeEntity.ExpiresAt <= now)
                return (StatusCodes.Status410Gone, "This credit code has expired.", null);

            if (codeEntity.RedeemedAt is not null)
                return (StatusCodes.Status409Conflict, "This credit code has already been redeemed.", null);

            if (_db.Database.IsRelational())
            {
                var updated = await _db.CreditRedemptionCodes
                    .Where(c => c.Id == codeEntity.Id && c.RedeemedAt == null && c.RevokedAt == null && c.ExpiresAt > now)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(c => c.RedeemedAt, now)
                        .SetProperty(c => c.RedeemedByUserId, user.Id)
                        .SetProperty(c => c.RedeemedByEmail, user.Email),
                        ct);
                if (updated != 1)
                    return (StatusCodes.Status409Conflict, "This credit code has already been redeemed.", null);
            }
            else
            {
                codeEntity.RedeemedAt = now;
                codeEntity.RedeemedByUserId = user.Id;
                codeEntity.RedeemedByEmail = user.Email;
            }

            creditsAdded = codeEntity.Credits;
            user.HostCreditBalance += creditsAdded;
            newBalance = user.HostCreditBalance;

            tx = new HostCreditTransactionEntity
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                Delta = creditsAdded,
                BalanceAfter = newBalance,
                TransactionType = HostCreditTransactionType.CodeRedemption,
                IdempotencyKey = $"code-redeem:{codeEntity.Id}",
                Reason = $"Redeemed code {codeEntity.CodePreview} (+{creditsAdded} Leon).",
                ActorUserId = user.Id,
                ActorEmail = user.Email,
                CreditCodeId = codeEntity.Id,
                CreatedAt = now
            };
            audit = new AuditEventEntity
            {
                Id = Guid.NewGuid(),
                EventType = "CreditCodeRedeemed",
                ActorUserId = user.Id,
                ActorEmail = user.Email,
                Summary = $"User {user.Email} redeemed code {codeEntity.CodePreview} (+{creditsAdded} Leon, NewBalance={newBalance}).",
                OccurredAt = now
            };

            _db.HostCreditTransactions.Add(tx);
            _db.AuditEvents.Add(audit);
            await _db.SaveChangesAsync(ct);
        }
        finally
        {
            WalletLock.Release();
        }

        await _notifier.NotifyAuditCreatedAsync(EntityMappers.ToDto(audit), ct);
        await SendAccountFundedNotificationAsync(
            redeemedUser,
            creditsAdded,
            newBalance,
            newBalance - creditsAdded,
            tx.Id,
            tx.Reason,
            ct);
        return (StatusCodes.Status200OK, null, new RedeemCreditCodeResponseDto(creditsAdded, newBalance, ToDto(tx)));
    }
}
