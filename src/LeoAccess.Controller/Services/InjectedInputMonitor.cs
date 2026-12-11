using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Watches global low-level injected mouse/keyboard events so the Controller can ignore synthetic
/// input that it caused itself. This matters when the Host and Controller run on the same desktop
/// (single-PC loopback testing): without it, input injected by the local Host is captured again by
/// the Controller and re-sent, producing echoed moves and repeated keystrokes. On a real two-PC
/// setup it is a no-op because the Host injects on the other machine.
/// </summary>
public sealed class InjectedInputMonitor : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const uint LLMHF_INJECTED = 0x00000001;
    private const uint LLKHF_INJECTED = 0x00000010;

    // Injected events are delivered to this desktop within a few milliseconds. The short window
    // stops an unconsumed flag (injected over another window) from swallowing a later real event.
    private static readonly TimeSpan InjectionWindow = TimeSpan.FromMilliseconds(75);

    private readonly LowLevelMouseProc _mouseProc;
    private readonly LowLevelKeyboardProc _keyboardProc;
    private readonly IntPtr _moduleHandle;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private long _lastInjectedMouseTimestamp;
    private long _lastInjectedKeyboardTimestamp;
    private int _disposed;

    public InjectedInputMonitor()
    {
        _mouseProc = MouseHookCallback;
        _keyboardProc = KeyboardHookCallback;

        if (!OperatingSystem.IsWindows())
            return;

        _moduleHandle = GetModuleHandle(null);
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, _moduleHandle, 0);
        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, _moduleHandle, 0);
    }

    public bool MouseHookInstalled => _mouseHook != IntPtr.Zero;
    public bool KeyboardHookInstalled => _keyboardHook != IntPtr.Zero;

    /// <summary>
    /// Physical (non-injected) mouse movement in screen pixels. Loopback Host injection is filtered
    /// out, so the Controller can distinguish its own pointer leaving the viewer from the Host moving
    /// the shared system cursor.
    /// </summary>
    public event Action<int, int>? PhysicalMouseMoved;

    /// <summary>True when the mouse message currently being dispatched was injected by software.</summary>
    public bool IsInjectedMouse() => ConsumeInjected(ref _lastInjectedMouseTimestamp);

    /// <summary>True when the keyboard message currently being dispatched was injected by software.</summary>
    public bool IsInjectedKeyboard() => ConsumeInjected(ref _lastInjectedKeyboardTimestamp);

    public static bool HasInjectedMouseFlag(uint flags) => (flags & LLMHF_INJECTED) != 0;
    public static bool HasInjectedKeyboardFlag(uint flags) => (flags & LLKHF_INJECTED) != 0;

    private static bool ConsumeInjected(ref long timestamp)
    {
        var last = Interlocked.Read(ref timestamp);
        if (last == 0)
            return false;

        if (Stopwatch.GetElapsedTime(last) > InjectionWindow)
            return false;

        Interlocked.Exchange(ref timestamp, 0);
        return true;
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (uint)wParam is 0x0200 or 0x0201 or 0x0202 or 0x0203 or 0x020A or 0x020E)
        {
            try
            {
                var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                if (HasInjectedMouseFlag(data.flags))
                    Interlocked.Exchange(ref _lastInjectedMouseTimestamp, Stopwatch.GetTimestamp());
                else if ((uint)wParam is 0x0200 or 0x0201 or 0x0202 or 0x0204 or 0x0205 or 0x0207 or 0x0208 or 0x020B or 0x020C)
                    PhysicalMouseMoved?.Invoke(data.pt.X, data.pt.Y);
            }
            catch
            {
                // Never let a hook callback destabilise the UI thread.
            }
        }

        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (uint)wParam is 0x0100 or 0x0101 or 0x0104 or 0x0105)
        {
            try
            {
                var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                if (HasInjectedKeyboardFlag(data.flags))
                    Interlocked.Exchange(ref _lastInjectedKeyboardTimestamp, Stopwatch.GetTimestamp());
            }
            catch
            {
                // Never let a hook callback destabilise the UI thread.
            }
        }

        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }

        if (_keyboardHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = IntPtr.Zero;
        }
    }

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);
    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}
