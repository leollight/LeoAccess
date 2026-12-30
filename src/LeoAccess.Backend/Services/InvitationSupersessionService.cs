using LeoAccess.Contracts.Devices;
using LeoAccess.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LeoAccess.Backend.Services;

/// <summary>
/// A Host may have two invitation documents opened while the first is still installing.
/// When the newer invitation starts or enrols, retire the older pending token so its
/// delayed installer cannot complete later and overwrite the active Host identity.
/// A connected old invitation is marked revoked on the token only; the device stays
/// owned by the newer invitation (EnrolledViaTokenId).
/// </summary>
public static class InvitationSupersessionService
{
    public static async Task SupersedeEarlierAsync(
        ApplicationDbContext db,
        Guid newInvitationId,
        Guid? deviceId,
        string? hostName,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var normalizedHost = string.IsNullOrWhiteSpace(hostName)
            ? null
            : InvitationHostCycleService.NormalizeHostKey(hostName);

        var candidateIds = new HashSet<Guid>();
        if (deviceId is Guid hostDeviceId)
        {
            foreach (var id in await db.EnrolmentTokens.AsNoTracking()
                         .Where(t => t.Id != newInvitationId
                             && t.UsedByDeviceId == hostDeviceId
                             && t.RevokedAt == null)
                         .Select(t => t.Id)
                         .ToListAsync(cancellationToken))
            {
                candidateIds.Add(id);
            }
        }

        if (normalizedHost is not null)
        {
            foreach (var id in await db.InvitationHostCycles.AsNoTracking()
                         .Where(c => c.InvitationId != newInvitationId
                             && c.HostKey == normalizedHost)
                         .Select(c => c.InvitationId)
                         .Distinct()
                         .ToListAsync(cancellationToken))
            {
                candidateIds.Add(id);
            }
        }

        if (candidateIds.Count == 0)
            return;

        var candidates = await db.EnrolmentTokens
            .Where(t => candidateIds.Contains(t.Id)
                && t.Id != newInvitationId
                && t.RevokedAt == null)
            .ToListAsync(cancellationToken);

        foreach (var token in candidates)
        {
            var isConnected = token.LifecycleState is InvitationLifecycleState.Active
                or InvitationLifecycleState.Approved
                or InvitationLifecycleState.Consumed;
            if (!isConnected
                && token.LifecycleState is not (
                    InvitationLifecycleState.Created or
                    InvitationLifecycleState.Delivered or
                    InvitationLifecycleState.Opened or
                    InvitationLifecycleState.Downloaded or
                    InvitationLifecycleState.AwaitingHostConsent or
                    InvitationLifecycleState.InstallationStarted or
                    InvitationLifecycleState.EnrolmentPending or
                    InvitationLifecycleState.Failed))
            {
                continue;
            }

            token.LifecycleState = isConnected
                ? InvitationLifecycleState.Revoked
                : InvitationLifecycleState.Failed;
            token.RevokedAt ??= isConnected ? now : null;
            token.RevokedByEmail ??= isConnected ? "system: superseded" : null;
            token.LastLifecycleError = isConnected
                ? "Superseded by a newer invitation; the Host was updated to the newer invitation."
                : "Superseded by a newer invitation; installation cancelled.";
            token.LifecycleUpdatedAt = now;
        }

        var cycles = await db.InvitationHostCycles
            .Where(c => candidateIds.Contains(c.InvitationId))
            .ToListAsync(cancellationToken);
        foreach (var cycle in cycles)
        {
            cycle.State = InvitationLifecycleState.Failed;
            cycle.UpdatedAt = now;
        }
    }
}
