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
/// therefore remains live for the Controller while the physical monitors show black.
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
    private const byte OverlayAlpha = 246;
    // COLORREF is 0x00BBGGRR. A near-black navy keeps the physical display
    // unreadable while still looking deliberate rather than like a dead panel.
    private const uint OverlayBackgroundColor = 0x0020120B;
    private const uint OverlayTitleColor = 0x00F4F7FB;
    private const uint OverlayBodyColor = 0x00B7C5D8;
    private const uint OverlayBrandColor = 0x007FA7D8;

    private readonly AgentLogger _log;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly List<IntPtr> _windows = [];
    private Thread? _thread;
    private Dispatcher? _dispatcher;
    private WndProcDelegate? _wndProc;
    private IntPtr _hInstance;
    private ushort _classAtom;
    private volatile bool _active;
    private int _disposed;
    private string? _lastError;
    private IntPtr _backgroundBrush;
    private IntPtr _titleFont;
    private IntPtr _bodyFont;
    private IntPtr _brandFont;

    public PrivacyScreenController(AgentLogger log)
    {
        _log = log;
    }

    public bool IsActive => _active;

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
            DestroyWindowsCore();
            if (!EnsureWindowClass())
                return Fail("Host Privacy Screen could not register its overlay window class.");

            EnsureFontsAndBrush();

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
        _active = false;
        ScreenCapturePrivacy.IsPrivacyScreenActive = false;
    }

    private static void DestroyCreated(List<IntPtr> created)
    {
        foreach (var hwnd in created)
        {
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

    private void PaintOverlay(IntPtr hwnd)
    {
        var hdc = BeginPaint(hwnd, out var paint);
        try
        {
            if (!GetClientRect(hwnd, out var bounds))
                return;

            EnsureFontsAndBrush();
            FillRect(hdc, ref bounds, _backgroundBrush);
            SetBkMode(hdc, TRANSPARENT_BK_MODE);

            var width = Math.Max(1, bounds.Right - bounds.Left);
            var height = Math.Max(1, bounds.Bottom - bounds.Top);
            var titleHeight = Math.Max(56, height / 10);

            var brandRect = new RECT
            {
                Left = 0,
                Right = width,
                Top = Math.Max(18, height / 12),
                Bottom = Math.Max(18, height / 12) + Math.Max(24, height / 32)
            };
            SelectObject(hdc, _brandFont);
            SetTextColor(hdc, OverlayBrandColor);
            DrawText(hdc, "LEO ACCESS", -1, ref brandRect,
                DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);

            var titleRect = new RECT
            {
                Left = 0,
                Right = width,
                Top = height / 2 - titleHeight / 2,
                Bottom = height / 2 + titleHeight / 2
            };
            SelectObject(hdc, _titleFont);
            SetTextColor(hdc, OverlayTitleColor);
            DrawText(hdc, "PRIVACY MODE", -1, ref titleRect,
                DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);

            var bodyTop = titleRect.Bottom + Math.Max(10, height / 60);
            var bodyHeight = Math.Max(26, height / 30);
            SelectObject(hdc, _bodyFont);
            SetTextColor(hdc, OverlayBodyColor);
            var line1 = new RECT { Left = 0, Right = width, Top = bodyTop, Bottom = bodyTop + bodyHeight };
            DrawText(hdc, "This computer is being viewed and controlled remotely.", -1, ref line1,
                DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
            var line2 = new RECT
            {
                Left = 0,
                Right = width,
                Top = line1.Bottom + 4,
                Bottom = line1.Bottom + 4 + bodyHeight
            };
            DrawText(hdc, "The local display is hidden; remote input remains active.", -1, ref line2,
                DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
        }
        finally
        {
            EndPaint(hwnd, ref paint);
        }
    }

    private void EnsureFontsAndBrush()
    {
        var dpi = GetDpiForSystem();
        if (_backgroundBrush == IntPtr.Zero)
            _backgroundBrush = CreateSolidBrush(OverlayBackgroundColor);
        if (_titleFont == IntPtr.Zero)
            _titleFont = CreateFont(-MulDiv(58, (int)dpi, 96), 0, 0, 0, 600, 0, 0, 0,
                (uint)CharSet.Unicode, 0, 0, 5, 0, "Segoe UI Semibold");
        if (_bodyFont == IntPtr.Zero)
            _bodyFont = CreateFont(-MulDiv(20, (int)dpi, 96), 0, 0, 0, 400, 0, 0, 0,
                (uint)CharSet.Unicode, 0, 0, 5, 0, "Segoe UI");
        if (_brandFont == IntPtr.Zero)
            _brandFont = CreateFont(-MulDiv(15, (int)dpi, 96), 0, 0, 0, 700, 0, 0, 0,
                (uint)CharSet.Unicode, 0, 0, 5, 0, "Segoe UI");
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

        foreach (var handle in new[] { _backgroundBrush, _titleFont, _bodyFont, _brandFont })
        {
            if (handle != IntPtr.Zero)
            {
                try { DeleteObject(handle); } catch { }
            }
        }

        _backgroundBrush = IntPtr.Zero;
        _titleFont = IntPtr.Zero;
        _bodyFont = IntPtr.Zero;
        _brandFont = IntPtr.Zero;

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
    private static extern int SetBkMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(IntPtr hdc, uint color);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DrawText(IntPtr hdc, string text, int length, ref RECT rect, uint format);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFont(
        int height,
        int width,
        int escapement,
        int orientation,
        int weight,
        uint italic,
        uint underline,
        uint strikeOut,
        uint charSet,
        uint outputPrecision,
        uint clipPrecision,
        uint quality,
        uint pitchAndFamily,
        string faceName);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("kernel32.dll")]
    private static extern int MulDiv(int number, int numerator, int denominator);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int objectIndex);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);
}
