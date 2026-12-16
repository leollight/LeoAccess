using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LeoAccess.Media;

namespace LeoAccess.Host.Agent;

/// <summary>
/// One physical pointer sample read from the Windows low-level mouse hook. Coordinates are
/// normalized against the monitor that is being captured, not the whole virtual desktop.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed record HostPhysicalPointerSample(
    double NormalizedX,
    double NormalizedY,
    bool Visible,
    DateTimeOffset CapturedAtUtc);

/// <summary>
/// Source-aware Host input monitor. It distinguishes genuine physical mouse/keyboard activity from
/// software-injected events using the Windows low-level hook flags (LLMHF_INJECTED / LLKHF_INJECTED),
/// which keeps physical activity telemetry separate from software-injected remote input.
///
/// In Exclusive Control it swallows non-injected events at the hook, so the person at the Host
/// cannot move the pointer or type while the Controller is driving. Hooks run on their own thread
/// with a message loop so a busy Hub or media thread can never delay input classification.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HostInputMonitor : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;

    private const uint LLMHF_INJECTED = 0x00000001;
    private const uint LLMHF_LOWER_IL_INJECTED = 0x00000002;
    private const uint LLKHF_INJECTED = 0x00000010;

    private const uint WM_QUIT = 0x0012;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_MBUTTONDOWN = 0x0207;
    private const uint WM_MBUTTONUP = 0x0208;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_XBUTTONDOWN = 0x020B;
    private const uint WM_XBUTTONUP = 0x020C;
    private const uint WM_MOUSEHWHEEL = 0x020E;

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_XUP = 0x0100;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    private const uint XBUTTON1 = 0x0001;
    private const uint XBUTTON2 = 0x0002;

    private static readonly TimeSpan PointerReportInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan ActivityReportInterval = TimeSpan.FromMilliseconds(250);

    private readonly LowLevelMouseProc _mouseProc;
    private readonly LowLevelKeyboardProc _keyboardProc;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly object _stateLock = new();
    private readonly HashSet<ushort> _physicalKeysDown = [];
    private readonly HashSet<uint> _physicalButtonsDown = [];

    private MonitorInfo _captureMonitor;
    private readonly int? _loopbackControllerPid;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private IntPtr _moduleHandle;
    private int _threadId;
    private int _installed;
    private int _disposed;
    private volatile bool _exclusive;
    private long _lastPointerReportTicks;
    private long _lastActivityReportTicks;
    private HostPhysicalPointerSample? _lastSample;

    public HostInputMonitor(MonitorInfo captureMonitor, int? loopbackControllerPid = null)
    {
        ArgumentNullException.ThrowIfNull(captureMonitor);
        _captureMonitor = captureMonitor;
        _loopbackControllerPid = loopbackControllerPid is > 0 ? loopbackControllerPid : null;
        _mouseProc = MouseHookCallback;
        _keyboardProc = KeyboardHookCallback;

        _thread = new Thread(HookThreadMain)
        {
            IsBackground = true,
            Name = "LeoAccess.HostInputHook"
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    /// <summary>True when both low-level hooks installed successfully.</summary>
    public bool IsInstalled => Volatile.Read(ref _installed) == 1;

    public bool IsExclusive => _exclusive;

    public HostPhysicalPointerSample? LastSample => _lastSample;

    /// <summary>Reads the current pointer as a physical sample without raising a hook event.</summary>
    public HostPhysicalPointerSample? GetCurrentSample()
    {
        if (!GetCursorPos(out var point))
            return _lastSample;

        var monitor = Volatile.Read(ref _captureMonitor);
        if (!TryNormalizePoint(point.X, point.Y, monitor, out var x, out var y, out var visible))
            return _lastSample;

        return new HostPhysicalPointerSample(x, y, visible, DateTimeOffset.UtcNow);
    }

    /// <summary>True when a low-level mouse event was produced by software (SendInput).</summary>
    public static bool IsInjectedMouseFlags(uint flags) =>
        (flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) != 0;

    /// <summary>True when a low-level keyboard event was produced by software (SendInput).</summary>
    public static bool IsInjectedKeyboardFlags(uint flags) => (flags & LLKHF_INJECTED) != 0;

    /// <summary>Normalizes a physical screen point against the monitor currently being captured.</summary>
    public static bool TryNormalizePoint(
        int x,
        int y,
        MonitorInfo monitor,
        out double normalizedX,
        out double normalizedY,
        out bool visible)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        var width = Math.Max(1, monitor.Width);
        var height = Math.Max(1, monitor.Height);
        visible = x >= monitor.Left
            && y >= monitor.Top
            && x < monitor.Left + width
            && y < monitor.Top + height;
        normalizedX = Math.Clamp((x - monitor.Left) / (double)Math.Max(1, width - 1), 0.0, 1.0);
        normalizedY = Math.Clamp((y - monitor.Top) / (double)Math.Max(1, height - 1), 0.0, 1.0);
        return double.IsFinite(normalizedX) && double.IsFinite(normalizedY);
    }

    public event Action<HostPhysicalPointerSample>? PhysicalPointerMoved;

    public event Action<DateTimeOffset>? PhysicalActivity;

    /// <summary>Fired when the Host user presses Ctrl+Alt+Shift+Esc to reclaim local input.</summary>
    public event Action? EmergencyReleaseRequested;

    /// <summary>Points normalization at the monitor that the WebRTC capture is sending.</summary>
    public void UpdateCaptureMonitor(MonitorInfo captureMonitor)
    {
        ArgumentNullException.ThrowIfNull(captureMonitor);
        Interlocked.Exchange(ref _captureMonitor, captureMonitor);
    }

    /// <summary>
    /// Enables or disables suppression of physical Host input. Entering Exclusive releases any
    /// physical keys/buttons that were already held so the Host cannot leave a key stuck down.
    /// </summary>
    public void SetExclusive(bool exclusive)
    {
        if (Volatile.Read(ref _disposed) != 0 || _exclusive == exclusive)
            return;

        lock (_stateLock)
        {
            if (_exclusive == exclusive)
                return;

            _exclusive = exclusive;
            if (exclusive)
                ReleasePhysicalInputsLocked();
        }
    }

    private void HookThreadMain()
    {
        _threadId = unchecked((int)GetCurrentThreadId());
        try
        {
            _moduleHandle = GetModuleHandle(null);
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, _moduleHandle, 0);
            _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, _moduleHandle, 0);

            if (_mouseHook == IntPtr.Zero || _keyboardHook == IntPtr.Zero)
            {
                _ready.Set();
                return;
            }

            Volatile.Write(ref _installed, 1);
            // Force creation of this thread's message queue before signalling readiness, so a
            // very early Dispose can post WM_QUIT without racing the first GetMessage call.
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
            _ready.Set();

            // Seed the Controller with the current physical position before the first real move.
            if (GetCursorPos(out var initial))
                ReportPointer(initial, DateTimeOffset.UtcNow, force: true);

            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        finally
        {
            _ready.Set();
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

            _threadId = 0;
        }
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);

        try
        {
            var message = unchecked((uint)wParam.ToInt64());
            var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            var injected = IsInjectedMouseFlags(data.flags);

            if (!injected)
            {
                UpdatePhysicalButtonState(message, data.mouseData);
                RaisePhysicalActivity();

                // A swallowed physical move must not be reflected in the remote cursor. The
                // authoritative pointer is the one driven by authorised injected input.
                if (_exclusive && !IsLoopbackControllerMouseTarget(data.pt))
                    return 1;

                ReportPointer(data.pt, DateTimeOffset.UtcNow, force: false);
            }
            else
            {
                // SendInput-driven remote movement is the real Host pointer while a controller
                // is driving. Feed it back to the viewer immediately instead of waiting for the
                // two-second cursor heartbeat.
                ReportPointer(data.pt, DateTimeOffset.UtcNow, force: false);
            }
        }
        catch
        {
            // A hook callback must never destabilise the Host process.
        }

        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
            return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);

        try
        {
            var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            var injected = IsInjectedKeyboardFlags(data.flags);
            var isKeyDown = (data.flags & 0x80) == 0;

            if (!injected)
            {
                var vk = unchecked((ushort)Math.Min(data.vkCode, 0xFF));
                lock (_stateLock)
                {
                    if (isKeyDown)
                        _physicalKeysDown.Add(vk);
                    else
                        _physicalKeysDown.Remove(vk);
                }

                RaisePhysicalActivity();

                if (isKeyDown
                    && data.vkCode == 0x1B
                    && IsDown(0x11)
                    && IsDown(0x12)
                    && IsDown(0x10))
                {
                    var wasExclusive = _exclusive;
                    SetExclusive(false);
                    if (wasExclusive)
                        EmergencyReleaseRequested?.Invoke();
                    return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
                }

                if (_exclusive && !IsLoopbackControllerKeyboardTarget())
                    return 1;
            }
        }
        catch
        {
            // A hook callback must never destabilise the Host process.
        }

        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private void UpdatePhysicalButtonState(uint message, uint mouseData)
    {
        uint button;
        var down = message is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN;
        var up = message is WM_LBUTTONUP or WM_RBUTTONUP or WM_MBUTTONUP or WM_XBUTTONUP;
        if (!down && !up)
            return;

        switch (message)
        {
            case WM_LBUTTONDOWN or WM_LBUTTONUP:
                button = 0;
                break;
            case WM_RBUTTONDOWN or WM_RBUTTONUP:
                button = 1;
                break;
            case WM_MBUTTONDOWN or WM_MBUTTONUP:
                button = 2;
                break;
            case WM_XBUTTONDOWN or WM_XBUTTONUP:
                var xButton = (mouseData >> 16) & 0xFFFF;
                button = xButton == XBUTTON2 ? 4u : 3u;
                break;
            default:
                return;
        }

        lock (_stateLock)
        {
            if (down)
                _physicalButtonsDown.Add(button);
            else
                _physicalButtonsDown.Remove(button);
        }
    }

    private void ReportPointer(POINT point, DateTimeOffset now, bool force)
    {
        var ticks = Stopwatch.GetTimestamp();
        if (!force && Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastPointerReportTicks), ticks) < PointerReportInterval)
            return;

        Interlocked.Exchange(ref _lastPointerReportTicks, ticks);

        var monitor = Volatile.Read(ref _captureMonitor);
        if (!TryNormalizePoint(point.X, point.Y, monitor, out var normalizedX, out var normalizedY, out var visible))
            return;

        var sample = new HostPhysicalPointerSample(normalizedX, normalizedY, visible, now);
        _lastSample = sample;

        try
        {
            PhysicalPointerMoved?.Invoke(sample);
        }
        catch
        {
            // Cursor telemetry is best effort and must not break the hook chain.
        }
    }

    private void RaisePhysicalActivity()
    {
        var ticks = Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastActivityReportTicks), ticks) < ActivityReportInterval)
            return;

        Interlocked.Exchange(ref _lastActivityReportTicks, ticks);
        try
        {
            PhysicalActivity?.Invoke(DateTimeOffset.UtcNow);
        }
        catch
        {
            // Activity notification is best effort.
        }
    }

    private void ReleasePhysicalInputsLocked()
    {
        var buttons = _physicalButtonsDown.ToArray();
        var keys = _physicalKeysDown.ToArray();
        _physicalButtonsDown.Clear();
        _physicalKeysDown.Clear();

        foreach (var button in buttons)
        {
            try
            {
                SendMouseButtonUp(button);
            }
            catch
            {
                // Best effort safe release.
            }
        }

        foreach (var key in keys)
        {
            try
            {
                SendKeyUp(key);
            }
            catch
            {
                // Best effort safe release.
            }
        }
    }

    private static void SendMouseButtonUp(uint button)
    {
        var flags = button switch
        {
            0 => MOUSEEVENTF_LEFTUP,
            1 => MOUSEEVENTF_RIGHTUP,
            2 => MOUSEEVENTF_MIDDLEUP,
            3 => MOUSEEVENTF_XUP,
            4 => MOUSEEVENTF_XUP,
            _ => 0u
        };
        if (flags == 0)
            return;

        var input = new INPUT
        {
            Type = INPUT_MOUSE,
            Union = new INPUTUNION
            {
                Mouse = new MOUSEINPUT
                {
                    MouseData = button == 4 ? XBUTTON2 : button == 3 ? XBUTTON1 : 0,
                    Flags = flags
                }
            }
        };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static void SendKeyUp(ushort virtualKey)
    {
        var input = new INPUT
        {
            Type = INPUT_KEYBOARD,
            Union = new INPUTUNION
            {
                Keyboard = new KEYBDINPUT
                {
                    VirtualKey = virtualKey,
                    Flags = KEYEVENTF_KEYUP
                }
            }
        };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            SetExclusive(false);
        }
        catch
        {
        }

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
            _thread.Join(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }

        _ready.Dispose();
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

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public INPUTUNION Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)]
        public MOUSEINPUT Mouse;
        [FieldOffset(0)]
        public KEYBDINPUT Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    private bool IsLoopbackControllerMouseTarget(POINT pt)
    {
        if (_loopbackControllerPid is not int controllerPid)
            return false;

        var hwnd = WindowFromPoint(pt);
        if (hwnd != IntPtr.Zero)
        {
            _ = GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == unchecked((uint)controllerPid))
                return true;
        }

        return IsLoopbackControllerKeyboardTarget();
    }

    private bool IsLoopbackControllerKeyboardTarget()
    {
        if (_loopbackControllerPid is not int controllerPid)
            return false;

        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero)
            return false;

        _ = GetWindowThreadProcessId(fg, out var pid);
        return pid == unchecked((uint)controllerPid);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    private static bool IsDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG message, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG message, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint removeMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG message);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint idThread, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint numberOfInputs, [In] INPUT[] inputs, int sizeOfInputStructure);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
