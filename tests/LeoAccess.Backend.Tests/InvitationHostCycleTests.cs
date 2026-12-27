using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Devices;
using LeoAccess.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class InvitationHostCycleTests
{
    [Fact]
    public void ToHostCycle_TracksEachHostFromInstallationStarted()
    {
        var now = DateTimeOffset.UtcNow;
        var installed = now.AddDays(-1);
        var token = new EnrolmentTokenEntity
        {
            Id = Guid.NewGuid(),
            InstallationStartedAt = installed,
            DownloadedAt = installed.AddMinutes(1),
            ConsentPromptedAt = installed.AddMinutes(2),
            IsReusable = true
        };
        var registered = now.AddHours(-1);

        var active = EntityMappers.ToHostCycle(token, new DeviceEntity
        {
            Id = Guid.NewGuid(),
            DisplayName = "HOST-A",
            RegisteredAt = registered,
            IsApproved = true,
            Status = DeviceStatus.Online,
            LastConnectedAt = now.AddMinutes(-5)
        }, now);

        Assert.Equal("HOST-A", active.HostName);
        Assert.Equal(InvitationLifecycleState.Active, active.State);
        Assert.Equal(installed, active.InstallationStartedAt);
        Assert.Equal(installed.AddMinutes(1), active.DownloadedAt);
        Assert.Equal(installed.AddMinutes(2), active.ConsentPromptedAt);
        Assert.Equal(registered, active.EnrolledAt);
        Assert.Equal(registered, active.ApprovedAt);
        Assert.Equal(now.AddMinutes(-5), active.LastActiveAt);

        var pending = EntityMappers.ToHostCycle(token, new DeviceEntity
        {
            Id = Guid.NewGuid(),
            DisplayName = "HOST-B",
            RegisteredAt = now.AddMinutes(-10),
            IsApproved = false,
            Status = DeviceStatus.PendingApproval
        }, now);

        Assert.Equal("HOST-B", pending.HostName);
        Assert.Equal(InvitationLifecycleState.EnrolmentPending, pending.State);
        Assert.Null(pending.ApprovedAt);
    }

    [Fact]
    public async Task UpsertAsync_CreatesOneCyclePerHostName()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase("invitation-host-cycles-" + Guid.NewGuid().ToString("N"))
            .Options;
        using var db = new ApplicationDbContext(options);
        var token = new EnrolmentTokenEntity
        {
            Id = Guid.NewGuid(),
            TokenPreview = "INV…",
            IssuedByEmail = "admin@example.test",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        };
        db.EnrolmentTokens.Add(token);
        await db.SaveChangesAsync();

        var now = DateTimeOffset.UtcNow;
        await InvitationHostCycleService.UpsertAsync(
            db, token.Id, "HOST-A", null, InvitationLifecycleState.InstallationStarted, now, CancellationToken.None);
        await InvitationHostCycleService.UpsertAsync(
            db, token.Id, "HOST-B", null, InvitationLifecycleState.AwaitingHostConsent, now.AddSeconds(1), CancellationToken.None);
        await InvitationHostCycleService.UpsertAsync(
            db, token.Id, "HOST-A", null, InvitationLifecycleState.InstallationStarted, now.AddSeconds(2), CancellationToken.None);
        await db.SaveChangesAsync();

        var cycles = await db.InvitationHostCycles
            .Where(c => c.InvitationId == token.Id)
            .OrderBy(c => c.HostName)
            .ToListAsync();

        Assert.Equal(2, cycles.Count);
        Assert.Equal("HOST-A", cycles[0].HostName);
        Assert.Equal("HOST-B", cycles[1].HostName);
        Assert.NotNull(cycles[1].ConsentPromptedAt);
    }

    [Fact]
    public void InvitationSummary_WithoutCycles_HasEmptyReadOnlyList()
    {
        var now = DateTimeOffset.UtcNow;
        var summary = EntityMappers.ToInvitationSummaryDto(
            new EnrolmentTokenEntity
            {
                Id = Guid.NewGuid(),
                TokenPreview = "INV…",
                IssuedByEmail = "admin@example.test",
                CreatedAt = now,
                ExpiresAt = now.AddHours(1)
            },
            null,
            now);

        Assert.Empty(summary.HostCycleRows);
    }
}
