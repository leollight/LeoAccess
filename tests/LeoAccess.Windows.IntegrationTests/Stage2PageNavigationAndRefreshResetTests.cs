using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Updates;
using LeoAccess.Controller;
using LeoAccess.Controller.Dialogs;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed class Stage2PageNavigationAndRefreshResetTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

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
            Task.FromResult(new StepUpPromptResult(true, "Stage2Admin#2026!"));
    }

    [Fact]
    public async Task PageNavigationAndRefresh_ClearTransientSelectionsAndMessages_WhilePreservingNotificationsUpdateBannerAndData()
    {
        const string adminEmail = "stage2-admin@example.com";
        const string adminPass = "Stage2Admin#2026!";

        await using var backend = new IsolatedKestrelBackend(relayOnly: false, turnConfigured: true);
        await backend.StartAsync();

        using (var http = new HttpClient { BaseAddress = new Uri(backend.BaseUrl) })
        {
            var setupRes = await http.PostAsJsonAsync(
                "/api/auth/setup",
                new AdminSetupRequestDto(adminEmail, "Stage2 Admin", adminPass),
                WebJson);
            setupRes.EnsureSuccessStatusCode();
            var login = (await setupRes.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);

            // Create and approve one Host + one Invitation
            var invRes = await http.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
                TargetDeviceName: "STAGE2-PC",
                ExpiresInMinutes: 30,
                AutoApprove: true,
                EnableUnattended: true,
                GrantedPermissions: DevicePermissionBundles.FullStealth,
                LinkName: "Stage2 Link"), WebJson);
            invRes.EnsureSuccessStatusCode();
            var inv = (await invRes.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var pub = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
            var enrolRes = await http.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
                "STAGE2-PC",
                "Windows 11",
                "1.1.6",
                pub,
                inv.RawToken,
                new DeviceCapabilitiesDto(1, true, true, "VP8", false, true),
                MachineHardwareId: "hw-stage2-01"), WebJson);
            enrolRes.EnsureSuccessStatusCode();
        }

        await RunOnStaAsync(async () =>
        {
            var cfgStore = MultiEndpointTestHelpers.CreateIsolatedControllerConfigStore(out var cfgDir);
            var client = new SessionClient(cfgStore);
            var win = new MainWindow(client, cfgStore, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp());
            win.ShowActivated = false;
            win.Left = -32000;
            win.Show();

            // Suppress the live startup update feed check so it cannot clear the seeded
            // fake update banner while this test is exercising refresh/navigation.
            typeof(MainWindow)
                .GetField("_startupUpdateCheckDone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(win, true);

            try
            {
                await win.SignInProgrammaticallyAsync(backend.BaseUrl, adminEmail, adminPass);

                // Seed persistent notification + global top update banner (must survive navigation & refresh)
                await win.HandleDiscoveredReleaseUpdateAsync(
                    new UpdateCheckResult(
                        UpdateAvailable: true,
                        CurrentVersion: "1.1.6",
                        LatestVersion: "9.9.9",
                        Manifest: new ReleaseManifestDto(
                            "LeoAccess.Controller",
                            "9.9.9",
                            "17763",
                            "https://updates.example/ctrl.zip",
                            new string('a', 64),
                            1024,
                            "Update notes",
                            RequireAuthenticodeSignature: false,
                            DateTimeOffset.UtcNow),
                        UserMessage: "Update ready"),
                    isBackgroundCheck: false);

                Assert.Equal(Visibility.Visible, win.ApplicationUpdateBanner.Visibility);
                var initialNotifCount = win.AdminViewModel.Notifications.Count;
                Assert.True(initialNotifCount >= 1);

                // Seed a local file in Gallery to test Files selection reset without deletion
                var hostPhotoFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "LeoAccess",
                    "Captures");
                // Create a sample item directly via GalleryItemsList / navigate to Devices & Invitations & Files
                win.NavigateToSection(AdminNavSection.Devices);
                await MultiEndpointTestHelpers.WaitUntilAsync(
                    () => win.DevicesList.Items.Count > 0,
                    TimeSpan.FromSeconds(5),
                    "Devices list did not populate.");

                win.DeviceSearchBox.Text = "STAGE2";
                win.DevicesList.SelectedIndex = 0;
                Assert.NotNull(win.DevicesList.SelectedItem);
                Assert.Contains("STAGE2-PC", win.SelectedDeviceDetailsText.Text);

                // An unrelated tap/click clears the list highlight and details.
                var unrelatedClick = new System.Windows.Input.MouseButtonEventArgs(
                    System.Windows.Input.Mouse.PrimaryDevice,
                    Environment.TickCount,
                    System.Windows.Input.MouseButton.Left)
                {
                    RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent,
                    Source = win.OverviewTitleText
                };
                win.RaiseEvent(unrelatedClick);
                Assert.Null(win.DevicesList.SelectedItem);
                Assert.Equal(Visibility.Collapsed, win.HostDetailsScroll.Visibility);
                win.DevicesList.SelectedIndex = 0;
                Assert.NotNull(win.DevicesList.SelectedItem);

                // Refresh retains the selected row and its details indefinitely.
                win.RefreshAllButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await MultiEndpointTestHelpers.WaitUntilAsync(
                    () => win.AdminViewModel.StatusBannerText.StartsWith("Refreshed ", StringComparison.Ordinal),
                    TimeSpan.FromSeconds(15),
                    "Manual refresh did not complete.");
                await Task.Delay(150);
                Assert.NotNull(win.DevicesList.SelectedItem);
                Assert.Equal("STAGE2", win.DeviceSearchBox.Text);
                Assert.Contains("STAGE2-PC", win.SelectedDeviceDetailsText.Text);
                await MultiEndpointTestHelpers.WaitUntilAsync(
                    () => win.HostDetailsScroll.Visibility == Visibility.Visible,
                    TimeSpan.FromSeconds(5),
                    "Host details did not reappear after refresh.");
                Assert.Equal(Visibility.Visible, win.HostDetailsScroll.Visibility);
                Assert.True(win.DevicesList.Items.Count > 0);
                await MultiEndpointTestHelpers.WaitUntilAsync(
                    () => win.ApplicationUpdateBanner.Visibility == Visibility.Visible,
                    TimeSpan.FromSeconds(10),
                    "Application update banner did not reappear after refresh.");
                Assert.Equal(Visibility.Visible, win.ApplicationUpdateBanner.Visibility);
                Assert.Equal(initialNotifCount, win.AdminViewModel.Notifications.Count);

                // Navigation away and back still clears selection.
                win.DevicesList.SelectedIndex = 0;
                Assert.NotNull(win.DevicesList.SelectedItem);
                win.NavigateToSection(AdminNavSection.Overview);
                win.NavigateToSection(AdminNavSection.Devices);
                Assert.Null(win.DevicesList.SelectedItem);
                Assert.Equal(Visibility.Collapsed, win.HostDetailsScroll.Visibility);

                // Invitations selection clears on navigation away
                win.NavigateToSection(AdminNavSection.Invitations);
                await MultiEndpointTestHelpers.WaitUntilAsync(
                    () => win.InvitationLinksGrid.Items.Count > 0,
                    TimeSpan.FromSeconds(5),
                    "Invitations list did not populate.");
                win.InvitationLinksGrid.SelectedIndex = 0;
                Assert.NotNull(win.InvitationLinksGrid.SelectedItem);

                win.NavigateToSection(AdminNavSection.Gallery);
                win.NavigateToSection(AdminNavSection.Invitations);
                Assert.Null(win.InvitationLinksGrid.SelectedItem);

                // Overview selection also clears on navigation
                win.NavigateToSection(AdminNavSection.Overview);
                if (win.OverviewInvitationsList.Items.Count > 0)
                {
                    win.OverviewInvitationsList.SelectedIndex = 0;
                    Assert.NotNull(win.OverviewInvitationsList.SelectedItem);
                    win.NavigateToSection(AdminNavSection.Settings);
                    win.NavigateToSection(AdminNavSection.Overview);
                    Assert.Null(win.OverviewInvitationsList.SelectedItem);
                }

                // Files Gallery search text & permanent notifications remain intact; update banner remains visible
                win.NavigateToSection(AdminNavSection.Gallery);
                win.GallerySearchBox.Text = "photo";
                win.NavigateToSection(AdminNavSection.Overview);
                win.NavigateToSection(AdminNavSection.Gallery);
                Assert.Equal("photo", win.GallerySearchBox.Text);
                Assert.Null(win.GalleryItemsList.SelectedItem);
                Assert.False(win.GalleryDeleteButton.IsEnabled);
                Assert.Equal(Visibility.Visible, win.ApplicationUpdateBanner.Visibility);
                Assert.Equal(initialNotifCount, win.AdminViewModel.Notifications.Count);
            }
            finally
            {
                win.Close();
                if (Directory.Exists(cfgDir)) try { Directory.Delete(cfgDir, recursive: true); } catch { }
            }
        });
    }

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
}
