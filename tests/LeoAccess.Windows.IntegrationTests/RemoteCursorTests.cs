using LeoAccess.Controller.Rendering;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class RemoteCursorTests
{
    [Fact]
    public void CursorMapper_AlignsToLetterboxedVideo_AtCenterAndCorners()
    {
        // 1920x1080 source in a 1000x700 viewport -> 1000x562.5 rendered, 68.75px top/bottom bars.
        Assert.True(RemoteCursorMapper.TryMap(0.5, 0.5, 1920, 1080, 1000, 700, out var cx, out var cy));
        Assert.Equal(500, cx, 3);
        Assert.Equal(350, cy, 3);

        Assert.True(RemoteCursorMapper.TryMap(0, 0, 1920, 1080, 1000, 700, out var x0, out var y0));
        Assert.Equal(0, x0, 3);
        Assert.Equal(68.75, y0, 3);

        Assert.True(RemoteCursorMapper.TryMap(1, 1, 1920, 1080, 1000, 700, out var x1, out var y1));
        Assert.Equal(1000, x1, 3);
        Assert.Equal(631.25, y1, 3);
    }

    [Fact]
    public void CursorMapper_RecalculatesAfterViewportResize_AndRejectsInvalidInput()
    {
        Assert.True(RemoteCursorMapper.TryMap(0.75, 0.25, 1600, 900, 800, 600, out var firstX, out var firstY));
        Assert.True(RemoteCursorMapper.TryMap(0.75, 0.25, 1600, 900, 1200, 900, out var secondX, out var secondY));
        Assert.NotEqual(firstX, secondX, 3);
        Assert.NotEqual(firstY, secondY, 3);

        Assert.False(RemoteCursorMapper.TryMap(double.NaN, 0.5, 1920, 1080, 800, 600, out _, out _));
        Assert.False(RemoteCursorMapper.TryMap(-0.1, 0.5, 1920, 1080, 800, 600, out _, out _));
        Assert.False(RemoteCursorMapper.TryMap(0.5, 1.1, 1920, 1080, 800, 600, out _, out _));
        Assert.False(RemoteCursorMapper.TryMap(0.5, 0.5, 0, 1080, 800, 600, out _, out _));
        Assert.False(RemoteCursorMapper.TryMap(0.5, 0.5, 1920, 1080, 0, 600, out _, out _));
    }
}
