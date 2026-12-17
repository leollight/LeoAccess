using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LeoAccess.Media;
using LeoAccess.Windows;

namespace LeoAccess.Host.Agent;

/// <summary>
/// One physical pointer sample read from the Windows low-level mouse hook or cursor query.
/// Coordinates are normalized against the monitor that is being captured, not the whole virtual desktop.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed record HostPhysicalPointerSample(
    double NormalizedX,
    double NormalizedY,
    bool Visible,
    DateTimeOffset CapturedAtUtc);

/// <summary>
/// Fail-safe, source-aware Host input authority.
///
/// Safety guarantees:
/// 1. Suppression hooks (WH_MOUSE_LL and WH_KEYBOARD_LL) are installed ONLY while Exclusive Control
///    is active and are unhooked immediately upon release, disconnect, timeout, or disposal.
/// 2. Physical modifier keys (Alt, Ctrl, Shift) are tracked directly from raw non-injected hook
///    events BEFORE any suppression return, so suppressed modifiers never blind emergency shortcuts
///    (fixing the Win32 GetAsyncKeyState() suppressed-modifier defect).
/// 3. Local emergency release works independently of SignalR, the backend, the remote session, and
///    the Controller UI thread via three independent mechanisms:
///      - WH_KEYBOARD_LL detection of Alt+X, configured emergency shortcut, and Ctrl+Alt+Shift+Esc
///        regardless of foreground window;
///      - Win32 RegisterHotKey (WM_HOTKEY) backup on the dedicated hook thread;
///      - Per-user Windows named EventWaitHandle (EmergencyReleaseSignal) for sub-millisecond local
///        signalling from the Controller's non-UI thread.
/// 4. An independent fail-safe lease watchdog thread (sharing zero locks with SignalR or policy
///    handlers) automatically restores local input and unhooks all hooks when the control lease
///    expires without heartbeat renewal OR when the loopback Controller PID exits/crashes.
/// 5. All release, cleanup, and disposal paths are strictly idempotent.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HostInputMonitor : IDisposable
{
    // The Controller renews every 4 seconds. Keep a generous margin so a busy UI thread,
    // a relay hiccup, or a single dropped heartbeat cannot silently drop Exclusive Control.
    public static readonly TimeSpan DefaultExclusiveLeaseDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WatchdogPollInterval = TimeSpan.FromMilliseconds(200);

    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;

    private const uint LLMHF_INJECTED = 0x00000001;
    private const uint LLMHF_LOWER_IL_INJECTED = 0x00000002;
    private const uint LLKHF_ALTDOWN = 0x00000020;
    private const uint LLKHF_INJECTED = 0x00000010;
    private const uint LLKHF_UP = 0x00000080;

    private const uint WM_QUIT = 0x0012;
    private const uint WM_HOTKEY = 0x0312;
    private const uint WM_SYNC_EXCLUSIVE = 0x8001; // WM_APP + 1
    private const uint WM_REFRESH_HOTKEYS = 0x8002; // WM_APP + 2

    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_MBUTTONDOWN = 0x0207;
    private const uint WM_MBUTTONUP = 0x0208;
    private const uint WM_XBUTTONDOWN = 0x020B;
    private const uint WM_XBUTTONUP = 0x020C;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;

    private const int HotKeyIdAltX = 0x4C41;
    private const int HotKeyIdCtrlAltShiftEsc = 0x4C42;
    private const int HotKeyIdCustom = 0x4C43;

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_XUP = 0x0100;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    private const uint XBUTTON1 = 0x0001;
    private const uint XBUTTON2 = 0x0002;

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint STILL_ACTIVE = 259;

    private static readonly TimeSpan PointerReportInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan ActivityReportInterval = TimeSpan.FromMilliseconds(250);

    private readonly LowLevelMouseProc _mouseProc;
    private readonly LowLevelKeyboardProc _keyboardProc;
    private readonly Thread _hookThread;
    private readonly Thread _watchdogThread;
    private readonly IDisposable? _emergencySignalListener;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly ManualResetEventSlim _syncCompleted = new(true);
    private readonly ManualResetEvent _stopWatchdog = new(false);
    private readonly object _stateLock = new();
    private readonly HashSet<ushort> _physicalKeysDown = [];
    private readonly HashSet<uint> _physicalButtonsDown = [];
    private readonly int? _loopbackControllerPid;
    private readonly TimeSpan _defaultLeaseDuration;
    private readonly EventHandler _processExitHandler;

    private MonitorInfo _captureMonitor;
    private volatile string _emergencyShortcut;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private IntPtr _moduleHandle;
    private int _hookThreadId;
    private int _installed;
    private int _suppressionHooksActive;
    private int _hotKeyRegistered;
    private bool _registeredAltXHotKey;
    private bool _registeredFallbackHotKey;
    private bool _registeredCustomHotKey;
    private int _disposed;
    private int _desiredExclusive;
    private volatile bool _exclusive;
    private long _syncRequestedGeneration;
    private long _syncAppliedGeneration;
    private long _leaseExpiryTicks;
    private long _lastPointerReportTicks;
    private long _lastActivityReportTicks;
    private HostPhysicalPointerSample? _lastSample;

    // Raw non-injected physical modifier tracking updated BEFORE any hook suppression return.
    private volatile bool _physAltLeft;
    private volatile bool _physAltRight;
    private volatile bool _physCtrlLeft;
    private volatile bool _physCtrlRight;
    private volatile bool _physShiftLeft;
    private volatile bool _physShiftRight;

    public HostInputMonitor(
        MonitorInfo captureMonitor,
        int? loopbackControllerPid = null,
        string? emergencyShortcut = null,
        TimeSpan? exclusiveLeaseDuration = null,
        string? emergencySignalChannelName = null)
    {
        ArgumentNullException.ThrowIfNull(captureMonitor);
        _captureMonitor = captureMonitor;
        _loopbackControllerPid = loopbackControllerPid is > 0 ? loopbackControllerPid : null;
        _emergencyShortcut = NormalizeShortcut(emergencyShortcut);
        _defaultLeaseDuration = exclusiveLeaseDuration is { TotalMilliseconds: >= 200 }
            ? exclusiveLeaseDuration.Value
            : DefaultExclusiveLeaseDuration;

        _mouseProc = MouseHookCallback;
        _keyboardProc = KeyboardHookCallback;

        _hookThread = new Thread(HookThreadMain)
        {
            IsBackground = true,
            Name = "LeoAccess.HostInputHook"
        };
        _hookThread.SetApartmentState(ApartmentState.STA);
        _hookThread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));

        _watchdogThread = new Thread(WatchdogThreadMain)
        {
            IsBackground = true,
            Name = "LeoAccess.HostInputWatchdog"
        };
        _watchdogThread.Start();

        try
        {
            _emergencySignalListener = EmergencyReleaseSignal.StartListener(
                () => TriggerEmergencyRelease("Local Windows emergency release signal received."),
                emergencySignalChannelName);
        }
        catch
        {
            _emergencySignalListener = null;
        }

        _processExitHandler = (_, _) =>
        {
            try
            {
                SetExclusive(false);
            }
            catch
            {
            }
        };
        AppDomain.CurrentDomain.ProcessExit += _processExitHandler;
    }

    /// <summary>True when low-level hooks were verified installable on this desktop.</summary>
    public bool IsInstalled => Volatile.Read(ref _installed) == 1;

    /// <summary>True when Exclusive Control input suppression is currently active.</summary>
    public bool IsExclusive => _exclusive;

    /// <summary>True when WH_MOUSE_LL and WH_KEYBOARD_LL suppression hooks are currently installed.</summary>
    public bool AreSuppressionHooksActive => Volatile.Read(ref _suppressionHooksActive) == 1;

    /// <summary>True when at least one Win32 RegisterHotKey backup is currently active on the hook thread.</summary>
    public bool IsEmergencyHotKeyRegistered => Volatile.Read(ref _hotKeyRegistered) == 1;

    public string EmergencyShortcut => _emergencyShortcut;

    public HostPhysicalPointerSample? LastSample => _lastSample;

    /// <summary>Reads the current pointer as a physical sample without requiring an active hook.</summary>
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

    /// <summary>Fired asynchronously on ThreadPool when any local emergency release triggers.</summary>
    public event Action? EmergencyReleaseRequested;

    /// <summary>Fired asynchronously on ThreadPool with the specific emergency-release reason.</summary>
    public event Action<string>? EmergencyReleaseWithReason;

    /// <summary>Fired asynchronously on ThreadPool when the independent lease/PID watchdog restores input.</summary>
    public event Action<string>? LeaseExpired;

    /// <summary>Points normalization at the monitor that the WebRTC capture is sending.</summary>
    public void UpdateCaptureMonitor(MonitorInfo captureMonitor)
    {
        ArgumentNullException.ThrowIfNull(captureMonitor);
        Interlocked.Exchange(ref _captureMonitor, captureMonitor);
    }

    /// <summary>Updates the configured emergency release shortcut (Alt+X and Ctrl+Alt+Shift+Esc remain active too).</summary>
    public void SetEmergencyShortcut(string? shortcut)
    {
        var normalized = NormalizeShortcut(shortcut);
        if (string.Equals(_emergencyShortcut, normalized, StringComparison.OrdinalIgnoreCase))
            return;

        _emergencyShortcut = normalized;
        var threadId = Volatile.Read(ref _hookThreadId);
        if (threadId != 0 && _exclusive)
        {
            try
            {
                PostThreadMessage(unchecked((uint)threadId), WM_REFRESH_HOTKEYS, IntPtr.Zero, IntPtr.Zero);
            }
            catch
            {
            }
        }
    }

    /// <summary>Renews the fail-safe Exclusive Control lease while Exclusive Control is active.</summary>
    public void RenewLease(TimeSpan? leaseDuration = null)
    {
        if (!_exclusive || Volatile.Read(ref _desiredExclusive) == 0 || Volatile.Read(ref _disposed) != 0)
            return;

        ArmLease(leaseDuration ?? _defaultLeaseDuration);
    }

    /// <summary>
    /// Enables or disables suppression of physical Host input. Entering Exclusive installs the
    /// suppression hooks and arms the fail-safe lease; disabling immediately clears suppression and
    /// unhooks all low-level mouse/keyboard hooks and hotkeys. Strictly idempotent.
    /// </summary>
    public void SetExclusive(bool exclusive) => SetExclusive(exclusive, leaseDuration: null);

    public bool SetExclusive(bool exclusive, TimeSpan? leaseDuration)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        if (!exclusive)
        {
            ForceReleaseLocal(fromHookCallback: IsOnHookThread());
            return false;
        }

        if (!IsInstalled)
            return false;

        // If loopback Controller PID already exited, refuse to enter Exclusive Control!
        if (_loopbackControllerPid is int pid && !IsProcessAlive(pid))
            return false;

        // If already Exclusive and hooks are active, just renew the lease cleanly.
        if (_exclusive && AreSuppressionHooksActive && Volatile.Read(ref _desiredExclusive) == 1)
        {
            ArmLease(leaseDuration ?? _defaultLeaseDuration);
            return true;
        }

        ArmLease(leaseDuration ?? _defaultLeaseDuration);
        Volatile.Write(ref _desiredExclusive, 1);
        RequestHookSyncAndWait(fromHookCallback: IsOnHookThread(), timeoutMs: 2000);
        return _exclusive && AreSuppressionHooksActive;
    }

    /// <summary>
    /// Immediately restores normal local input and unhooks all suppression hooks without waiting on
    /// SignalR, the backend, or any UI thread. Safe to call repeatedly from any thread.
    /// </summary>
    public bool TriggerEmergencyRelease(string reason = "Emergency release triggered.")
    {
        var wasActive = _exclusive
            || Volatile.Read(ref _desiredExclusive) != 0
            || AreSuppressionHooksActive;

        ForceReleaseLocal(fromHookCallback: IsOnHookThread());

        if (wasActive)
            DispatchEmergencyReleaseAsync(reason);

        return wasActive;
    }

    /// <summary>
    /// Deterministic test seam executing the exact physical-key tracking, emergency-shortcut
    /// matching, and suppression decision used by WH_KEYBOARD_LL. Returns true if the key event
    /// was suppressed (swallowed).
    /// </summary>
    internal bool ProcessPhysicalKeyForTest(int vkCode, bool isKeyDown, uint flags = 0) =>
        HandlePhysicalKeyEvent(vkCode, isKeyDown, flags, fromHookCallback: false, out _);

    internal void ProcessPhysicalMouseButtonForTest(uint message, uint mouseData = 0) =>
        UpdatePhysicalButtonState(message, mouseData);

    internal int TrackedPhysicalKeyCount
    {
        get
        {
            lock (_stateLock)
                return _physicalKeysDown.Count;
        }
    }

    internal int TrackedPhysicalButtonCount
    {
        get
        {
            lock (_stateLock)
                return _physicalButtonsDown.Count;
        }
    }

    internal bool HasTrackedModifiers =>
        _physAltLeft || _physAltRight || _physCtrlLeft || _physCtrlRight || _physShiftLeft || _physShiftRight;

    internal bool PostEmergencyHotKeyForTest()
    {
        var threadId = Volatile.Read(ref _hookThreadId);
        return threadId != 0
            && PostThreadMessage(unchecked((uint)threadId), WM_HOTKEY, new IntPtr(HotKeyIdAltX), IntPtr.Zero);
    }

    private void ForceReleaseLocal(bool fromHookCallback)
    {
        // Lock-free atomic release first so any in-flight hook callback immediately stops suppressing.
        Volatile.Write(ref _desiredExclusive, 0);
        _exclusive = false;
        Interlocked.Exchange(ref _leaseExpiryTicks, 0);
        ClearTrackedModifiers();

        ReleasePhysicalInputsSafe();
        RequestHookSyncAndWait(fromHookCallback, timeoutMs: 1500);
    }

    private void RequestHookSyncAndWait(bool fromHookCallback, int timeoutMs)
    {
        var threadId = Volatile.Read(ref _hookThreadId);
        if (threadId == 0)
            return;

        var targetGen = Interlocked.Increment(ref _syncRequestedGeneration);
        if (!fromHookCallback)
            _syncCompleted.Reset();

        try
        {
            PostThreadMessage(unchecked((uint)threadId), WM_SYNC_EXCLUSIVE, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            return;
        }

        if (fromHookCallback)
            return;

        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * (timeoutMs / 1000.0));
        while (Interlocked.Read(ref _syncAppliedGeneration) < targetGen && Volatile.Read(ref _hookThreadId) != 0)
        {
            var remainingMs = (int)Math.Clamp(
                (deadline - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency,
                1,
                100);
            _syncCompleted.Wait(remainingMs);
            if (Stopwatch.GetTimestamp() >= deadline)
                break;
        }
    }

    private void ArmLease(TimeSpan duration)
    {
        var ticks = (long)(Stopwatch.Frequency * duration.TotalSeconds);
        Interlocked.Exchange(ref _leaseExpiryTicks, Stopwatch.GetTimestamp() + Math.Max(1, ticks));
    }

    private bool IsOnHookThread()
    {
        var threadId = Volatile.Read(ref _hookThreadId);
        return threadId != 0 && unchecked((int)GetCurrentThreadId()) == threadId;
    }

    private void HookThreadMain()
    {
        _hookThreadId = unchecked((int)GetCurrentThreadId());
        try
        {
            _moduleHandle = GetModuleHandle(null);

            // Force creation of this thread's message queue before signalling readiness so early
            // SetExclusive / Dispose messages never race the first GetMessage call.
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0);

            // Probe hook installation on startup, then immediately unhook so Shared mode leaves
            // ZERO global WH_MOUSE_LL / WH_KEYBOARD_LL hooks installed on the system.
            var probeMouse = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, _moduleHandle, 0);
            var probeKeyboard = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, _moduleHandle, 0);
            var canInstall = probeMouse != IntPtr.Zero && probeKeyboard != IntPtr.Zero;
            if (probeMouse != IntPtr.Zero)
                UnhookWindowsHookEx(probeMouse);
            if (probeKeyboard != IntPtr.Zero)
                UnhookWindowsHookEx(probeKeyboard);

            if (!canInstall)
            {
                _ready.Set();
                return;
            }

            Volatile.Write(ref _installed, 1);
            _ready.Set();

            if (GetCursorPos(out var initial))
                ReportPointer(initial, DateTimeOffset.UtcNow, force: true);

            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                if (message.message == WM_SYNC_EXCLUSIVE)
                {
                    SyncSuppressionStateOnHookThread();
                    continue;
                }

                if (message.message == WM_REFRESH_HOTKEYS)
                {
                    if (_exclusive)
                        RegisterEmergencyHotKeysOnHookThread();
                    continue;
                }

                if (message.message == WM_HOTKEY)
                {
                    var hotKeyId = message.wParam.ToUInt64();
                    if (hotKeyId is HotKeyIdAltX or HotKeyIdCtrlAltShiftEsc or HotKeyIdCustom)
                    {
                        var label = hotKeyId switch
                        {
                            HotKeyIdAltX => "Alt+X",
                            HotKeyIdCtrlAltShiftEsc => "Ctrl+Alt+Shift+Esc",
                            _ => _emergencyShortcut
                        };
                        var wasActive = _exclusive || Volatile.Read(ref _desiredExclusive) != 0 || AreSuppressionHooksActive;
                        Volatile.Write(ref _desiredExclusive, 0);
                        _exclusive = false;
                        Interlocked.Exchange(ref _leaseExpiryTicks, 0);
                        ClearTrackedModifiers();
                        DeactivateSuppressionOnHookThread();
                        ReleasePhysicalInputsSafe();
                        if (wasActive)
                            DispatchEmergencyReleaseAsync($"Emergency hotkey ({label}) pressed; local input restored.");
                    }
                    continue;
                }

                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        finally
        {
            Volatile.Write(ref _desiredExclusive, 0);
            _exclusive = false;
            DeactivateSuppressionOnHookThread();
            _ready.Set();
            _syncCompleted.Set();
            _hookThreadId = 0;
        }
    }

    private void SyncSuppressionStateOnHookThread()
    {
        var appliedGen = Interlocked.Read(ref _syncRequestedGeneration);
        try
        {
            if (Volatile.Read(ref _desiredExclusive) == 1 && Volatile.Read(ref _disposed) == 0)
            {
                ActivateSuppressionOnHookThread();
            }
            else
            {
                _exclusive = false;
                DeactivateSuppressionOnHookThread();
            }
        }
        finally
        {
            Interlocked.Exchange(ref _syncAppliedGeneration, appliedGen);
            _syncCompleted.Set();
        }
    }

    private void ActivateSuppressionOnHookThread()
    {
        if (_mouseHook == IntPtr.Zero)
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, _moduleHandle, 0);
        if (_keyboardHook == IntPtr.Zero)
            _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, _moduleHandle, 0);

        if (_mouseHook == IntPtr.Zero || _keyboardHook == IntPtr.Zero)
        {
            _exclusive = false;
            DeactivateSuppressionOnHookThread();
            return;
        }

        RegisterEmergencyHotKeysOnHookThread();
        Volatile.Write(ref _suppressionHooksActive, 1);

        // Re-check _desiredExclusive in case an emergency release raced during SetWindowsHookEx.
        if (Volatile.Read(ref _desiredExclusive) != 1 || Volatile.Read(ref _disposed) != 0)
        {
            _exclusive = false;
            DeactivateSuppressionOnHookThread();
            return;
        }

        ReleasePhysicalInputsSafe();
        _exclusive = true;
    }

    private void DeactivateSuppressionOnHookThread()
    {
        UnregisterEmergencyHotKeysOnHookThread();

        if (_mouseHook != IntPtr.Zero)
        {
            try { UnhookWindowsHookEx(_mouseHook); } catch { }
            _mouseHook = IntPtr.Zero;
        }

        if (_keyboardHook != IntPtr.Zero)
        {
            try { UnhookWindowsHookEx(_keyboardHook); } catch { }
            _keyboardHook = IntPtr.Zero;
        }

        Volatile.Write(ref _suppressionHooksActive, 0);
    }

    private void RegisterEmergencyHotKeysOnHookThread()
    {
        UnregisterEmergencyHotKeysOnHookThread();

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

        if (ControlShortcutParser.TryParse(_emergencyShortcut, out var parsed))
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

        Volatile.Write(
            ref _hotKeyRegistered,
            (_registeredAltXHotKey || _registeredFallbackHotKey || _registeredCustomHotKey) ? 1 : 0);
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

        Volatile.Write(ref _hotKeyRegistered, 0);
    }

    private void WatchdogThreadMain()
    {
        while (!_stopWatchdog.WaitOne(WatchdogPollInterval))
        {
            if (Volatile.Read(ref _disposed) != 0)
                break;

            if (!_exclusive && !AreSuppressionHooksActive)
                continue;

            // 1. Fail-safe loopback Controller crash / forced-termination check.
            if (_loopbackControllerPid is int pid && !IsProcessAlive(pid))
            {
                ForceReleaseLocal(fromHookCallback: false);
                DispatchLeaseExpiredAsync($"Loopback Controller process (PID {pid}) exited; local input restored automatically.");
                continue;
            }

            // 2. Independent monotonic lease deadline check (does not depend on SignalR or policy locks).
            var expiryTicks = Interlocked.Read(ref _leaseExpiryTicks);
            if (expiryTicks > 0 && Stopwatch.GetTimestamp() >= expiryTicks)
            {
                ForceReleaseLocal(fromHookCallback: false);
                DispatchLeaseExpiredAsync("Exclusive Control lease expired without Controller renewal; local input restored automatically.");
            }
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

                if (_exclusive && !IsLoopbackControllerMouseTarget(data.pt))
                    return new IntPtr(1);

                ReportPointer(data.pt, DateTimeOffset.UtcNow, force: false);
            }
            else
            {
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
            if (!injected)
            {
                var isKeyDown = (data.flags & LLKHF_UP) == 0;
                var suppressed = HandlePhysicalKeyEvent(
                    unchecked((int)data.vkCode),
                    isKeyDown,
                    data.flags,
                    fromHookCallback: true,
                    out _);

                if (suppressed)
                    return new IntPtr(1);
            }
        }
        catch
        {
            // A hook callback must never destabilise the Host process.
        }

        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private bool HandlePhysicalKeyEvent(
        int vkCode,
        bool isKeyDown,
        uint flags,
        bool fromHookCallback,
        out bool emergencyTriggered)
    {
        emergencyTriggered = false;
        var vk = unchecked((ushort)Math.Clamp(vkCode, 0, 0xFF));

        // Update raw physical modifier tracking FIRST — before any suppression return!
        // When WH_KEYBOARD_LL swallows a modifier keydown, Windows does not update GetAsyncKeyState().
        UpdateTrackedModifier(vk, isKeyDown);

        lock (_stateLock)
        {
            if (isKeyDown)
                _physicalKeysDown.Add(vk);
            else
                _physicalKeysDown.Remove(vk);
        }

        RaisePhysicalActivity();

        if (isKeyDown && _exclusive)
        {
            var alt = _physAltLeft || _physAltRight || (flags & LLKHF_ALTDOWN) != 0 || IsDown(ControlShortcutParser.VkMenu);
            var ctrl = _physCtrlLeft || _physCtrlRight || IsDown(ControlShortcutParser.VkControl);
            var shift = _physShiftLeft || _physShiftRight || IsDown(ControlShortcutParser.VkShift);

            string? matchedEmergency = null;
            if (vk == ControlShortcutParser.VkX && alt && !ctrl && !shift)
            {
                matchedEmergency = "Alt+X";
            }
            else if (vk == ControlShortcutParser.VkEscape && ctrl && alt && shift)
            {
                matchedEmergency = "Ctrl+Alt+Shift+Esc";
            }
            else if (ControlShortcutParser.Matches(_emergencyShortcut, vk, alt, ctrl, shift))
            {
                matchedEmergency = _emergencyShortcut;
            }

            if (matchedEmergency is not null)
            {
                emergencyTriggered = true;
                ForceReleaseLocal(fromHookCallback);
                DispatchEmergencyReleaseAsync($"Emergency shortcut ({matchedEmergency}) pressed; local input restored immediately.");
                // Swallow the release keystroke itself so it does not type into the foreground app.
                return true;
            }
        }

        return _exclusive && !IsLoopbackControllerKeyboardTarget();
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
    }

    private void DispatchEmergencyReleaseAsync(string reason)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { EmergencyReleaseWithReason?.Invoke(reason); } catch { }
            try { EmergencyReleaseRequested?.Invoke(); } catch { }
        });
    }

    private void DispatchLeaseExpiredAsync(string reason)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { LeaseExpired?.Invoke(reason); } catch { }
            try { EmergencyReleaseWithReason?.Invoke(reason); } catch { }
            try { EmergencyReleaseRequested?.Invoke(); } catch { }
        });
    }

    private static string NormalizeShortcut(string? shortcut) =>
        ControlShortcutParser.TryParse(shortcut, out _)
            ? shortcut!.Trim()
            : ControlShortcutParser.DefaultControlShortcut;

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
            return false;

        var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, bInheritHandle: false, unchecked((uint)pid));
        if (handle == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            // ERROR_ACCESS_DENIED (5) means the process exists with higher privilege.
            return err == 5;
        }

        try
        {
            return GetExitCodeProcess(handle, out var exitCode) && exitCode == STILL_ACTIVE;
        }
        finally
        {
            CloseHandle(handle);
        }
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

    private void ReleasePhysicalInputsSafe()
    {
        uint[] buttons;
        ushort[] keys;
        lock (_stateLock)
        {
            if (_physicalButtonsDown.Count == 0 && _physicalKeysDown.Count == 0)
                return;
            buttons = _physicalButtonsDown.ToArray();
            keys = _physicalKeysDown.ToArray();
            _physicalButtonsDown.Clear();
            _physicalKeysDown.Clear();
        }

        foreach (var button in buttons)
        {
            try { SendMouseButtonUp(button); } catch { }
        }

        foreach (var key in keys)
        {
            try { SendKeyUp(key); } catch { }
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

        AppDomain.CurrentDomain.ProcessExit -= _processExitHandler;

        try { _emergencySignalListener?.Dispose(); } catch { }
        try { _stopWatchdog.Set(); } catch { }
        try { _watchdogThread.Join(TimeSpan.FromSeconds(1)); } catch { }

        try
        {
            ForceReleaseLocal(fromHookCallback: IsOnHookThread());
        }
        catch
        {
        }

        var threadId = Volatile.Read(ref _hookThreadId);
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

        try { _hookThread.Join(TimeSpan.FromSeconds(2)); } catch { }
        try { _stopWatchdog.Dispose(); } catch { }
        try { _syncCompleted.Dispose(); } catch { }
        try { _ready.Dispose(); } catch { }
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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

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

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
