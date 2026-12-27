using LeoAccess.Contracts.Devices;
using LeoAccess.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace LeoAccess.Backend.Services;

/// <summary>
/// Persists one lifecycle cycle per Host name for reusable invitations. The token's own
/// timestamps are shared by every host, so pre-enrolment telemetry and enrolment events
/// must be attributed to the Host that reported them.
/// </summary>
public static class InvitationHostCycleService
{
    public static string NormalizeHostKey(string? hostName) =>
        (hostName ?? string.Empty).Trim().ToLowerInvariant();

    public static async Task<InvitationHostCycleEntity?> UpsertAsync(
        ApplicationDbContext db,
        Guid invitationId,
        string? hostName,
        DeviceEntity? device,
        InvitationLifecycleState state,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        Guid? deviceId = null)
    {
        var name = (hostName ?? device?.DisplayName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
            return null;

        var hostKey = NormalizeHostKey(name);
        var cycle = db.InvitationHostCycles.Local
            .FirstOrDefault(c => c.InvitationId == invitationId && c.HostKey == hostKey)
            ?? await db.InvitationHostCycles
                .FirstOrDefaultAsync(c => c.InvitationId == invitationId && c.HostKey == hostKey, cancellationToken);

        if (cycle is null)
        {
            cycle = new InvitationHostCycleEntity
            {
                Id = Guid.NewGuid(),
                InvitationId = invitationId,
                HostKey = hostKey,
                HostName = name,
                InstallationStartedAt = now,
                State = InvitationLifecycleState.InstallationStarted,
                UpdatedAt = now
            };
            db.InvitationHostCycles.Add(cycle);
        }

        cycle.HostName = name;
        cycle.UpdatedAt = now;
        cycle.DeviceId ??= deviceId ?? device?.Id;
        if (deviceId is Guid id)
            cycle.DeviceId = id;

        if (state == InvitationLifecycleState.InstallationStarted)
        {
            cycle.InstallationStartedAt = cycle.InstallationStartedAt == default
                ? now
                : cycle.InstallationStartedAt;
        }
        else if (state == InvitationLifecycleState.AwaitingHostConsent)
        {
            cycle.ConsentPromptedAt ??= now;
        }
        else if (state is InvitationLifecycleState.EnrolmentPending
                 or InvitationLifecycleState.Approved
                 or InvitationLifecycleState.Active
                 or InvitationLifecycleState.Consumed)
        {
            cycle.EnrolledAt ??= now;
            if (state is InvitationLifecycleState.Approved
                or InvitationLifecycleState.Active
                or InvitationLifecycleState.Consumed)
            {
                cycle.ApprovedAt ??= now;
            }
        }

        // Do not let a delayed installation heartbeat downgrade a host that already
        // enrolled or connected. Failures and the current state still win.
        if (state == InvitationLifecycleState.Failed
            || cycle.State is not (InvitationLifecycleState.Active
                or InvitationLifecycleState.Approved
                or InvitationLifecycleState.Consumed))
        {
            cycle.State = state;
        }

        return cycle;
    }
}
