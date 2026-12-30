using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LeoAccess.Media.Windows;

/// <summary>
/// Captures the Windows lock screen (LockApp / LogonUI) and, where the desktop permits
/// it, a UAC consent window with PrintWindow.
///
/// DXGI/WGC deliberately cannot capture the secure desktop. The lock screen is still a
/// normal top-level window owned by LockApp/LogonUI on the interactive window station, so
/// PrintWindow can render it without a SYSTEM process and without the WGC yellow border.
/// The provider returns PlatformNotSupportedException while Windows is unlocked so the
/// normal DXGI desktop path remains first choice.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LockScreenPrintCaptureProvider : IScreenCapture
{
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;
    private const int SRCCOPY = 0x00CC0020;

    private readonly object _sync = new();
    private IntPtr _memoryDc;
    private IntPtr _bitmap;
    private IntPtr _previousBitmap;
    private byte[] _buffer = Array.Empty<byte>();
    private int _width;
    private int _height;
    private long _frames;
    private long _lastWakeTicks;
    private string _status = "Idle";
    private string? _lastError;

    public string ProviderName => "LockScreenPrintWindow";
    public bool SupportsDisplayAffinityExclusion => true;
    public bool IsSupported() => OperatingSystem.IsWindows() && FindLockWindow() != IntPtr.Zero;

    public static bool IsLockWindowPresent() => OperatingSystem.IsWindows() && FindLockWindow() != IntPtr.Zero;

    public IReadOnlyList<MonitorInfo> EnumerateMonitors() => Win32MonitorEnumerator.EnumerateMonitors();

    public Task InitializeAsync(int monitorIndex, CancellationToken cancellationToken) =>
        InitializeAsync(new CaptureOptions(monitorIndex), cancellationToken);

    public Task InitializeAsync(CaptureOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hwnd = FindLockWindow();
        if (hwnd == IntPtr.Zero)
            throw new PlatformNotSupportedException("Windows is not showing a LockApp/LogonUI lock screen.");

        lock (_sync)
        {
            DisposeNativeUnlocked();
            if (!GetWindowRect(hwnd, out var rect) || rect.Right <= rect.Left || rect.Bottom <= rect.Top)
                throw new PlatformNotSupportedException("The lock-screen window has no drawable bounds.");

            _width = Math.Max(1, rect.Right - rect.Left);
            _height = Math.Max(1, rect.Bottom - rect.Top);
            _buffer = new byte[_width * _height * 4];
            var screenDc = GetDC(IntPtr.Zero);
            _memoryDc = CreateCompatibleDC(screenDc);
            _bitmap = CreateCompatibleBitmap(screenDc, _width, _height);
            ReleaseDC(IntPtr.Zero, screenDc);
            if (_memoryDc == IntPtr.Zero || _bitmap == IntPtr.Zero)
                throw new PlatformNotSupportedException("Could not allocate the lock-screen capture surface.");
            _previousBitmap = SelectObject(_memoryDc, _bitmap);
            _status = "Capturing lock screen";
            _lastError = null;
        }

        LockScreenDisplayWake.Enable();
        LockScreenDisplayWake.TryWake(TimeSpan.Zero);
        return Task.CompletedTask;
    }

    public Task<VideoFrame?> CaptureNextFrameAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hwnd = FindLockWindow();
        if (hwnd == IntPtr.Zero)
            throw new CaptureSessionUnavailableException("The Windows lock-screen window closed or Windows unlocked.");

        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastWakeTicks) >= 5000)
        {
            Interlocked.Exchange(ref _lastWakeTicks, now);
            LockScreenDisplayWake.TryWake(TimeSpan.Zero);
        }

        lock (_sync)
        {
            if (_memoryDc == IntPtr.Zero || _bitmap == IntPtr.Zero)
                throw new ObjectDisposedException(nameof(LockScreenPrintCaptureProvider));

            var printed = PrintWindow(hwnd, _memoryDc, PW_RENDERFULLCONTENT);
            if (!printed)
            {
                _lastError = $"PrintWindow failed (Win32 {Marshal.GetLastWin32Error()}).";
                throw new CaptureSessionUnavailableException(_lastError);
            }

            var info = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = _width,
                    biHeight = -_height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BI_RGB
                }
            };
            var copied = GetDIBits(_memoryDc, _bitmap, 0, (uint)_height, _buffer, ref info, DIB_RGB_COLORS);
            if (copied == 0)
            {
                _lastError = "GetDIBits returned no lock-screen pixels.";
                throw new CaptureSessionUnavailableException(_lastError);
            }

            Interlocked.Increment(ref _frames);
            _status = "Capturing lock screen";
            _lastError = null;
            return Task.FromResult<VideoFrame?>(new VideoFrame(
                _width,
                _height,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                _buffer,
                Stride: _width * 4,
                MonitorIndex: 0));
        }
    }

    public CaptureDiagnostics GetDiagnostics() => new(
        ProviderName,
        0,
        _width,
        _height,
        Interlocked.Read(ref _frames),
        2,
        _status,
        _lastError,
        _lastError is not null);

    private static IntPtr FindLockWindow()
    {
        var foreground = GetForegroundWindow();
        if (foreground != IntPtr.Zero && IsLockProcess(foreground))
            return foreground;

        // After the lock screen is dismissed, the password prompt belongs to LogonUI.
        // Prefer it over the LockApp background window, otherwise the Controller sees the
        // wallpaper while the Host is actually asking for the Windows password.
        foreach (var className in new[] { "LogonUI", "LockApp" })
        {
            var found = FindWindow(className, null);
            if (found != IntPtr.Zero)
                return found;
        }

        IntPtr enumerated = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd))
                return true;
            if (IsLockProcess(hwnd))
            {
                enumerated = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return enumerated;
    }

    private static bool IsLockProcess(IntPtr hwnd)
    {
        try
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0)
                return false;
            using var process = Process.GetProcessById((int)pid);
            var name = process.ProcessName;
            return name.Equals("LockApp", StringComparison.OrdinalIgnoreCase)
                || name.Equals("LogonUI", StringComparison.OrdinalIgnoreCase)
                || name.Equals("consent", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void DisposeNativeUnlocked()
    {
        if (_memoryDc != IntPtr.Zero)
        {
            if (_previousBitmap != IntPtr.Zero)
            {
                try { SelectObject(_memoryDc, _previousBitmap); } catch { }
            }
            DeleteDC(_memoryDc);
        }
        if (_bitmap != IntPtr.Zero)
            DeleteObject(_bitmap);

        _memoryDc = IntPtr.Zero;
        _bitmap = IntPtr.Zero;
        _previousBitmap = IntPtr.Zero;
    }

    public ValueTask DisposeAsync()
    {
        LockScreenDisplayWake.Disable();
        lock (_sync)
        {
            DisposeNativeUnlocked();
            _status = "Disposed";
        }
        return ValueTask.CompletedTask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? className, string? windowName);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr bitmap, uint start, uint lines, byte[] bits, ref BITMAPINFO info, uint usage);
}
