namespace LeoAccess.Controller.Rendering;

/// <summary>
/// Maps normalized remote Host cursor coordinates onto the letterboxed Uniform
/// remote-video image. Kept independent of WPF so resizing/scaling math is testable.
/// </summary>
public static class RemoteCursorMapper
{
    public static bool TryMap(
        double normalizedX,
        double normalizedY,
        int sourceWidth,
        int sourceHeight,
        double viewportWidth,
        double viewportHeight,
        out double x,
        out double y)
    {
        x = 0;
        y = 0;
        if (!double.IsFinite(normalizedX) || !double.IsFinite(normalizedY)
            || normalizedX is < 0 or > 1 || normalizedY is < 0 or > 1
            || sourceWidth <= 0 || sourceHeight <= 0
            || viewportWidth <= 1 || viewportHeight <= 1)
        {
            return false;
        }

        var scale = Math.Min(viewportWidth / sourceWidth, viewportHeight / sourceHeight);
        if (!double.IsFinite(scale) || scale <= 0)
            return false;

        var renderedWidth = sourceWidth * scale;
        var renderedHeight = sourceHeight * scale;
        var offsetX = (viewportWidth - renderedWidth) / 2;
        var offsetY = (viewportHeight - renderedHeight) / 2;

        x = offsetX + normalizedX * renderedWidth;
        y = offsetY + normalizedY * renderedHeight;
        return double.IsFinite(x) && double.IsFinite(y);
    }
}
