using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Devices;
using LeoAccess.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class InvitationSupersessionTests
{
    private static ApplicationDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase("invitation-supersession-" + Guid.NewGuid().ToString("N"))
            .Options);

    private static EnrolmentTokenEntity Token(
        Guid ownerId,
        string tokenHash,
        InvitationLifecycleState state,
        string? hostName = null,
        Guid? usedByDeviceId = null,
        Guid? targetDeviceId = null) =>
        new()
        {
            Id = Guid.NewGuid(),
            TokenHash = tokenHash,
            TokenPreview = "INV_TEST",
            IssuedByUserId = ownerId,
            OwnerUserId = ownerId,
            IssuedByEmail = "admin@example.test",
            OwnerEmail = "owner@example.test",
            TargetDeviceName = hostName,
            LifecycleState = state,
            UsedByDeviceId = usedByDeviceId,
            TargetDeviceId = targetDeviceId,
            UsedAt = usedByDeviceId is null ? null : DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
            LifecycleUpdatedAt = DateTimeOffset.UtcNow
        };

    private static InvitationHostCycleEntity Cycle(Guid invitationId, string hostKey, Guid? deviceId = null) =>
        new()
        {
            Id = Guid.NewGuid(),
            InvitationId = invitationId,
            HostKey = hostKey,
            HostName = hostKey,
            DeviceId = deviceId,
            State = InvitationLifecycleState.InstallationStarted,
            InstallationStartedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

    [Fact]
    public async Task IncompleteSupersession_IsOwnerScoped_AndNeverTouchesConnectedTokens()
    {
        await using var db = CreateDb();
        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var oldA = Token(ownerA, "hash-a", InvitationLifecycleState.InstallationStarted, "SHARED-PC");
        var oldB = Token(ownerB, "hash-b", InvitationLifecycleState.InstallationStarted, "SHARED-PC");
        var connectedA = Token(ownerA, "hash-connected", InvitationLifecycleState.Active, "SHARED-PC",
            usedByDeviceId: Guid.NewGuid());
        var newA = Token(ownerA, "hash-new", InvitationLifecycleState.InstallationStarted, "SHARED-PC");
        db.EnrolmentTokens.AddRange(oldA, oldB, connectedA, newA);
        db.InvitationHostCycles.AddRange(
            Cycle(oldA.Id, "shared-pc"),
            Cycle(oldB.Id, "shared-pc"),
            Cycle(connectedA.Id, "shared-pc"),
            Cycle(newA.Id, "shared-pc"));
        await db.SaveChangesAsync();

        await InvitationSupersessionService.SupersedeIncompleteAsync(
            db, newA, deviceId: null, machineHardwareId: null, explicitSupersededTokenHash: oldA.TokenHash,
            hostName: "SHARED-PC", now, CancellationToken.None);
        await db.SaveChangesAsync();

        Assert.Equal(InvitationLifecycleState.Failed, oldA.LifecycleState);
        Assert.NotNull(oldA.RevokedAt);
        Assert.Equal("system: superseded", oldA.RevokedByEmail);
        Assert.Equal(InvitationLifecycleState.InstallationStarted, oldB.LifecycleState);
        Assert.Null(oldB.RevokedAt);
        Assert.Equal(InvitationLifecycleState.Active, connectedA.LifecycleState);
        Assert.Null(connectedA.RevokedAt);
        Assert.Equal(InvitationLifecycleState.InstallationStarted, newA.LifecycleState);
    }

    [Fact]
    public async Task IncompleteSupersession_OnlyRetiresTheMatchingHostCycle()
    {
        await using var db = CreateDb();
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var oldToken = Token(owner, "hash-old", InvitationLifecycleState.InstallationStarted);
        var newToken = Token(owner, "hash-new", InvitationLifecycleState.InstallationStarted);
        db.EnrolmentTokens.AddRange(oldToken, newToken);
        db.InvitationHostCycles.AddRange(
            Cycle(oldToken.Id, "host-one"),
            Cycle(oldToken.Id, "host-two"),
            Cycle(newToken.Id, "host-one"));
        await db.SaveChangesAsync();

        await InvitationSupersessionService.SupersedeIncompleteAsync(
            db, newToken, null, null, oldToken.TokenHash, "HOST-ONE", now, CancellationToken.None);
        await db.SaveChangesAsync();

        var cycles = await db.InvitationHostCycles
            .Where(c => c.InvitationId == oldToken.Id)
            .OrderBy(c => c.HostKey)
            .ToListAsync();
        Assert.Equal(InvitationLifecycleState.Failed, cycles[0].State);
        Assert.Equal(InvitationLifecycleState.InstallationStarted, cycles[1].State);
    }

    [Fact]
    public async Task ConnectedSupersession_RequiresTheSameDevice_AndKeepsDeviceApproved()
    {
        await using var db = CreateDb();
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var device = new DeviceEntity
        {
            Id = Guid.NewGuid(),
            DisplayName = "HOST",
            OwnerUserId = owner,
            OwnerEmail = "owner@example.test",
            IsApproved = true,
            MachineHardwareId = "HW-1"
        };
        var oldToken = Token(owner, "hash-old", InvitationLifecycleState.Active,
            usedByDeviceId: device.Id);
        var otherToken = Token(owner, "hash-other", InvitationLifecycleState.Active,
            usedByDeviceId: Guid.NewGuid());
        var newToken = Token(owner, "hash-new", InvitationLifecycleState.Approved,
            usedByDeviceId: device.Id);
        db.Devices.Add(device);
        db.EnrolmentTokens.AddRange(oldToken, otherToken, newToken);
        db.InvitationHostCycles.AddRange(
            Cycle(oldToken.Id, "host", device.Id),
            Cycle(otherToken.Id, "other", otherToken.UsedByDeviceId),
            Cycle(newToken.Id, "host", device.Id));
        await db.SaveChangesAsync();

        await InvitationSupersessionService.SupersedeConnectedAfterEnrolAsync(
            db, newToken, device, oldToken.Id, now, CancellationToken.None);
        await db.SaveChangesAsync();

        Assert.Equal(InvitationLifecycleState.Revoked, oldToken.LifecycleState);
        Assert.NotNull(oldToken.RevokedAt);
        Assert.Equal(InvitationLifecycleState.Active, otherToken.LifecycleState);
        Assert.True(device.IsApproved);
        Assert.False(device.IsRevoked);
    }

    [Fact]
    public async Task IncompleteSupersession_ByHardwareId_WorksAcrossRenamedHosts()
    {
        await using var db = CreateDb();
        var owner = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var device = new DeviceEntity
        {
            Id = Guid.NewGuid(),
            DisplayName = "RENAMED-HOST",
            OwnerUserId = owner,
            MachineHardwareId = "HW-RENAMED"
        };
        var oldToken = Token(owner, "hash-old", InvitationLifecycleState.InstallationStarted);
        var newToken = Token(owner, "hash-new", InvitationLifecycleState.InstallationStarted);
        db.Devices.Add(device);
        db.EnrolmentTokens.AddRange(oldToken, newToken);
        db.InvitationHostCycles.AddRange(
            Cycle(oldToken.Id, "old-name", device.Id),
            Cycle(newToken.Id, "new-name"));
        await db.SaveChangesAsync();

        await InvitationSupersessionService.SupersedeIncompleteAsync(
            db, newToken, null, "HW-RENAMED", null, "NEW-NAME", now, CancellationToken.None);
        await db.SaveChangesAsync();

        Assert.Equal(InvitationLifecycleState.Failed, oldToken.LifecycleState);
        Assert.NotNull(oldToken.RevokedAt);
    }
}
