using System.Runtime.InteropServices;
using LeoAccess.Media.Windows;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class GdiCursorCompositorTests
{
    [Fact]
    public void Composite_DrawsVisibleWindowCursorIntoMonitorFrame()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var positioned = SetCursorPos(300, 300);
        var read = GetCursorPos(out var point);
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" && (!positioned || !read))
            return; // Headless CI runners have no interactive cursor.

        Assert.True(positioned);
        Assert.True(read);

        const int width = 640;
        const int height = 480;
        const int stride = width * 4;
        var frame = new byte[stride * height];

        using var compositor = new GdiCursorCompositor();
        compositor.Composite(frame, width, height, stride, 0, 0);

        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" && !compositor.LastCursorVisible)
            return; // No visible cursor is exposed by the hosted runner desktop.

        Assert.True(compositor.LastCursorVisible);
        Assert.True(compositor.LastDrawSucceeded);

        var changed = 0;
        for (var y = Math.Max(0, point.Y - 24); y < Math.Min(height, point.Y + 24); y++)
        {
            for (var x = Math.Max(0, point.X - 24); x < Math.Min(width, point.X + 24); x++)
            {
                var offset = (y * stride) + (x * 4);
                if (frame[offset] != 0 || frame[offset + 1] != 0 || frame[offset + 2] != 0)
                    changed++;
            }
        }

        Assert.True(changed > 5, $"Expected the real cursor to be composited; changed pixels={changed} at {point.X},{point.Y}.");
    }

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }
}
