using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Controller;
using LeoAccess.Controller.Services;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class RemoteCursorRenderingTests
{
    [Fact]
    public async Task SingleHostCursor_RendersInsideTheRemoteViewport()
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
                var image = (System.Windows.Controls.Image)GetField(window, "RemoteVideoImage")!;
                image.Source = new WriteableBitmap(1920, 1080, 96, 96, PixelFormats.Bgr24, null);
                window.UpdateLayout();

                var applyCursor = typeof(MainWindow).GetMethod("ApplyHostCursor", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("ApplyHostCursor not found.");
                applyCursor.Invoke(window, [new HostCursorPositionDto(sessionId, 0.5, 0.5, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]);

                var viewport = (FrameworkElement)GetField(window, "ViewportBorder")!;
                var controllerCursor = (FrameworkElement)GetField(window, "ControllerCursorOverlay")!;
                var hostCursor = (FrameworkElement)GetField(window, "RemoteCursorOverlay")!;

                var updateController = typeof(MainWindow).GetMethod("UpdateControllerCursor", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("UpdateControllerCursor not found.");
                updateController.Invoke(window, [new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2), true]);

                Assert.Equal(Visibility.Collapsed, controllerCursor.Visibility);
                Assert.Equal(Visibility.Visible, hostCursor.Visibility);

                window.UpdateLayout();
                var bitmap = new RenderTargetBitmap(
                    Math.Max(1, (int)viewport.ActualWidth),
                    Math.Max(1, (int)viewport.ActualHeight),
                    96,
                    96,
                    PixelFormats.Pbgra32);
                bitmap.Render(viewport);
                var stride = bitmap.PixelWidth * 4;
                var pixels = new byte[stride * bitmap.PixelHeight];
                bitmap.CopyPixels(pixels, stride, 0);

                var red = 0;
                var white = 0;
                for (var i = 0; i + 3 < pixels.Length; i += 4)
                {
                    var b = pixels[i];
                    var g = pixels[i + 1];
                    var r = pixels[i + 2];
                    if (r > 240 && g is > 25 and < 75 && b is > 25 and < 75)
                        red++;
                    if (r > 245 && g > 245 && b > 245)
                        white++;
                }

                Assert.True(red > 10, $"Expected the red Host cursor to render; red pixels={red}.");
                // The red cursor has a thin white outline; a second white pointer would add a
                // much larger white footprint. The controller cursor is also asserted collapsed.
                Assert.True(white < 200, $"The duplicate white Controller cursor must not render; white pixels={white}.");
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
                var disconnect = (System.Windows.Controls.Button)GetField(window, "DisconnectSessionButton")!;

                Assert.Equal("Exclusive Control", exclusiveItem.Content);
                Assert.Equal("Privacy Screen", privacy.Content);
                Assert.False(exclusiveItem.IsEnabled);
                Assert.False(privacy.IsEnabled);
                Assert.Equal(Visibility.Visible, disconnect.Visibility);
                Assert.True(disconnect.IsEnabled);

                var bundle = (System.Windows.Controls.ComboBox)GetField(window, "InviteBundleCombo")!;
                Assert.Equal(3, bundle.Items.Count);
                var bundleLabels = bundle.Items.Cast<System.Windows.Controls.ComboBoxItem>().Select(item => item.Content?.ToString()).ToList();
                Assert.Equal(["Full Access", "Standard Control", "View Only"], bundleLabels);

                var hostConnect = (System.Windows.Controls.Button)GetField(window, "HostConnectionButton")!;
                Assert.Equal("Connect", hostConnect.Content);
                Assert.Same(window.FindResource("SuccessButtonStyle"), hostConnect.Style);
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

    private static void SetField(object instance, string name, object value) =>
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


