using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace LeoAccess.Media.Windows;

/// <summary>
/// Process-wide capture state shared between the privacy overlay and the capture providers.
/// GDI BitBlt does not honor WDA_EXCLUDEFROMCAPTURE, so the GDI fallback must step aside
/// while the black privacy overlay is visible and let WGC/DXGI (which do honor it) capture.
/// </summary>
public static class ScreenCapturePrivacy
{
    public static volatile bool IsPrivacyScreenActive;
}

/// <summary>
/// Last-resort CPU screen capture using GDI BitBlt from the interactive desktop.
///
/// Windows Graphics Capture and DXGI Desktop Duplication both depend on D3D11 and can
/// wedge on some display drivers (notably after a display sleep/resume cycle). When that
/// happens the GPU providers initialise but never raise a frame, leaving the Controller on
/// a black screen. GDI BitBlt reads the desktop surface directly and always produces a
/// frame on an unlocked desktop, so it is used as the final capture fallback.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class GdiScreenCaptureProvider : IScreenCapture
{
    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;
    private const int HALFTONE = 4;
    private const int MaxMediaWidth = 1920;
    private const int MaxMediaHeight = 1080;
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MonitorCheckInterval = TimeSpan.FromSeconds(2);

    private readonly object _sync = new();
    private readonly GdiCursorCompositor _cursorCompositor = new();
    private IntPtr _screenDc;
    private IntPtr _memoryDc;
    private IntPtr _bitmap;
    private IntPtr _previousBitmap;
    private byte[] _buffer = Array.Empty<byte>();
    private byte[] _spareBuffer = Array.Empty<byte>();
    private int _monitorLeft;
    private int _monitorTop;
    private int _sourceWidth;
    private int _sourceHeight;
    private int _width;
    private int _height;
    private int _monitorIndex;
    private bool _includeCursor;
    private bool _scaled;
    private long _capturedFrames;
    private long _lastTimestampMs;
    private long _lastMonitorCheckTicks;
    private string? _lastError;
    private bool _sessionUnavailable;
    private volatile bool _isDisposed;
    private int _captureTimedOut;

    public string ProviderName => "GdiBitBlt";

    public bool SupportsDisplayAffinityExclusion => false;

    public bool IsSupported() => OperatingSystem.IsWindows() && !LockScreenCaptureState.IsLockDesktopActive;

    public IReadOnlyList<MonitorInfo> EnumerateMonitors() => Win32MonitorEnumerator.EnumerateMonitors();

    public Task InitializeAsync(int monitorIndex, CancellationToken cancellationToken) =>
        InitializeAsync(new CaptureOptions(monitorIndex), cancellationToken);

    public Task InitializeAsync(CaptureOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (ScreenCapturePrivacy.IsPrivacyScreenActive)
        {
            throw new PlatformNotSupportedException(
                "GDI BitBlt is skipped while the Host Privacy Screen overlay is active; WGC/DXGI is used to exclude the overlay.");
        }

        DisposeNative();

        if (!Win32MonitorEnumerator.IsInputDesktopAvailable())
        {
            _sessionUnavailable = true;
            _lastError = $"Interactive desktop is locked or on the secure desktop (desktop={Win32MonitorEnumerator.GetInputDesktopName() ?? "unknown"}).";
            throw new CaptureSessionUnavailableException(_lastError);
        }

        lock (_sync)
        {
            var monitor = Win32MonitorEnumerator.ResolveMonitor(options.MonitorIndex);
            _monitorIndex = monitor.Index;
            _monitorLeft = monitor.Left;
            _monitorTop = monitor.Top;
            _sourceWidth = monitor.Width;
            _sourceHeight = monitor.Height;
            _includeCursor = options.IncludeCursor;

            // Preview runs at 2 fps and keeps full resolution (including the cursor).
            // Realtime media is CPU-bound on the GDI fallback; cap it at 720p so the
            // old HD 620 Hosts can encode without allocating a full 4K buffer per frame.
            var mediaProfile = options.NormalizedFps > 5;
            if (mediaProfile && (_sourceWidth > MaxMediaWidth || _sourceHeight > MaxMediaHeight))
            {
                var scale = Math.Min((double)MaxMediaWidth / _sourceWidth, (double)MaxMediaHeight / _sourceHeight);
                _width = Math.Max(1, (int)Math.Round(_sourceWidth * scale));
                _height = Math.Max(1, (int)Math.Round(_sourceHeight * scale));
                _scaled = true;
            }
            else
            {
                _width = _sourceWidth;
                _height = _sourceHeight;
                _scaled = false;
            }

            _isDisposed = false;
            _sessionUnavailable = false;
            _lastError = null;
            _capturedFrames = 0;
            _lastMonitorCheckTicks = Environment.TickCount64;
            Interlocked.Exchange(ref _captureTimedOut, 0);

            CreateSurfaceUnlocked();
        }

        return Task.CompletedTask;
    }

    public async Task<VideoFrame?> CaptureNextFrameAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_isDisposed)
            throw new ObjectDisposedException(nameof(GdiScreenCaptureProvider));

        if (ScreenCapturePrivacy.IsPrivacyScreenActive)
            throw new PlatformNotSupportedException("GDI BitBlt skipped while the Host Privacy Screen is active.");

        if (!Win32MonitorEnumerator.IsInputDesktopAvailable())
        {
            _sessionUnavailable = true;
            throw new CaptureSessionUnavailableException(
                $"Interactive desktop is locked or on the secure desktop (desktop={Win32MonitorEnumerator.GetInputDesktopName() ?? "unknown"}).");
        }

        if (Volatile.Read(ref _captureTimedOut) != 0)
            throw new PlatformNotSupportedException("GDI BitBlt capture previously timed out; rotating to another provider.");

        // BitBlt is a blocking GDI call. Run it off the capture loop and bound it so a
        // wedged display driver cannot freeze the preview/server session forever.
        var captureTask = Task.Run(() => CaptureFrameCore(), CancellationToken.None);
        try
        {
            return await captureTask.WaitAsync(CaptureTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Interlocked.Exchange(ref _captureTimedOut, 1);
            _lastError = $"GDI BitBlt did not complete within {CaptureTimeout.TotalSeconds:0}s.";
            throw new PlatformNotSupportedException(_lastError);
        }
    }

    private VideoFrame? CaptureFrameCore()
    {
        lock (_sync)
        {
            if (_isDisposed || _memoryDc == IntPtr.Zero || _bitmap == IntPtr.Zero)
                return null;

            var nowTicks = Environment.TickCount64;
            if (nowTicks - _lastMonitorCheckTicks >= (long)MonitorCheckInterval.TotalMilliseconds)
            {
                _lastMonitorCheckTicks = nowTicks;
                var monitor = Win32MonitorEnumerator.ResolveMonitor(_monitorIndex);
                if (monitor.Left != _monitorLeft
                    || monitor.Top != _monitorTop
                    || monitor.Width != _sourceWidth
                    || monitor.Height != _sourceHeight)
                {
                    // A new provider instance will initialize with the new monitor bounds.
                    throw new PlatformNotSupportedException(
                        $"Display configuration changed ({_sourceWidth}x{_sourceHeight} -> {monitor.Width}x{monitor.Height}); reinitializing capture.");
                }
            }

            if (!BlitScreenUnlocked())
            {
                var firstError = Marshal.GetLastWin32Error();
                _lastError = $"{(_scaled ? "StretchBlt" : "BitBlt")} failed (0x{firstError:X8}).";

                // GDI can transiently fail with ERROR_NOT_ENOUGH_MEMORY (0x8) after long
                // sessions, heavy WPF/desktop activity, or a desktop/DC switch even though
                // the process still has handles. Rebuild the DC/bitmap once and retry
                // before declaring capture unavailable.
                try
                {
                    DisposeNative();
                    CreateSurfaceUnlocked();
                }
                catch (Exception ex)
                {
                    _lastError = $"{_lastError} GDI surface reinitialization failed: {ex.Message}";
                    throw new ExternalException(_lastError);
                }

                if (!BlitScreenUnlocked())
                {
                    _lastError = $"{(_scaled ? "StretchBlt" : "BitBlt")} failed twice (first 0x{firstError:X8}, retry 0x{Marshal.GetLastWin32Error():X8}).";
                    throw new ExternalException(_lastError);
                }
            }

            var info = new BitmapInfo
            {
                Header = new BitmapInfoHeader
                {
                    Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    Width = _width,
                    // Negative height requests a top-down DIB so rows arrive in screen order.
                    Height = -_height,
                    Planes = 1,
                    BitCount = 32,
                    Compression = BI_RGB,
                    SizeImage = (uint)(_width * _height * 4)
                }
            };

            var scanLines = GetDIBits(
                _memoryDc,
                _bitmap,
                0,
                (uint)_height,
                _buffer,
                ref info,
                DIB_RGB_COLORS);
            if (scanLines == 0)
            {
                _lastError = $"GetDIBits failed (0x{Marshal.GetLastWin32Error():X8}).";
                throw new ExternalException(_lastError);
            }

            Interlocked.Increment(ref _capturedFrames);
            var nowMs = Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;
            if (nowMs <= _lastTimestampMs)
                nowMs = _lastTimestampMs + 1;
            _lastTimestampMs = nowMs;

            // Hand the just-filled buffer to the consumer and keep the previous frame
            // as the next DIB target. Two buffers are enough for the capture/encode
            // pipeline and avoid a full-frame allocation every tick.
            var pixels = _buffer;
            _buffer = _spareBuffer;
            _spareBuffer = pixels;

            if (_includeCursor && !_scaled)
            {
                try
                {
                    _cursorCompositor.Composite(pixels, _width, _height, _width * 4, _monitorLeft, _monitorTop);
                }
                catch
                {
                    // Cursor compositing is best-effort; the screen frame is still valid.
                }
            }

            _lastError = null;
            return new VideoFrame(
                _width,
                _height,
                nowMs,
                pixels,
                Stride: _width * 4,
                MonitorIndex: _monitorIndex);
        }
    }

    public CaptureDiagnostics GetDiagnostics()
    {
        lock (_sync)
        {
            return new CaptureDiagnostics(
                ProviderName,
                _monitorIndex,
                _width,
                _height,
                Interlocked.Read(ref _capturedFrames),
                ActualFps: 0,
                Status: _lastError is null ? "Capturing" : "Reinitializing",
                LastError: _lastError,
                IsSessionUnavailable: _sessionUnavailable);
        }
    }

    public ValueTask DisposeAsync()
    {
        DisposeNative();
        return ValueTask.CompletedTask;
    }

    private bool BlitScreenUnlocked() => _scaled
        ? StretchBlt(_memoryDc, 0, 0, _width, _height, _screenDc, _monitorLeft, _monitorTop, _sourceWidth, _sourceHeight, SRCCOPY | CAPTUREBLT)
        : BitBlt(_memoryDc, 0, 0, _width, _height, _screenDc, _monitorLeft, _monitorTop, SRCCOPY | CAPTUREBLT);

    private void CreateSurfaceUnlocked()
    {
        _screenDc = GetDC(IntPtr.Zero);
        if (_screenDc == IntPtr.Zero)
        {
            _lastError = $"GetDC(NULL) failed (0x{Marshal.GetLastWin32Error():X8}).";
            throw new ExternalException(_lastError);
        }

        _memoryDc = CreateCompatibleDC(_screenDc);
        _bitmap = CreateCompatibleBitmap(_screenDc, _width, _height);
        if (_memoryDc == IntPtr.Zero || _bitmap == IntPtr.Zero)
        {
            _lastError = $"GDI capture surface creation failed ({_width}x{_height}).";
            DisposeNative();
            throw new ExternalException(_lastError);
        }

        _previousBitmap = SelectObject(_memoryDc, _bitmap);
        if (_scaled)
        {
            // HALFTONE produces a cleaner downscaled image than the default COLORONCOLOR.
            SetStretchBltMode(_memoryDc, HALFTONE);
        }

        var requiredBytes = _width * _height * 4;
        if (_buffer.Length != requiredBytes)
        {
            _buffer = new byte[requiredBytes];
            _spareBuffer = new byte[requiredBytes];
        }

        _isDisposed = false;
    }

    private void DisposeNative()
    {
        lock (_sync)
        {
            _isDisposed = true;
            if (_memoryDc != IntPtr.Zero && _previousBitmap != IntPtr.Zero)
            {
                try { SelectObject(_memoryDc, _previousBitmap); } catch { }
            }
            if (_bitmap != IntPtr.Zero)
            {
                try { DeleteObject(_bitmap); } catch { }
            }
            if (_memoryDc != IntPtr.Zero)
            {
                try { DeleteDC(_memoryDc); } catch { }
            }
            if (_screenDc != IntPtr.Zero)
            {
                try { ReleaseDC(IntPtr.Zero, _screenDc); } catch { }
            }

            _previousBitmap = IntPtr.Zero;
            _bitmap = IntPtr.Zero;
            _memoryDc = IntPtr.Zero;
            _screenDc = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(
        IntPtr hdcDest,
        int x,
        int y,
        int width,
        int height,
        IntPtr hdcSrc,
        int srcX,
        int srcY,
        uint rop);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool StretchBlt(
        IntPtr hdcDest,
        int xDest,
        int yDest,
        int widthDest,
        int heightDest,
        IntPtr hdcSrc,
        int xSrc,
        int ySrc,
        int widthSrc,
        int heightSrc,
        uint rop);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetDIBits(
        IntPtr hdc,
        IntPtr hBitmap,
        uint startScan,
        uint scanLines,
        byte[] bits,
        ref BitmapInfo bitmapInfo,
        uint usage);
}
