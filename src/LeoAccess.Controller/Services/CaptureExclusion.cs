using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Hides LEO ACCESS windows from screen capture while leaving them visible on the local display.
/// This is what makes single-PC loopback testing usable: the Host captures the desktop but never
/// sees the Controller window, so the remote image does not recursively contain itself.
/// On a normal two-PC setup it has no effect because the Controller windows are not on the Host PC.
/// </summary>
public static class CaptureExclusion
{
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const uint WDA_MONITOR = 0x00000001;

    public static void Exclude(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            return;

        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
        {
            Apply(window);
            return;
        }

        window.SourceInitialized += (_, _) => Apply(window);
    }

    private static void Apply(Window window)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero)
                return;

            // WDA_EXCLUDEFROMCAPTURE: window is invisible to DXGI/WGC/BitBlt capture but normal on screen.
            // Fall back to WDA_MONITOR (blank capture) on builds that reject the newer flag.
            if (!SetWindowDisplayAffinity(handle, WDA_EXCLUDEFROMCAPTURE))
                SetWindowDisplayAffinity(handle, WDA_MONITOR);
        }
        catch
        {
            // Capture exclusion is a testing/UX enhancement; never fail window creation over it.
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);
}
