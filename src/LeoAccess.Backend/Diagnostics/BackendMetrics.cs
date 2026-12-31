using System.Diagnostics.Metrics;

namespace LeoAccess.Backend.Diagnostics;

/// <summary>
/// Opt-in backend metrics for the Phase 1 hot paths. Read them with
/// `dotnet-counters` or an OpenTelemetry meter listener.
/// </summary>
public static class BackendMetrics
{
    public static readonly Meter Meter = new("LeoAccess.Backend", "1.0");

    public static readonly Histogram<double> InvitationListMilliseconds =
        Meter.CreateHistogram<double>("backend.invitations.list.ms", "ms");

    public static readonly Counter<long> RemoteInputEvents =
        Meter.CreateCounter<long>("backend.input.events");

    public static readonly Histogram<double> RemoteInputMilliseconds =
        Meter.CreateHistogram<double>("backend.input.ms", "ms");
}
