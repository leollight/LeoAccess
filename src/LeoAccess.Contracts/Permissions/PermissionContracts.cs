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

public static class DevicePermissionGroups
{
    /// <summary>
    /// Camera and microphone are presented and granted as one combined capability. The two
    /// underlying bits remain distinct for wire compatibility, but every write path normalizes
    /// them to both-or-neither so a partial grant can never leak one capability.
    /// </summary>
    public const DevicePermission CameraAudio =
        DevicePermission.CameraAccess | DevicePermission.AudioAccess;

    public const DevicePermission InputControl =
        DevicePermission.ControlMouse | DevicePermission.ControlKeyboard;

    public static DevicePermission Normalize(DevicePermission permissions)
    {
        var media = permissions & CameraAudio;
        return media == CameraAudio ? permissions : permissions & ~CameraAudio;
    }

    public static bool AllowsCameraAudio(DevicePermission permissions) =>
        (permissions & CameraAudio) == CameraAudio;
}

/// <summary>
/// Unified permission bundles so Controllers and the Administrator grant required capabilities cleanly in a single step
/// rather than prompting repeatedly during a remote session. Camera and microphone are one combined capability.
/// </summary>
public static class DevicePermissionBundles
{
    public const DevicePermission ViewAndAudio =
        DevicePermission.ViewScreen | DevicePermissionGroups.CameraAudio;

    public const DevicePermission StandardRemoteControl =
        DevicePermission.ViewScreen
        | DevicePermission.ControlMouse
        | DevicePermission.ControlKeyboard
        | DevicePermissionGroups.CameraAudio;

    /// <summary>Screen, mouse and keyboard only; used by the Host permission preset.</summary>
    public const DevicePermission StandardControl =
        DevicePermission.ViewScreen
        | DevicePermission.ControlMouse
        | DevicePermission.ControlKeyboard;

    /// <summary>The stealth capability set exposed as first-class permissions.</summary>
    public const DevicePermission StealthCapabilities =
        DevicePermissionGroups.CameraAudio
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

    /// <summary>Every implemented bit, including administrative manage capabilities.</summary>
    public const DevicePermission All =
        FullStealth | DevicePermission.DeviceManage | DevicePermission.SessionManage;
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
        DevicePermissionGroups.Normalize(ceiling & selection);

    public static DevicePermission Effective(int ceiling, int selection) =>
        DevicePermissionGroups.Normalize((DevicePermission)(ceiling & selection));
}

public sealed record UpsertPermissionDto(
    Guid UserId,
    Guid DeviceId,
    DevicePermission Permissions,
    bool AllowUnattendedAccess);
