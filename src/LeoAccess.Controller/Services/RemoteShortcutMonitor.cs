using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LeoAccess.Windows;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Control-mode and emergency-release shortcut monitor running on a dedicated non-UI STA thread.
///
/// Key safety properties:
/// 1. Tracks physical Alt/Ctrl/Shift keydowns directly from raw non-injected WH_KEYBOARD_LL events
///    so suppressed modifiers (whose GetAsyncKeyState() stays 0 under Windows) never break Alt+X.
/// 2. While Exclusive Control is active, registers Win32 RegisterHotKey backups AND matches Alt+X,
///    the configured shortcut, and Ctrl+Alt+Shift+Esc GLOBALLY regardless of foreground window.
/// 3. Emergency release NEVER depends on the WPF UI thread or SignalR: it immediately triggers the
///    local Windows named EmergencyReleaseSignal (<1 ms loopback/local Host release) and invokes
///    EmergencyReleaseRequested on the ThreadPool.
/// 4. While in Shared mode, only reacts when a Leo Access window owns the foreground and respects a
///    post-emergency anti-bounce cooldown so releasing Exclusive can never accidentally re-enter it.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RemoteShortcutMonitor : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_HOTKEY = 0x0312;
    private const uint WM_SYNC_HOTKEYS = 0x8001; // WM_APP + 1
    private const uint LLKHF_ALTDOWN = 0x00000020;
    private const uint LLKHF_INJECTED = 0x00000010;
    private const uint LLKHF_UP = 0x00000080;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;

    private const int HotKeyIdAltX = 0x4341;
    private const int HotKeyIdCtrlAltShiftEsc = 0x4342;
    private const int HotKeyIdCustom = 0x4343;

    private static readonly TimeSpan ToggleDebounce = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan PostEmergencyCooldown = TimeSpan.FromMilliseconds(700);

    private readonly LowLevelKeyboardProc _keyboardProc;
    private readonly string? _emergencySignalChannelName;
    private readonly ManualResetEventSlim _ready = new(false);
    private volatile string _modeShortcutText;
    private volatile string _disconnectShortcutText = "Alt+D";
    private volatile string _privacyModeShortcutText = "Alt+P";
    private volatile string _audioToggleShortcutText = "Alt+A";
    private volatile string _microphoneToggleShortcutText = "Alt+V";
    private volatile string _cameraToggleShortcutText = "Alt+C";
    private volatile bool _remoteScreenActive;
    private volatile bool _shortcutRecordingActive;
    private volatile bool _minimizedMode;
    private IntPtr[] _floatingWindowHandles = [];
    private Thread? _thread;
    private IntPtr _hook;
    private int _threadId;
    private int _disposed;
    private long _lastTriggerTicks;
    private long _lastEmergencyReleaseTicks;
    private volatile bool _enabled;
    private volatile bool _exclusiveModeActive;
    private bool _registeredAltXHotKey;
    private bool _registeredFallbackHotKey;
    private bool _registeredCustomHotKey;

    // Direct physical modifier tracking (unaffected by downstream WH_KEYBOARD_LL suppression).
    private volatile bool _physAltLeft;
    private volatile bool _physAltRight;
    private volatile bool _physCtrlLeft;
    private volatile bool _physCtrlRight;
    private volatile bool _physShiftLeft;
    private volatile bool _physShiftRight;
    private volatile bool _physWinLeft;
    private volatile bool _physWinRight;
    private volatile bool _captureRemoteKeys;

    public RemoteShortcutMonitor(string modeShortcut, string? emergencySignalChannelName = null)
    {
        _modeShortcutText = NormalizeShortcut(modeShortcut);
        _emergencySignalChannelName = emergencySignalChannelName;
        _keyboardProc = KeyboardHookCallback;
    }

    /// <summary>Fired (on ThreadPool) when user presses the control-mode shortcut in Shared mode.</summary>
    public event Action? ToggleModeRequested;

    /// <summary>
    /// Fired directly on ThreadPool (never blocked on WPF UI thread) when user presses Alt+X,
    /// the configured shortcut, or Ctrl+Alt+Shift+Esc while Exclusive Control is active.
    /// </summary>
    public event Action<string>? EmergencyReleaseRequested;

    /// <summary>Fired globally while a remote session is active when Alt+D is pressed.</summary>
    public event Action? DisconnectRequested;

    public event Action? PrivacyToggleRequested;
    public event Action? AudioToggleRequested;
    public event Action? MicrophoneToggleRequested;
    public event Action? CameraToggleRequested;

    /// <summary>
    /// Fired for physical Windows-key combinations (and Alt+Tab / Alt+F4) while remote keyboard
    /// capture is armed. The event is raised on the hook thread and the key is suppressed locally.
    /// </summary>
    public event Action<int, bool>? RemoteKeyCaptured;

    public bool IsRunning => _thread is { IsAlive: true } && _hook != IntPtr.Zero;

    public bool IsExclusiveModeActive => _exclusiveModeActive;

    public bool IsEmergencyHotKeyRegistered =>
        _registeredAltXHotKey || _registeredFallbackHotKey || _registeredCustomHotKey;

    internal bool HasTrackedModifiers =>
        _physAltLeft || _physAltRight || _physCtrlLeft || _physCtrlRight
        || _physShiftLeft || _physShiftRight || _physWinLeft || _physWinRight;

    public void SetCaptureRemoteKeys(bool capture)
    {
        _captureRemoteKeys = capture;
        if (capture)
            Start();
    }

    public string CurrentShortcut => _modeShortcutText;

    /// <summary>
    /// Remote shortcuts (mode toggle and disconnect) only fire while the Remote Screen
    /// or its detached viewer owns the interaction. Settings/Files/Connections are excluded.
    /// </summary>
    public void SetRemoteScreenActive(bool active) => _remoteScreenActive = active;

    /// <summary>
    /// While a shortcut field is being recorded, never intercept the keys being typed.
    /// </summary>
    public void SetShortcutRecordingActive(bool active) => _shortcutRecordingActive = active;

    public bool IsRemoteScreenActive => _remoteScreenActive;

    internal bool IsShortcutRecordingActive => _shortcutRecordingActive;

    public void UpdateShortcut(string modeShortcut)
    {
        _modeShortcutText = NormalizeShortcut(modeShortcut);
        PostSyncHotKeys();
    }

    public void UpdateDisconnectShortcut(string disconnectShortcut)
    {
        _disconnectShortcutText = NormalizeShortcut(disconnectShortcut, "Alt+D");
        PostSyncHotKeys();
    }

    public void UpdateRemoteShortcuts(
        string privacyShortcut,
        string audioShortcut,
        string microphoneShortcut,
        string cameraShortcut)
    {
        _privacyModeShortcutText = NormalizeShortcut(privacyShortcut, "Alt+P");
        _audioToggleShortcutText = NormalizeShortcut(audioShortcut, "Alt+A");
        _microphoneToggleShortcutText = NormalizeShortcut(microphoneShortcut, "Alt+V");
        _cameraToggleShortcutText = NormalizeShortcut(cameraShortcut, "Alt+C");
        PostSyncHotKeys();
    }

    /// <summary>
    /// While the Controller is minimised, every non-emergency shortcut is scoped to the
    /// floating remote viewer and camera window under the physical cursor. Moving the
    /// mouse away restores those keys to the foreground application.
    /// </summary>
    public void SetMinimizedMode(bool isMinimized, params IntPtr[] floatingWindowHandles)
    {
        _minimizedMode = isMinimized;
        _floatingWindowHandles = isMinimized
            ? (floatingWindowHandles ?? []).Where(handle => handle != IntPtr.Zero).Distinct().ToArray()
            : [];
    }

    internal static bool PointInsideBounds(int left, int top, int right, int bottom, int x, int y) =>
        x >= left && x < right && y >= top && y < bottom;

    private bool IsCursorOverFloatingWindows()
    {
        if (!_minimizedMode)
            return true;
        if (_floatingWindowHandles.Length == 0 || !GetCursorPos(out var point))
            return false;

        foreach (var handle in _floatingWindowHandles)
        {
            if (!IsWindowVisible(handle) || !GetWindowRect(handle, out var rect))
                continue;
            if (PointInsideBounds(rect.Left, rect.Top, rect.Right, rect.Bottom, point.X, point.Y))
                return true;
        }
        return false;
    }

    public static bool TryValidateShortcut(string? shortcut, out string normalized, out string error) =>
        ControlShortcutParser.TryValidate(shortcut, out normalized, out error);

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
        out string error) =>
        ControlShortcutParser.TryFormat(virtualKey, alt, ctrl, shift, out shortcut, out error);

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (enabled)
        {
            Start();
            PostSyncHotKeys();
        }
        else
        {
            _exclusiveModeActive = false;
            ClearTrackedModifiers();
            Stop();
        }
    }

    /// <summary>
    /// Arms or disarms global emergency-release mode. While active, Alt+X, the configured shortcut,
    /// and Ctrl+Alt+Shift+Esc are honoured globally regardless of foreground window and backed by
    /// Win32 RegisterHotKey.
    /// </summary>
    public void SetExclusiveMode(bool exclusiveActive)
    {
        _exclusiveModeActive = exclusiveActive;
        if (exclusiveActive && !_enabled)
        {
            _enabled = true;
            Start();
        }

        PostSyncHotKeys();
    }

    /// <summary>
    /// Deterministic test seam executing the exact physical-key tracking and emergency/toggle
    /// dispatch logic used by WH_KEYBOARD_LL.
    /// </summary>
    internal bool ProcessPhysicalKeyForTest(int vkCode, bool isKeyDown, uint flags = 0, bool? isForegroundOverride = null) =>
        HandlePhysicalKeyEvent(vkCode, isKeyDown, flags, isForegroundOverride);

    internal bool PostEmergencyHotKeyForTest()
    {
        var threadId = Volatile.Read(ref _threadId);
        return threadId != 0
            && PostThreadMessage(unchecked((uint)threadId), WM_HOTKEY, new IntPtr(HotKeyIdAltX), IntPtr.Zero);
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

    private void PostSyncHotKeys()
    {
        var threadId = Volatile.Read(ref _threadId);
        if (threadId == 0)
            return;

        try
        {
            PostThreadMessage(unchecked((uint)threadId), WM_SYNC_HOTKEYS, IntPtr.Zero, IntPtr.Zero);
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
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
            _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, GetModuleHandle(null), 0);
            SyncEmergencyHotKeysOnHookThread();
            _ready.Set();
            if (_hook == IntPtr.Zero && !_exclusiveModeActive)
                return;

            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                if (message.message == WM_SYNC_HOTKEYS)
                {
                    SyncEmergencyHotKeysOnHookThread();
                    continue;
                }

                if (message.message == WM_HOTKEY)
                {
                    var hotKeyId = message.wParam.ToUInt64();
                    if (_exclusiveModeActive && hotKeyId is HotKeyIdAltX or HotKeyIdCtrlAltShiftEsc or HotKeyIdCustom)
                    {
                        var label = hotKeyId switch
                        {
                            HotKeyIdAltX => "Alt+X",
                            HotKeyIdCtrlAltShiftEsc => "Ctrl+Alt+Shift+Esc",
                            _ => _modeShortcutText
                        };
                        TriggerEmergencyReleaseImmediate($"Emergency hotkey ({label}) pressed.");
                        SyncEmergencyHotKeysOnHookThread();
                    }
                    continue;
                }

                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        finally
        {
            UnregisterEmergencyHotKeysOnHookThread();
            _ready.Set();
            if (_hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
            }

            _threadId = 0;
        }
    }

    private void SyncEmergencyHotKeysOnHookThread()
    {
        UnregisterEmergencyHotKeysOnHookThread();
        if (!_exclusiveModeActive || Volatile.Read(ref _disposed) != 0)
            return;

        _registeredAltXHotKey = RegisterHotKey(
            IntPtr.Zero,
            HotKeyIdAltX,
            MOD_ALT | MOD_NOREPEAT,
            (uint)ControlShortcutParser.VkX);

        _registeredFallbackHotKey = RegisterHotKey(
            IntPtr.Zero,
            HotKeyIdCtrlAltShiftEsc,
            MOD_CONTROL | MOD_ALT | MOD_SHIFT | MOD_NOREPEAT,
            (uint)ControlShortcutParser.VkEscape);

        if (ControlShortcutParser.TryParse(_modeShortcutText, out var parsed))
        {
            var isAltX = parsed.VirtualKey == ControlShortcutParser.VkX && parsed.Alt && !parsed.Ctrl && !parsed.Shift;
            var isFallback = parsed.VirtualKey == ControlShortcutParser.VkEscape && parsed.Alt && parsed.Ctrl && parsed.Shift;
            if (!isAltX && !isFallback)
            {
                uint mods = MOD_NOREPEAT;
                if (parsed.Alt) mods |= MOD_ALT;
                if (parsed.Ctrl) mods |= MOD_CONTROL;
                if (parsed.Shift) mods |= MOD_SHIFT;
                _registeredCustomHotKey = RegisterHotKey(IntPtr.Zero, HotKeyIdCustom, mods, (uint)parsed.VirtualKey);
            }
        }
    }

    private void UnregisterEmergencyHotKeysOnHookThread()
    {
        if (_registeredAltXHotKey)
        {
            try { UnregisterHotKey(IntPtr.Zero, HotKeyIdAltX); } catch { }
            _registeredAltXHotKey = false;
        }
        if (_registeredFallbackHotKey)
        {
            try { UnregisterHotKey(IntPtr.Zero, HotKeyIdCtrlAltShiftEsc); } catch { }
            _registeredFallbackHotKey = false;
        }
        if (_registeredCustomHotKey)
        {
            try { UnregisterHotKey(IntPtr.Zero, HotKeyIdCustom); } catch { }
            _registeredCustomHotKey = false;
        }
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0)
            return CallNextHookEx(_hook, nCode, wParam, lParam);

        try
        {
            var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if ((data.flags & LLKHF_INJECTED) != 0)
                return CallNextHookEx(_hook, nCode, wParam, lParam);

            var isKeyDown = (data.flags & LLKHF_UP) == 0;
            var handled = HandlePhysicalKeyEvent(
                unchecked((int)data.vkCode),
                isKeyDown,
                data.flags,
                isForegroundOverride: null);

            if (handled)
                return new IntPtr(1);
        }
        catch
        {
            // Never destabilise the keyboard hook chain.
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private bool HandlePhysicalKeyEvent(int vk, bool isKeyDown, uint flags, bool? isForegroundOverride)
    {
        // Always update physical modifier tracking FIRST — even before checking foreground/enabled
        // and even when downstream hooks swallow modifier keydowns!
        UpdateTrackedModifier(vk, isKeyDown);

        var win = _physWinLeft || _physWinRight || IsDown(0x5B) || IsDown(0x5C);
        var altNow = _physAltLeft || _physAltRight || IsDown(ControlShortcutParser.VkMenu);
        if (_captureRemoteKeys && (isForegroundOverride ?? IsForegroundLeoAccess())
            && (win || vk is 0x5B or 0x5C || (altNow && vk is 0x09 or 0x73)))
        {
            try { RemoteKeyCaptured?.Invoke(vk, isKeyDown); } catch { }
            return true;
        }

        if (!isKeyDown)
            return false;

        if (!_enabled && !_exclusiveModeActive)
            return false;

        // In minimised mode the cursor must be physically over one of our floating
        // windows. Outside those bounds every normal shortcut belongs to the app below.
        var minimizedHover = IsCursorOverFloatingWindows();
        if (_minimizedMode && !minimizedHover && !_exclusiveModeActive)
            return false;

        var alt = _physAltLeft || _physAltRight || (flags & LLKHF_ALTDOWN) != 0 || IsDown(ControlShortcutParser.VkMenu);
        var ctrl = _physCtrlLeft || _physCtrlRight || IsDown(ControlShortcutParser.VkControl);
        var shift = _physShiftLeft || _physShiftRight || IsDown(ControlShortcutParser.VkShift);

        var disconnectScope = _minimizedMode
            ? minimizedHover
            : (_remoteScreenActive && IsForegroundLeoAccess()) || _exclusiveModeActive;
        if (!_shortcutRecordingActive
            && disconnectScope
            && ControlShortcutParser.Matches(_disconnectShortcutText, vk, alt, ctrl, shift))
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { DisconnectRequested?.Invoke(); } catch { }
            });
            return true;
        }

        // Emergency escape path when Exclusive Control is active: works GLOBALLY regardless of
        // foreground window and NEVER blocks on the WPF UI thread or SignalR.
        if (_exclusiveModeActive)
        {
            string? matchedEmergency = null;
            if (vk == ControlShortcutParser.VkX && alt && !ctrl && !shift)
                matchedEmergency = "Alt+X";
            else if (vk == ControlShortcutParser.VkEscape && ctrl && alt && shift)
                matchedEmergency = "Ctrl+Alt+Shift+Esc";
            else if (ControlShortcutParser.Matches(_modeShortcutText, vk, alt, ctrl, shift))
                matchedEmergency = _modeShortcutText;

            if (matchedEmergency is not null)
            {
                TriggerEmergencyReleaseImmediate($"Emergency shortcut ({matchedEmergency}) pressed.");
                PostSyncHotKeys();
                return true;
            }

            return false;
        }

        // Normal shortcuts require Leo Access in the foreground. While minimised the
        // floating viewer under the cursor replaces the foreground requirement.
        var isForeground = isForegroundOverride ?? IsForegroundLeoAccess();
        var interactionAllowed = _minimizedMode ? minimizedHover : isForeground;
        if (!_enabled || !interactionAllowed || !_remoteScreenActive || _shortcutRecordingActive)
            return false;

        void QueueShortcut(Action? handler)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { handler?.Invoke(); } catch { }
            });
        }

        if (ControlShortcutParser.Matches(_privacyModeShortcutText, vk, alt, ctrl, shift))
        {
            QueueShortcut(PrivacyToggleRequested);
            return true;
        }
        if (ControlShortcutParser.Matches(_audioToggleShortcutText, vk, alt, ctrl, shift))
        {
            QueueShortcut(AudioToggleRequested);
            return true;
        }
        if (ControlShortcutParser.Matches(_microphoneToggleShortcutText, vk, alt, ctrl, shift))
        {
            QueueShortcut(MicrophoneToggleRequested);
            return true;
        }
        if (ControlShortcutParser.Matches(_cameraToggleShortcutText, vk, alt, ctrl, shift))
        {
            QueueShortcut(CameraToggleRequested);
            return true;
        }

        if (!ControlShortcutParser.Matches(_modeShortcutText, vk, alt, ctrl, shift))
            return false;

        var now = Stopwatch.GetTimestamp();
        var lastEmergency = Interlocked.Read(ref _lastEmergencyReleaseTicks);
        if (lastEmergency != 0 && Stopwatch.GetElapsedTime(lastEmergency, now) < PostEmergencyCooldown)
            return true;

        var lastTrigger = Interlocked.Read(ref _lastTriggerTicks);
        if (lastTrigger != 0 && Stopwatch.GetElapsedTime(lastTrigger, now) < ToggleDebounce)
            return true;

        Interlocked.Exchange(ref _lastTriggerTicks, now);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { ToggleModeRequested?.Invoke(); } catch { }
        });
        return true;
    }

    private void TriggerEmergencyReleaseImmediate(string reason)
    {
        var now = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref _lastEmergencyReleaseTicks, now);
        Interlocked.Exchange(ref _lastTriggerTicks, now);
        _exclusiveModeActive = false;

        // 1. Immediate out-of-band local Windows release signal (<1 ms, zero SignalR / UI thread dependency).
        EmergencyReleaseSignal.Trigger(_emergencySignalChannelName);

        // 2. Dispatch non-UI emergency release notification on ThreadPool.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { EmergencyReleaseRequested?.Invoke(reason); } catch { }
        });
    }

    private void UpdateTrackedModifier(int vk, bool isKeyDown)
    {
        switch (vk)
        {
            case ControlShortcutParser.VkLMenu:
                _physAltLeft = isKeyDown;
                break;
            case ControlShortcutParser.VkRMenu:
                _physAltRight = isKeyDown;
                break;
            case ControlShortcutParser.VkMenu:
                _physAltLeft = isKeyDown;
                if (!isKeyDown) _physAltRight = false;
                break;
            case ControlShortcutParser.VkLControl:
                _physCtrlLeft = isKeyDown;
                break;
            case ControlShortcutParser.VkRControl:
                _physCtrlRight = isKeyDown;
                break;
            case ControlShortcutParser.VkControl:
                _physCtrlLeft = isKeyDown;
                if (!isKeyDown) _physCtrlRight = false;
                break;
            case ControlShortcutParser.VkLShift:
                _physShiftLeft = isKeyDown;
                break;
            case ControlShortcutParser.VkRShift:
                _physShiftRight = isKeyDown;
                break;
            case ControlShortcutParser.VkShift:
                _physShiftLeft = isKeyDown;
                if (!isKeyDown) _physShiftRight = false;
                break;
            case 0x5B:
                _physWinLeft = isKeyDown;
                break;
            case 0x5C:
                _physWinRight = isKeyDown;
                break;
        }
    }

    private void ClearTrackedModifiers()
    {
        _physAltLeft = false;
        _physAltRight = false;
        _physCtrlLeft = false;
        _physCtrlRight = false;
        _physShiftLeft = false;
        _physShiftRight = false;
        _physWinLeft = false;
        _physWinRight = false;
    }

    private static string NormalizeShortcut(string? shortcut, string fallback = ControlShortcutParser.DefaultControlShortcut) =>
        ControlShortcutParser.TryParse(shortcut, out _)
            ? shortcut!.Trim()
            : fallback;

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
        _exclusiveModeActive = false;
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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG message, IntPtr hWnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG message, IntPtr hWnd, uint min, uint max, uint removeMsg);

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
