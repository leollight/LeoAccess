using LeoAccess.Backend.Services;
using LeoAccess.Contracts.Devices;
using LeoAccess.Infrastructure.Persistence;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class DevicePresenceTests
{
    private static DeviceEntity Device(DeviceStatus status) => new()
    {
        Id = Guid.NewGuid(),
        DisplayName = "PRESENCE-PC",
        OperatingSystem = "Windows 11",
        AppVersion = "1.3.115",
        Status = status,
        IsApproved = true,
        RegisteredAt = DateTimeOffset.UtcNow.AddDays(-1),
        LastSeenAt = DateTimeOffset.UtcNow.AddHours(-8),
        LastOnlineAt = DateTimeOffset.UtcNow.AddHours(-8)
    };

    [Fact]
    public void ActiveSignallingConnection_OverridesStaleOfflineStatus()
    {
        var device = Device(DeviceStatus.Offline);

        Assert.Equal(
            DeviceStatus.Online,
            EntityMappers.ResolveEffectiveDeviceStatus(
                device,
                presence: null,
                hasActiveConnection: true));
    }

    [Fact]
    public void ActiveSignallingConnection_PreservesSessionAndSleepStates()
    {
        Assert.Equal(
            DeviceStatus.InSession,
            EntityMappers.ResolveEffectiveDeviceStatus(
                Device(DeviceStatus.InSession),
                presence: null,
                hasActiveConnection: true));
        Assert.Equal(
            DeviceStatus.Sleeping,
            EntityMappers.ResolveEffectiveDeviceStatus(
                Device(DeviceStatus.Sleeping),
                presence: null,
                hasActiveConnection: true));
    }

    [Fact]
    public void NoConnection_StillMarksAStaleHostOffline()
    {
        Assert.Equal(
            DeviceStatus.Offline,
            EntityMappers.ResolveEffectiveDeviceStatus(
                Device(DeviceStatus.Online),
                presence: null,
                hasActiveConnection: false,
                heartbeatTimeout: TimeSpan.FromSeconds(90)));
    }
}
