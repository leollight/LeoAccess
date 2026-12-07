using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Devices;
using LeoAccess.Infrastructure.Persistence;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class HostStateMappingTests
{
    private static DeviceEntity Device(DeviceStatus status, string? activity = null) => new()
    {
        Id = Guid.NewGuid(),
        DisplayName = "TEST-HOST",
        Status = status,
        IsApproved = true,
        ActivityState = activity,
        LastSeenAt = DateTimeOffset.UtcNow
    };

    private static SignallingConnectionTracker.HostPresenceSnapshot Presence(
        DeviceStatus status,
        string? power = "Awake",
        bool locked = false) =>
        new(DateTimeOffset.UtcNow, status, null, power, locked, null);

    [Fact]
    public void ActiveSession_ReportsInUse()
    {
        var state = EntityMappers.ResolveHostState(Device(DeviceStatus.InSession), Presence(DeviceStatus.InSession));
        Assert.Equal(HostState.InUse, state);
    }

    [Fact]
    public void ActiveDesktop_ReportsInUse()
    {
        var state = EntityMappers.ResolveHostState(
            Device(DeviceStatus.Online, activity: "Active"),
            Presence(DeviceStatus.Online));
        Assert.Equal(HostState.InUse, state);
    }

    [Fact]
    public void WindowsSuspend_ReportsHibernatingDistinctFromIdle()
    {
        var hibernating = EntityMappers.ResolveHostState(
            Device(DeviceStatus.Sleeping),
            Presence(DeviceStatus.Sleeping, power: "Suspend"));
        var idle = EntityMappers.ResolveHostState(
            Device(DeviceStatus.Online, activity: "Idle"),
            Presence(DeviceStatus.Online));

        Assert.Equal(HostState.Hibernating, hibernating);
        Assert.Equal(HostState.Idle, idle);
    }

    [Fact]
    public void LockedDesktop_ReportsScreenLocked()
    {
        var state = EntityMappers.ResolveHostState(
            Device(DeviceStatus.Online, activity: "Locked"),
            Presence(DeviceStatus.Online, locked: true));
        Assert.Equal(HostState.ScreenLocked, state);
    }

    [Fact]
    public void OfflineHost_DistinguishesSwitchedOffFromUnreachableAndOnlineReportsAvailable()
    {
        Assert.Equal(HostState.Offline,
            EntityMappers.ResolveHostState(Device(DeviceStatus.Offline), hasActiveConnection: false));
        Assert.Equal(HostState.SwitchedOff,
            EntityMappers.ResolveHostState(
                Device(DeviceStatus.Offline),
                Presence(DeviceStatus.Offline, power: "Shutdown"),
                hasActiveConnection: false));
        Assert.Equal(HostState.Available,
            EntityMappers.ResolveHostState(Device(DeviceStatus.Online), Presence(DeviceStatus.Online)));
    }
}
