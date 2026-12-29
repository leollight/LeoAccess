using LeoAccess.Controller.Services;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class AsyncOperationGuardTests
{
    [Fact]
    public void Guard_RejectsConcurrentLease_AndAllowsReentryAfterDispose()
    {
        var guard = new AsyncOperationGuard();

        using (var lease = guard.TryEnter())
        {
            Assert.NotNull(lease);
            Assert.Null(guard.TryEnter());
        }

        using var next = guard.TryEnter();
        Assert.NotNull(next);
    }

    [Fact]
    public void Guard_ReleasesAfterException()
    {
        var guard = new AsyncOperationGuard();

        Assert.Throws<InvalidOperationException>((Action)(() =>
        {
            using var lease = guard.TryEnter();
            throw new InvalidOperationException("boom");
        }));

        using var next = guard.TryEnter();
        Assert.NotNull(next);
    }
}
