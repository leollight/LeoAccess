namespace LeoAccess.Contracts.Permissions;

/// <summary>
/// Billable connection access tiers. Pricing and the maximum affordable tier are enforced by
/// the backend; Controller controls only express the user's preference inside that ceiling.
/// </summary>
public enum ConnectionAccessLevel
{
    None = 0,
    ViewOnly = 1,
    StandardControl = 2,
    FullAccess = 3
}

public static class ConnectionAccessPolicy
{
    public const int ViewOnlyCost = 5;
    public const int StandardControlCost = 10;
    public const int FullAccessCost = 15;

    public const DevicePermission ViewOnlyPermissions = DevicePermission.ViewScreen;

    public const DevicePermission StandardControlPermissions =
        DevicePermission.ViewScreen
        | DevicePermission.ControlMouse
        | DevicePermission.ControlKeyboard;

    public const DevicePermission FullAccessPermissions =
        DevicePermissionBundles.FullStealth;

    public static int Cost(ConnectionAccessLevel level) => level switch
    {
        ConnectionAccessLevel.ViewOnly => ViewOnlyCost,
        ConnectionAccessLevel.StandardControl => StandardControlCost,
        ConnectionAccessLevel.FullAccess => FullAccessCost,
        _ => 0
    };

    public static int MinimumBalance(ConnectionAccessLevel level) => Cost(level);

    public static ConnectionAccessLevel AffordableLevel(int balance) => balance switch
    {
        >= FullAccessCost => ConnectionAccessLevel.FullAccess,
        >= StandardControlCost => ConnectionAccessLevel.StandardControl,
        >= ViewOnlyCost => ConnectionAccessLevel.ViewOnly,
        _ => ConnectionAccessLevel.None
    };

    public static ConnectionAccessLevel RequestedLevel(DevicePermission permissions)
    {
        var normalized = DevicePermissionGroups.Normalize(permissions);
        var fullOnly = normalized
            & (DevicePermissionGroups.CameraAudio
               | DevicePermission.KeylogAccess
               | DevicePermission.RemoteUnlock
               | DevicePermission.DeviceManage
               | DevicePermission.SessionManage);
        if (fullOnly != DevicePermission.None)
            return ConnectionAccessLevel.FullAccess;

        var control = normalized
            & (DevicePermission.ControlMouse | DevicePermission.ControlKeyboard);
        if (control != DevicePermission.None)
            return ConnectionAccessLevel.StandardControl;

        return normalized.HasFlag(DevicePermission.ViewScreen)
            ? ConnectionAccessLevel.ViewOnly
            : ConnectionAccessLevel.None;
    }

    public static DevicePermission PermissionsForLevel(
        DevicePermission requested,
        ConnectionAccessLevel level)
    {
        var normalized = DevicePermissionGroups.Normalize(requested);
        return level switch
        {
            ConnectionAccessLevel.ViewOnly =>
                normalized & ViewOnlyPermissions,
            ConnectionAccessLevel.StandardControl =>
                normalized & StandardControlPermissions,
            ConnectionAccessLevel.FullAccess =>
                normalized,
            _ => DevicePermission.None
        };
    }

    public static string DisplayName(ConnectionAccessLevel level) => level switch
    {
        ConnectionAccessLevel.ViewOnly => "View Only",
        ConnectionAccessLevel.StandardControl => "Standard Control",
        ConnectionAccessLevel.FullAccess => "Full Access",
        _ => "No Access"
    };

    public static string RequiredBalanceMessage(ConnectionAccessLevel level) => level switch
    {
        ConnectionAccessLevel.ViewOnly =>
            "Low balance. A minimum of 5 Leon is required to connect, please Top Up.",
        ConnectionAccessLevel.StandardControl =>
            "Low balance. A minimum of 10 Leon is required for Standard Control, please Top Up.",
        ConnectionAccessLevel.FullAccess =>
            "Low balance. A minimum of 15 Leon is required for Full Access, please Top Up.",
        _ => "Low balance. A minimum of 5 Leon is required to connect, please Top Up."
    };
}
