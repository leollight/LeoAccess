using System.Diagnostics;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Media;
using LeoAccess.Media.WebRtc;
using SIPSorceryMedia.Abstractions;
using Xunit;

namespace LeoAccess.Security.Tests;

public sealed class Stage4ScreenQualityTests
{
    [Theory]
    [InlineData(0, 0, 0, 2)]
    [InlineData(255, 255, 255, 2)]
    [InlineData(15, 23, 42, 4)]
    [InlineData(23, 105, 255, 4)]
    [InlineData(16, 185, 129, 5)]
    [InlineData(220, 38, 38, 10)]
    public void FullRangeVp8RoundTrip_PreservesTrueBlacksWhites_AndDesktopColorFidelity(
        byte r, byte g, byte b, int maxChannelError)
    {
        const int w = 32;
        const int h = 32;
        var bgra = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            bgra[i * 4] = b;
            bgra[i * 4 + 1] = g;
            bgra[i * 4 + 2] = r;
            bgra[i * 4 + 3] = 255;
        }

        using var encoder = new Vp8VideoEncoderAdapter();
        using var decoder = new Vp8VideoDecoderAdapter();

        var encoded = encoder.EncodeFrame(
            new VideoFrame(w, h, 1000, bgra, w * 4, 0),
            targetBitrateKbps: 15000,
            maxWidth: w,
            maxHeight: h,
            quantizerIndex: 4);

        var decoded = Assert.Single(decoder.DecodeFrame(encoded, VideoPixelFormatsEnum.Bgr));
        var centerOffset = ((h / 2) * w + (w / 2)) * 3;
        var outB = decoded.PixelData[centerOffset];
        var outG = decoded.PixelData[centerOffset + 1];
        var outR = decoded.PixelData[centerOffset + 2];

        Assert.InRange(Math.Abs(outR - r), 0, maxChannelError);
        Assert.InRange(Math.Abs(outG - g), 0, maxChannelError);
        Assert.InRange(Math.Abs(outB - b), 0, maxChannelError);
    }

    [Fact]
    public void Vp8Encoder_ExposesKeyFrameBitInFirstPayloadByte()
    {
        const int w = 32;
        const int h = 32;
        var bgra = Enumerable.Repeat((byte)128, w * h * 4).ToArray();
        using var encoder = new Vp8VideoEncoderAdapter();
        encoder.ForceKeyFrame();
        var key = encoder.EncodeFrame(new VideoFrame(w, h, 1000, bgra, w * 4, 0), 500, w, h);
        var delta = encoder.EncodeFrame(new VideoFrame(w, h, 1100, bgra, w * 4, 0), 500, w, h);

        Assert.True(key.Length > 0 && delta.Length > 0);
        Assert.True(Vp8FrameInspector.IsKeyFrame(key), $"Expected key frame tag, first bytes: {BitConverter.ToString(key.Take(8).ToArray())}");
        Assert.False(Vp8FrameInspector.IsKeyFrame(delta), $"Expected inter frame tag, first bytes: {BitConverter.ToString(delta.Take(8).ToArray())}");
    }

    [Fact]
    public void Vp8KeyFrameInspector_ReadsDimensions_AndRejectsTruncatedFrames()
    {
        const int w = 64;
        const int h = 48;
        var bgra = Enumerable.Repeat((byte)96, w * h * 4).ToArray();
        using var encoder = new Vp8VideoEncoderAdapter();
        encoder.ForceKeyFrame();
        var key = encoder.EncodeFrame(new VideoFrame(w, h, 1000, bgra, w * 4, 0), 2000, w, h);

        Assert.True(Vp8FrameInspector.TryReadKeyFrameDimensions(key, out var parsedW, out var parsedH));
        Assert.Equal(w, parsedW);
        Assert.Equal(h, parsedH);

        Assert.False(Vp8FrameInspector.TryReadKeyFrameDimensions(key.AsSpan(0, 8), out _, out _));
        var corrupted = key.ToArray();
        corrupted[4] = 0x00;
        Assert.False(Vp8FrameInspector.TryReadKeyFrameDimensions(corrupted, out _, out _));
    }

    [Fact]
    public void Vp8Decoder_ResetOnKeyFrame_HandlesResolutionChange()
    {
        using var encoder = new Vp8VideoEncoderAdapter();
        using var decoder = new Vp8VideoDecoderAdapter();

        var firstBgra = Enumerable.Repeat((byte)64, 64 * 48 * 4).ToArray();
        encoder.ForceKeyFrame();
        var first = encoder.EncodeFrame(new VideoFrame(64, 48, 1000, firstBgra, 64 * 4, 0), 2000, 64, 48);
        var firstFrame = Assert.Single(decoder.DecodeFrame(first, VideoPixelFormatsEnum.Bgr, resetDecoder: true));
        Assert.Equal(64, firstFrame.Width);
        Assert.Equal(48, firstFrame.Height);

        // The Host recreates its encoder when adaptive quality changes dimensions, so
        // the next keyframe belongs to a new resolution/stream.
        var secondBgra = Enumerable.Repeat((byte)160, 96 * 64 * 4).ToArray();
        encoder.ForceKeyFrame();
        var second = encoder.EncodeFrame(new VideoFrame(96, 64, 2000, secondBgra, 96 * 4, 0), 2500, 96, 64);
        var secondFrame = Assert.Single(decoder.DecodeFrame(second, VideoPixelFormatsEnum.Bgr, resetDecoder: true));
        Assert.Equal(96, secondFrame.Width);
        Assert.Equal(64, secondFrame.Height);

        // Inter frames must decode against the newly reset reference frame.
        var interBgra = secondBgra.ToArray();
        interBgra[0] = 0;
        var inter = encoder.EncodeFrame(new VideoFrame(96, 64, 2100, interBgra, 96 * 4, 0), 2500, 96, 64);
        Assert.False(Vp8FrameInspector.IsKeyFrame(inter));
        var interFrame = Assert.Single(decoder.DecodeFrame(inter, VideoPixelFormatsEnum.Bgr, resetDecoder: false));
        Assert.Equal(96, interFrame.Width);
        Assert.Equal(64, interFrame.Height);
    }

    [Fact]
    public void Vp8Decoder_RepeatedPeriodicKeyFrameAtSameResolution_ReusesCodec()
    {
        using var encoder = new Vp8VideoEncoderAdapter();
        using var decoder = new Vp8DecoderCore();

        var bgra = Enumerable.Repeat((byte)80, 64 * 48 * 4).ToArray();
        encoder.ForceKeyFrame();
        var first = encoder.EncodeFrame(new VideoFrame(64, 48, 1000, bgra, 64 * 4, 0), 2000, 64, 48);
        Assert.Single(decoder.Decode(first, VideoPixelFormatsEnum.Bgr, reset: true));
        Assert.Equal(1, decoder.ResetCount);

        // Periodic keyframe, same resolution: VP8 is self-contained and must not
        // destroy the reference buffers every two seconds.
        encoder.ForceKeyFrame();
        var periodic = encoder.EncodeFrame(new VideoFrame(64, 48, 2500, bgra, 64 * 4, 0), 2000, 64, 48);
        Assert.Single(decoder.Decode(periodic, VideoPixelFormatsEnum.Bgr, reset: true));
        Assert.Equal(1, decoder.ResetCount);

        var inter = encoder.EncodeFrame(new VideoFrame(64, 48, 2600, bgra, 64 * 4, 0), 2000, 64, 48);
        Assert.False(Vp8FrameInspector.IsKeyFrame(inter));
        Assert.Single(decoder.Decode(inter, VideoPixelFormatsEnum.Bgr, reset: false));
        Assert.Equal(1, decoder.ResetCount);
    }

    [Fact]
    public void AreaFilteredDownscale_PreservesThinWhiteLinesAndTextStems_AtFastEncodeSpeed()
    {
        // Build a 1920x1080 dark canvas with thin 1px white vertical & horizontal text/hairlines
        const int srcW = 1920;
        const int srcH = 1080;
        var bgra = new byte[srcW * srcH * 4];
        for (var y = 0; y < srcH; y++)
        {
            for (var x = 0; x < srcW; x++)
            {
                var idx = (y * srcW + x) * 4;
                var isHairline = x % 7 == 0 || y % 9 == 0;
                bgra[idx] = isHairline ? (byte)255 : (byte)20;
                bgra[idx + 1] = isHairline ? (byte)255 : (byte)20;
                bgra[idx + 2] = isHairline ? (byte)255 : (byte)20;
                bgra[idx + 3] = 255;
            }
        }

        const int dstW = 1440;
        const int dstH = 810;
        var dest = new byte[VideoFrameConverter.GetI420BufferSize(dstW, dstH)];
        var frame = new VideoFrame(srcW, srcH, 1000, bgra, srcW * 4, 0);

        var sw = Stopwatch.StartNew();
        VideoFrameConverter.ConvertBgraToI420(frame, dstW, dstH, dest);
        sw.Stop();

        // Check Y plane variance (hairlines retained across downscaled output instead of dropped/all-dark)
        byte minY = 255, maxY = 0;
        for (var i = 0; i < dstW * dstH; i++)
        {
            var yVal = dest[i];
            if (yVal < minY) minY = yVal;
            if (yVal > maxY) maxY = yVal;
        }
        Assert.True(maxY - minY >= 35, $"Downscaled hairlines lost contrast (minY={minY}, maxY={maxY}).");
        // Keep a generous ceiling for shared CI runners; this still catches accidental
        // order-of-magnitude regressions in the area-averaged downscaler.
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Area downscale took unexpectedly long: {sw.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public void ProductionDesktopProfile_UsesReadableQuantizerAndPeriodicKeyframes()
    {
        // Host View Only profile: 1080p target, 720p floor, 2.5-12 Mbps.
        Assert.InRange(AdaptiveQualityController.ComputeQuantizerIndex(6000, 2500, 12000), 4, 32);
        Assert.InRange(AdaptiveQualityController.ComputeQuantizerIndex(12000, 2500, 12000), 4, 20);
        Assert.InRange(AdaptiveQualityController.ComputeQuantizerIndex(2500, 2500, 12000), 30, 48);

        const int w = 64;
        const int h = 48;
        var bgra = Enumerable.Repeat((byte)128, w * h * 4).ToArray();
        using var encoder = new Vp8VideoEncoderAdapter(keyframeIntervalFrames: 30);
        encoder.ForceKeyFrame();
        var first = encoder.EncodeFrame(new VideoFrame(w, h, 1000, bgra, w * 4, 0), 6000, w, h);
        var second = encoder.EncodeFrame(new VideoFrame(w, h, 1100, bgra, w * 4, 0), 6000, w, h);

        Assert.True(Vp8FrameInspector.IsKeyFrame(first));
        Assert.False(Vp8FrameInspector.IsKeyFrame(second));
        Assert.True(first.Length > 0 && second.Length > 0);
    }

    [Fact]
    public void AdaptiveQualityController_Uses1080pStartOn4KHosts_AndStepsUpOnlyUnderHealthyTelemetry()
    {
        var now = DateTimeOffset.UtcNow;
        var config4k = new MediaQualityConfigDto(
            MaxWidth: 3840,
            MaxHeight: 2160,
            MinWidth: 1280,
            MinHeight: 720,
            MinFps: 10,
            TargetFps: 30,
            MinBitrateKbps: 1500,
            MaxBitrateKbps: 15000);

        // 1. 1080p host starts directly at native 1920x1080
        var ctrl1080 = new AdaptiveQualityController(config4k, sourceWidth: 1920, sourceHeight: 1080, utcNow: () => now);
        Assert.Equal(1920, ctrl1080.CurrentDecision.TargetWidth);
        Assert.Equal(1080, ctrl1080.CurrentDecision.TargetHeight);

        // 2. 4K host starts safely at 1920x1080 (NOT forced 4K on connect)
        var ctrl4k = new AdaptiveQualityController(config4k, sourceWidth: 3840, sourceHeight: 2160, utcNow: () => now);
        Assert.Equal(1920, ctrl4k.CurrentDecision.TargetWidth);
        Assert.Equal(1080, ctrl4k.CurrentDecision.TargetHeight);
        Assert.Equal(6000, ctrl4k.CurrentDecision.TargetBitrateKbps);

        // Healthy telemetry over upgrade dwell advances bitrate & resolution toward 4K / 15 Mbps ceiling
        for (var i = 0; i < 6; i++)
        {
            now = now.AddSeconds(9);
            _ = ctrl4k.Evaluate(new AdaptiveTelemetrySnapshot(
                EncodeDurationMs: 12.0,
                DecodeDurationMs: 6.0,
                RttMs: 15.0,
                PacketLossPercent: 0.0,
                RenderedFps: 30.0,
                DroppedFramesDelta: 0,
                QueueDepth: 0,
                IsConnected: true));
        }

        Assert.True(ctrl4k.CurrentDecision.TargetWidth > 1920, $"Expected adaptive upgrade above 1920w, got {ctrl4k.CurrentDecision.TargetWidth}.");
        Assert.True(ctrl4k.CurrentDecision.TargetBitrateKbps > 6000);
        Assert.True(ctrl4k.CurrentDecision.QuantizerIndex <= 20);
    }
}
