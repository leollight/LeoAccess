using LeoAccess.Contracts.Devices;
using LeoAccess.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LeoAccess.Backend.Services;

/// <summary>
/// Retires earlier invitation tokens that belong to the same owner and Host identity.
/// A token is never revoked until the newer invitation actually starts installing, and a
/// connected token is only superseded after the newer invitation successfully enrols the
/// same device. Matching uses an explicit superseded token or the machine hardware ID,
/// never a raw Host name across different PCs or accounts.
/// </summary>
public static class InvitationSupersessionService
{
    private static readonly InvitationLifecycleState[] IncompleteStates =
    [
        InvitationLifecycleState.Created,
        InvitationLifecycleState.Delivered,
        InvitationLifecycleState.Opened,
        InvitationLifecycleState.Downloaded,
        InvitationLifecycleState.AwaitingHostConsent,
        InvitationLifecycleState.InstallationStarted,
        InvitationLifecycleState.EnrolmentPending,
        InvitationLifecycleState.Failed
    ];

    /// <summary>
    /// Called when a newer invitation starts installing. Only older, not-yet-used tokens
    /// issued by the same owner for the same Host are retired. Connected tokens are left
    /// untouched until enrolment completes.
    /// </summary>
    public static async Task SupersedeIncompleteAsync(
        ApplicationDbContext db,
        EnrolmentTokenEntity newInvitation,
        Guid? deviceId,
        string? machineHardwareId,
        string? explicitSupersededTokenHash,
        string? hostName,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var ownerId = newInvitation.OwnerUserId
            ?? (newInvitation.IssuedByUserId != Guid.Empty ? newInvitation.IssuedByUserId : null);
        if (ownerId is null)
            return;

        var normalizedHardwareId = string.IsNullOrWhiteSpace(machineHardwareId)
            ? null
            : machineHardwareId.Trim();
        var normalizedHash = string.IsNullOrWhiteSpace(explicitSupersededTokenHash)
            ? null
            : explicitSupersededTokenHash.Trim().ToLowerInvariant();

        var candidateIds = new HashSet<Guid>();

        foreach (var id in await OwnedIncompleteTokens(db, newInvitation, ownerId.Value)
                     .Where(t => t.TokenHash == normalizedHash)
                     .Select(t => t.Id)
                     .ToListAsync(cancellationToken))
        {
            candidateIds.Add(id);
        }

        if (deviceId is Guid hostDeviceId)
        {
            foreach (var id in await OwnedIncompleteTokens(db, newInvitation, ownerId.Value)
                         .Where(t => t.UsedByDeviceId == hostDeviceId
                             || t.TargetDeviceId == hostDeviceId)
                         .Select(t => t.Id)
                         .ToListAsync(cancellationToken))
            {
                candidateIds.Add(id);
            }
        }

        if (normalizedHardwareId is not null)
        {
            foreach (var id in await (
                         from cycle in db.InvitationHostCycles.AsNoTracking()
                         join device in db.Devices.AsNoTracking() on cycle.DeviceId equals device.Id
                         where cycle.InvitationId != newInvitation.Id
                             && device.MachineHardwareId == normalizedHardwareId
                         select cycle.InvitationId)
                     .Distinct()
                     .ToListAsync(cancellationToken))
            {
                candidateIds.Add(id);
            }
        }

        if (candidateIds.Count == 0)
            return;

        var candidates = await OwnedIncompleteTokens(db, newInvitation, ownerId.Value)
            .Where(t => candidateIds.Contains(t.Id)
                && IncompleteStates.Contains(t.LifecycleState))
            .ToListAsync(cancellationToken);

        foreach (var token in candidates)
        {
            token.LifecycleState = InvitationLifecycleState.Failed;
            token.RevokedAt ??= now;
            token.RevokedByEmail ??= "system: superseded";
            token.LastLifecycleError =
                "Superseded by a newer invitation; installation cancelled.";
            token.LifecycleUpdatedAt = now;
        }

        var retiredInvitationIds = candidates.Select(t => t.Id).ToHashSet();
        if (retiredInvitationIds.Count > 0)
        {
            var normalizedHost = NormalizeHostKey(hostName);
            var cycles = await db.InvitationHostCycles
                .Where(c => retiredInvitationIds.Contains(c.InvitationId))
                .Where(c => deviceId != null
                    ? c.DeviceId == deviceId
                    : normalizedHost != null && c.HostKey == normalizedHost)
                .ToListAsync(cancellationToken);
            foreach (var cycle in cycles)
            {
                cycle.State = InvitationLifecycleState.Failed;
                cycle.UpdatedAt = now;
            }
        }
    }

    /// <summary>
    /// Called only after a device has completed enrolment through the newer invitation.
    /// Earlier connected tokens for that exact device are revoked, while the device itself
    /// stays enrolled and approved.
    /// </summary>
    public static async Task SupersedeConnectedAfterEnrolAsync(
        ApplicationDbContext db,
        EnrolmentTokenEntity newInvitation,
        DeviceEntity device,
        Guid? previousEnrolledTokenId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var candidateIds = new HashSet<Guid>();
        if (previousEnrolledTokenId is Guid previousId && previousId != newInvitation.Id)
            candidateIds.Add(previousId);

        foreach (var id in await db.EnrolmentTokens.AsNoTracking()
                     .Where(t => t.Id != newInvitation.Id
                         && (t.UsedByDeviceId == device.Id || t.TargetDeviceId == device.Id)
                         && t.RevokedAt == null)
                     .Select(t => t.Id)
                     .ToListAsync(cancellationToken))
        {
            candidateIds.Add(id);
        }

        foreach (var id in await db.InvitationHostCycles.AsNoTracking()
                     .Where(c => c.InvitationId != newInvitation.Id
                         && c.DeviceId == device.Id)
                     .Select(c => c.InvitationId)
                     .Distinct()
                     .ToListAsync(cancellationToken))
        {
            candidateIds.Add(id);
        }

        if (candidateIds.Count == 0)
            return;

        var connectedStates = new[]
        {
            InvitationLifecycleState.Active,
            InvitationLifecycleState.Approved,
            InvitationLifecycleState.Consumed
        };
        var candidates = await db.EnrolmentTokens
            .Where(t => candidateIds.Contains(t.Id)
                && t.Id != newInvitation.Id
                && t.RevokedAt == null
                && connectedStates.Contains(t.LifecycleState))
            .ToListAsync(cancellationToken);

        foreach (var token in candidates)
        {
            token.LifecycleState = InvitationLifecycleState.Revoked;
            token.RevokedAt ??= now;
            token.RevokedByEmail ??= "system: superseded";
            token.LastLifecycleError =
                "Superseded by a newer invitation after this Host re-enrolled; the device remains connected.";
            token.LifecycleUpdatedAt = now;
        }

        var retiredInvitationIds = candidates.Select(t => t.Id).ToHashSet();
        if (retiredInvitationIds.Count == 0)
            return;

        var cycles = await db.InvitationHostCycles
            .Where(c => retiredInvitationIds.Contains(c.InvitationId)
                && c.DeviceId == device.Id)
            .ToListAsync(cancellationToken);
        foreach (var cycle in cycles)
        {
            cycle.State = InvitationLifecycleState.Revoked;
            cycle.UpdatedAt = now;
        }
    }

    private static IQueryable<EnrolmentTokenEntity> OwnedIncompleteTokens(
        ApplicationDbContext db,
        EnrolmentTokenEntity newInvitation,
        Guid ownerId)
    {
        return db.EnrolmentTokens.Where(t =>
            t.Id != newInvitation.Id
            && t.RevokedAt == null
            && t.UsedAt == null
            && (t.OwnerUserId == ownerId || t.IssuedByUserId == ownerId));
    }

    internal static string NormalizeHostKey(string? hostName) =>
        InvitationHostCycleService.NormalizeHostKey(hostName);
}
