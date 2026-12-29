using Microsoft.AspNetCore.SignalR.Client;

namespace LeoAccess.Controller.Services;

/// <summary>
/// Keeps retrying SignalR connections with a capped backoff. The default
/// automatic-reconnect policy stops after a short list; a sleeping laptop or
/// prolonged network outage must be able to recover without a manual restart.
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
