using Microsoft.AspNetCore.SignalR.Client;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Keeps the Host control-plane retry loop alive with a capped backoff. The
/// outer Agent loop also reconnects, but this prevents SignalR from closing the
/// hub permanently after a short outage or laptop sleep.
/// </summary>
internal sealed class InfiniteHubRetryPolicy : IRetryPolicy
{
    private static readonly TimeSpan[] Delays =
    [
        TimeSpan.Zero,
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30)
    ];

    public TimeSpan? NextRetryDelay(RetryContext retryContext) =>
        Delays[Math.Min(Math.Max(0, retryContext.PreviousRetryCount), Delays.Length - 1)];
}
