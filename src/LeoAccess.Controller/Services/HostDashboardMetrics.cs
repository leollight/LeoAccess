using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Dashboard counts for the Overview tiles. These deliberately ignore revoked rows, fold
/// re-enrolment duplicates that share a machine hardware id, and exclude the Controller's
/// own local test Host from "Saved Computers".
/// </summary>
public static class HostDashboardMetrics
{
    public static bool IsLocalTestHost(DeviceDto device, string? localMachineHardwareId) =>
        !string.IsNullOrWhiteSpace(localMachineHardwareId)
        && !string.IsNullOrWhiteSpace(device.MachineHardwareId)
        && string.Equals(
            device.MachineHardwareId.Trim(),
            localMachineHardwareId.Trim(),
            StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<DeviceDto> SavedHosts(
        IEnumerable<DeviceDto>? devices,
        string? localMachineHardwareId)
    {
        return (devices ?? [])
            .Where(device => device.IsApproved
                && !device.IsRevoked
                && device.Status != DeviceStatus.PendingApproval
                && !IsLocalTestHost(device, localMachineHardwareId))
            .GroupBy(IdentityKey, StringComparer.OrdinalIgnoreCase)
            .Select(PickPreferred)
            .OrderBy(device => device.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static int SavedHostsCount(IEnumerable<DeviceDto>? devices, string? localMachineHardwareId) =>
        SavedHosts(devices, localMachineHardwareId).Count;

    public static int OnlineHostsCount(IEnumerable<DeviceDto>? devices, string? localMachineHardwareId) =>
        SavedHosts(devices, localMachineHardwareId).Count(device => device.IsCurrentlyOnline);

    public static int OfflineHostsCount(IEnumerable<DeviceDto>? devices, string? localMachineHardwareId) =>
        SavedHosts(devices, localMachineHardwareId).Count(device => !device.IsCurrentlyOnline);

    /// <summary>
    /// Active Connections: saved, usable Hosts that are online now or checked in during the
    /// last 48 hours. Current online state alone does not remove a recently used Host.
    /// </summary>
    public static int ActiveConnectionsCount(
        IEnumerable<DeviceDto>? devices,
        string? localMachineHardwareId,
        DateTimeOffset? now = null)
    {
        var cutoff = (now ?? DateTimeOffset.UtcNow).AddHours(-48);
        return SavedHosts(devices, localMachineHardwareId).Count(device =>
        {
            var permissions = device.EffectivePermissions == DevicePermission.None
                ? device.ConsentedPermissions
                : device.EffectivePermissions;
            if (!permissions.HasFlag(DevicePermission.ViewScreen))
                return false;

            return device.IsCurrentlyOnline
                || (device.LastSeenAt ?? device.LastOnlineAt) is DateTimeOffset seen && seen >= cutoff;
        });
    }

    private static string IdentityKey(DeviceDto device) =>
        string.IsNullOrWhiteSpace(device.MachineHardwareId)
            ? "id:" + device.Id.ToString("N")
            : "hw:" + device.MachineHardwareId.Trim().ToUpperInvariant();

    private static DeviceDto PickPreferred(IEnumerable<DeviceDto> group) =>
        group
            .OrderByDescending(device => device.IsCurrentlyOnline)
            .ThenByDescending(device => device.LastSeenAt ?? device.LastOnlineAt ?? device.RegisteredAt)
            .ThenByDescending(device => device.RegisteredAt)
            .First();
}
