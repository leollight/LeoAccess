using System.Collections.Concurrent;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Host.Agent;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class SessionPreviewContinuityTests
{
    [Fact]
    public async Task PreviewPublisher_KeepsProducingFramesOnAStaticDesktop()
    {
        var frames = new ConcurrentQueue<CaptureFramePreviewDto>();
        var logger = new AgentLogger();
        var publisher = new SessionPreviewPublisher(logger, dto =>
        {
            frames.Enqueue(dto);
            return Task.CompletedTask;
        });

        var sessionId = Guid.NewGuid();
        try
        {
            publisher.Start(sessionId);
            await Task.Delay(TimeSpan.FromSeconds(6));

            Assert.True(frames.Count >= 2,
                $"Expected at least two continuous preview frames, received {frames.Count}.");
            Assert.All(frames, frame =>
            {
                Assert.Equal(sessionId, frame.SessionId);
                Assert.False(string.IsNullOrWhiteSpace(frame.JpegBase64));
                Assert.True(frame.Width > 0);
                Assert.True(frame.Height > 0);
            });
        }
        finally
        {
            await publisher.StopAsync();
            await publisher.DisposeAsync();
        }
    }
}
