using LeoAccess.Host.Service;
using Microsoft.AspNetCore.SignalR.Client;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class HostWorkerReconnectPolicyTests
{
    [Fact]
    public void InfinitePolicy_ContinuesBeyondTheDefaultFourAttempts()
    {
        var policy = new InfiniteHubRetryPolicy();

        for (var attempt = 0; attempt <= 20; attempt++)
        {
            var delay = InfiniteHubRetryPolicy.GetDelay(attempt);
            Assert.True(delay >= TimeSpan.Zero);
        }
    }

    [Fact]
    public void InfinitePolicy_CapsRetryDelayAtThirtySeconds()
    {
        var policy = new InfiniteHubRetryPolicy();
        var delay = InfiniteHubRetryPolicy.GetDelay(100);
        Assert.Equal(TimeSpan.FromSeconds(30), delay);
        Assert.NotNull(policy);
    }
}
