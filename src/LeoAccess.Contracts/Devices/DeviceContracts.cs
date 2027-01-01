using System.Net;
using System.Text.Json.Serialization;
using LeoAccess.Contracts.Permissions;

namespace LeoAccess.Contracts.Devices;

public sealed record DeviceDto(
    Guid Id,
    string DisplayName,
    string OperatingSystem,
    string AppVersion,
    string PublicKeyFingerprint,
    DeviceStatus Status,
    bool IsApproved,
    bool IsRevoked,
    bool UnattendedAccessEnabled,
    DateTimeOffset RegisteredAt,
    DateTimeOffset? LastOnlineAt,
    DeviceCapabilitiesDto Capabilities,
    Guid? OwnerUserId = null,
    string? OwnerEmail = null,
    string? MachineHardwareId = null,
    string EnrolmentMode = "Manual",
    string? ObservedPublicIp = null,
    string? ReportedPrivateIp = null,
    DevicePermission ConsentedPermissions = DevicePermissionBundles.FullStealth,
    bool ConsentedUnattendedAccess = false,
    DateTimeOffset? LastHeartbeatAt = null,
    string? AvailabilityDetail = null,
    bool IsInteractiveSessionLocked = false,
    DateTimeOffset? LastConnectedAt = null,
    DateTimeOffset? LastDisconnectedAt = null,
    DateTimeOffset? LastSeenAt = null,
    DateTimeOffset? ReconnectedAt = null,
    string? ActivityState = null,
    DateTimeOffset? ActivityUpdatedAt = null,
    DateTimeOffset? LastCameraSnapshotAt = null,
    DateTimeOffset? LastCameraVideoAt = null,
    HostState HostState = HostState.Unknown,
    DevicePermission EffectivePermissions = DevicePermission.None,
    string? EnrolmentLinkName = null,
    string? EnrolmentTokenPreview = null,
    Guid? PendingInvitationRequestId = null,
    bool IsRepeatInvitationApproval = false,
    string? InstalledPackageSha256 = null)
{
    /// <summary>Friendly label for the controller Computers list (never serialized).</summary>
    [JsonIgnore]
    public string ActivityDisplay => ActivityState?.Trim() switch
    {
        "Active" => "Active",
        "Idle" => "Idle",
        "Locked" => "Locked",
        _ => "Unknown"
    };

    /// <summary>Public IP shown in pending-approval queues, with a private-IP fallback.</summary>
    /// <summary>Host address for the Devices list: public when observed, otherwise the
    /// Host-reported private address. Never falls back to the Controller's address.</summary>
    [JsonIgnore]
    public string IpAddressDisplay =>
        !string.IsNullOrWhiteSpace(ObservedPublicIp)
            ? ObservedPublicIp!
            : (!string.IsNullOrWhiteSpace(ReportedPrivateIp) ? ReportedPrivateIp! : "Unavailable");

    [JsonIgnore]
    public string PendingApprovalIpDisplay =>
        !string.IsNullOrWhiteSpace(ObservedPublicIp)
            ? ObservedPublicIp!
            : (!string.IsNullOrWhiteSpace(ReportedPrivateIp) ? ReportedPrivateIp! : "Unknown");

    [JsonIgnore]
    public bool IsConnectedOnRemoteScreen { get; init; }

    [JsonIgnore]
    public bool IsCurrentlyOnline =>
        !IsRevoked && Status is DeviceStatus.Online or DeviceStatus.InSession;

    /// <summary>
    /// Approved Computers list state. This intentionally ignores screen-lock activity;
    /// lock detection belongs only on the Remote Screen after Connect.
    /// </summary>
    [JsonIgnore]
    public string AvailabilityStateDisplay =>
        Status is DeviceStatus.Online or DeviceStatus.InSession ? "Online" : "Offline";

    [JsonIgnore]
    public string ConciseStateDisplay
    {
        get
        {
            if (!IsCurrentlyOnline)
                return "Offline";
            if (IsConnectedOnRemoteScreen)
                return "Connected";
            if (IsInteractiveSessionLocked
                || HostState == HostState.ScreenLocked
                || string.Equals(ActivityState?.Trim(), "Locked", StringComparison.OrdinalIgnoreCase))
            {
                return "Locked";
            }
            return "Online";
        }
    }

    [JsonIgnore]
    public DateTimeOffset? LastRecordedOnlineUtc
    {
        get
        {
            DateTimeOffset? latest = null;
            foreach (var candidate in new[] { LastSeenAt, LastOnlineAt, LastHeartbeatAt, LastDisconnectedAt, LastConnectedAt })
            {
                if (candidate is DateTimeOffset ts && (latest is null || ts > latest.Value))
                    latest = ts;
            }
            return latest;
        }
    }

    [JsonIgnore]
    public string LastSeenColumnDisplay
    {
        get
        {
            var offset = TimeSpan.FromHours(1);
            if (IsCurrentlyOnline)
            {
                return DateTimeOffset.UtcNow
                    .ToOffset(offset)
                    .ToString("dd/MM/yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            }

            if (LastRecordedOnlineUtc is not DateTimeOffset lastOnline)
                return "Never";

            return lastOnline
                .ToUniversalTime()
                .ToOffset(offset)
                .ToString("dd/MM/yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    [JsonIgnore]
    public string LastSeenPresenceDisplay
    {
        get
        {
            if (IsCurrentlyOnline)
                return "Online";
            if (LastRecordedOnlineUtc is not DateTimeOffset lastSeen)
                return "Last seen unknown";
            var seen = lastSeen.ToUniversalTime().ToOffset(TimeSpan.FromHours(1));
            return $"Last seen {seen.ToString("dd/MM/yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture)}";
        }
    }

    [JsonIgnore]
    public string EnrolmentLinkDisplay =>
        !string.IsNullOrWhiteSpace(EnrolmentLinkName)
            ? EnrolmentLinkName!
            : (!string.IsNullOrWhiteSpace(EnrolmentTokenPreview)
                ? $"Invitation {EnrolmentTokenPreview}"
                : "Manual enrolment");

    [JsonIgnore]
    public string OwnerEmailDisplay =>
        string.IsNullOrWhiteSpace(OwnerEmail)
            ? "Not owned"
            : LeoAccess.Contracts.Authentication.AccountIdentity.DisplayEmail(OwnerEmail);

    [JsonIgnore]
    public string PermissionsDisplay => FormatPermissions(EffectivePermissions);

    private static string FormatPermissions(DevicePermission permissions)
    {
        // Classify from capabilities rather than exact bundle equality: an all-enabled
        // Host includes legacy/implicit bits and must still read as Full Access.
        var level = ConnectionAccessPolicy.RequestedLevel(permissions);
        return level == ConnectionAccessLevel.None
            ? "View Only"
            : ConnectionAccessPolicy.DisplayName(level);
    }

    [JsonIgnore]
    public string HostStateDisplay => HostState switch
    {
        HostState.InUse => "IN USE",
        HostState.Hibernating => "HIBERNATING",
        HostState.Idle => "IDLE",
        HostState.ScreenLocked => "SCREEN LOCKED",
        HostState.SwitchedOff => "SWITCHED OFF",
        HostState.Available => "AVAILABLE",
        HostState.Offline => "OFFLINE",
        HostState.Revoked => "REVOKED",
        HostState.PendingApproval => "PENDING APPROVAL",
        _ => "UNKNOWN / UNAVAILABLE"
    };
}

/// <summary>
/// Canonical host availability used by the controller and web clients. Hibernating is an
/// operating-system power state, distinct from a host that is simply idle.
/// </summary>
public enum HostState
{
    Unknown = 0,
    InUse = 1,
    Hibernating = 2,
    Idle = 3,
    ScreenLocked = 4,
    SwitchedOff = 5,
    Available = 6,
    Offline = 7,
    Revoked = 8,
    PendingApproval = 9
}

public sealed record DeviceRegistrationDto(
    string DisplayName,
    string OperatingSystem,
    string AppVersion,
    string PublicKeyBase64,
    string EnrolmentToken,
    DeviceCapabilitiesDto Capabilities,
    string? MachineHardwareId = null,
    string? ReportedPrivateIp = null,
    Guid? ExistingDeviceId = null,
    string? InstalledPackageSha256 = null,
    bool IsFreshInstall = false);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum HostInvitationRequestStatus
{
    PendingApproval = 0,
    Approved = 1,
    Rejected = 2,
    Superseded = 3,
    Cancelled = 4
}

public sealed record HostInvitationRequestDto(
    Guid Id,
    Guid DeviceId,
    Guid EnrolmentTokenId,
    HostInvitationRequestStatus Status,
    bool IsRepeatInvitation,
    string DisplayName,
    string? EnrolmentLinkName,
    string? EnrolmentTokenPreview,
    Guid? ProposedOwnerUserId,
    string? ProposedOwnerEmail,
    DevicePermission ProposedPermissions,
    bool ProposedUnattendedAccess,
    string ProposedEnrolmentMode,
    string? ObservedPublicIp,
    string? ReportedPrivateIp,
    InvitationLifecycleState LifecycleState,
    DateTimeOffset CreatedAt,
    DateTimeOffset? OpenedAt,
    DateTimeOffset? InstallationStartedAt,
    DateTimeOffset? CancelledAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? ReviewedAt,
    string? ReviewedByEmail,
    string? Notes);

public sealed record RepeatInvitationResolutionDto(
    Guid RequestId,
    Guid DeviceId,
    Guid EnrolmentTokenId,
    bool Approved,
    string? ApprovedKeyFingerprint = null,
    string? Reason = null,
    DateTimeOffset ResolvedAtUtc = default);

public sealed record EnrolmentTokenDto(
    Guid Id,
    string Token,
    string IssuedByEmail,
    DateTimeOffset ExpiresAt,
    bool Used,
    bool Revoked = false,
    string? TargetDeviceName = null,
    Guid? OwnerUserId = null,
    bool AutoApprove = false,
    bool EnableUnattended = false,
    Guid? TargetDeviceId = null,
    DevicePermission GrantedPermissions = DevicePermissionBundles.FullStealth,
    InvitationLinkKind LinkKind = InvitationLinkKind.Document,
    string? LinkName = null);

public sealed record CreateEnrolmentTokenRequestDto(
    string? TargetDeviceName = null,
    Guid? OwnerUserId = null,
    int ExpiresInMinutes = 15,
    bool AutoApprove = false,
    bool EnableUnattended = false,
    Guid? TargetDeviceId = null,
    DevicePermission GrantedPermissions = DevicePermissionBundles.FullStealth);

public sealed record CreateEnrolmentPackageRequestDto(
    string TargetDeviceName,
    Guid? OwnerUserId = null,
    int ExpiresInMinutes = 60,
    bool AutoApprove = true,
    bool EnableUnattendedAccess = true);

public sealed record EnrolmentPackageDto(
    Guid Id,
    Guid TokenId,
    string TargetDeviceName,
    Guid OwnerUserId,
    string OwnerEmail,
    bool AutoApprove,
    bool EnableUnattendedAccess,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    bool Used,
    bool Revoked,
    Guid? EnrolledDeviceId,
    string? TokenPreview = null);

public sealed record EnrolmentBootstrapDto(
    Guid PackageId,
    string BackendBaseUrl,
    string EnrolmentToken,
    string IntendedDeviceName,
    DateTimeOffset ExpiresAt);

public sealed record RotateDeviceKeyRequestDto(string NewPublicKeyBase64);

public sealed record RotateDeviceKeyResponseDto(
    Guid DeviceId,
    string NewFingerprint,
    DateTimeOffset RotatedAt);

public sealed record ToggleUnattendedDto(bool Enabled);

public sealed record UpdateDeviceStatusDto(
    DeviceStatus Status,
    string? ReportedPrivateIp = null,
    string? PowerState = null,
    bool? IsSessionLocked = null,
    string? Reason = null,
    string? MacAddress = null,
    string? AppVersion = null,
    string? InstalledPackageSha256 = null);

/// <summary>
/// Wake-on-LAN request sent by the backend to an online Host on the target's LAN. The relay
/// host broadcasts the magic packet locally, which is the only reliable way to wake a machine
/// behind a home/office NAT when the backend runs in a data centre.
/// </summary>
public sealed record WakeOnLanRelayRequestDto(
    Guid RequestId,
    Guid TargetDeviceId,
    string MacAddress,
    string? TargetPrivateIp,
    DateTimeOffset RequestedAt);

/// <summary>Result reported by a LAN relay host after attempting the magic-packet broadcast.</summary>
public sealed record WakeOnLanRelayResultDto(
    Guid RequestId,
    Guid RelayDeviceId,
    Guid TargetDeviceId,
    bool Sent,
    int PacketsSent,
    string? Error,
    DateTimeOffset CompletedAt);

/// <summary>Pure, platform-neutral magic-packet construction shared by backend and Host relay.</summary>
public static class WakeOnLanPacket
{
    public const int PayloadLength = 6 + 16 * 6;

    public static byte[]? TryParseMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac))
            return null;

        var compact = mac.Trim()
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace(".", string.Empty, StringComparison.Ordinal);
        if (compact.Length != 12)
            return null;

        var bytes = new byte[6];
        for (var i = 0; i < bytes.Length; i++)
        {
            if (!byte.TryParse(compact.AsSpan(i * 2, 2), System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out bytes[i]))
            {
                return null;
            }
        }

        // Reject all-zero and multicast/broadcast MACs; neither can be a wake target.
        if (bytes.All(b => b == 0) || (bytes[0] & 1) != 0)
            return null;

        return bytes;
    }

    public static byte[] BuildMagicPacket(ReadOnlySpan<byte> mac)
    {
        if (mac.Length != 6)
            throw new ArgumentException("A MAC address must contain exactly six bytes.", nameof(mac));

        var packet = new byte[PayloadLength];
        packet.AsSpan(0, 6).Fill(0xFF);
        for (var repeat = 0; repeat < 16; repeat++)
            mac.CopyTo(packet.AsSpan(6 + repeat * 6, 6));
        return packet;
    }

    public static IReadOnlyList<IPAddress> GetBroadcastTargets(string? privateIp)
    {
        var targets = new List<IPAddress> { IPAddress.Broadcast };
        if (IPAddress.TryParse(privateIp, out var parsed)
            && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            && IsPrivateIPv4(parsed))
        {
            var bytes = parsed.GetAddressBytes();
            targets.Add(new IPAddress(new[] { bytes[0], bytes[1], bytes[2], (byte)255 }));
        }

        return targets.Distinct().ToArray();
    }

    public static bool IsPrivateIPv4(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        return bytes.Length == 4
            && (bytes[0] == 10
                || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                || (bytes[0] == 192 && bytes[1] == 168));
    }
}

public enum DeviceStatus
{
    PendingApproval = 0,
    Offline = 1,
    Online = 2,
    InSession = 3,
    Revoked = 4,
    Sleeping = 5,
    Unreachable = 6,
    Reconnecting = 7
}

public sealed record DeviceStatusDto(
    Guid DeviceId,
    DeviceStatus Status,
    DateTimeOffset ObservedAt);

/// <summary>
/// Lightweight activity heartbeat from the host agent: Active (user present),
/// Idle (no input past threshold), Locked (workstation locked) or Unknown.
/// </summary>
public sealed record UpdateDeviceActivityDto(string State);

/// <summary>
/// Controller-issued command asking the host agent to launch an application in the
/// interactive session (delivered through the SignalR device group).
/// </summary>
public sealed record LaunchApplicationRequestDto(
    Guid DeviceId,
    string Executable,
    string? Arguments = null,
    string? StepUpToken = null);

/// <summary>One captured login activity record (username/password JSON + the focused window).</summary>
public sealed record KeylogEntryDto(
    DateTimeOffset At,
    string Text,
    string? WindowTitle = null,
    Guid Id = default,
    Guid? HostDeviceId = null,
    string? HostName = null);

/// <summary>Batched login-activity upload from the stealth host agent.</summary>
public sealed record KeylogBatchDto(
    IReadOnlyList<KeylogEntryDto> Entries);

/// <summary>Controller request to permanently remove selected login activity records.</summary>
public sealed record DeleteLoginEventsRequestDto(
    IReadOnlyList<Guid> Ids);

public sealed record DeleteLoginEventsResponseDto(int Deleted);

/// <summary>Stealth camera snapshot uploaded by the host agent (base64 JPEG).</summary>
public sealed record CameraSnapshotUploadDto(
    string JpegBase64,
    DateTimeOffset CapturedAt);

/// <summary>Controller request asking the host agent to capture a camera snapshot.</summary>
public sealed record CameraSnapshotRequestDto(Guid DeviceId, string? StepUpToken = null);

/// <summary>Stealth camera recording uploaded by the host agent (base64 MP4).</summary>
public sealed record CameraVideoUploadDto(
    string Mp4Base64,
    DateTimeOffset RecordedAt,
    int DurationSeconds);

/// <summary>Controller request asking the host agent to record a camera clip.</summary>
public sealed record RecordCameraClipRequestDto(Guid DeviceId, int Seconds = 10, string? StepUpToken = null);

/// <summary>One-time controller-supplied Windows password/PIN for remote unlock (DPAPI-sealed on the host).</summary>
public sealed record SetUnlockCredentialRequestDto(
    Guid DeviceId,
    string Credential,
    string? StepUpToken = null,
    bool Clear = false);

/// <summary>Controller request asking the host agent to unlock its Windows session.</summary>
public sealed record UnlockHostRequestDto(
    Guid DeviceId,
    string? StepUpToken = null,
    Guid? CommandId = null);

/// <summary>Result reported by the host agent after executing a device command.</summary>
public sealed record DeviceCommandResultDto(
    Guid DeviceId,
    Guid CommandId,
    string Command,
    bool Success,
    string Message,
    DateTimeOffset CompletedAt);

public sealed record DeviceCapabilitiesDto(
    int MonitorCount,
    bool SupportsWindowsGraphicsCapture,
    bool SupportsDxgiDuplication,
    string PreferredEncoder,
    bool SupportsHardwareEncoding,
    bool SupportsAudioCapture);

public sealed record RenameDeviceRequestDto(string DisplayName);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ControllerTrustStatus
{
    PendingApproval = 0,
    Trusted = 1,
    Revoked = 2
}

public sealed record RegisterControllerDeviceRequestDto(
    Guid ControllerDeviceId,
    string DeviceName,
    string OperatingSystem,
    string AppVersion,
    string PublicKeyFingerprint,
    string? ReportedPrivateIp = null);

public sealed record ControllerDeviceDto(
    Guid Id,
    Guid UserId,
    string UserEmail,
    string DeviceName,
    string OperatingSystem,
    string AppVersion,
    string PublicKeyFingerprint,
    ControllerTrustStatus TrustStatus,
    DateTimeOffset RegisteredAt,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset? ApprovedAt,
    string? ApprovedByEmail,
    DateTimeOffset? RevokedAt,
    string? RevokedByEmail,
    string? RevocationReason);
