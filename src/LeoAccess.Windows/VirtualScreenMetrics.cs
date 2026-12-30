using System.Runtime.InteropServices;

namespace LeoAccess.Windows;

/// <summary>
/// Physical bounds of the Windows virtual desktop. Secure-desktop capture and input
/// must use the full virtual screen, not only the primary monitor.
/// </summary>
public readonly record struct VirtualScreenMetrics(int X, int Y, int Width, int Height)
{
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    public static VirtualScreenMetrics Get()
    {
        var x = GetSystemMetrics(SmXVirtualScreen);
        var y = GetSystemMetrics(SmYVirtualScreen);
        var width = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        var height = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));
        return new VirtualScreenMetrics(x, y, width, height);
    }

    public int CenterX => X + (Width / 2);
    public int CenterY => Y + (Height / 2);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
