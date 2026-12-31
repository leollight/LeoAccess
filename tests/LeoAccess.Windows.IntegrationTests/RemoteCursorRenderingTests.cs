using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Controller;
using LeoAccess.Controller.Dialogs;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;
using LeoAccess.Controller.Controls;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class RemoteCursorRenderingTests
{
    [Fact]
    public async Task SingleCapturedCursor_HidesLocalPointerInsideVideo_AndHasNoArtificialOverlays()
    {
        await RunOnStaAsync(() =>
        {
            var temp = Path.Combine(Path.GetTempPath(), $"leoaccess-cursor-{Guid.NewGuid():N}.json");
            var store = new ControllerConfigStore(temp);
            var client = new SessionClient(store);
            var window = new MainWindow(client, store, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp())
            {
                Width = 1280,
                Height = 860,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 40,
                Top = 40
            };

            try
            {
                window.Show();
                window.UpdateLayout();
                var leoView = (FrameworkElement)GetField(window, "LeoAccessView")!;
                leoView.Visibility = Visibility.Visible;
                var authShell = (FrameworkElement)GetField(window, "AuthShellGrid")!;
                authShell.Visibility = Visibility.Collapsed;
                var authShellAuth = (FrameworkElement)GetField(window, "AuthenticatedShellGrid")!;
                authShellAuth.Visibility = Visibility.Visible;
                window.UpdateLayout();
                var sessionId = Guid.NewGuid();
                SetField(window, "_activeSessionId", (Guid?)sessionId);
                SetField(window, "_remoteControlActive", true);
                SetField(window, "_remoteVideoWidth", 1920);
                SetField(window, "_remoteVideoHeight", 1080);
                SetField(client, "_activeSessionPermissions", DevicePermissionBundles.StandardRemoteControl);
                var image = (System.Windows.Controls.Image)GetField(window, "RemoteVideoImage")!;
                image.Source = new WriteableBitmap(1920, 1080, 96, 96, PixelFormats.Bgr24, null);
                window.UpdateLayout();

                var applyCursor = typeof(MainWindow).GetMethod("ApplyHostCursor", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("ApplyHostCursor not found.");
                applyCursor.Invoke(window, [new HostCursorPositionDto(sessionId, 0.5, 0.5, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]);

                // A stationary Host pointer must remain visible. The Host heartbeat refreshes
                // CapturedAtUtc, but older agents send the last movement time; the overlay
                // must not disappear after a few seconds of a static desktop.
                applyCursor.Invoke(window, [new HostCursorPositionDto(
                    sessionId, 0.5, 0.5, true,
                    DateTimeOffset.UtcNow.AddMinutes(-5),
                    DateTimeOffset.UtcNow.AddMinutes(-5))]);

                // The captured Host cursor is the only pointer. There must be no synthetic
                // red overlay in the main surface or the detached viewer.
                Assert.Null(window.FindName("HostPointerOverlay"));
                Assert.Null(window.FindName("HostPointerCanvas"));
                Assert.Null(window.FindName("RemoteCursorOverlay"));
                Assert.Null(window.FindName("ControllerCursorOverlay"));

                var viewport = (FrameworkElement)GetField(window, "ViewportBorder")!;
                var imageElement = (System.Windows.Controls.Image)GetField(window, "RemoteVideoImage")!;
                var updateController = typeof(MainWindow).GetMethod("UpdateControllerCursor", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("UpdateControllerCursor not found.");

                // Shared mode (LeoConnect behavior) always preserves the local visible cursor.
                SetField(window, "_controlMode", ControlMode.Shared);
                SetField(window, "_hasRenderedWebRtcFrame", true);
                SetField(window, "_lastRenderedFrameUtc", DateTime.UtcNow);
                updateController.Invoke(window, [new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2), true]);
                Assert.Equal(Cursors.Arrow, viewport.Cursor);
                Assert.Equal(Cursors.Arrow, imageElement.Cursor);

                // Exclusive mode without live rendered video (e.g. preview fallback) preserves local cursor.
                SetField(window, "_controlMode", ControlMode.Exclusive);
                SetField(window, "_previewFallbackActive", true);
                updateController.Invoke(window, [new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2), true]);
                Assert.Equal(Cursors.Arrow, viewport.Cursor);
                Assert.Equal(Cursors.Arrow, imageElement.Cursor);

                // Exclusive mode with live WebRTC video + confirmed visible host cursor hides local cursor inside video.
                SetField(window, "_previewFallbackActive", false);
                updateController.Invoke(window, [new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2), true]);
                Assert.Equal(Cursors.None, viewport.Cursor);
                Assert.Equal(Cursors.None, imageElement.Cursor);

                // Privacy Mode blanks the Host cursor, so the local pointer must stay visible
                // for the operator to aim; ending privacy restores the captured-cursor policy.
                SetField(window, "_privacyScreenEnabled", true);
                updateController.Invoke(window, [new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2), true]);
                Assert.Equal(Cursors.Arrow, viewport.Cursor);
                Assert.Equal(Cursors.Arrow, imageElement.Cursor);
                SetField(window, "_privacyScreenEnabled", false);
                updateController.Invoke(window, [new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2), true]);
                Assert.Equal(Cursors.None, viewport.Cursor);
                Assert.Equal(Cursors.None, imageElement.Cursor);

                // Leaving video or stopping control restores local visible cursor.
                updateController.Invoke(window, [new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2), false]);
                Assert.Equal(Cursors.Arrow, viewport.Cursor);
                Assert.Equal(Cursors.Arrow, imageElement.Cursor);

                updateController.Invoke(window, [new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2), true]);
                Assert.Equal(Cursors.None, viewport.Cursor);
                var hideCursors = typeof(MainWindow).GetMethod("HideControllerCursors", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("HideControllerCursors not found.");
                hideCursors.Invoke(window, null);
                Assert.Equal(Cursors.Arrow, viewport.Cursor);
                Assert.Equal(Cursors.Arrow, imageElement.Cursor);

                // Ending the session retires the local cursor policy; no synthetic pointer is involved.
                SetField(window, "_activeSessionId", (Guid?)null);
                var updateSessionButtons = typeof(MainWindow).GetMethod(
                    "UpdateSessionControlButtons", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("UpdateSessionControlButtons not found.");
                updateSessionButtons.Invoke(window, [false, DevicePermission.None]);
                Assert.Null(window.FindName("HostPointerOverlay"));

                // Loopback sessions must never hide local cursor and must not auto-open full-screen on control start.
                SetField(window, "_loopbackSession", true);
                updateController.Invoke(window, [new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2), true]);
                Assert.Equal(Cursors.Arrow, viewport.Cursor);
                Assert.Null(GetField(window, "_remoteFullScreenWindow"));
            }
            finally
            {
                window.Close();
                try { File.Delete(temp); } catch { }
                try { File.Delete(temp + ".key.dat"); } catch { }
            }

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ViewOnlyMode_IsSelectableAndNeverStartsRemoteInput()
    {
        await RunOnStaAsync(async () =>
        {
            var temp = Path.Combine(Path.GetTempPath(), $"leoaccess-viewonly-{Guid.NewGuid():N}.json");
            var store = new ControllerConfigStore(temp);
            var client = new SessionClient(store);
            var window = new MainWindow(client, store, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp())
            {
                Width = 1280,
                Height = 860,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 40,
                Top = 40
            };
            try
            {
                window.Show();
                window.UpdateLayout();

                var combo = (System.Windows.Controls.ComboBox)GetField(window, "ControlModeComboBox")!;
                Assert.Equal(3, combo.Items.Count);
                Assert.Equal("Shared Control", ((System.Windows.Controls.ComboBoxItem)combo.Items[0]).Content);
                Assert.Equal("Exclusive Control", ((System.Windows.Controls.ComboBoxItem)combo.Items[1]).Content);
                Assert.Equal("View Only", ((System.Windows.Controls.ComboBoxItem)combo.Items[2]).Content);

                combo.SelectedIndex = 2;
                Assert.Equal(ControlMode.ViewOnly, (ControlMode)GetField(window, "_controlMode")!);
                Assert.True((bool)GetField(window, "_autoInputBlocked")!);

                // With a session id present, the View Only guard must prevent the automatic
                // input path from claiming a Host lease even if pointer movement tries.
                SetField(window, "_activeSessionId", (Guid?)Guid.NewGuid());
                SetField(window, "_autoInputPointerInside", true);
                SetField(window, "_autoInputBlocked", false);
                SetField(window, "_remoteControlActive", false);

                var ensure = typeof(MainWindow).GetMethod(
                    "EnsureAutoRemoteInputActiveAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("EnsureAutoRemoteInputActiveAsync not found.");
                var task = (Task)ensure.Invoke(window, null)!;
                await task;
                Assert.False((bool)GetField(window, "_remoteControlActive")!);
                Assert.Null(GetField(window, "_autoInputStartTask"));

                SetField(window, "_activeSessionId", null);
            }
            finally
            {
                window.Close();
                try { File.Delete(temp); } catch { }
                try { File.Delete(temp + ".key.dat"); } catch { }
            }
        });
    }

    [Fact]
    public async Task HeaderSessionIndicator_FollowsTheLocalSessionImmediately()
    {
        await RunOnStaAsync(() =>
        {
            var temp = Path.Combine(Path.GetTempPath(), $"leoaccess-indicator-{Guid.NewGuid():N}.json");
            var store = new ControllerConfigStore(temp);
            var client = new SessionClient(store);
            var window = new MainWindow(client, store, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp());
            try
            {
                var indicator = (System.Windows.Shapes.Ellipse)GetField(window, "ActiveSessionIndicator")!;
                var update = typeof(MainWindow).GetMethod(
                    "UpdateActiveSessionIndicator", BindingFlags.Instance | BindingFlags.NonPublic)!;

                SetField(window, "_activeSessionId", null);
                update.Invoke(window, null);
                Assert.Equal(Visibility.Collapsed, indicator.Visibility);

                SetField(window, "_activeSessionId", (Guid?)Guid.NewGuid());
                update.Invoke(window, null);
                Assert.Equal(Visibility.Visible, indicator.Visibility);

                // A sleeping/offline Host keeps the recovery session but must not leave the
                // yellow lamp blinking with a frozen last frame on screen.
                SetField(window, "_hostUnavailable", true);
                update.Invoke(window, null);
                Assert.Equal(Visibility.Collapsed, indicator.Visibility);
                SetField(window, "_hostUnavailable", false);

                SetField(window, "_activeSessionId", null);
                update.Invoke(window, null);
                Assert.Equal(Visibility.Collapsed, indicator.Visibility);
            }
            finally
            {
                window.Close();
                try { File.Delete(temp); } catch { }
                try { File.Delete(temp + ".key.dat"); } catch { }
            }

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task HostSleep_BlanksTheLastFrameAndHidesTheSessionLamp()
    {
        await RunOnStaAsync(() =>
        {
            var temp = Path.Combine(Path.GetTempPath(), $"leoaccess-sleep-{Guid.NewGuid():N}.json");
            var store = new ControllerConfigStore(temp);
            var client = new SessionClient(store);
            var window = new MainWindow(client, store, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp())
            {
                Width = 1280,
                Height = 860,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 40,
                Top = 40
            };

            try
            {
                window.Show();
                window.UpdateLayout();
                var image = (System.Windows.Controls.Image)GetField(window, "RemoteVideoImage")!;
                image.Source = new WriteableBitmap(640, 360, 96, 96, PixelFormats.Bgr24, null);
                SetField(window, "_activeSessionId", (Guid?)Guid.NewGuid());
                SetField(window, "_hasRenderedWebRtcFrame", true);
                SetField(window, "_lastRenderedFrameUtc", DateTime.UtcNow);

                var updateBanner = typeof(MainWindow).GetMethod(
                    "UpdateFriendlyConnectionBanner", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("UpdateFriendlyConnectionBanner not found.");
                var indicator = (System.Windows.Shapes.Ellipse)GetField(window, "ActiveSessionIndicator")!;

                updateBanner.Invoke(window, [
                    new FriendlyConnectionStatus(FriendlyConnectionState.HostSleeping, "Asleep", "Host is asleep.")
                ]);

                Assert.Null(image.Source);
                Assert.True((bool)GetField(window, "_hostUnavailable")!);
                Assert.Equal(Visibility.Collapsed, indicator.Visibility);

                // A stale "connected" media diagnostic must not resurrect the frozen frame.
                updateBanner.Invoke(window, [
                    new FriendlyConnectionStatus(FriendlyConnectionState.Connected, "Connected", "Connected.")
                ]);
                Assert.Null(image.Source);
                Assert.True((bool)GetField(window, "_hostUnavailable")!);

                // The first fresh frame after wake restores the surface and the lamp.
                SetField(window, "_lastRenderedFrameUtc", DateTime.UtcNow);
                var renderer = GetField(window, "_videoRenderer")!;
                SetField(renderer, "_renderedFrames", 1L);
                updateBanner.Invoke(window, [
                    new FriendlyConnectionStatus(FriendlyConnectionState.Connected, "Connected", "Connected.")
                ]);
                Assert.False((bool)GetField(window, "_hostUnavailable")!);
                Assert.Equal(Visibility.Visible, indicator.Visibility);
            }
            finally
            {
                window.Close();
                try { File.Delete(temp); } catch { }
                try { File.Delete(temp + ".key.dat"); } catch { }
            }

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task RemoteScreenToolkit_IsEmbeddedInPageLayout_NotOverlaidOnTheVideo()
    {
        await RunOnStaAsync(() =>
        {
            var temp = Path.Combine(Path.GetTempPath(), $"leoaccess-toolbar-{Guid.NewGuid():N}.json");
            var store = new ControllerConfigStore(temp);
            var client = new SessionClient(store);
            var window = new MainWindow(client, store, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp())
            {
                Width = 1280,
                Height = 860,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 40,
                Top = 40
            };
            try
            {
                window.Show();
                ((FrameworkElement)GetField(window, "AuthShellGrid")!).Visibility = Visibility.Collapsed;
                ((FrameworkElement)GetField(window, "AuthenticatedShellGrid")!).Visibility = Visibility.Visible;
                window.NavigateToSection(AdminNavSection.LeoAccess);
                window.UpdateLayout();
                var toolbar = (System.Windows.Controls.StackPanel)GetField(window, "ViewportToolbar")!;
                var viewport = (System.Windows.Controls.Border)GetField(window, "ViewportBorder")!;
                Assert.False(IsVisualDescendantOf(toolbar, viewport),
                    "The in-app viewer toolkit must be part of the page layout, not an overlay inside the remote video viewport.");
                Assert.NotNull(window.FindName("PreviewMetaText"));
                var mainMic = (System.Windows.Controls.Button)GetField(window, "ToggleMicrophoneButton")!;
                var mainMicIcon = (LeoAccess.Controller.Controls.AudioStateIcon)GetField(window, "MainMicrophoneIcon")!;
                Assert.Equal(LeoAccess.Controller.Controls.AudioStateIconKind.Microphone, mainMicIcon.Kind);
                Assert.False(mainMicIcon.IsOn);
                Assert.IsType<LeoAccess.Controller.Controls.AudioStateIcon>(mainMic.Content);
                Assert.Equal(Visibility.Visible, mainMic.Visibility);
                Assert.False(string.IsNullOrWhiteSpace(mainMic.Content?.ToString()));
                Assert.Equal("Mic", System.Windows.Automation.AutomationProperties.GetName(mainMic));
                Assert.StartsWith("Mic", mainMic.ToolTip?.ToString());

                var updateMic = typeof(MainWindow).GetMethod(
                    "UpdateMicrophoneButton", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("UpdateMicrophoneButton not found.");
                SetField(window, "_activeSessionId", Guid.NewGuid());
                updateMic.Invoke(window, [true]);
                Assert.True(mainMicIcon.IsOn);
                Assert.Same(window.FindResource("DangerButtonStyle"), mainMic.Style);
                updateMic.Invoke(window, [false]);
                Assert.False(mainMicIcon.IsOn);
                Assert.Same(window.FindResource("SecondaryButtonStyle"), mainMic.Style);
                SetField(window, "_activeSessionId", null);

                var cameraButton = (System.Windows.Controls.Button)GetField(window, "ToggleCameraButton")!;
                var cameraDevice = new DeviceDto(
                    Guid.NewGuid(), "CAM-BUTTON-PC", "Windows 11", "1.1.9.5", "fp-camera",
                    DeviceStatus.InSession, IsApproved: true, IsRevoked: false,
                    UnattendedAccessEnabled: true, RegisteredAt: DateTimeOffset.UtcNow,
                    LastOnlineAt: DateTimeOffset.UtcNow,
                    Capabilities: new DeviceCapabilitiesDto(1, true, true, "VP8", false, true),
                    ConsentedPermissions: DevicePermissionBundles.FullStealth);
                var camera = new CameraWindow(
                    (ControllerAdminViewModel)GetField(window, "_adminVm")!,
                    cameraDevice, enableLiveAudio: false);
                try
                {
                    SetField(window, "_activeCameraWindow", camera);
                    var updateCamera = typeof(MainWindow).GetMethod(
                        "UpdateCameraButtonState", BindingFlags.Instance | BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException("UpdateCameraButtonState not found.");
                    updateCamera.Invoke(window, null);
                    Assert.Same(window.FindResource("PrimaryButtonStyle"), cameraButton.Style);
                    Assert.Contains("open", cameraButton.ToolTip?.ToString(), StringComparison.OrdinalIgnoreCase);

                    SetField(window, "_activeCameraWindow", null);
                    updateCamera.Invoke(window, null);
                    Assert.Same(window.FindResource("SecondaryButtonStyle"), cameraButton.Style);
                }
                finally
                {
                    camera.Close();
                }

                // The redesigned control panel is one horizontal line; every control must share
                // the same vertical centre, and all status text lives in the lower panel.
                var topControls = new FrameworkElement[]
                {
                    (FrameworkElement)GetField(window, "RemoteScreenHostSelector")!,
                    (FrameworkElement)GetField(window, "ControlModeComboBox")!,
                    (FrameworkElement)GetField(window, "ToggleAudioButton")!,
                    mainMic,
                    (FrameworkElement)GetField(window, "ToggleCameraButton")!,
                    (FrameworkElement)GetField(window, "UnlockRemoteHostButton")!,
                    (FrameworkElement)GetField(window, "ToggleHudButton")!,
                    (FrameworkElement)GetField(window, "RemoteScreenConnectButton")!
                };
                var topPanel = (FrameworkElement)GetField(window, "ConnectionStatusPillBorder")!;
                var lowerPanel = (FrameworkElement)GetField(window, "ConnectionStatusPanel")!;
                Assert.All(topControls, control => Assert.True(IsVisualDescendantOf(control, topPanel),
                    "Every top control must live in the single-line control panel."));
                var status = (FrameworkElement)GetField(window, "PreviewMetaText")!;
                Assert.False(IsVisualDescendantOf(status, topPanel));
                Assert.True(IsVisualDescendantOf(status, lowerPanel),
                    "The single connection status must live in the lower status panel.");
                Assert.Equal(Visibility.Collapsed, status.Visibility);
            }
            finally
            {
                window.Close();
                try { File.Delete(temp); } catch { }
                try { File.Delete(temp + ".key.dat"); } catch { }
            }

            return Task.CompletedTask;
        });
    }

    private static bool IsVisualDescendantOf(DependencyObject child, DependencyObject ancestor)
    {
        for (var current = child; current is not null; current = System.Windows.Media.VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ancestor))
                return true;
        }
        return false;
    }

    [Fact]
    public async Task RemoteScreenHeading_ShowsModeAndPrivacyWithoutLoopbackSuffix_AndKeepsDisconnectVisible()
    {
        await RunOnStaAsync(() =>
        {
            var temp = Path.Combine(Path.GetTempPath(), $"leoaccess-heading-{Guid.NewGuid():N}.json");
            var store = new ControllerConfigStore(temp);
            var client = new SessionClient(store);
            var window = new MainWindow(client, store, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp());
            try
            {
                SetField(window, "_loopbackSession", true);
                SetField(window, "_activeSessionId", (Guid?)Guid.NewGuid());
                var update = typeof(MainWindow).GetMethod("UpdateSessionControlButtons", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("UpdateSessionControlButtons not found.");
                update.Invoke(window, [true, LeoAccess.Contracts.Permissions.DevicePermissionBundles.FullStealth]);

                var exclusiveItem = (System.Windows.Controls.ComboBoxItem)GetField(window, "ExclusiveControlModeItem")!;
                var privacy = (System.Windows.Controls.CheckBox)GetField(window, "PrivacyScreenToggle")!;
                var disconnect = (System.Windows.Controls.Button)GetField(window, "RemoteScreenConnectButton")!;
                Assert.Null(window.FindName("DisconnectSessionButton"));

                Assert.Equal("Exclusive Control", exclusiveItem.Content);
                Assert.Equal("Privacy Mode", privacy.Content);
                // Local PC sessions use Shared Control only; Exclusive Control and Privacy Mode
                // are disabled while Disconnect stays visible.
                Assert.False(exclusiveItem.IsEnabled);
                Assert.False(privacy.IsEnabled);
                Assert.Equal(Visibility.Visible, disconnect.Visibility);
                Assert.True(disconnect.IsEnabled);

                var bundle = (System.Windows.Controls.ComboBox)GetField(window, "InviteBundleCombo")!;
                Assert.Equal(3, bundle.Items.Count);
                var bundleLabels = bundle.Items.Cast<System.Windows.Controls.ComboBoxItem>().Select(item => item.Content?.ToString()).ToList();
                Assert.Equal(["Full Access", "Standard Control", "View Only"], bundleLabels);

                Assert.Null(window.FindName("HostConnectionButton"));
                var remoteConnect = (System.Windows.Controls.Button)GetField(window, "RemoteScreenConnectButton")!;
                Assert.NotNull(remoteConnect);
                Assert.Equal("Disconnect", remoteConnect.Content);
                Assert.Same(window.FindResource("DangerButtonStyle"), remoteConnect.Style);
            }
            finally
            {
                window.Close();
                try { File.Delete(temp); } catch { }
                try { File.Delete(temp + ".key.dat"); } catch { }
            }

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task AutomaticInput_HasNoStartStopUi_AndTracksPointerEnterLeave()
    {
        await RunOnStaAsync(() =>
        {
            var temp = Path.Combine(Path.GetTempPath(), $"leoaccess-autoinput-{Guid.NewGuid():N}.json");
            var store = new ControllerConfigStore(temp);
            var client = new SessionClient(store);
            var window = new MainWindow(client, store, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp())
            {
                Width = 1280,
                Height = 860,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 40,
                Top = 40
            };

            try
            {
                window.Show();
                window.UpdateLayout();
                var video = (System.Windows.Controls.Image)GetField(window, "RemoteVideoImage")!;
                video.IsHitTestVisible = false;

                Assert.Null(window.FindName("ToggleControlButton"));
                Assert.Null(window.FindName("RemoteInputActivePanel"));
                Assert.Null(window.FindName("StopControlNowButton"));
                Assert.Null(window.FindName("EmergencyReleaseShortcutBox"));

                var shortcutBox = (System.Windows.Controls.TextBox)GetField(window, "ControlModeShortcutBox")!;
                Assert.True(shortcutBox.IsReadOnly);

                var sent = (System.Windows.Controls.DataGrid)GetField(window, "InvitationsList")!;
                Assert.Equal(
                    ["Host", "Type", "Name", "Status"],
                    sent.Columns.Select(c => c.Header?.ToString())
                        .Where(h => !string.IsNullOrWhiteSpace(h) && h != "System.Windows.Controls.Border"));
                var recent = (System.Windows.Controls.DataGrid)GetField(window, "OverviewInvitationsList")!;
                Assert.Equal(
                    ["Host", "Type", "Name", "Status"],
                    recent.Columns.Select(c => c.Header?.ToString())
                        .Where(h => !string.IsNullOrWhiteSpace(h) && h != "System.Windows.Controls.Border"));
                var accounts = (System.Windows.Controls.DataGrid)GetField(window, "UsersList")!;
                Assert.DoesNotContain(accounts.Columns, column => string.Equals(column.Header?.ToString(), "Last Seen", StringComparison.Ordinal));

                Assert.NotNull(window.FindName("StorageDashboardCard"));
                Assert.NotNull(window.FindName("StorageUsedProgressBar"));
                Assert.Contains(
                    window.RemoteScreenHostSelector.Items.OfType<LeoAccess.Contracts.Devices.DeviceDto>(),
                    host => host.DisplayName == Environment.MachineName.ToUpperInvariant());
                Assert.DoesNotContain(
                    window.RemoteScreenHostSelector.Items.OfType<LeoAccess.Contracts.Devices.DeviceDto>(),
                    host => host.DisplayName.Contains("Test Remote Control", StringComparison.OrdinalIgnoreCase));
                Assert.Null(window.FindName("InvitationPermissionEditorPanel"));
                Assert.NotNull(window.FindName("InvitationLinkEditSavePanel"));
                Assert.NotNull(window.FindName("OverviewFundingHistoryButton"));
                Assert.NotNull(window.FindName("StorageCategoriesList"));

                var provider = (System.Windows.Controls.ComboBox)GetField(window, "InviteMeetingProviderCombo")!;
                var tags = provider.Items.Cast<System.Windows.Controls.ComboBoxItem>().Select(i => i.Tag?.ToString()).ToList();
                Assert.Equal(["Zoom", "MicrosoftTeams", "GoogleMeet"], tags);

                var pointerMethod = typeof(MainWindow).GetMethod("SetRemoteVideoPointerInside", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("SetRemoteVideoPointerInside not found.");
                pointerMethod.Invoke(window, [true]);
                Assert.True((bool)GetField(window, "_autoInputPointerInside")!);
                pointerMethod.Invoke(window, [false]);
                Assert.False((bool)GetField(window, "_autoInputPointerInside")!);

                SetField(window, "_remoteControlActive", true);
                pointerMethod.Invoke(window, [true]);
                pointerMethod.Invoke(window, [false]);
                Assert.False((bool)GetField(window, "_remoteControlActive")!);

                // Leaving the video releases input but never changes the selected control mode.
                SetField(window, "_controlMode", LeoAccess.Contracts.Input.ControlMode.Exclusive);
                var setMode = typeof(MainWindow).GetMethod("SetControlModeSelection", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("SetControlModeSelection not found.");
                setMode.Invoke(window, [LeoAccess.Contracts.Input.ControlMode.Exclusive]);
                SetField(window, "_remoteControlActive", true);
                pointerMethod.Invoke(window, [true]);
                pointerMethod.Invoke(window, [false]);
                Assert.Equal(LeoAccess.Contracts.Input.ControlMode.Exclusive, (LeoAccess.Contracts.Input.ControlMode)GetField(window, "_controlMode")!);
                var modeCombo = (System.Windows.Controls.ComboBox)GetField(window, "ControlModeComboBox")!;
                Assert.Equal(1, modeCombo.SelectedIndex);
            }
            finally
            {
                window.Close();
                try { File.Delete(temp); } catch { }
                try { File.Delete(temp + ".key.dat"); } catch { }
            }

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task DetailPanels_UseSelectableTextBoxes_AndEncryptionPinPanelOnlyShowsWhenNeeded()
    {
        await RunOnStaAsync(() =>
        {
            var temp = Path.Combine(Path.GetTempPath(), $"leoaccess-details-{Guid.NewGuid():N}.json");
            var store = new ControllerConfigStore(temp);
            var client = new SessionClient(store);
            var window = new MainWindow(client, store, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp());
            try
            {
                window.Show();
                window.UpdateLayout();

                // Only the first profile summary and the first right-hand account info panel are
                // selectable read-only text. Other panels stay normal text.
                foreach (var name in new[]
                         {
                             "SelectedDeviceDetailsText",
                             "AccountUsernameText",
                             "AccountEmailText",
                             "AccountIdText",
                             "AccountStatusText",
                             "AccountMemberSinceText",
                             "AccountPresenceStatusText",
                             "AccountLastKnownIpText",
                             "ProfileSummaryNameText",
                             "ProfileSummaryEmailText",
                             "ProfileSummaryAccountIdText"
                         })
                {
                    var field = GetField(window, name);
                    var textBox = Assert.IsType<System.Windows.Controls.TextBox>(field);
                    Assert.True(textBox.IsReadOnly, $"{name} must remain read-only.");
                    Assert.Equal(0, textBox.BorderThickness.Left);
                }

                Assert.IsType<System.Windows.Controls.TextBlock>(GetField(window, "SelectedHostDetailsText"));
                Assert.IsType<System.Windows.Controls.TextBlock>(GetField(window, "AccountLeonBalanceText"));
                Assert.IsType<System.Windows.Controls.TextBlock>(GetField(window, "UserActionStatusText"));

                var panel = (FrameworkElement)GetField(window, "FileEncryptionPinPanel")!;
                var protection = GetField(window, "_fileProtection")!;
                var configured = (bool)(protection.GetType().GetProperty("IsGlobalConfigured")?.GetValue(protection) ?? false);
                if (!configured)
                {
                    Assert.Equal(Visibility.Collapsed, panel.Visibility);
                    SetField(window, "_fileEncryptionSetupPending", true);
                    typeof(MainWindow).GetMethod("SyncFileEncryptionUi", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(window, null);
                    Assert.Equal(Visibility.Visible, panel.Visibility);
                    SetField(window, "_fileEncryptionSetupPending", false);
                    typeof(MainWindow).GetMethod("SyncFileEncryptionUi", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(window, null);
                    Assert.Equal(Visibility.Collapsed, panel.Visibility);
                }

                var history = new FundingHistoryWindow(
                    Array.Empty<LeoAccess.Contracts.Credits.HostCreditTransactionDto>(), 0);
                try
                {
                    Assert.Null(history.FindName("FundingHistorySelectableText"));
                    var creditsGrid = (System.Windows.Controls.DataGrid)GetField(history, "CreditsGrid")!;
                    var debitsGrid = (System.Windows.Controls.DataGrid)GetField(history, "DebitsGrid")!;
                    Assert.Equal(System.Windows.Controls.DataGridSelectionMode.Extended, creditsGrid.SelectionMode);
                    Assert.Equal(System.Windows.Controls.DataGridSelectionMode.Extended, debitsGrid.SelectionMode);
                    Assert.IsType<System.Windows.Controls.Button>(GetField(history, "CopyCreditsButton"));
                    Assert.IsType<System.Windows.Controls.Button>(GetField(history, "CopyDebitsButton"));
                }
                finally
                {
                    history.Close();
                }
            }
            finally
            {
                window.Close();
                try { File.Delete(temp); } catch { }
                try { File.Delete(temp + ".key.dat"); } catch { }
            }

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task RemoteOverlayWindow_PreservesLocalCursorByDefault_AndOnlyHidesWhenAllowed()
    {
        await RunOnStaAsync(() =>
        {
            var temp = Path.Combine(Path.GetTempPath(), $"leoaccess-overlay-{Guid.NewGuid():N}.json");
            var store = new ControllerConfigStore(temp);
            var client = new SessionClient(store);
            var owner = new MainWindow(client, store, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp())
            {
                Width = 1024,
                Height = 768,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 20,
                Top = 20
            };

            try
            {
                owner.Show();
                var renderer = (LeoAccess.Controller.Rendering.RemoteVideoRenderer)GetField(owner, "_videoRenderer")!;
                var overlay = new LeoAccess.Controller.Dialogs.RemoteOverlayWindow(renderer, owner, fullScreen: false);
                try
                {
                    var image = (System.Windows.Controls.Image)GetField(overlay, "_image")!;
                    var setInside = typeof(LeoAccess.Controller.Dialogs.RemoteOverlayWindow)
                        .GetMethod("SetPointerInsideVideo", BindingFlags.Instance | BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException("SetPointerInsideVideo not found.");

                    overlay.SetSessionState(canControl: true, sessionActive: true, allowHideLocalCursor: false);
                    setInside.Invoke(overlay, [true]);
                    Assert.Equal(Cursors.Arrow, image.Cursor);

                    overlay.SetAllowHideLocalCursor(true);
                    Assert.Equal(Cursors.None, image.Cursor);

                    overlay.SetAllowHideLocalCursor(false);
                    Assert.Equal(Cursors.Arrow, image.Cursor);
                }
                finally
                {
                    overlay.Close();
                }
            }
            finally
            {
                owner.Close();
                try { File.Delete(temp); } catch { }
                try { File.Delete(temp + ".key.dat"); } catch { }
            }

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task InvitePermissionDropdown_UpgradesFromViewOnlyWithoutShrinkingTheCeiling()
    {
        await RunOnStaAsync(() =>
        {
            var temp = Path.Combine(Path.GetTempPath(), $"leoaccess-invite-ceiling-{Guid.NewGuid():N}.json");
            var store = new ControllerConfigStore(temp);
            var client = new SessionClient(store);
            var window = new MainWindow(client, store, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp());
            try
            {
                var adminVm = (ControllerAdminViewModel)GetField(window, "_adminVm")!;
                adminVm.GetType().GetProperty("HostCreditBalance")!
                    .SetValue(adminVm, ConnectionAccessPolicy.FullAccessCost);
                SetField(window, "_invitePermissionBaseCeiling", DevicePermissionBundles.FullStealth);
                SetField(window, "_invitePermissionCeiling", DevicePermission.ViewScreen);

                var bundle = (System.Windows.Controls.ComboBox)GetField(window, "InviteBundleCombo")!;
                bundle.SelectedIndex = 2;
                bundle.SelectedIndex = 0;

                Assert.Equal(0, bundle.SelectedIndex);
                Assert.True(((System.Windows.Controls.CheckBox)GetField(window, "InvitePermViewScreenCheck")!).IsChecked);
                Assert.True(((System.Windows.Controls.CheckBox)GetField(window, "InvitePermKeyboardMouseCheck")!).IsChecked);
                Assert.True(((System.Windows.Controls.CheckBox)GetField(window, "InvitePermCameraAudioCheck")!).IsChecked);
                Assert.True(((System.Windows.Controls.CheckBox)GetField(window, "InvitePermKeylogCheck")!).IsChecked);
                Assert.True(((System.Windows.Controls.CheckBox)GetField(window, "InvitePermUnlockCheck")!).IsChecked);
            }
            finally
            {
                window.Close();
                try { File.Delete(temp); } catch { }
                try { File.Delete(temp + ".key.dat"); } catch { }
            }

            return Task.CompletedTask;
        });
    }

    private static object? GetField(object instance, string name) =>
        instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(instance);

    private static void SetField(object instance, string name, object? value) =>
        (instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
         ?? throw new InvalidOperationException($"Field {name} not found.")).SetValue(instance, value);

    private static Task RunOnStaAsync(Func<Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            _ = ExecuteAsync();

            async Task ExecuteAsync()
            {
                try
                {
                    await body();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }

            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    private sealed class NoopClipboard : IClipboardService
    {
        public void SetText(string text) { }
    }

    private sealed class AlwaysConfirm : IConfirmationService
    {
        public bool Confirm(string title, string message, bool isDestructive = false) => true;
    }

    private sealed class StubStepUp : IStepUpAuthPrompt
    {
        public Task<StepUpPromptResult> PromptAsync(string actionTitle, string actionDetail, bool mfaEnabled) =>
            Task.FromResult(new StepUpPromptResult(true, "LeoWpfAdmin#2026!"));
    }
}


