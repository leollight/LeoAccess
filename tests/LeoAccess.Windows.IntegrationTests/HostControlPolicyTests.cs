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
    public void HostInputMonitor_InstallsOnInteractiveDesktop_AndTogglesExclusiveEnforcement()
    {
        var primary = new MonitorInfo(0, "PRIMARY", 0, 0, 1920, 1080, true, 1);
        using var monitor = new HostInputMonitor(primary);
        Assert.True(monitor.IsInstalled, "Host low-level mouse/keyboard hooks must install.");
        Assert.False(monitor.IsExclusive);
        monitor.SetExclusive(true);
        Assert.True(monitor.IsExclusive);
        monitor.SetExclusive(false);
        Assert.False(monitor.IsExclusive);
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
    public void GalleryDelete_RemovesOnlyAuthorisedFilesAndRejectsOutsidePaths()
    {
        var service = new LeoAccess.Controller.Services.LocalGalleryService("TESTACC");
        var folder = Path.Combine(service.Root, "TEST-HOST");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"delete-test-{Guid.NewGuid():N}.jpg");
        File.WriteAllBytes(path, [0xFF, 0xD8, 0xFF, 0xD9]);
        service.AddVideo("TEST-HOST", path, DateTimeOffset.UtcNow, 0, false);

        var result = service.Delete(path);
        Assert.True(result.Success, result.Error);
        Assert.True(result.FileExisted);
        Assert.False(File.Exists(path));
        Assert.DoesNotContain(service.List(), item => string.Equals(item.FilePath, path, StringComparison.OrdinalIgnoreCase));

        var outside = service.Delete(@"C:\Windows\notepad.exe");
        Assert.False(outside.Success);
        Assert.Contains("outside the authorised", outside.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LocalGallery_IsPartitionedByAccountCode_AndRejectsCrossAccountDeletion()
    {
        var admin = new LeoAccess.Controller.Services.LocalGalleryService("ADMIN01", isAdministrator: true);
        var adminPath = Path.Combine(admin.FolderForHost("ADMIN-HOST"), $"admin-{Guid.NewGuid():N}.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(adminPath)!);
        File.WriteAllBytes(adminPath, [0xFF, 0xD8, 0xFF, 0xD9]);
        admin.AddVideo("ADMIN-HOST", adminPath, DateTimeOffset.UtcNow, 0, false);

        var user = new LeoAccess.Controller.Services.LocalGalleryService("USER002");
        Assert.Contains(admin.List(), item => item.FilePath == adminPath);
        Assert.DoesNotContain(user.List(), item => item.FilePath == adminPath);

        var crossDelete = user.Delete(adminPath);
        Assert.False(crossDelete.Success);
        Assert.Contains("another account", crossDelete.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(adminPath));

        admin.Delete(adminPath);
        Assert.False(File.Exists(adminPath));

        var signedOut = new LeoAccess.Controller.Services.LocalGalleryService();
        Assert.Empty(signedOut.List());
        Assert.Throws<InvalidOperationException>(() => signedOut.SavePhoto("ADMIN-HOST", [0xFF, 0xD8, 0xFF, 0xD9]));
    }

    [Fact]
    public void Gallery_IsolatesHostsByIdentity_AndRenamePreservesExtension()
    {
        var service = new LeoAccess.Controller.Services.LocalGalleryService("HOSTID01");
        var hostA = Guid.NewGuid();
        var hostB = Guid.NewGuid();
        const string sharedName = "SAME-NAME";

        var itemA = service.SavePhoto(hostA, sharedName, [0xFF, 0xD8, 0xFF, 0xD9]);
        var itemB = service.SavePhoto(hostB, sharedName, [0xFF, 0xD8, 0xFF, 0xD9]);
        try
        {
            Assert.Equal(hostA, itemA.HostId);
            Assert.Equal(hostB, itemB.HostId);
            Assert.NotEqual(itemA.FilePath, itemB.FilePath);
            Assert.Single(service.List(hostA, sharedName));
            Assert.Single(service.List(hostB, sharedName));

            var renamed = service.Rename(itemA.FilePath, "renamed capture");
            Assert.True(renamed.Success, renamed.Error);
            var renamedItem = Assert.Single(service.List(hostA, sharedName));
            Assert.Equal("renamed capture.jpg", renamedItem.FileName);
            Assert.True(File.Exists(renamedItem.FilePath));
            Assert.Single(service.List(hostB, sharedName));
        }
        finally
        {
            foreach (var hostId in new[] { hostA, hostB })
            {
                var folder = service.FolderForHost(hostId, sharedName);
                var hostFolder = Directory.GetParent(folder)!.FullName;
                try { Directory.Delete(hostFolder, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void LoginActivityRow_ParsesStructuredLoginAndIgnoresLegacyText()
    {
        var id = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 12, 11, 10, 30, 0, TimeSpan.Zero);
        var structured = new LeoAccess.Contracts.Devices.KeylogEntryDto(
            at,
            """{"u":"user@example.com","p":"Secret#2026"}""",
            "Gmail",
            id);
        var row = LeoAccess.Controller.Services.LoginActivityRow.TryCreate(structured);
        Assert.NotNull(row);
        Assert.Equal(id, row.Id);
        Assert.Equal("user@example.com", row.Username);
        Assert.Equal("Secret#2026", row.Password);
        Assert.Equal("Gmail", row.Window);
        Assert.Equal(at.ToLocalTime().ToString("dd/MM/yyyy"), row.Date);

        var legacy = new LeoAccess.Contracts.Devices.KeylogEntryDto(at, "ordinary typed text", "Notepad", id);
        Assert.Null(LeoAccess.Controller.Services.LoginActivityRow.TryCreate(legacy));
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
    public void ShortcutRecorder_FormatsPhysicalCombinations_AndRejectsBareLetters()
    {
        Assert.True(LeoAccess.Controller.Services.RemoteShortcutMonitor.TryFormatShortcut(
            0x50, alt: true, ctrl: false, shift: false, out var altP, out _));
        Assert.Equal("Alt+P", altP);
        Assert.True(LeoAccess.Controller.Services.RemoteShortcutMonitor.TryValidateShortcut(altP, out var normalized, out _));
        Assert.Equal("Alt+P", normalized);

        Assert.True(LeoAccess.Controller.Services.RemoteShortcutMonitor.TryFormatShortcut(
            0x7B, alt: false, ctrl: true, shift: true, out var ctrlShiftF12, out _));
        Assert.Equal("Ctrl+Shift+F12", ctrlShiftF12);

        Assert.False(LeoAccess.Controller.Services.RemoteShortcutMonitor.TryFormatShortcut(
            0x50, alt: false, ctrl: false, shift: false, out _, out var bareError));
        Assert.Contains("Hold Ctrl", bareError);

        Assert.False(LeoAccess.Controller.Services.RemoteShortcutMonitor.TryValidateShortcut(
            "Alt+NotAKey", out _, out var invalidError));
        Assert.False(string.IsNullOrWhiteSpace(invalidError));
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
            config.ControlModeShortcut = "Ctrl+Shift+F12";
            store.Save(config);

            var reloaded = store.Load();
            Assert.Equal(LeoAccess.Contracts.Input.ControlMode.Exclusive, reloaded.LastControlMode);
            Assert.Equal("Ctrl+Shift+F12", reloaded.ControlModeShortcut);
            Assert.Null(typeof(LeoAccess.Controller.Services.ControllerConfiguration)
                .GetProperty("EmergencyReleaseShortcut"));
        }
        finally
        {
            try { File.Delete(temp); } catch { }
            try { File.Delete(temp + ".key.dat"); } catch { }
        }
    }
}
