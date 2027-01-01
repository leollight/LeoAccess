using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class ControllerUpdateAndShortcutScopeTests
{
    [Fact]
    public void ControllerConfigStore_PersistsStagedUpdateAndDisconnectShortcut()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-config-{Guid.NewGuid():N}");
        try
        {
            var store = new ControllerConfigStore(Path.Combine(root, "controller-config.json"));
            var cfg = store.Load();
            cfg.StagedUpdateVersion = "1.1.16.99";
            cfg.StagedUpdateSha256 = new string('a', 64);
            cfg.StagedPayloadDirectory = Path.Combine(root, "payload");
            cfg.StagedRootDirectory = Path.Combine(root, "staging");
            cfg.DisconnectShortcut = "Ctrl+D";
            store.Save(cfg);

            var reloaded = new ControllerConfigStore(Path.Combine(root, "controller-config.json")).Load();
            Assert.Equal("1.1.16.99", reloaded.StagedUpdateVersion);
            Assert.Equal(new string('a', 64), reloaded.StagedUpdateSha256);
            Assert.Equal(cfg.StagedPayloadDirectory, reloaded.StagedPayloadDirectory);
            Assert.Equal(cfg.StagedRootDirectory, reloaded.StagedRootDirectory);
            Assert.Equal("Ctrl+D", reloaded.DisconnectShortcut);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task RemoteShortcutMonitor_OnlyTogglesOnRemoteScreenAndNotWhileRecording()
    {
        using var monitor = new RemoteShortcutMonitor("Alt+X");
        monitor.SetEnabled(true);
        var toggles = 0;
        monitor.ToggleModeRequested += () => Interlocked.Increment(ref toggles);

        // Settings/other pages: Alt+X must pass through.
        monitor.SetRemoteScreenActive(false);
        Assert.False(monitor.ProcessPhysicalKeyForTest(
            ControlShortcutParser.VkLMenu, isKeyDown: true, flags: 0, isForegroundOverride: true));
        Assert.False(monitor.ProcessPhysicalKeyForTest(
            ControlShortcutParser.VkX, isKeyDown: true, flags: 0, isForegroundOverride: true));

        // Remote Screen: the same chord fires the mode toggle.
        monitor.SetRemoteScreenActive(true);
        Assert.True(monitor.ProcessPhysicalKeyForTest(
            ControlShortcutParser.VkX, isKeyDown: true, flags: 0, isForegroundOverride: true));
        await WaitUntilAsync(() => Volatile.Read(ref toggles) == 1);
        Assert.Equal(1, Volatile.Read(ref toggles));

        // Recording a shortcut in Settings must never toggle control mode.
        monitor.SetShortcutRecordingActive(true);
        Assert.False(monitor.ProcessPhysicalKeyForTest(
            ControlShortcutParser.VkX, isKeyDown: true, flags: 0, isForegroundOverride: true));
        await Task.Delay(100);
        Assert.Equal(1, Volatile.Read(ref toggles));

        monitor.SetShortcutRecordingActive(false);
        monitor.SetRemoteScreenActive(false);
    }

    [Fact]
    public void HostAgentPayloadScript_PinsCompatibleControllerMinimum()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LeoAccess.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);

        var script = File.ReadAllText(Path.Combine(
            directory!.FullName, "scripts", "Build-HostAgentPayload.ps1"));
        Assert.Contains("$MinimumCompatibleControllerVersion = \"1.1.16.40\"", script, StringComparison.Ordinal);
        Assert.DoesNotContain("$MinimumCompatibleControllerVersion = $controllerVersion", script, StringComparison.Ordinal);
        Assert.DoesNotContain("$MinControllerVersion = $controllerVersion", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(InvitationLifecycleState.DownloadStarted, "Info")]
    [InlineData(InvitationLifecycleState.DownloadingHostAgent, "Info")]
    [InlineData(InvitationLifecycleState.DownloadCompleted, "Teal")]
    [InlineData(InvitationLifecycleState.InstallationCompleted, "Teal")]
    [InlineData(InvitationLifecycleState.InstallationPaused, "Warning")]
    [InlineData(InvitationLifecycleState.DownloadFailed, "Danger")]
    [InlineData(InvitationLifecycleState.InstallationFailed, "Danger")]
    [InlineData(InvitationLifecycleState.Available, "Success")]
    public void MapInvitationSummary_AssignsDistinctStatusToneToGranularStages(
        InvitationLifecycleState stage,
        string expectedTone)
    {
        var now = DateTimeOffset.UtcNow;
        var summary = new InvitationSummaryDto(
            Id: Guid.NewGuid(),
            MaskedPreview: "INV_TEST...",
            IssuedByEmail: "admin@leoaccess.local",
            ControllerDeviceName: "CTRL",
            OrganisationName: "Leo Access",
            ConfiguredBackendUrl: "https://example.test",
            TargetDeviceName: "TARGET-PC",
            OwnerUserId: null,
            GrantedPermissions: DevicePermissionBundles.FullStealth,
            AutoApprove: true,
            EnableUnattended: true,
            LifecycleState: InvitationLifecycleState.InstallationStarted,
            CreatedAt: now.AddMinutes(-2),
            ExpiresAt: now.AddHours(1),
            DeliveredAt: now.AddMinutes(-1),
            OpenedAt: now.AddMinutes(-1),
            DownloadedAt: now.AddMinutes(-1),
            DownloadCount: 1,
            ConsentPromptedAt: null,
            InstallationStartedAt: now.AddMinutes(-1),
            UsedAt: null,
            RevokedAt: null,
            EnrolledDeviceId: null,
            EnrolledDeviceStatus: null,
            LastLifecycleError: null,
            LifecycleUpdatedAt: now,
            LifecycleStage: stage);

        var mapped = ControllerAdminViewModel.MapInvitationSummary(summary, now);
        Assert.Equal(expectedTone, mapped.StatusTone);
        Assert.Equal(
            InvitationLifecycleTransitions.FormatFriendlyState(stage),
            mapped.Status);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(20);
        }
    }
}
