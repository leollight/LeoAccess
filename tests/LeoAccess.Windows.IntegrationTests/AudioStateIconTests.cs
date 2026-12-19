using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LeoAccess.Controller.Controls;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class AudioStateIconTests
{
    [Fact]
    public void AudioStateIcon_OffAddsSlash_WithoutChangingTheOnShape()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                foreach (var kind in new[] { AudioStateIconKind.Microphone, AudioStateIconKind.Speaker })
                {
                    var icon = new AudioStateIcon { Kind = kind, IsOn = true, Foreground = Brushes.Black };
                    var on = Render(icon);
                    icon.IsOn = false;
                    var off = Render(icon);
                    Assert.True(on.Count > 0, $"{kind} ON produced no pixels.");
                    Assert.True(off.Count > 0, $"{kind} OFF produced no pixels.");
                    Assert.NotEqual(on.Count, off.Count);
                    Assert.True(AlphaAt(off, 6, 6) > 32, $"{kind} OFF must draw the diagonal slash.");
                    Assert.True(AlphaAt(on, 6, 6) == 0, $"{kind} ON must not draw the slash.");
                    if (kind == AudioStateIconKind.Microphone)
                        Assert.True(off.Count > on.Count, "Microphone OFF must only add the slash.");
                }
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(10));
        if (error is not null)
            throw error;
    }

    private sealed record Rendered(int Count, byte[] Pixels);

    private static int AlphaAt(Rendered rendered, int x, int y) =>
        rendered.Pixels[((y * 32) + x) * 4 + 3];

    private static Rendered Render(AudioStateIcon icon)
    {
        const int size = 32;
        icon.Width = size;
        icon.Height = size;
        icon.Measure(new Size(size, size));
        icon.Arrange(new Rect(0, 0, size, size));
        icon.UpdateLayout();
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(icon);
        var pixels = new byte[size * size * 4];
        bitmap.CopyPixels(pixels, size * 4, 0);
        var count = 0;
        for (var i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] > 32)
                count++;
        }
        return new Rendered(count, pixels);
    }
}
