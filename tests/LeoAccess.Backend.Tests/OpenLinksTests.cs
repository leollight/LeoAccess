using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace LeoAccess.Backend.Tests;

public sealed class OpenLinksTests
{
    [Fact]
    public async Task MobileAndUnsupportedDevices_GoToLandingPage()
    {
        await using var factory = new BackendTestFactory(turnConfigured: false, authRateLimitPermitCount: 10);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X)");

        using var response = await client.GetAsync("/open/account?target=wallet");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task WindowsBrowser_ReceivesSafeDeepLinkWithoutTokens()
    {
        await using var factory = new BackendTestFactory(turnConfigured: false, authRateLimitPermitCount: 10);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");

        var html = await client.GetStringAsync("/open/account?target=account");

        Assert.Contains("leoaccess://open?target=account", html, StringComparison.Ordinal);
        Assert.Contains("Continue to the LEO ACCESS website", html, StringComparison.Ordinal);
        Assert.DoesNotContain("token=", html, StringComparison.OrdinalIgnoreCase);
    }
}
