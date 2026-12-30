using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using LeoAccess.Media.Windows;

namespace LeoAccess.Host.Agent;

public enum AgentActivityState
{
    Unknown = 0,
    Active = 1,
    Idle = 2,
    Locked = 3
}

/// <summary>
/// Detects whether the host is actively using the computer (keystroke/mouse idle time) and whether
/// the workstation is locked, so controllers can wait for a safe moment before taking over.
/// </summary>
public sealed class ActivityMonitor : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("kernel32.dll")]
    private static extern uint GetTickCount();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    // WTSINFOEX layout: Level (4 bytes + 4 padding), SessionId, SessionState,
    // SessionFlags. SessionFlags == 1 means the workstation is locked. This is the
    // authoritative lock signal; process presence is not, because LockApp.exe can
    // linger after a successful unlock and produce a permanent false "Locked".
    [StructLayout(LayoutKind.Explicit)]
    private struct WtsInfoEx
    {
        [FieldOffset(0)] public int Level;
        [FieldOffset(8)] public int SessionId;
        [FieldOffset(12)] public int SessionState;
        [FieldOffset(16)] public int SessionFlags;
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    private const int WtsInfoExClass = 25;
    // WTS_SESSIONSTATE_LOCK is 0 and WTS_SESSIONSTATE_UNLOCK is 1. (Only
    // Windows 7 / Server 2008 R2 reversed these two values.)
    private const int WtsSessionStateLocked = 0;

    public static bool TryGetSessionLockState(int sessionId, out bool locked)
    {
        locked = false;
        var buffer = IntPtr.Zero;
        try
        {
            if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, WtsInfoExClass, out buffer, out var bytes)
                || buffer == IntPtr.Zero
                || bytes < 20)
                return false;

            var info = Marshal.PtrToStructure<WtsInfoEx>(buffer);
            locked = info.SessionFlags == WtsSessionStateLocked;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                WTSFreeMemory(buffer);
        }
    }

    private bool _disposed;
    private static volatile bool _lastSessionSwitchLocked;

    public TimeSpan IdleThreshold { get; set; } = TimeSpan.FromSeconds(90);

    public bool IsSessionLocked { get; private set; }

    /// <summary>
    /// Reads the actual input desktop. Only Winlogon/Screen-saver is a genuine Windows lock;
    /// an unavailable/secure capture desktop during a provider transition is not lock state.
    /// </summary>
    public static bool IsSessionLockedNow()
    {
        // WTSINFOEX is authoritative and reflects the real sign-in state even when
        // LockApp.exe stays alive after unlock or a normal user process cannot open
        // the secure input desktop.
        try
        {
            var sessionId = Process.GetCurrentProcess().SessionId;
            if (TryGetSessionLockState(sessionId, out var locked))
            {
                LockScreenCaptureState.IsLocked = locked;
                return locked;
            }
        }
        catch
        {
            // Fall through to the desktop/process checks below.
        }

        // SessionSwitch survives the case where a normal user process cannot open the
        // Winlogon input desktop (OpenInputDesktop returns null on the secure desktop).
        if (_lastSessionSwitchLocked)
        {
            LockScreenCaptureState.IsLocked = true;
            return true;
        }

        var desktop = Win32MonitorEnumerator.GetInputDesktopName();
        if (string.Equals(desktop, "Winlogon", StringComparison.OrdinalIgnoreCase)
            || string.Equals(desktop, "Screen-saver", StringComparison.OrdinalIgnoreCase))
        {
            LockScreenCaptureState.IsLocked = true;
            return true;
        }

        // When the user dismisses the lock-screen wallpaper, Windows shows the password
        // prompt through LogonUI. A standard user process cannot always open that secure
        // desktop, so the process presence is the reliable signal that sign-in is still
        // pending and the Controller must not report "unlocked".
        try
        {
            var sessionId = Process.GetCurrentProcess().SessionId;
            if (AnyProcessInSession("LogonUI", sessionId))
            {
                LockScreenCaptureState.IsLocked = true;
                return true;
            }
            if (AnyProcessInSession("LockApp", sessionId))
            {
                LockScreenCaptureState.IsLocked = true;
                return true;
            }
        }
        catch
        {
            // Process lookup is best effort; fall back to desktop/foreground checks.
        }

        // Windows 10/11 show the lock screen as LockApp on the Default desktop.
        // OpenInputDesktop therefore returns "Default" even though the workstation
        // is locked, and remote unlock previously reported "Host is not locked".
        try
        {
            var foreground = GetForegroundWindow();
            if (foreground != IntPtr.Zero)
            {
                GetWindowThreadProcessId(foreground, out var processId);
                if (processId != 0)
                {
                    using var process = Process.GetProcessById((int)processId);
                    var name = process.ProcessName;
                    if (name.Equals("LockApp", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("LogonUI", StringComparison.OrdinalIgnoreCase))
                    {
                        LockScreenCaptureState.IsLocked = true;
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Process lookup is diagnostic only; fall through to the desktop result.
        }

        return false;
    }

    private static bool AnyProcessInSession(string processName, int sessionId)
    {
        foreach (var process in Process.GetProcessesByName(processName))
        {
            try
            {
                if (process.SessionId == sessionId)
                    return true;
            }
            catch
            {
                // The process may exit during enumeration.
            }
            finally
            {
                process.Dispose();
            }
        }

        return false;
    }

    public event Action<AgentActivityState>? StateChanged;

    public ActivityMonitor()
    {
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.SessionEnding += OnSessionEnding;
    }

    public AgentActivityState CurrentState
    {
        get
        {
            if (IsSessionLocked || IsSessionLockedNow())
                return AgentActivityState.Locked;

            try
            {
                return GetIdleTime() >= IdleThreshold
                    ? AgentActivityState.Idle
                    : AgentActivityState.Active;
            }
            catch
            {
                return AgentActivityState.Unknown;
            }
        }
    }

    public static TimeSpan GetIdleTime()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
            return TimeSpan.Zero;

        var elapsedMs = unchecked(GetTickCount() - info.Time);
        return TimeSpan.FromMilliseconds(elapsedMs);
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case SessionSwitchReason.SessionLock:
            case SessionSwitchReason.ConsoleDisconnect:
            case SessionSwitchReason.RemoteDisconnect:
                IsSessionLocked = true;
                _lastSessionSwitchLocked = true;
                LockScreenCaptureState.IsLocked = true;
                StateChanged?.Invoke(AgentActivityState.Locked);
                break;

            case SessionSwitchReason.SessionUnlock:
            case SessionSwitchReason.ConsoleConnect:
            case SessionSwitchReason.RemoteConnect:
                IsSessionLocked = false;
                _lastSessionSwitchLocked = false;
                LockScreenCaptureState.IsLocked = false;
                StateChanged?.Invoke(CurrentState);
                break;
        }
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        StateChanged?.Invoke(AgentActivityState.Unknown);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.SessionEnding -= OnSessionEnding;
    }
}
