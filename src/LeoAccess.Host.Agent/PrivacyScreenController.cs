using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows.Threading;
using LeoAccess.Media;
using LeoAccess.Media.Windows;

namespace LeoAccess.Host.Agent;

public sealed record PrivacyScreenResult(bool Success, bool Active, string? Error);

public sealed record PrivacyOverlayRect(int Left, int Top, int Width, int Height);

/// <summary>
/// Host Privacy Screen. Creates one opaque, click-through, topmost window per physical monitor
/// and marks every window with WDA_EXCLUDEFROMCAPTURE before showing it. The captured desktop
/// therefore remains live for the Controller while the physical monitors keep showing the last
/// visible desktop frame captured when privacy was enabled.
///
/// Fail-safe rules:
///  - the overlay is only shown after GetWindowDisplayAffinity confirms capture exclusion;
///  - any window failure destroys all overlays and reports an error instead of risking a black
///    remote image;
///  - windows are owned by the Host agent process, so an agent crash removes them automatically;
///  - Enumerate/rebuild runs on a dedicated STA dispatcher thread.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PrivacyScreenController : IDisposable
{
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const int SW_SHOWNOACTIVATE = 4;
    private const int HWND_TOPMOST = -1;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint WM_PAINT = 0x000F;
    private const uint WM_DISPLAYCHANGE = 0x007E;
    private const uint WM_SETCURSOR = 0x0020;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_NCHITTEST = 0x0084;
    private const uint LWA_ALPHA = 0x00000002;
    private const int HTTRANSPARENT = -1;
    private const int BLACK_BRUSH = 4;
    private const int TRANSPARENT_BK_MODE = 1;
    private const uint DT_CENTER = 0x00000001;
    private const uint DT_VCENTER = 0x00000004;
    private const uint DT_SINGLELINE = 0x00000020;
    private const uint DT_NOPREFIX = 0x00000800;
    private const byte OverlayAlpha = 255;
    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
    private const int HALFTONE = 4;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const uint SPI_SETCURSORS = 0x0057;
    private const uint SPIF_SENDCHANGE = 0x0002;
    private static readonly uint[] SystemCursorIds =
    [
        32512, // OCR_NORMAL
        32513, // OCR_IBEAM
        32514, // OCR_WAIT
        32515, // OCR_CROSS
        32516, // OCR_UP
        32640, // OCR_SIZE
        32641, // OCR_ICON
        32642, // OCR_SIZENWSE
        32643, // OCR_SIZENESW
        32644, // OCR_SIZEWE
        32645, // OCR_SIZENS
        32646, // OCR_SIZEALL
        32648, // OCR_NO
        32649, // OCR_HAND
        32650, // OCR_APPSTARTING
        32651, // OCR_HELP
        32671, // OCR_PIN
        32672  // OCR_PERSON
    ];
    // Fallback only; normal privacy mode paints the last captured desktop frame.
    private const uint OverlayBackgroundColor = 0x00201D1A;

    private readonly AgentLogger _log;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly List<IntPtr> _windows = [];
    private readonly Dictionary<IntPtr, PrivacyOverlayRect> _windowRects = [];
    private IntPtr _snapshotBitmap;
    private int _snapshotLeft;
    private int _snapshotTop;
    private int _snapshotWidth;
    private int _snapshotHeight;
    private Thread? _thread;
    private Dispatcher? _dispatcher;
    private WndProcDelegate? _wndProc;
    private IntPtr _hInstance;
    private ushort _classAtom;
    private volatile bool _active;
    private int _disposed;
    private string? _lastError;
    private IntPtr _backgroundBrush;
    private bool _cursorHidden;
    private int _cursorHideSteps;
    private bool _systemCursorReplaced;
    private System.Threading.Timer? _cursorRefreshTimer;

    /// <summary>
    /// Written when the blank system cursors are installed and deleted after a clean
    /// restore. If the Agent crashes while Privacy Screen is active the marker survives,
    /// and the next Agent start (or ProcessExit) restores the standard cursor set.
    /// </summary>
    public static string CursorCrashMarkerPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LeoAccess",
        "privacy-cursor.marker");

    public static void RecoverAbandonedCursorState(AgentLogger? log)
    {
        try
        {
            if (!File.Exists(CursorCrashMarkerPath))
                return;
            SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0);
            File.Delete(CursorCrashMarkerPath);
            log?.Info("Restored system cursors after an interrupted Privacy Screen session.");
        }
        catch (Exception ex)
        {
            log?.Warn($"Could not restore the system cursors after an interrupted Privacy Screen session: {ex.Message}");
        }
    }

    internal static bool RecoverAbandonedCursorState(string markerPath, Action restore)
    {
        try
        {
            if (!File.Exists(markerPath))
                return false;
            restore();
            File.Delete(markerPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public PrivacyScreenController(AgentLogger log)
    {
        _log = log;
    }

    public bool IsActive => _active;

    internal bool IsHostCursorHidden => _cursorHidden;

    internal bool IsSystemCursorReplaced => _systemCursorReplaced;

    public string? LastError => _lastError;

    /// <summary>One overlay rect per active physical monitor, covering the full monitor bounds.</summary>
    public static IReadOnlyList<PrivacyOverlayRect> ComputeOverlayRects(IReadOnlyList<MonitorInfo> monitors)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        var rects = new List<PrivacyOverlayRect>(monitors.Count);
        foreach (var monitor in monitors)
        {
            rects.Add(new PrivacyOverlayRect(
                monitor.Left,
                monitor.Top,
                Math.Max(1, monitor.Width),
                Math.Max(1, monitor.Height)));
        }

        return rects;
    }

    public async Task<PrivacyScreenResult> EnableAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return new PrivacyScreenResult(false, false, "Host Privacy Screen is shutting down.");

        if (_active)
            return new PrivacyScreenResult(true, true, null);

        EnsureThread();
        if (_dispatcher is null)
            return new PrivacyScreenResult(false, false, "Host Privacy Screen could not start its display thread.");

        var tcs = new TaskCompletionSource<PrivacyScreenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = _dispatcher.BeginInvoke(new Action(() => tcs.TrySetResult(EnableCore())));
        try
        {
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(6), ct);
        }
        catch (TimeoutException)
        {
            ScreenCapturePrivacy.IsPrivacyScreenActive = false;
            _lastError = "Host Privacy Screen did not initialise within the timeout.";
            return new PrivacyScreenResult(false, false, _lastError);
        }
    }

    public async Task DisableAsync()
    {
        var dispatcher = _dispatcher;
        if (dispatcher is null)
            return;

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            _active = false;
            ScreenCapturePrivacy.IsPrivacyScreenActive = false;
            return;
        }

        try
        {
            await dispatcher.InvokeAsync(DisableCore).Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch
        {
            _active = false;
            ScreenCapturePrivacy.IsPrivacyScreenActive = false;
        }
    }

    private void EnsureThread()
    {
        if (_thread is not null)
            return;

        _thread = new Thread(() =>
        {
            _dispatcher = Dispatcher.CurrentDispatcher;
            _ready.Set();
            Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "LeoAccess.PrivacyScreen"
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    private PrivacyScreenResult EnableCore()
    {
        try
        {
            if (_windows.Count > 0 || _cursorHidden || _systemCursorReplaced || File.Exists(CursorCrashMarkerPath))
                DestroyWindowsCore();
            if (!EnsureWindowClass())
                return Fail("Host Privacy Screen could not register its overlay window class.");

            EnsureFontsAndBrush();
            if (!CaptureDesktopSnapshot())
                return Fail("Host Privacy Screen could not capture the last visible desktop frame.");

            var monitors = Win32MonitorEnumerator.EnumerateMonitors();
            if (monitors.Count == 0)
                return Fail("No active monitor was detected for Host Privacy Screen.");

            var created = new List<IntPtr>(monitors.Count);
            foreach (var rect in ComputeOverlayRects(monitors))
            {
                var hwnd = CreateWindowEx(
                    WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_LAYERED,
                    "LeoAccessPrivacyOverlay",
                    string.Empty,
                    WS_POPUP,
                    rect.Left,
                    rect.Top,
                    rect.Width,
                    rect.Height,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    _hInstance,
                    IntPtr.Zero);

                if (hwnd == IntPtr.Zero)
                {
                    DestroyCreated(created);
                    return Fail($"Host Privacy Screen could not create an overlay window (Win32 {Marshal.GetLastWin32Error()}).");
                }

                created.Add(hwnd);
                _windowRects[hwnd] = rect;
                // WS_EX_LAYERED + WS_EX_TRANSPARENT is the combination that removes a
                // top-level window from system-wide hit testing. Without LAYERED, the
                // overlay still received every remote click and the Host applications
                // underneath never saw the input while Privacy Screen was active.
                if (!SetLayeredWindowAttributes(hwnd, 0, OverlayAlpha, LWA_ALPHA))
                {
                    DestroyCreated(created);
                    return Fail($"Host Privacy Screen could not enable click-through input (Win32 {Marshal.GetLastWin32Error()}).");
                }

                if (!SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)
                    || !GetWindowDisplayAffinity(hwnd, out var affinity)
                    || affinity != WDA_EXCLUDEFROMCAPTURE)
                {
                    DestroyCreated(created);
                    return Fail("Host Privacy Screen is unsupported: the capture exclusion could not be verified.");
                }
            }

            foreach (var hwnd in created)
            {
                ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                SetWindowPos(
                    hwnd,
                    new IntPtr(HWND_TOPMOST),
                    0,
                    0,
                    0,
                    0,
                    SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOSIZE | SWP_NOMOVE);
            }

            _windows.AddRange(created);
            _active = true;
            ScreenCapturePrivacy.IsPrivacyScreenActive = true;
            // The physical monitor is now showing the frozen frame. Hide the Host's
            // hardware cursor as well; otherwise the Host still sees the pointer move
            // over the frozen desktop while the Controller is working.
            HideHostCursor();
            _lastError = null;
            _log.Info($"Host Privacy Screen active across {created.Count} monitor(s).");
            return new PrivacyScreenResult(true, true, null);
        }
        catch (Exception ex)
        {
            DestroyWindowsCore();
            _lastError = ex.Message;
            _log.Warn($"Host Privacy Screen failed: {ex.Message}");
            return new PrivacyScreenResult(false, false, ex.Message);
        }
    }

    private void DisableCore()
    {
        DestroyWindowsCore();
        _active = false;
        ScreenCapturePrivacy.IsPrivacyScreenActive = false;
        _lastError = null;
    }

    private void DestroyWindowsCore()
    {
        RestoreHostCursor();
        foreach (var hwnd in _windows)
        {
            try
            {
                DestroyWindow(hwnd);
            }
            catch
            {
            }
        }

        _windows.Clear();
        _windowRects.Clear();
        ReleaseSnapshot();
        _active = false;
        ScreenCapturePrivacy.IsPrivacyScreenActive = false;
    }

    private void HideHostCursor()
    {
        if (_cursorHidden)
            return;

        _cursorHideSteps = 0;
        try
        {
            if (ReplaceSystemCursors() > 0)
            {
                _cursorHidden = true;
                _systemCursorReplaced = true;
                TryWriteCursorCrashMarker();
                HideForegroundCursor();
                StartCursorRefreshTimer();
                return;
            }
        }
        catch
        {
            // Fall through to the per-thread display counter.
        }

        // Fallback for environments where system cursor replacement is blocked.
        while (ShowCursor(false) >= 0 && _cursorHideSteps < 64)
            _cursorHideSteps++;
        _cursorHidden = true;
    }

    private int ReplaceSystemCursors()
    {
        var blank = CreateBlankCursor();
        if (blank == IntPtr.Zero)
            return 0;

        try
        {
            var replaced = 0;
            foreach (var cursorId in SystemCursorIds)
            {
                var copy = CopyIcon(blank);
                if (copy == IntPtr.Zero)
                    continue;
                if (SetSystemCursor(copy, cursorId))
                    replaced++;
                else
                    DestroyCursor(copy);
            }

            return replaced;
        }
        finally
        {
            DestroyCursor(blank);
        }
    }

    /// <summary>
    /// The system cursor replacement updates the cursor resources, but the currently
    /// displayed cursor belongs to the foreground input queue. Attach to that queue and
    /// clear it once so the pointer disappears immediately instead of at the next move.
    /// </summary>
    private static void HideForegroundCursor()
    {
        try
        {
            var foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero)
                return;

            var foregroundThread = GetWindowThreadProcessId(foreground, out _);
            var currentThread = GetCurrentThreadId();
            if (foregroundThread == 0 || foregroundThread == currentThread)
            {
                SetCursor(IntPtr.Zero);
                return;
            }

            if (!AttachThreadInput(currentThread, foregroundThread, true))
                return;
            try
            {
                SetCursor(IntPtr.Zero);
            }
            finally
            {
                AttachThreadInput(currentThread, foregroundThread, false);
            }
        }
        catch
        {
            // Cursor hiding remains effective through SetSystemCursor.
        }
    }

    private void StartCursorRefreshTimer()
    {
        _cursorRefreshTimer ??= new System.Threading.Timer(_ =>
        {
            if (Volatile.Read(ref _disposed) != 0 || !_active)
                return;

            var dispatcher = _dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return;

            try
            {
                dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_active && _cursorHidden)
                        ReplaceSystemCursors();
                }));
            }
            catch
            {
                // The privacy thread may be shutting down.
            }
        }, state: null, dueTime: TimeSpan.FromSeconds(1.5), period: TimeSpan.FromSeconds(1.5));
    }

    private void RestoreHostCursor()
    {
        try { _cursorRefreshTimer?.Dispose(); } catch { }
        _cursorRefreshTimer = null;

        if (!_systemCursorReplaced && !File.Exists(CursorCrashMarkerPath))
        {
            if (!_cursorHidden)
                return;
        }

        try
        {
            SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0);
        }
        catch
        {
            // Best effort; the fallback counter below still restores visibility.
        }

        for (var i = 0; i < _cursorHideSteps; i++)
            ShowCursor(true);

        try { File.Delete(CursorCrashMarkerPath); } catch { }
        _cursorHidden = false;
        _cursorHideSteps = 0;
        _systemCursorReplaced = false;
    }

    private static void TryWriteCursorCrashMarker()
    {
        try
        {
            var directory = Path.GetDirectoryName(CursorCrashMarkerPath)!;
            Directory.CreateDirectory(directory);
            File.WriteAllText(CursorCrashMarkerPath, DateTimeOffset.UtcNow.ToString("O"));
        }
        catch
        {
            // Cursor restoration still succeeds through the normal restore path.
        }
    }

    private static IntPtr CreateBlankCursor()
    {
        // 32x32 monochrome cursor: all AND bits transparent, all XOR bits clear.
        var andPlane = new byte[32 * 32 / 8];
        Array.Fill(andPlane, (byte)0xFF);
        var xorPlane = new byte[32 * 32 / 8];
        return CreateCursor(IntPtr.Zero, 0, 0, 32, 32, andPlane, xorPlane);
    }

    private void DestroyCreated(List<IntPtr> created)
    {
        foreach (var hwnd in created)
        {
            _windowRects.Remove(hwnd);
            try
            {
                DestroyWindow(hwnd);
            }
            catch
            {
            }
        }

        created.Clear();
    }

    private PrivacyScreenResult Fail(string error)
    {
        _active = false;
        ScreenCapturePrivacy.IsPrivacyScreenActive = false;
        ReleaseSnapshot();
        _windowRects.Clear();
        _lastError = error;
        _log.Warn(error);
        return new PrivacyScreenResult(false, false, error);
    }

    private bool EnsureWindowClass()
    {
        if (_classAtom != 0)
            return true;

        _hInstance = GetModuleHandle(null);
        _wndProc = WindowProc;
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            style = 0,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            cbClsExtra = 0,
            cbWndExtra = 0,
            hInstance = _hInstance,
            hIcon = IntPtr.Zero,
            hCursor = IntPtr.Zero,
            hbrBackground = GetStockObject(BLACK_BRUSH),
            lpszMenuName = null,
            lpszClassName = "LeoAccessPrivacyOverlay",
            hIconSm = IntPtr.Zero
        };

        _classAtom = RegisterClassEx(ref wc);
        return _classAtom != 0;
    }

    private IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            // The overlay is opaque but must never intercept input. WS_EX_TRANSPARENT alone
            // does not remove it from system-wide hit-testing; WS_EX_LAYERED is what makes the
            // transparent style click-through for applications owned by other threads/processes.
            case WM_NCHITTEST:
                return new IntPtr(HTTRANSPARENT);

            case WM_ERASEBKGND:
                return new IntPtr(1);

            case WM_PAINT:
                PaintOverlay(hwnd);
                return IntPtr.Zero;

            case WM_SETCURSOR:
                SetCursor(IntPtr.Zero);
                return new IntPtr(1);

            case WM_DISPLAYCHANGE:
                if (_active && _dispatcher is not null)
                    _dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_active)
                            EnableCore();
                    }));
                return IntPtr.Zero;
        }

        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    private bool CaptureDesktopSnapshot()
    {
        ReleaseSnapshot();

        var left = GetSystemMetrics(SM_XVIRTUALSCREEN);
        var top = GetSystemMetrics(SM_YVIRTUALSCREEN);
        var width = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        var height = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (width <= 0 || height <= 0)
            return false;

        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            return false;

        var memoryDc = CreateCompatibleDC(screenDc);
        if (memoryDc == IntPtr.Zero)
        {
            ReleaseDC(IntPtr.Zero, screenDc);
            return false;
        }

        var bitmap = CreateCompatibleBitmap(screenDc, width, height);
        if (bitmap == IntPtr.Zero)
        {
            DeleteDC(memoryDc);
            ReleaseDC(IntPtr.Zero, screenDc);
            return false;
        }

        var previous = SelectObject(memoryDc, bitmap);
        var copied = BitBlt(
            memoryDc,
            0,
            0,
            width,
            height,
            screenDc,
            left,
            top,
            SRCCOPY | CAPTUREBLT);
        SelectObject(memoryDc, previous);
        DeleteDC(memoryDc);
        ReleaseDC(IntPtr.Zero, screenDc);

        if (!copied)
        {
            DeleteObject(bitmap);
            return false;
        }

        _snapshotBitmap = bitmap;
        _snapshotLeft = left;
        _snapshotTop = top;
        _snapshotWidth = width;
        _snapshotHeight = height;
        return true;
    }

    private void ReleaseSnapshot()
    {
        if (_snapshotBitmap == IntPtr.Zero)
            return;

        try { DeleteObject(_snapshotBitmap); } catch { }
        _snapshotBitmap = IntPtr.Zero;
        _snapshotWidth = 0;
        _snapshotHeight = 0;
    }

    private void PaintOverlay(IntPtr hwnd)
    {
        var hdc = BeginPaint(hwnd, out var paint);
        try
        {
            if (!GetClientRect(hwnd, out var bounds))
                return;

            EnsureFontsAndBrush();
            if (_snapshotBitmap != IntPtr.Zero && _windowRects.TryGetValue(hwnd, out var rect))
            {
                var memoryDc = CreateCompatibleDC(hdc);
                if (memoryDc != IntPtr.Zero)
                {
                    var previous = SelectObject(memoryDc, _snapshotBitmap);
                    SetStretchBltMode(hdc, HALFTONE);
                    StretchBlt(
                        hdc,
                        0,
                        0,
                        bounds.Right,
                        bounds.Bottom,
                        memoryDc,
                        rect.Left - _snapshotLeft,
                        rect.Top - _snapshotTop,
                        rect.Width,
                        rect.Height,
                        SRCCOPY);
                    SelectObject(memoryDc, previous);
                    DeleteDC(memoryDc);
                    return;
                }
            }

            FillRect(hdc, ref bounds, _backgroundBrush);
        }
        finally
        {
            EndPaint(hwnd, ref paint);
        }
    }

    private void EnsureFontsAndBrush()
    {
        if (_backgroundBrush == IntPtr.Zero)
            _backgroundBrush = CreateSolidBrush(OverlayBackgroundColor);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            var dispatcher = _dispatcher;
            if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                dispatcher.Invoke(DisableCore);
        }
        catch
        {
        }

        ReleaseSnapshot();
        try { _cursorRefreshTimer?.Dispose(); } catch { }
        _cursorRefreshTimer = null;

        try
        {
            _dispatcher?.InvokeShutdown();
        }
        catch
        {
        }

        try
        {
            _thread?.Join(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }

        if (_classAtom != 0 && _hInstance != IntPtr.Zero)
        {
            try
            {
                UnregisterClass("LeoAccessPrivacyOverlay", _hInstance);
            }
            catch
            {
            }
        }

        if (_backgroundBrush != IntPtr.Zero)
        {
            try { DeleteObject(_backgroundBrush); } catch { }
        }

        _backgroundBrush = IntPtr.Zero;

        _ready.Dispose();
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public bool fErase;
        public RECT rcPaint;
        public bool fRestore;
        public bool fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] rgbReserved;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX windowClass);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClass(string className, IntPtr hInstance);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(
        uint exStyle,
        string className,
        string windowName,
        uint style,
        int x,
        int y,
        int width,
        int height,
        IntPtr parent,
        IntPtr menu,
        IntPtr hInstance,
        IntPtr parameters);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(
        IntPtr hdcDest,
        int xDest,
        int yDest,
        int width,
        int height,
        IntPtr hdcSource,
        int xSource,
        int ySource,
        uint rop);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool StretchBlt(
        IntPtr hdcDest,
        int xDest,
        int yDest,
        int widthDest,
        int heightDest,
        IntPtr hdcSource,
        int xSource,
        int ySource,
        int widthSource,
        int heightSource,
        uint rop);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hwnd, out PAINTSTRUCT paint);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(IntPtr hwnd, ref PAINTSTRUCT paint);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hdc, ref RECT rect, IntPtr brush);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("user32.dll")]
    private static extern int ShowCursor(bool show);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetSystemCursor(IntPtr cursor, uint id);

    [DllImport("user32.dll")]
    private static extern IntPtr CopyIcon(IntPtr cursor);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyCursor(IntPtr cursor);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateCursor(
        IntPtr instance,
        int hotSpotX,
        int hotSpotY,
        int width,
        int height,
        byte[] andPlane,
        byte[] xorPlane);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(
        uint action,
        uint parameter,
        IntPtr value,
        uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int objectIndex);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);
}
