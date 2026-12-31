using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LeoAccess.Media.Diagnostics;

namespace LeoAccess.Media.Windows;

/// <summary>
/// Fallback cursor compositor for capture providers that do not expose a cursor capture option
/// (currently DXGI Desktop Duplication). It draws the current Windows cursor exactly once into
/// the captured BGRA frame using the monitor-relative cursor hotspot.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class GdiCursorCompositor : IDisposable
{
    private const uint CURSOR_SHOWING = 0x00000001;
    private const uint DI_NORMAL = 0x0003;
    private const uint DIB_RGB_COLORS = 0;
    private const uint BI_RGB = 0;
    private const int CursorSurfaceSize = 256;

    private readonly object _sync = new();

    private IntPtr _fullDc;
    private IntPtr _fullBitmap;
    private IntPtr _fullPreviousBitmap;
    private IntPtr _fullBits;
    private int _fullWidth;
    private int _fullHeight;
    private int _fullStride;

    private IntPtr _cursorDc;
    private IntPtr _cursorBitmap;
    private IntPtr _cursorPreviousBitmap;
    private IntPtr _cursorBits;

    private IntPtr _cachedCursor;
    private uint _cachedHotspotX;
    private uint _cachedHotspotY;
    private int _cachedCursorWidth;
    private int _cachedCursorHeight;

    internal bool LastCursorVisible { get; private set; }
    internal bool LastDrawSucceeded { get; private set; }
    internal int LastDrawError { get; private set; }

    public void Composite(byte[] pixels, int width, int height, int stride, int monitorLeft, int monitorTop)
    {
        if (pixels.Length < stride * height || width <= 0 || height <= 0)
            return;

        var started = Stopwatch.GetTimestamp();
        long copiedBytes = 0;

        lock (_sync)
        {
            LastDrawSucceeded = false;
            LastDrawError = 0;

            var cursor = new CURSORINFO { cbSize = (uint)sizeof(CURSORINFO) };
            LastCursorVisible = GetCursorInfo(ref cursor)
                && (cursor.flags & CURSOR_SHOWING) != 0
                && cursor.hCursor != IntPtr.Zero;

            if (!LastCursorVisible)
                return;

            if (!TryGetCursorMetrics(cursor.hCursor, out var cursorWidth, out var cursorHeight))
                return;

            var x = cursor.ptScreenPos.x - monitorLeft - (int)_cachedHotspotX;
            var y = cursor.ptScreenPos.y - monitorTop - (int)_cachedHotspotY;

            var left = Math.Max(0, x);
            var top = Math.Max(0, y);
            var right = Math.Min(width, x + cursorWidth);
            var bottom = Math.Min(height, y + cursorHeight);
            if (right <= left || bottom <= top)
                return;

            var rectWidth = right - left;
            var rectHeight = bottom - top;

            if (MediaFeatureFlags.CursorRegionComposite
                && cursorWidth <= CursorSurfaceSize
                && cursorHeight <= CursorSurfaceSize
                && EnsureCursorSurface())
            {
                fixed (byte* frame = pixels)
                {
                    CopyRectangle(
                        frame, stride, left, top,
                        (byte*)_cursorBits, CursorSurfaceSize * 4, 0, 0,
                        rectWidth, rectHeight);
                    LastDrawSucceeded = DrawIconEx(
                        _cursorDc, x - left, y - top, cursor.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
                    LastDrawError = LastDrawSucceeded ? 0 : Marshal.GetLastWin32Error();
                    if (LastDrawSucceeded)
                    {
                        CopyRectangle(
                            (byte*)_cursorBits, CursorSurfaceSize * 4, 0, 0,
                            frame, stride, left, top,
                            rectWidth, rectHeight);
                    }
                }
                copiedBytes = (long)rectWidth * rectHeight * 4 * 2;
            }
            else
            {
                copiedBytes = CompositeFullFrame(pixels, width, height, stride, cursor, x, y);
            }
        }

        var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (MediaMetrics.CursorCompositeMilliseconds.Enabled)
            MediaMetrics.CursorCompositeMilliseconds.Record(elapsedMs);
        MediaMetrics.CursorCompositeBytes.Add(copiedBytes);
    }

    private long CompositeFullFrame(
        byte[] pixels,
        int width,
        int height,
        int stride,
        CURSORINFO cursor,
        int x,
        int y)
    {
        EnsureFullSurface(width, height, stride);
        if (_fullBits == IntPtr.Zero || _fullDc == IntPtr.Zero)
            return 0;

        var length = stride * height;
        fixed (byte* source = pixels)
        {
            Buffer.MemoryCopy(source, (void*)_fullBits, length, length);
        }

        if (x > -64 && y > -64 && x < width + 64 && y < height + 64)
        {
            LastDrawSucceeded = DrawIconEx(_fullDc, x, y, cursor.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
            LastDrawError = LastDrawSucceeded ? 0 : Marshal.GetLastWin32Error();
        }

        fixed (byte* destination = pixels)
        {
            Buffer.MemoryCopy((void*)_fullBits, destination, length, length);
        }

        return (long)length * 2;
    }

    private bool TryGetCursorMetrics(IntPtr cursorHandle, out int width, out int height)
    {
        if (cursorHandle == _cachedCursor && _cachedCursorWidth > 0 && _cachedCursorHeight > 0)
        {
            width = _cachedCursorWidth;
            height = _cachedCursorHeight;
            return true;
        }

        width = 0;
        height = 0;
        if (!GetIconInfo(cursorHandle, out var icon))
            return false;

        try
        {
            var bitmapHandle = icon.hbmColor != IntPtr.Zero ? icon.hbmColor : icon.hbmMask;
            if (bitmapHandle == IntPtr.Zero)
                return false;

            var bitmap = new BITMAP();
            if (GetObject(bitmapHandle, sizeof(BITMAP), ref bitmap) == 0)
                return false;

            width = Math.Abs(bitmap.bmWidth);
            height = Math.Abs(bitmap.bmHeight);
            // A monochrome cursor has only the mask bitmap, which stores XOR and AND halves.
            if (icon.hbmColor == IntPtr.Zero)
                height /= 2;

            if (width <= 0 || height <= 0)
                return false;

            _cachedCursor = cursorHandle;
            _cachedHotspotX = icon.xHotspot;
            _cachedHotspotY = icon.yHotspot;
            _cachedCursorWidth = width;
            _cachedCursorHeight = height;
            return true;
        }
        finally
        {
            if (icon.hbmMask != IntPtr.Zero) DeleteObject(icon.hbmMask);
            if (icon.hbmColor != IntPtr.Zero) DeleteObject(icon.hbmColor);
        }
    }

    private static void CopyRectangle(
        byte* source,
        int sourceStride,
        int sourceX,
        int sourceY,
        byte* destination,
        int destinationStride,
        int destinationX,
        int destinationY,
        int width,
        int height)
    {
        var rowBytes = width * 4;
        for (var row = 0; row < height; row++)
        {
            Buffer.MemoryCopy(
                source + ((sourceY + row) * sourceStride) + (sourceX * 4),
                destination + ((destinationY + row) * destinationStride) + (destinationX * 4),
                rowBytes,
                rowBytes);
        }
    }

    private bool EnsureCursorSurface()
    {
        if (_cursorBitmap != IntPtr.Zero && _cursorDc != IntPtr.Zero)
            return true;

        ReleaseCursorSurface();
        _cursorDc = CreateCompatibleDC(IntPtr.Zero);
        if (_cursorDc == IntPtr.Zero)
            return false;

        var info = CreateBitmapInfo(CursorSurfaceSize, CursorSurfaceSize, CursorSurfaceSize * 4);
        _cursorBitmap = CreateDIBSection(_cursorDc, ref info, DIB_RGB_COLORS, out _cursorBits, IntPtr.Zero, 0);
        if (_cursorBitmap == IntPtr.Zero)
        {
            ReleaseCursorSurface();
            return false;
        }

        _cursorPreviousBitmap = SelectObject(_cursorDc, _cursorBitmap);
        return true;
    }

    private void EnsureFullSurface(int width, int height, int stride)
    {
        if (_fullBitmap != IntPtr.Zero && _fullWidth == width && _fullHeight == height && _fullStride == stride)
            return;

        ReleaseFullSurface();
        _fullDc = CreateCompatibleDC(IntPtr.Zero);
        if (_fullDc == IntPtr.Zero)
            return;

        var info = CreateBitmapInfo(width, height, stride);
        _fullBitmap = CreateDIBSection(_fullDc, ref info, DIB_RGB_COLORS, out _fullBits, IntPtr.Zero, 0);
        if (_fullBitmap == IntPtr.Zero)
        {
            ReleaseFullSurface();
            return;
        }

        _fullPreviousBitmap = SelectObject(_fullDc, _fullBitmap);
        _fullWidth = width;
        _fullHeight = height;
        _fullStride = stride;
    }

    private static BITMAPINFO CreateBitmapInfo(int width, int height, int stride) =>
        new()
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)sizeof(BITMAPINFOHEADER),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB,
                biSizeImage = (uint)(stride * Math.Abs(height))
            }
        };

    private void ReleaseCursorSurface()
    {
        if (_cursorDc != IntPtr.Zero)
        {
            if (_cursorPreviousBitmap != IntPtr.Zero)
                SelectObject(_cursorDc, _cursorPreviousBitmap);
            if (_cursorBitmap != IntPtr.Zero)
                DeleteObject(_cursorBitmap);
            DeleteDC(_cursorDc);
        }

        _cursorDc = IntPtr.Zero;
        _cursorBitmap = IntPtr.Zero;
        _cursorPreviousBitmap = IntPtr.Zero;
        _cursorBits = IntPtr.Zero;
    }

    private void ReleaseFullSurface()
    {
        if (_fullDc != IntPtr.Zero)
        {
            if (_fullPreviousBitmap != IntPtr.Zero)
                SelectObject(_fullDc, _fullPreviousBitmap);
            if (_fullBitmap != IntPtr.Zero)
                DeleteObject(_fullBitmap);
            DeleteDC(_fullDc);
        }

        _fullDc = IntPtr.Zero;
        _fullBitmap = IntPtr.Zero;
        _fullPreviousBitmap = IntPtr.Zero;
        _fullBits = IntPtr.Zero;
        _fullWidth = 0;
        _fullHeight = 0;
        _fullStride = 0;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            ReleaseCursorSurface();
            ReleaseFullSurface();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public uint cbSize;
        public uint flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public int fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }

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

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO cursorInfo);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO iconInfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DrawIconEx(
        IntPtr hdc,
        int x,
        int y,
        IntPtr hIcon,
        int cxWidth,
        int cyWidth,
        uint istepIfAniCur,
        IntPtr hbrFlickerFreeDraw,
        uint diFlags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hDc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hDc,
        ref BITMAPINFO pbmi,
        uint usage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint offset);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr hObject, int cbSize, ref BITMAP bitmap);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hDc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hDc);
}
