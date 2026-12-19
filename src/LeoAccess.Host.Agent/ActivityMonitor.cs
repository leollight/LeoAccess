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
        // SessionSwitch is authoritative and survives the case where a normal user
        // process cannot open the Winlogon input desktop (OpenInputDesktop returns null
        // on the secure desktop). Without this, remote unlock wrongly reported
        // "Host is not locked" while the device heartbeat said ScreenLocked.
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
                    var name = Process.GetProcessById((int)processId).ProcessName;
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
