using System.Collections.Concurrent;
using System.Windows.Media;

namespace LeoAccess.Controller;

/// <summary>Caches frozen brushes used by high-frequency controller UI updates.</summary>
internal static class UiBrushes
{
    private static readonly ConcurrentDictionary<(byte R, byte G, byte B), SolidColorBrush> Cache = new();

    public static SolidColorBrush FromRgb(byte r, byte g, byte b) =>
        Cache.GetOrAdd((r, g, b), key =>
        {
            var brush = new SolidColorBrush(Color.FromRgb(key.R, key.G, key.B));
            brush.Freeze();
            return brush;
        });
}
