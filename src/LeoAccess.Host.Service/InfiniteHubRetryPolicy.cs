using Microsoft.AspNetCore.SignalR.Client;

namespace LeoAccess.Host.Service;

/// <summary>
/// Keeps the Host service control-plane reconnects alive with a capped backoff.
/// The default automatic-reconnect policy gives up after a short list; a sleeping
/// machine or prolonged outage must recover without restarting the service.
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
        GetDelay((int)retryContext.PreviousRetryCount);

    internal static TimeSpan GetDelay(int previousRetryCount) =>
        Delays[Math.Min(Math.Max(0, previousRetryCount), Delays.Length - 1)];
}
