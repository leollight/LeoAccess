using LeoAccess.Contracts.Permissions;

namespace LeoAccess.Contracts.Input;

public enum RemoteInputEventKind
{
    KeyDown = 1,
    KeyUp = 2,
    MouseMoveAbsolute = 3,
    MouseMoveRelative = 4,
    MouseButtonDown = 5,
    MouseButtonUp = 6,
    MouseWheel = 7,
    MouseHorizontalWheel = 8,
    ReleaseAll = 9
}

public enum RemoteMouseButton
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 3,
    XButton1 = 4,
    XButton2 = 5
}

[Flags]
public enum RemoteInputModifiers
{
    None = 0,
    Shift = 1 << 0,
    Control = 1 << 1,
    Alt = 1 << 2,
    Meta = 1 << 3
}

public enum AudioCaptureSourceKind
{
    SystemPlaybackLoopback = 0,
    Microphone = 1
}

public sealed record RemoteInputEventDto(
    Guid SessionId,
    long SequenceNumber,
    RemoteInputEventKind Kind,
    ushort VirtualKeyCode = 0,
    ushort ScanCode = 0,
    bool IsExtendedKey = false,
    double NormalizedX = 0,
    double NormalizedY = 0,
    int RelativeDeltaX = 0,
    int RelativeDeltaY = 0,
    RemoteMouseButton MouseButton = RemoteMouseButton.None,
    int WheelDelta = 0,
    RemoteInputModifiers Modifiers = RemoteInputModifiers.None,
    int MonitorIndex = 0,
    DateTimeOffset SentAtUtc = default,
    string? Text = null);

/// <summary>
/// Selected remote-control policy. Shared allows the person at the Host to keep using the
/// physical mouse and keyboard. Exclusive suppresses Host physical input for the duration of
/// the control session while the Controller keeps injecting mouse and keyboard events.
/// </summary>
public enum ControlMode
{
    Shared = 0,
    Exclusive = 1,
    /// <summary>
    /// Controller displays the Host screen but never sends mouse or keyboard input.
    /// Hosts receive this as <see cref="Shared"/> with controlActive=false.
    /// </summary>
    ViewOnly = 2
}

public sealed record RemoteControlStateDto(
    Guid SessionId,
    bool ControlActive,
    bool AudioEnabled,
    DevicePermission RequestedCapabilities,
    DateTimeOffset UpdatedAtUtc,
    ControlMode Mode = ControlMode.Shared,
    bool PrivacyScreenEnabled = false,
    string? EmergencyShortcut = null,
    long? PolicySequence = null);

/// <summary>
/// Host confirmation of the applied control policy. The Controller must not show "Input ACTIVE"
/// or play the success sound until this acknowledgement reports ControlActive=true.
/// </summary>
public sealed record ControlPolicyStateDto(
    Guid SessionId,
    ControlMode Mode,
    bool ControlActive,
    bool ExclusiveEnforced,
    bool PrivacyScreenActive,
    string? Error,
    DateTimeOffset AppliedAtUtc,
    long? PolicySequence = null);

public sealed record RemoteInputDiagnosticsDto(
    Guid SessionId,
    bool InputDesktopAccessible,
    bool IsSessionLocked,
    long InjectedEvents,
    long RejectedEvents,
    int HeldKeysCount,
    int HeldMouseButtonsCount,
    string Status,
    string? LastError,
    DateTimeOffset ReportedAtUtc);
