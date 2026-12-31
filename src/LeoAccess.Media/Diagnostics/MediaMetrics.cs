using System.Diagnostics.Metrics;

namespace LeoAccess.Media.Diagnostics;

/// <summary>
/// Lightweight, opt-in metrics for the media hot paths. The counters are always cheap;
/// histograms are only recorded when a listener has enabled that instrument.
/// </summary>
public static class MediaMetrics
{
    public static readonly Meter Meter = new("LeoAccess.Media", "1.0");

    public static readonly Counter<long> CursorCompositeBytes =
        Meter.CreateCounter<long>("media.cursor.composite.bytes", "bytes");

    public static readonly Histogram<double> CursorCompositeMilliseconds =
        Meter.CreateHistogram<double>("media.cursor.composite.ms", "ms");

    public static readonly Counter<long> DecoderResets =
        Meter.CreateCounter<long>("media.vp8.decoder.resets");

    public static readonly Histogram<double> DecoderMilliseconds =
        Meter.CreateHistogram<double>("media.vp8.decode.ms", "ms");

    public static readonly Histogram<double> RenderMilliseconds =
        Meter.CreateHistogram<double>("controller.render.ms", "ms");

    public static readonly Counter<long> RenderBytes =
        Meter.CreateCounter<long>("controller.render.bytes", "bytes");
}
