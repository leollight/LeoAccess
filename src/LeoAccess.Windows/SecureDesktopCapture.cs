using System.IO;
using System.Runtime.InteropServices;

namespace LeoAccess.Windows;

/// <summary>
/// Small helper process created on winsta0\Winlogon. DXGI/WGC cannot capture the secure
/// desktop, but GDI can read the Winlogon/LockApp surface from a process attached to that
/// desktop. Frames are written as a tiny raw header + BGRA buffer for the Agent provider.
/// </summary>
public static class SecureDesktopCapture
{
    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const uint DESKTOP_READOBJECTS = 0x0001;
    private const uint DESKTOP_WRITEOBJECTS = 0x0080;
    private const uint DESKTOP_SWITCHDESKTOP = 0x0100;
    private const uint EsContinuous = 0x80000000;
    private const uint EsDisplayRequired = 0x00000002;

    public static bool Run(string framePath)
    {
        using var mutex = new Mutex(initiallyOwned: true, name: @"Global\LeoAccess.LockCapture", out var created);
        if (!created)
            return true;

        try
        {
            var desktop = OpenInputDesktop(0, false,
                DESKTOP_READOBJECTS | DESKTOP_WRITEOBJECTS | DESKTOP_SWITCHDESKTOP);
            if (desktop == IntPtr.Zero)
                desktop = OpenDesktop("Winlogon", 0, false,
                    DESKTOP_READOBJECTS | DESKTOP_WRITEOBJECTS | DESKTOP_SWITCHDESKTOP);
            if (desktop != IntPtr.Zero)
            {
                SetThreadDesktop(desktop);
            }

            var width = Math.Max(1, GetSystemMetrics(SM_CXSCREEN));
            var height = Math.Max(1, GetSystemMetrics(SM_CYSCREEN));
            var screenDc = GetDC(IntPtr.Zero);
            var memoryDc = CreateCompatibleDC(screenDc);
            var bitmap = CreateCompatibleBitmap(screenDc, width, height);
            var previous = SelectObject(memoryDc, bitmap);
            try
            {
                var pixels = new byte[width * height * 4];
                var info = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                        biWidth = width,
                        biHeight = -height,
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = BI_RGB
                    }
                };
                var header = new byte[8];
                var deadline = DateTimeOffset.UtcNow.AddMinutes(10);
                SetThreadExecutionState(EsContinuous | EsDisplayRequired);
                mouse_event(0x0001, 4, 0, 0, UIntPtr.Zero); // wake the display
                Thread.Sleep(900);
                while (DateTimeOffset.UtcNow < deadline)
                {
                    if (!BitBlt(memoryDc, 0, 0, width, height, screenDc, 0, 0, SRCCOPY | CAPTUREBLT))
                    {
                        Thread.Sleep(250);
                        continue;
                    }

                    if (GetDIBits(memoryDc, bitmap, 0, (uint)height, pixels, ref info, DIB_RGB_COLORS) > 0)
                    {
                        var temp = framePath + ".tmp";
                        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.Read))
                        {
                            BitConverter.TryWriteBytes(header.AsSpan(0, 4), width);
                            BitConverter.TryWriteBytes(header.AsSpan(4, 4), height);
                            stream.Write(header);
                            stream.Write(pixels);
                        }
                        File.Move(temp, framePath, overwrite: true);
                    }

                    Thread.Sleep(180);
                }
            }
            finally
            {
                if (previous != IntPtr.Zero) SelectObject(memoryDc, previous);
                DeleteObject(bitmap);
                DeleteDC(memoryDc);
                ReleaseDC(IntPtr.Zero, screenDc);
                if (desktop != IntPtr.Zero) CloseDesktop(desktop);
            }

            return true;
        }
        catch
        {
            return false;
        }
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

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr OpenDesktop(string desktop, uint flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height, IntPtr src, int srcX, int srcY, uint rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr hdc, IntPtr bitmap, uint start, uint lines, byte[] bits, ref BITMAPINFO info, uint usage);
    [DllImport("kernel32.dll")] private static extern bool SetThreadExecutionState(uint flags);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extraInfo);
}
