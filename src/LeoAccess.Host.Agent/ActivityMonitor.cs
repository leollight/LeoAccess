using System.Runtime.InteropServices;
using Microsoft.Win32;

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

    private bool _disposed;

    public TimeSpan IdleThreshold { get; set; } = TimeSpan.FromSeconds(90);

    public bool IsSessionLocked { get; private set; }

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
            if (IsSessionLocked)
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
                StateChanged?.Invoke(AgentActivityState.Locked);
                break;

            case SessionSwitchReason.SessionUnlock:
            case SessionSwitchReason.ConsoleConnect:
            case SessionSwitchReason.RemoteConnect:
                IsSessionLocked = false;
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
