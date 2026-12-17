using LeoAccess.Media;
using LeoAccess.Media.Windows;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class GdiCaptureFallbackTests
{
    [Fact]
    public async Task GdiProvider_ProducesContinuousFramesWithinThreeSeconds()
    {
        // A privacy test may have left the process-wide flag set; GDI intentionally
        // steps aside while the privacy overlay is active.
        ScreenCapturePrivacy.IsPrivacyScreenActive = false;

        var provider = new GdiScreenCaptureProvider();
        try
        {
            await provider.InitializeAsync(
                new CaptureOptions(MonitorIndex: 0, TargetFps: 2, IncludeCursor: true),
                CancellationToken.None);

            for (var i = 0; i < 3; i++)
            {
                var frame = await provider.CaptureNextFrameAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(3));
                Assert.NotNull(frame);
                Assert.True(frame!.Width > 0);
                Assert.True(frame.Height > 0);
                Assert.False(frame.BgraData.IsEmpty);
            }
        }
        finally
        {
            await provider.DisposeAsync();
        }
    }
}
