using LeoAccess.Host.Agent;
using LeoAccess.Media;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class HostControlPolicyTests
{
    [Fact]
    public void InjectedFlags_AreDistinguishedFromPhysicalInput()
    {
        Assert.False(HostInputMonitor.IsInjectedMouseFlags(0));
        Assert.True(HostInputMonitor.IsInjectedMouseFlags(0x00000001));
        Assert.True(HostInputMonitor.IsInjectedMouseFlags(0x00000002));

        Assert.False(HostInputMonitor.IsInjectedKeyboardFlags(0));
        Assert.False(HostInputMonitor.IsInjectedKeyboardFlags(0x00000001));
        Assert.True(HostInputMonitor.IsInjectedKeyboardFlags(0x00000010));
    }

    [Fact]
    public void PhysicalPoint_NormalizesAgainstCapturedMonitor_AndMarksOutsideCoordinatesInvisible()
    {
        var primary = new MonitorInfo(0, "PRIMARY", 0, 0, 1920, 1080, true, 1);

        Assert.True(HostInputMonitor.TryNormalizePoint(960, 540, primary, out var x, out var y, out var visible));
        Assert.True(visible);
        Assert.InRange(x, 0.499, 0.501);
        Assert.InRange(y, 0.499, 0.501);

        Assert.True(HostInputMonitor.TryNormalizePoint(2500, 100, primary, out _, out _, out var offMonitor));
        Assert.False(offMonitor);
    }

    [Fact]
    public void PhysicalPoint_MapsSecondMonitorUsingItsOwnOrigin()
    {
        var secondary = new MonitorInfo(1, "SECONDARY", 1920, 0, 1920, 1080, false, 2);

        Assert.True(HostInputMonitor.TryNormalizePoint(2880, 540, secondary, out var x, out var y, out var visible));
        Assert.True(visible);
        Assert.InRange(x, 0.499, 0.501);
        Assert.InRange(y, 0.499, 0.501);
    }

    [Fact]
    public void PrivacyOverlay_CoversEveryMonitorAtFullBounds()
    {
        var monitors = new[]
        {
            new MonitorInfo(0, "PRIMARY", 0, 0, 1920, 1080, true, 1),
            new MonitorInfo(1, "SECONDARY", 1920, -200, 2560, 1440, false, 2)
        };

        var rects = PrivacyScreenController.ComputeOverlayRects(monitors);

        Assert.Equal(2, rects.Count);
        Assert.Equal(new PrivacyOverlayRect(0, 0, 1920, 1080), rects[0]);
        Assert.Equal(new PrivacyOverlayRect(1920, -200, 2560, 1440), rects[1]);
    }

    [Fact]
    public async Task PrivacyOverlay_EnablesOnlyWhenCaptureExclusionIsVerified_AndRestores()
    {
        var controller = new PrivacyScreenController(new AgentLogger());
        try
        {
            var enabled = await controller.EnableAsync();
            Assert.True(enabled.Success, enabled.Error);
            Assert.True(enabled.Active);
            Assert.True(controller.IsActive);

            await controller.DisableAsync();
            Assert.False(controller.IsActive);
            Assert.False(controller.LastError is { Length: > 0 });
        }
        finally
        {
            controller.Dispose();
        }
    }

    [Fact]
    public void ControllerConfig_PersistsDeliberateExclusiveMode()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"leoaccess-mode-{Guid.NewGuid():N}.json");
        try
        {
            var store = new LeoAccess.Controller.Services.ControllerConfigStore(temp);
            var config = store.Load();
            Assert.Equal(LeoAccess.Contracts.Input.ControlMode.Shared, config.LastControlMode);

            config.LastControlMode = LeoAccess.Contracts.Input.ControlMode.Exclusive;
            store.Save(config);

            var reloaded = store.Load();
            Assert.Equal(LeoAccess.Contracts.Input.ControlMode.Exclusive, reloaded.LastControlMode);
            Assert.Equal("Alt+P", reloaded.ControlModeShortcut);
            Assert.Equal("Alt+Esc", reloaded.EmergencyReleaseShortcut);
        }
        finally
        {
            try { File.Delete(temp); } catch { }
            try { File.Delete(temp + ".key.dat"); } catch { }
        }
    }
}
