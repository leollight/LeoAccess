using LeoAccess.Controller.Services;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class DeepLinkValidationTests
{
    [Theory]
    [InlineData("leoaccess://open?target=account", "account")]
    [InlineData("leoaccess://open?target=wallet", "wallet")]
    [InlineData("leoaccess://open?target=CONNECTIONS", "connections")]
    [InlineData("leoaccess://open?target=unknown", "account")]
    [InlineData("leoaccess://account", "account")]
    [InlineData("leoaccess://open?token=ignored", "account")]
    public void ValidDeepLinks_UseWhitelistedTargets(string link, string expected)
    {
        Assert.True(DeepLinkService.TryParseTarget(link, out var target));
        Assert.Equal(expected, target);
    }

    [Theory]
    [InlineData("https://connect.leoaccess.online/open/account?target=account")]
    [InlineData("leoaccess://evil?target=account")]
    [InlineData("not-a-link")]
    public void InvalidDeepLinks_AreRejectedOrDefaultSafely(string link)
    {
        Assert.False(DeepLinkService.TryParseTarget(link, out _));
    }
}
