using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LeoAccess.Media.Windows;

/// <summary>
/// Keeps the lock screen awake while a remote session is watching it. Windows turns the
/// display off after the lock-screen timeout, which leaves DXGI/GDI/PrintWindow with a
/// black surface even though the session is alive. A tiny relative mouse movement on the
/// active input desktop wakes the monitor without dismissing the lock screen.
/// </summary>
[SupportedOSPlatform("windows")]
public static class LockScreenDisplayWake
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsDisplayRequired = 0x00000002;
    private const uint DesktopReadObjects = 0x0001;
    private const uint DesktopWriteObjects = 0x0080;
    private const uint DesktopSwitchDesktop = 0x0100;
    private const uint MouseEventMove = 0x0001;
    private static long _lastWakeTicks;

    /// <summary>Ask Windows to keep the display on for this thread's provider lifetime.</summary>
    public static void Enable() => SetThreadExecutionState(EsContinuous | EsDisplayRequired);

    /// <summary>Release the display-required request.</summary>
    public static void Disable() => SetThreadExecutionState(EsContinuous);

    /// <summary>Wake the monitor at most once every <paramref name="minInterval"/>.</summary>
    public static void TryWake(TimeSpan minInterval)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastWakeTicks);
        if (now - last < (long)minInterval.TotalMilliseconds)
            return;
        if (Interlocked.CompareExchange(ref _lastWakeTicks, now, last) != last)
            return;

        try
        {
            Enable();
            var desktopName = Win32MonitorEnumerator.GetInputDesktopName();
            if (string.Equals(desktopName, "Winlogon", StringComparison.OrdinalIgnoreCase)
                || string.Equals(desktopName, "Screen-saver", StringComparison.OrdinalIgnoreCase))
            {
                var desktop = OpenInputDesktop(0, false,
                    DesktopReadObjects | DesktopWriteObjects | DesktopSwitchDesktop);
                if (desktop == IntPtr.Zero)
                    return;

                var thread = new Thread(() =>
                {
                    try
                    {
                        if (SetThreadDesktop(desktop))
                            Jiggle();
                    }
                    catch
                    {
                        // Best effort.
                    }
                })
                {
                    IsBackground = true,
                    Name = "LeoAccess.LockScreenWake"
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                thread.Join(TimeSpan.FromSeconds(2));
                CloseDesktop(desktop);
            }
            else
            {
                Jiggle();
            }
        }
        catch
        {
            // Display wake is best effort; capture continues even if it fails.
        }
    }

    private static void Jiggle()
    {
        SendMouseMove(1, 0);
        Thread.Sleep(30);
        SendMouseMove(-1, 0);
    }

    private static void SendMouseMove(int dx, int dy)
    {
        var input = new Input
        {
            Type = 0, // INPUT_MOUSE
            Data = new InputUnion
            {
                Mouse = new MouseInput
                {
                    Dx = dx,
                    Dy = dy,
                    Flags = MouseEventMove
                }
            }
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<Input>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr desktop);
}
