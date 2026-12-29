using LeoAccess.Host.Agent;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class SecureDesktopPipeRelayTests
{
    private static string Cmd => Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";

    [Fact]
    public async Task Relay_DrainsLargeStderr_WithoutDeadlocking()
    {
        var result = await SecureDesktopPipeClient.RunRelayProcessAsync(
            Cmd,
            ["/d", "/c", "for /L %i in (1,1,50000) do @echo x 1>&2 & echo OK-large-stderr"],
            TimeSpan.FromSeconds(20),
            CancellationToken.None);

        Assert.StartsWith("OK-large-stderr", result);
    }

    [Fact]
    public async Task Relay_TimesOut_AndKillsTheChild()
    {
        var result = await SecureDesktopPipeClient.RunRelayProcessAsync(
            Cmd,
            ["/d", "/c", "ping -n 10 127.0.0.1 >nul & echo OK-late"],
            TimeSpan.FromMilliseconds(300),
            CancellationToken.None);

        Assert.Contains("timed out", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Relay_HonoursCancellation()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var result = await SecureDesktopPipeClient.RunRelayProcessAsync(
            Cmd,
            ["/d", "/c", "ping -n 10 127.0.0.1 >nul & echo OK-late"],
            TimeSpan.FromSeconds(20),
            cts.Token);

        Assert.Contains("cancelled", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Relay_ReportsStartupFailure()
    {
        var result = await SecureDesktopPipeClient.RunRelayProcessAsync(
            Path.Combine(Path.GetTempPath(), $"missing-relay-{Guid.NewGuid():N}.exe"),
            [],
            TimeSpan.FromSeconds(2),
            CancellationToken.None);

        Assert.StartsWith("Secure-desktop relay error", result);
    }
}
