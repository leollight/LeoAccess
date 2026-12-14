using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Application-scoped keyboard shortcut for switching Shared/Exclusive control. Runs its own
/// low-level keyboard hook on a dedicated message loop so the shortcut still works while the WPF
/// surface is busy, but only while remote input is active and a Leo Access window owns the
/// foreground. It never touches keys typed into another application.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RemoteShortcutMonitor : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const uint WM_QUIT = 0x0012;
    private const uint LLKHF_INJECTED = 0x00000010;
    private const int VK_MENU = 0x12;
    private const int VK_CONTROL = 0x11;
    private const int VK_SHIFT = 0x10;

    private readonly LowLevelKeyboardProc _keyboardProc;
    private volatile string _modeShortcutText;
    private readonly ManualResetEventSlim _ready = new(false);
    private Thread? _thread;
    private IntPtr _hook;
    private int _threadId;
    private int _disposed;
    private long _lastTriggerTicks;
    private volatile bool _enabled;

    public RemoteShortcutMonitor(string modeShortcut)
    {
        _modeShortcutText = string.IsNullOrWhiteSpace(modeShortcut) ? "Alt+P" : modeShortcut.Trim();
        _keyboardProc = KeyboardHookCallback;
    }

    public event Action? ToggleModeRequested;

    public bool IsRunning => _thread is { IsAlive: true } && _hook != IntPtr.Zero;

    public void UpdateShortcut(string modeShortcut) =>
        _modeShortcutText = string.IsNullOrWhiteSpace(modeShortcut) ? "Alt+P" : modeShortcut.Trim();

    public static bool TryValidateShortcut(string? shortcut, out string normalized, out string error)
    {
        normalized = (shortcut ?? string.Empty).Trim();
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(normalized))
        {
            error = "Press a key combination to record a shortcut.";
            return false;
        }

        if (!TryParse(normalized, out _, out _, out _, out _))
        {
            error = "Use Ctrl, Alt or Shift with a letter, number, function key, arrow, Esc, Space, Tab, Pause, Insert, Delete, Home, End, Page Up, Page Down, Backspace or Enter.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Formats a physical key press into the persisted shortcut text. Modifiers are read from the
    /// keyboard state so the field records exactly what the user pressed rather than typed text.
    /// </summary>
    public static bool TryFormatShortcut(
        int virtualKey,
        bool alt,
        bool ctrl,
        bool shift,
        out string shortcut,
        out string error)
    {
        shortcut = string.Empty;
        error = string.Empty;
        if (virtualKey is <= 0 or > 0xFE)
        {
            error = "Press a normal key while holding Ctrl, Alt or Shift.";
            return false;
        }

        if (!TryGetKeyToken(virtualKey, out var keyToken))
        {
            error = "That key is not supported for the control-mode shortcut.";
            return false;
        }

        if (!alt && !ctrl && !shift && !IsStandaloneSupportedKey(virtualKey))
        {
            error = "Hold Ctrl, Alt or Shift and press a key.";
            return false;
        }

        var parts = new List<string>(4);
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        parts.Add(keyToken);
        shortcut = string.Join("+", parts);
        return true;
    }

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (enabled)
            Start();
        else
            Stop();
    }

    private void Start()
    {
        if (_thread is { IsAlive: true } || Volatile.Read(ref _disposed) != 0)
            return;

        _ready.Reset();
        _thread = new Thread(HookThreadMain)
        {
            IsBackground = true,
            Name = "LeoAccess.RemoteShortcuts"
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(3));
    }

    private void Stop()
    {
        var thread = _thread;
        _thread = null;
        if (thread is null)
            return;

        var threadId = Volatile.Read(ref _threadId);
        if (threadId != 0)
        {
            try
            {
                PostThreadMessage(unchecked((uint)threadId), WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }
            catch
            {
            }
        }

        try
        {
            thread.Join(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }
    }

    private void HookThreadMain()
    {
        _threadId = unchecked((int)GetCurrentThreadId());
        try
        {
            _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, GetModuleHandle(null), 0);
            _ready.Set();
            if (_hook == IntPtr.Zero)
                return;

            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        finally
        {
            _ready.Set();
            if (_hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
            }

            _threadId = 0;
        }
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
            return CallNextHookEx(_hook, nCode, wParam, lParam);

        try
        {
            if (!_enabled || !IsForegroundLeoAccess())
                return CallNextHookEx(_hook, nCode, wParam, lParam);

            var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if ((data.flags & LLKHF_INJECTED) != 0 || (data.flags & 0x80) != 0)
                return CallNextHookEx(_hook, nCode, wParam, lParam);

            var vk = unchecked((int)data.vkCode);
            var alt = IsDown(VK_MENU);
            var ctrl = IsDown(VK_CONTROL);
            var shift = IsDown(VK_SHIFT);

            if (!Matches(_modeShortcutText, vk, alt, ctrl, shift))
                return CallNextHookEx(_hook, nCode, wParam, lParam);

            var now = Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastTriggerTicks), now) < TimeSpan.FromMilliseconds(350))
                return new IntPtr(1);

            Interlocked.Exchange(ref _lastTriggerTicks, now);
            ToggleModeRequested?.Invoke();
            return new IntPtr(1);
        }
        catch
        {
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }
    }

    private static bool Matches(string shortcut, int vk, bool alt, bool ctrl, bool shift)
    {
        if (!TryParse(shortcut, out var targetVk, out var needAlt, out var needCtrl, out var needShift))
            return false;
        return vk == targetVk && alt == needAlt && ctrl == needCtrl && shift == needShift;
    }

    private static bool TryParse(string shortcut, out int vk, out bool alt, out bool ctrl, out bool shift)
    {
        vk = 0;
        alt = ctrl = shift = false;
        var parts = shortcut.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return false;

        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToUpperInvariant())
            {
                case "ALT":
                    alt = true;
                    break;
                case "CTRL":
                case "CONTROL":
                    ctrl = true;
                    break;
                case "SHIFT":
                    shift = true;
                    break;
                default:
                    return false;
            }
        }

        return TryParseKeyToken(parts[^1], out vk);
    }

    private static bool TryParseKeyToken(string token, out int vk)
    {
        vk = 0;
        var key = token.Trim().ToUpperInvariant();
        if (key.Length == 1 && key[0] is >= 'A' and <= 'Z')
        {
            vk = key[0];
            return true;
        }

        if (key.Length == 1 && key[0] is >= '0' and <= '9')
        {
            vk = key[0];
            return true;
        }

        vk = key switch
        {
            "BACKSPACE" or "BACK" => 0x08,
            "TAB" => 0x09,
            "ENTER" or "RETURN" => 0x0D,
            "PAUSE" => 0x13,
            "ESC" or "ESCAPE" => 0x1B,
            "SPACE" => 0x20,
            "PAGEUP" or "PGUP" => 0x21,
            "PAGEDOWN" or "PGDN" => 0x22,
            "END" => 0x23,
            "HOME" => 0x24,
            "LEFT" => 0x25,
            "UP" => 0x26,
            "RIGHT" => 0x27,
            "DOWN" => 0x28,
            "INSERT" or "INS" => 0x2D,
            "DELETE" or "DEL" => 0x2E,
            _ => 0
        };

        if (vk != 0)
            return true;

        if (key.StartsWith('F') && int.TryParse(key[1..], out var f) && f is >= 1 and <= 24)
        {
            vk = 0x70 + (f - 1);
            return true;
        }

        return false;
    }

    private static bool TryGetKeyToken(int vk, out string token)
    {
        token = string.Empty;
        if (vk is >= 0x41 and <= 0x5A)
        {
            token = ((char)vk).ToString();
            return true;
        }

        if (vk is >= 0x30 and <= 0x39)
        {
            token = ((char)vk).ToString();
            return true;
        }

        token = vk switch
        {
            0x08 => "Backspace",
            0x09 => "Tab",
            0x0D => "Enter",
            0x13 => "Pause",
            0x1B => "Esc",
            0x20 => "Space",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x23 => "End",
            0x24 => "Home",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0x2D => "Insert",
            0x2E => "Delete",
            >= 0x70 and <= 0x87 => $"F{vk - 0x70 + 1}",
            _ => string.Empty
        };
        return token.Length > 0;
    }

    private static bool IsStandaloneSupportedKey(int vk) => vk is 0x13 or (>= 0x70 and <= 0x87);

    private static bool IsForegroundLeoAccess()
    {
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero)
            return false;

        GetWindowThreadProcessId(foreground, out var processId);
        return processId == unchecked((uint)Environment.ProcessId);
    }

    private static bool IsDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Stop();
        _ready.Dispose();
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int x;
        public int y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG message, IntPtr hWnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG message);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint idThread, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
