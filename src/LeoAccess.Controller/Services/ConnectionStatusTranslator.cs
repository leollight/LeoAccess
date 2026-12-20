using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Media.WebRtc;

namespace LeoAccess.Controller.Services;

public enum FriendlyConnectionState
{
    Idle = 0,
    Connecting = 1,
    WaitingForOtherComputer = 2,
    EstablishingSecureConnection = 3,
    Connected = 4,
    Reconnecting = 5,
    ConnectionFailed = 6,
    HostSleeping = 7,
    WaitingForWindowsResume = 8,
    WaitingForWindowsUnlock = 9,
    AccessRevoked = 10,
    SessionEnded = 11,
    RecoveryCancelled = 12
}

public sealed record FriendlyConnectionStatus(
    FriendlyConnectionState State,
    string Headline,
    string Detail);

public static class ConnectionStatusTranslator
{
    public static bool IsHostLockedNegotiationState(WebRtcNegotiationStateDto? state)
    {
        if (state is null || string.IsNullOrWhiteSpace(state.Phase))
            return false;

        return string.Equals(state.Phase, "HostLocked", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsLockedDesktopDetail(string? detail) =>
        !string.IsNullOrWhiteSpace(detail)
        && detail.Contains("locked", StringComparison.OrdinalIgnoreCase);

    public static FriendlyConnectionStatus ForSelectedHost(DeviceDto? host)
    {
        if (host is null)
            return new FriendlyConnectionStatus(FriendlyConnectionState.Idle, "Offline", string.Empty);

        if (!host.IsCurrentlyOnline)
        {
            if (host.HostState == HostState.Hibernating)
            {
                return new FriendlyConnectionStatus(
                    FriendlyConnectionState.HostSleeping,
                    "Asleep",
                    "Host is asleep at the moment.");
            }

            return new FriendlyConnectionStatus(
                FriendlyConnectionState.Idle,
                "Offline",
                "Host is offline at the moment.");
        }

        if (host.IsInteractiveSessionLocked
            || host.HostState == HostState.ScreenLocked
            || string.Equals(host.ActivityState?.Trim(), "Locked", StringComparison.OrdinalIgnoreCase))
        {
            return new FriendlyConnectionStatus(
                FriendlyConnectionState.WaitingForWindowsUnlock,
                "Locked",
                $"{host.DisplayName} is locked. Connect or use Unlock to sign in.");
        }

        return new FriendlyConnectionStatus(
            FriendlyConnectionState.Idle,
            "Offline",
            string.Empty);
    }

    public static FriendlyConnectionStatus FromPhase(
        FriendlyConnectionState state,
        string? hostName = null,
        string? detailOverride = null)
    {
        var target = string.IsNullOrWhiteSpace(hostName) ? "the host" : hostName.Trim();
        var cleanOverride = string.IsNullOrWhiteSpace(detailOverride)
            ? null
            : UserFriendlyErrorMapper.ToFriendlyMessage(detailOverride);

        return state switch
        {
            FriendlyConnectionState.Connecting => new FriendlyConnectionStatus(
                state,
                "Connecting",
                cleanOverride ?? $"Starting a secure session with {target}..."),

            FriendlyConnectionState.WaitingForOtherComputer => new FriendlyConnectionStatus(
                state,
                "Connecting",
                cleanOverride ?? $"Waiting for {target} to respond..."),

            FriendlyConnectionState.EstablishingSecureConnection => new FriendlyConnectionStatus(
                state,
                "Connecting",
                cleanOverride ?? $"Establishing encrypted stream with {target}..."),

            FriendlyConnectionState.Connected => new FriendlyConnectionStatus(
                state,
                "Connected",
                cleanOverride ?? $"Session active with {target}."),

            FriendlyConnectionState.Reconnecting => new FriendlyConnectionStatus(
                state,
                "Connecting",
                cleanOverride ?? $"Reconnecting to {target}..."),

            FriendlyConnectionState.HostSleeping => new FriendlyConnectionStatus(
                state,
                "Asleep",
                cleanOverride ?? $"{target} is asleep. Waiting for it to wake."),

            FriendlyConnectionState.WaitingForWindowsResume => new FriendlyConnectionStatus(
                state,
                "Asleep",
                cleanOverride ?? $"{target} entered sleep mode. Waiting for Windows to wake."),

            FriendlyConnectionState.WaitingForWindowsUnlock => new FriendlyConnectionStatus(
                state,
                "Locked",
                cleanOverride ?? $"{target} is locked. Use Unlock to sign in."),

            FriendlyConnectionState.AccessRevoked => new FriendlyConnectionStatus(
                state,
                "Offline",
                cleanOverride ?? $"Access to {target} was revoked."),

            FriendlyConnectionState.SessionEnded => new FriendlyConnectionStatus(
                state,
                "Offline",
                cleanOverride ?? string.Empty),

            FriendlyConnectionState.RecoveryCancelled => new FriendlyConnectionStatus(
                state,
                "Offline",
                cleanOverride ?? "Host is offline at the moment."),

            FriendlyConnectionState.ConnectionFailed => ClassifyUnavailablePhase(state, cleanOverride),

            _ => new FriendlyConnectionStatus(
                FriendlyConnectionState.Idle,
                "Offline",
                cleanOverride ?? string.Empty)
        };
    }

    private static FriendlyConnectionStatus ClassifyUnavailablePhase(
        FriendlyConnectionState state,
        string? cleanDetail)
    {
        if (!string.IsNullOrWhiteSpace(cleanDetail))
        {
            if (cleanDetail.Contains("locked", StringComparison.OrdinalIgnoreCase))
                return new FriendlyConnectionStatus(FriendlyConnectionState.WaitingForWindowsUnlock, "Locked", cleanDetail);
            if (cleanDetail.Contains("asleep", StringComparison.OrdinalIgnoreCase)
                || cleanDetail.Contains("sleep", StringComparison.OrdinalIgnoreCase)
                || cleanDetail.Contains("hibernat", StringComparison.OrdinalIgnoreCase))
            {
                return new FriendlyConnectionStatus(FriendlyConnectionState.HostSleeping, "Asleep", cleanDetail);
            }
        }

        return new FriendlyConnectionStatus(
            state,
            "Offline",
            string.IsNullOrWhiteSpace(cleanDetail) ? "Host is offline at the moment." : cleanDetail);
    }

    public static FriendlyConnectionStatus FromRecoveryProgress(
        SessionRecoveryProgressDto progress,
        string? hostName = null)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var state = progress.State switch
        {
            SessionRecoveryState.Connecting => FriendlyConnectionState.Connecting,
            SessionRecoveryState.SessionActive => FriendlyConnectionState.Connected,
            SessionRecoveryState.TemporarilyInterrupted or SessionRecoveryState.Reconnecting or SessionRecoveryState.HostProcessRestarting or SessionRecoveryState.BackendUnavailable => FriendlyConnectionState.Reconnecting,
            SessionRecoveryState.HostSleepingOrUnreachable => FriendlyConnectionState.HostSleeping,
            SessionRecoveryState.WaitingForWindowsResume => FriendlyConnectionState.WaitingForWindowsResume,
            SessionRecoveryState.WaitingForWindowsUnlock => FriendlyConnectionState.WaitingForWindowsUnlock,
            SessionRecoveryState.AccessRevoked => FriendlyConnectionState.AccessRevoked,
            SessionRecoveryState.SessionEnded => FriendlyConnectionState.SessionEnded,
            SessionRecoveryState.CancelledByUser => FriendlyConnectionState.RecoveryCancelled,
            SessionRecoveryState.ReconnectionFailed => FriendlyConnectionState.ConnectionFailed,
            _ => FriendlyConnectionState.Idle
        };

        var baseDetail = string.IsNullOrWhiteSpace(progress.Detail)
            ? FromPhase(state, hostName).Detail
            : UserFriendlyErrorMapper.ToFriendlyMessage(progress.Detail);

        var detail = baseDetail;
        if (progress.AttemptNumber > 0 && progress.MaxAttempts > 0 && progress.CanCancel)
        {
            var graceSuffix = progress.GracePeriodExpiresAtUtc is DateTimeOffset grace
                ? $" (grace window until {DisplayTime.Format(grace, "dd/MM/yyyy HH:mm:ss")})"
                : string.Empty;
            detail = $"{baseDetail} [Attempt {progress.AttemptNumber}/{progress.MaxAttempts}{graceSuffix}]";
        }

        return new FriendlyConnectionStatus(
            state,
            FromPhase(state, hostName).Headline,
            detail);
    }

    public static FriendlyConnectionStatus FromMediaDiagnostics(
        ControllerMediaDiagnosticsSnapshot snapshot,
        string? hostName = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var recentFrame = snapshot.LastFrameRenderedAtUtc is DateTimeOffset renderedAt
            && DateTimeOffset.UtcNow - renderedAt < TimeSpan.FromSeconds(2.5);
        return FromConnectionTelemetry(
            snapshot.ConnectionState,
            snapshot.EndToEndMediaVerified || recentFrame,
            snapshot.VideoWidth,
            snapshot.VideoHeight,
            snapshot.ReconnectAttemptCount,
            snapshot.LastError,
            hostName);
    }

    public static FriendlyConnectionStatus FromConnectionTelemetry(
        string? connectionState,
        bool hasRenderedFrames,
        int videoWidth,
        int videoHeight,
        int reconnectAttempts,
        string? lastError,
        string? hostName = null)
    {
        var stateText = connectionState ?? string.Empty;
        var target = string.IsNullOrWhiteSpace(hostName) ? "the host" : hostName.Trim();

        if (!string.IsNullOrWhiteSpace(lastError)
            && stateText.Contains("Failed", StringComparison.OrdinalIgnoreCase))
        {
            return FromPhase(
                FriendlyConnectionState.ConnectionFailed,
                target,
                UserFriendlyErrorMapper.ToFriendlyMessage(lastError));
        }

        if (!hasRenderedFrames
            && (stateText.Contains("Disconnected", StringComparison.OrdinalIgnoreCase)
                || stateText.Contains("Restarting", StringComparison.OrdinalIgnoreCase)
                || (reconnectAttempts > 0 && !stateText.Contains("Connected", StringComparison.OrdinalIgnoreCase))))
        {
            return FromPhase(FriendlyConnectionState.Reconnecting, target);
        }

        if (hasRenderedFrames)
        {
            return FromPhase(FriendlyConnectionState.Connected, target);
        }

        if (stateText.Contains("Connected", StringComparison.OrdinalIgnoreCase)
            || stateText.Contains("Checking", StringComparison.OrdinalIgnoreCase)
            || stateText.Contains("Connecting", StringComparison.OrdinalIgnoreCase))
        {
            return FromPhase(FriendlyConnectionState.EstablishingSecureConnection, target);
        }

        if (stateText.Contains("New", StringComparison.OrdinalIgnoreCase)
            || stateText.Contains("Offer", StringComparison.OrdinalIgnoreCase)
            || stateText.Contains("Waiting", StringComparison.OrdinalIgnoreCase)
            || stateText.Contains("Authorising", StringComparison.OrdinalIgnoreCase))
        {
            return FromPhase(FriendlyConnectionState.WaitingForOtherComputer, target);
        }

        if (stateText.Contains("Closed", StringComparison.OrdinalIgnoreCase)
            || stateText.Contains("Ended", StringComparison.OrdinalIgnoreCase))
        {
            return FromPhase(FriendlyConnectionState.Idle, target);
        }

        return FromPhase(FriendlyConnectionState.Connecting, target);
    }
}
