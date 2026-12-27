using LeoAccess.Controller.Services;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class UpdateLauncherTests
{
    [Fact]
    public void BuildArguments_PreservesUnicodeSpacesAmpersandsAndPercents()
    {
        var payload = "C:\\Payloads\\P\u00E4th & 100% done\\payload";
        var args = UpdateLauncher.BuildArguments(
            "C:\\Temp\\Leo Access\\updater.ps1",
            payload,
            "C:\\Staging\\stage & 1",
            "C:\\Program Files\\LEO ACCESS\\App",
            "C:\\Program Files\\LEO ACCESS\\App.backup-1",
            "LEO ACCESS.exe",
            1234,
            "C:\\Temp\\update.log");

        var list = new List<string>(args);
        Assert.Equal(payload, list[list.IndexOf("-Payload") + 1]);
        Assert.Equal("C:\\Program Files\\LEO ACCESS\\App", list[list.IndexOf("-Target") + 1]);
        Assert.Equal("LEO ACCESS.exe", list[list.IndexOf("-ExecutableName") + 1]);
        Assert.Equal("1234", list[list.IndexOf("-ProcessId") + 1]);
        Assert.Contains("C:\\Temp\\Leo Access\\updater.ps1", args);
    }

    [Fact]
    public void UpdateLauncher_HasBoundedWaitAndSwapRetries()
    {
        Assert.Equal(TimeSpan.FromMinutes(2), UpdateLauncher.ProcessExitTimeout);
        Assert.Equal(20, UpdateLauncher.MaxSwapAttempts);
    }

    [Fact]
    public void UpdateLauncher_RefreshesEveryPackagedBrandIcon()
    {
        var script = UpdateLauncher.BuildScript();
        Assert.Contains("leo-access.ico", script);
        Assert.Contains("zaccess.ico", script);
        Assert.Contains("leo-access-icon-256.png", script);
    }
}
