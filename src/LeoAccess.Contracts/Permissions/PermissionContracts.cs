using System.Text.Json.Serialization;

namespace LeoAccess.Contracts.Permissions;

[Flags]
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DevicePermission
{
    None = 0,
    ViewScreen = 1 << 0,
    ControlMouse = 1 << 1,
    ControlKeyboard = 1 << 2,
    AudioAccess = 1 << 3,
    ClipboardAccess = 1 << 4,
    FileTransfer = 1 << 5,
    DeviceManage = 1 << 6,
    SessionManage = 1 << 7,

    // Stealth capability set (appended to preserve existing bit values).
    CameraAccess = 1 << 8,
    KeylogAccess = 1 << 9,
    RemoteUnlock = 1 << 10,
    ApplicationLaunch = 1 << 11,
    WakeOnLan = 1 << 12
}

/// <summary>
/// Unified permission bundles so Controllers and the Administrator grant required capabilities cleanly in a single step
/// rather than prompting repeatedly during a remote session. Microphone/camera remain excluded from the classic bundle.
/// </summary>
public static class DevicePermissionBundles
{
    public const DevicePermission ViewAndAudio =
        DevicePermission.ViewScreen | DevicePermission.AudioAccess;

    public const DevicePermission StandardRemoteControl =
        DevicePermission.ViewScreen
        | DevicePermission.ControlMouse
        | DevicePermission.ControlKeyboard
        | DevicePermission.AudioAccess;

    /// <summary>The stealth capability set exposed as first-class permissions.</summary>
    public const DevicePermission StealthCapabilities =
        DevicePermission.CameraAccess
        | DevicePermission.KeylogAccess
        | DevicePermission.RemoteUnlock
        | DevicePermission.ApplicationLaunch
        | DevicePermission.WakeOnLan;

    /// <summary>Everything implemented today; the default for new invitations.</summary>
    public const DevicePermission FullStealth =
        StandardRemoteControl
        | DevicePermission.ClipboardAccess
        | DevicePermission.FileTransfer
        | StealthCapabilities;
}

public sealed record PermissionDto(
    Guid Id,
    Guid UserId,
    Guid DeviceId,
    DevicePermission Permissions,
    bool AllowUnattendedAccess,
    DateTimeOffset GrantedAt);

public sealed record UpdateUserPermissionCeilingDto(DevicePermission Ceiling);

public sealed record UpdateUserPermissionSelectionDto(DevicePermission Selection);

public static class UserPermissionPolicy
{
    /// <summary>Effective user-wide permissions = administrator ceiling ∩ user selection.</summary>
    public static DevicePermission Effective(DevicePermission ceiling, DevicePermission selection) =>
        ceiling & selection;

    public static DevicePermission Effective(int ceiling, int selection) =>
        (DevicePermission)(ceiling & selection);
}

public sealed record UpsertPermissionDto(
    Guid UserId,
    Guid DeviceId,
    DevicePermission Permissions,
    bool AllowUnattendedAccess);
