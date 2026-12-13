using System.Runtime.InteropServices;
using System.Runtime.Versioning;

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

    private readonly object _sync = new();
    private IntPtr _memoryDc;
    private IntPtr _bitmap;
    private IntPtr _previousBitmap;
    private IntPtr _bits;
    private int _width;
    private int _height;
    private int _stride;

    internal bool LastCursorVisible { get; private set; }
    internal bool LastDrawSucceeded { get; private set; }
    internal int LastDrawError { get; private set; }

    public void Composite(byte[] pixels, int width, int height, int stride, int monitorLeft, int monitorTop)
    {
        if (pixels.Length < stride * height || width <= 0 || height <= 0)
            return;

        lock (_sync)
        {
            EnsureSurface(width, height, stride);
            if (_bits == IntPtr.Zero || _memoryDc == IntPtr.Zero)
                return;

            var length = stride * height;
            fixed (byte* source = pixels)
            {
                Buffer.MemoryCopy(source, (void*)_bits, length, length);
            }

            var cursor = new CURSORINFO { cbSize = (uint)sizeof(CURSORINFO) };
            LastCursorVisible = GetCursorInfo(ref cursor)
                && (cursor.flags & CURSOR_SHOWING) != 0
                && cursor.hCursor != IntPtr.Zero;
            if (LastCursorVisible)
            {
                if (GetIconInfo(cursor.hCursor, out var icon))
                {
                    try
                    {
                        var x = cursor.ptScreenPos.x - monitorLeft - (int)icon.xHotspot;
                        var y = cursor.ptScreenPos.y - monitorTop - (int)icon.yHotspot;
                        if (x > -64 && y > -64 && x < width + 64 && y < height + 64)
                        {
                            LastDrawSucceeded = DrawIconEx(_memoryDc, x, y, cursor.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
                            LastDrawError = LastDrawSucceeded ? 0 : Marshal.GetLastWin32Error();
                        }
                    }
                    finally
                    {
                        if (icon.hbmMask != IntPtr.Zero) DeleteObject(icon.hbmMask);
                        if (icon.hbmColor != IntPtr.Zero) DeleteObject(icon.hbmColor);
                    }
                }
            }

            fixed (byte* destination = pixels)
            {
                Buffer.MemoryCopy((void*)_bits, destination, length, length);
            }
        }
    }

    private void EnsureSurface(int width, int height, int stride)
    {
        if (_bitmap != IntPtr.Zero && _width == width && _height == height && _stride == stride)
            return;

        ReleaseSurface();

        _memoryDc = CreateCompatibleDC(IntPtr.Zero);
        if (_memoryDc == IntPtr.Zero)
            return;

        var info = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)sizeof(BITMAPINFOHEADER),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB,
                biSizeImage = (uint)(stride * height)
            }
        };

        _bitmap = CreateDIBSection(_memoryDc, ref info, DIB_RGB_COLORS, out _bits, IntPtr.Zero, 0);
        if (_bitmap == IntPtr.Zero)
        {
            DeleteDC(_memoryDc);
            _memoryDc = IntPtr.Zero;
            _bits = IntPtr.Zero;
            return;
        }

        _previousBitmap = SelectObject(_memoryDc, _bitmap);
        _width = width;
        _height = height;
        _stride = stride;
    }

    private void ReleaseSurface()
    {
        if (_memoryDc != IntPtr.Zero)
        {
            if (_previousBitmap != IntPtr.Zero)
                SelectObject(_memoryDc, _previousBitmap);
            if (_bitmap != IntPtr.Zero)
                DeleteObject(_bitmap);
            DeleteDC(_memoryDc);
        }

        _memoryDc = IntPtr.Zero;
        _bitmap = IntPtr.Zero;
        _previousBitmap = IntPtr.Zero;
        _bits = IntPtr.Zero;
        _width = 0;
        _height = 0;
        _stride = 0;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            ReleaseSurface();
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
    private static extern IntPtr SelectObject(IntPtr hDc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hDc);
}
