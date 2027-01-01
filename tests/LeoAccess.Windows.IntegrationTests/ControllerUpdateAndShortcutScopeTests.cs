using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Controller.Controls;
using LeoAccess.Controller.Dialogs;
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

    [Theory]
    [InlineData(DeviceStatus.Online, true, "Online")]
    [InlineData(DeviceStatus.InSession, true, "Online")]
    [InlineData(DeviceStatus.Online, false, "Online")]
    [InlineData(DeviceStatus.Offline, true, "Offline")]
    [InlineData(DeviceStatus.Unreachable, true, "Offline")]
    public void ApprovedComputersState_NeverShowsLocked(
        DeviceStatus status,
        bool locked,
        string expected)
    {
        var device = new DeviceDto(
            Guid.NewGuid(),
            "HOST-PC",
            "Windows 11",
            "1.3.113",
            "fingerprint",
            status,
            IsApproved: true,
            IsRevoked: false,
            UnattendedAccessEnabled: false,
            RegisteredAt: DateTimeOffset.UtcNow,
            LastOnlineAt: DateTimeOffset.UtcNow,
            Capabilities: new DeviceCapabilitiesDto(1, true, true, "VP8", false, true),
            IsInteractiveSessionLocked: locked);

        Assert.Equal(expected, device.AvailabilityStateDisplay);
        Assert.NotEqual("Locked", device.AvailabilityStateDisplay);
    }

    private sealed record GridItem(Guid Id, string Name);

    [Fact]
    public void CenteredDataGrid_PreservesMultiSelectionAcrossRefresh_AndExplicitDeselectWins()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var items = new ObservableCollection<GridItem>(new[]
                {
                    new GridItem(Guid.NewGuid(), "One"),
                    new GridItem(Guid.NewGuid(), "Two"),
                    new GridItem(Guid.NewGuid(), "Three")
                });
                var grid = new CenteredDataGrid
                {
                    SelectionKeyPath = "Id",
                    SelectionMode = DataGridSelectionMode.Extended,
                    ItemsSource = items
                };
                var window = new Window
                {
                    Width = 480,
                    Height = 320,
                    Content = grid,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = 20,
                    Top = 20
                };
                try
                {
                    window.Show();
                    grid.UpdateLayout();

                    grid.SelectedItems.Add(items[0]);
                    grid.SelectedItems.Add(items[1]);
                    grid.SelectedItems.Add(items[2]);
                    Assert.Equal(3, grid.SelectedItems.Count);
                    var ids = items.Select(item => item.Id).ToArray();

                    items.Clear();
                    foreach (var id in ids)
                        items.Add(new GridItem(id, id.ToString("N")));
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(3, grid.SelectedItems.Count);

                    grid.ClearSelectionAndMemory();
                    Assert.Empty(grid.SelectedItems);
                    items.Clear();
                    items.Add(new GridItem(Guid.NewGuid(), "One"));
                    items.Add(new GridItem(Guid.NewGuid(), "Two"));
                    items.Add(new GridItem(Guid.NewGuid(), "Three"));
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Empty(grid.SelectedItems);

                    // Unchecking the last row / Ctrl+Click deselect must stay empty
                    // after a live collection refresh.
                    grid.SelectedItems.Add(items[0]);
                    grid.SelectedItems.Clear();
                    var refreshedIds = items.Select(item => item.Id).ToArray();
                    items.Clear();
                    foreach (var id in refreshedIds)
                        items.Add(new GridItem(id, id.ToString("N")));
                    Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Empty(grid.SelectedItems);
                    Assert.Equal(-1, RowSelectionCheckBox.GetAnchorForTest(grid));
                }
                finally
                {
                    window.Close();
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw new Exception("CenteredDataGrid multi-selection persistence check failed.", failure);
    }

    [Fact]
    public void RowSelectionCheckBox_ShiftAnchorCanBeSetAndCleared()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var grid = new CenteredDataGrid();
                RowSelectionCheckBox.SetAnchor(grid, 3);
                Assert.Equal(3, RowSelectionCheckBox.GetAnchorForTest(grid));
                RowSelectionCheckBox.ClearAnchor(grid);
                Assert.Equal(-1, RowSelectionCheckBox.GetAnchorForTest(grid));
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw new Exception("RowSelectionCheckBox anchor check failed.", failure);
    }

    [Fact]
    public async Task RemoteShortcutMonitor_MinimizedScopeRequiresCursorInsideFloatingBounds()
    {
        Assert.True(RemoteShortcutMonitor.PointInsideBounds(100, 100, 500, 400, 250, 250));
        Assert.False(RemoteShortcutMonitor.PointInsideBounds(100, 100, 500, 400, 99, 250));
        Assert.False(RemoteShortcutMonitor.PointInsideBounds(100, 100, 500, 400, 500, 250));

        using var monitor = new RemoteShortcutMonitor("Alt+X");
        monitor.SetEnabled(true);
        monitor.SetRemoteScreenActive(true);
        monitor.UpdateRemoteShortcuts("Alt+P", "Alt+A", "Alt+V", "Alt+C");

        var audio = 0;
        monitor.AudioToggleRequested += () => Interlocked.Increment(ref audio);

        // Mouse is not over a registered floating window: every shortcut passes through.
        monitor.SetMinimizedMode(true);
        Assert.False(monitor.ProcessPhysicalKeyForTest(
            ControlShortcutParser.VkLMenu, isKeyDown: true, flags: 0, isForegroundOverride: true));
        Assert.False(monitor.ProcessPhysicalKeyForTest(
            0x41, isKeyDown: true, flags: 0, isForegroundOverride: true));
        Assert.False(monitor.ProcessPhysicalKeyForTest(
            ControlShortcutParser.VkX, isKeyDown: true, flags: 0, isForegroundOverride: true));
        Assert.Equal(0, Volatile.Read(ref audio));

        monitor.SetMinimizedMode(false);
        Assert.True(monitor.ProcessPhysicalKeyForTest(
            0x41, isKeyDown: true, flags: 0, isForegroundOverride: true));
        await WaitUntilAsync(() => Volatile.Read(ref audio) == 1);
        Assert.Equal(1, Volatile.Read(ref audio));
    }

    [Theory]
    [InlineData(InvitationLinkKind.Document, InvitationLifecycleState.InstallationStarted, "Installation Started", "Info")]
    [InlineData(InvitationLinkKind.Document, InvitationLifecycleState.InstallationFailed, "Installation Failed", "Danger")]
    [InlineData(InvitationLinkKind.Document, InvitationLifecycleState.InstallationCompleted, "Installation Completed", "Success")]
    [InlineData(InvitationLinkKind.Document, InvitationLifecycleState.Available, "Available", "Success")]
    [InlineData(InvitationLinkKind.Zoom, InvitationLifecycleState.DownloadStarted, "Download Started", "Info")]
    [InlineData(InvitationLinkKind.Zoom, InvitationLifecycleState.DownloadPaused, "Download Paused", "Warning")]
    [InlineData(InvitationLinkKind.Zoom, InvitationLifecycleState.DownloadFailed, "Download Failed", "Danger")]
    [InlineData(InvitationLinkKind.Zoom, InvitationLifecycleState.DownloadCompleted, "Download Completed", "Success")]
    [InlineData(InvitationLinkKind.Zoom, InvitationLifecycleState.InstallationStarted, "Installation Started", "Info")]
    [InlineData(InvitationLinkKind.Zoom, InvitationLifecycleState.InstallationFailed, "Installation Failed", "Danger")]
    [InlineData(InvitationLinkKind.Zoom, InvitationLifecycleState.InstallationCompleted, "Installation Completed", "Success")]
    [InlineData(InvitationLinkKind.Zoom, InvitationLifecycleState.Available, "Available", "Success")]
    public void OverviewConnectionsStatus_UsesOnlyApprovedVocabulary(
        InvitationLinkKind kind,
        InvitationLifecycleState state,
        string expectedStatus,
        string expectedTone)
    {
        var item = new InvitationViewItem(
            Guid.NewGuid(),
            "INV_TEST...",
            "admin@example.test",
            "HOST-PC",
            "Full Access",
            DevicePermissionBundles.FullStealth,
            EnableUnattended: true,
            AutoApprove: true,
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            Status: "Connected",
            CanRevoke: true,
            LifecycleState: state,
            LinkKind: kind);

        Assert.Equal(expectedStatus, item.OverviewStatus);
        Assert.Equal(expectedTone, item.OverviewStatusTone);
    }

    [Fact]
    public void InvitationsPage_RemovesConnections_RenamesInvites_AndPreservesOuterScroll()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LeoAccess.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);

        var xaml = File.ReadAllText(Path.Combine(
            directory!.FullName, "src", "LeoAccess.Controller", "MainWindow.xaml"));
        Assert.DoesNotContain("SentInvitationsSection", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"InvitationsList\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"HostLifecyclePanel\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Invites\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Height=\"Auto\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ScrollViewer.VerticalScrollBarVisibility=\"Disabled\"", xaml, StringComparison.Ordinal);
        Assert.Contains("InvitationLinksGrid_PreviewMouseWheel", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"InviteDocumentPreviewBorder\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Name=\"InvitationLinksGrid\" Height=\"170\"", xaml, StringComparison.Ordinal);

        var code = File.ReadAllText(Path.Combine(
            directory!.FullName, "src", "LeoAccess.Controller", "MainWindow.xaml.cs"));
        Assert.Contains("RestoreInvitationLinksAnchor", code, StringComparison.Ordinal);
        Assert.DoesNotContain("ScrollToVerticalOffset(outerOffset)", code, StringComparison.Ordinal);
        Assert.Contains("ScrollViewer.RequestBringIntoViewEvent", code, StringComparison.Ordinal);
        Assert.Contains("ClearSelectionAndMemory", code, StringComparison.Ordinal);
        Assert.DoesNotContain("Dispatcher.BeginInvoke(RestoreSelections", code, StringComparison.Ordinal);
        Assert.Contains("rowCheckBox is not null", code, StringComparison.Ordinal);
        Assert.Contains("SetRemoteAudioPlaybackAsync(false)", code, StringComparison.Ordinal);
        Assert.Contains("SetRemoteMicrophoneEnabledAsync(false)", code, StringComparison.Ordinal);
        Assert.Contains("SetRemoteAudioEnabledAsync(", code, StringComparison.Ordinal);

        var theme = File.ReadAllText(Path.Combine(
            directory!.FullName, "src", "LeoAccess.Controller", "Styles", "AdminTheme.xaml"));
        Assert.Contains("RowSelectionCheckBox IsChecked=\"{Binding IsSelected", theme, StringComparison.Ordinal);
        Assert.Contains("Mode=OneWay", theme, StringComparison.Ordinal);
    }

    [Fact]
    public void UnlockCredentialDialog_UsesPcPinTitle_AndRetriesAfterIncorrectPassword()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dialog = new UnlockCredentialDialog();
                Assert.Equal("PC PIN / Password", dialog.Title);

                var attempts = 0;
                dialog.TrySaveAsync = (_, _) =>
                {
                    attempts++;
                    return Task.FromResult<string?>("Incorrect password. Please try again.");
                };
                dialog.ShowError("Incorrect password. Please enter the current PC PIN/Password.");

                var box = Assert.IsType<PasswordBox>(dialog.FindName("CredentialBox"));
                var error = Assert.IsType<TextBlock>(dialog.FindName("ErrorText"));
                var save = Assert.IsType<Button>(dialog.FindName("SaveButton"));
                box.Password = "wrong-pin";
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                // The async Save handler continues on the dispatcher.
                var frame = new DispatcherFrame();
                _ = Dispatcher.CurrentDispatcher.BeginInvoke(
                    DispatcherPriority.Background,
                    new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);

                Assert.Equal(1, attempts);
                Assert.Equal(Visibility.Visible, error.Visibility);
                Assert.Contains("Incorrect password", error.Text, StringComparison.OrdinalIgnoreCase);
                Assert.True(dialog.IsVisible || !dialog.IsLoaded);
                dialog.Close();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw new Exception("STA WPF unlock dialog retry check failed.", failure);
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

    [Fact]
    public void OverviewTiles_AreClickableFilteredAndHoverHighlighted_AndKeylogsAutoRefresh()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LeoAccess.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);

        var xaml = File.ReadAllText(Path.Combine(
            directory!.FullName, "src", "LeoAccess.Controller", "MainWindow.xaml"));
        Assert.Contains("Text=\"Awaiting Approval\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"Waiting Approval\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Online Now\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"Approved Computers\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"OverviewOnlineSection\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"OverviewPendingSection\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Tag=\"SavedComputers\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Tag=\"Online\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Tag=\"Offline\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Tag=\"ActiveConnections\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Tag=\"OpenInvitations\"", xaml, StringComparison.Ordinal);
        Assert.Contains("KpiCard_MouseLeftButtonUp", xaml, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding DisplayHost}\"", xaml, StringComparison.Ordinal);

        var theme = File.ReadAllText(Path.Combine(
            directory.FullName, "src", "LeoAccess.Controller", "Styles", "AdminTheme.xaml"));
        Assert.Contains("x:Key=\"KpiCardStyle\"", theme, StringComparison.Ordinal);
        Assert.Contains("<Trigger Property=\"IsMouseOver\" Value=\"True\">", theme, StringComparison.Ordinal);

        var code = File.ReadAllText(Path.Combine(
            directory.FullName, "src", "LeoAccess.Controller", "MainWindow.xaml.cs"));
        Assert.DoesNotContain("OpenDevicesWithFilter(\"Online\")", code, StringComparison.Ordinal);
        Assert.Contains("OverviewOnlineSection.BringIntoView", code, StringComparison.Ordinal);
        Assert.Contains("BlinkOnlineNowSectionAsync", code, StringComparison.Ordinal);
        Assert.Contains("SuccessGlow", code, StringComparison.Ordinal);
        Assert.Contains("OpenDevicesWithFilter(\"Offline\")", code, StringComparison.Ordinal);
        Assert.Contains("OpenDevicesWithFilter(\"Active\")", code, StringComparison.Ordinal);
        Assert.Contains("OpenActiveInvitations", code, StringComparison.Ordinal);
        Assert.Contains("StartKeylogRefreshTimer", code, StringComparison.Ordinal);
        Assert.Contains("KeylogUpdated", code, StringComparison.Ordinal);
        Assert.Contains("Records captured while the Host was offline", code, StringComparison.Ordinal);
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
