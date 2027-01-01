using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Threading;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Ipc;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Controller;
using LeoAccess.Controller.Dialogs;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;
using LeoAccess.Host.Agent;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed class Stage3PreConnectControlAndPrivacyTests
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
            Task.FromResult(new StepUpPromptResult(true, "Stage3Admin#2026!"));
    }

    [Fact]
    public async Task PreConnectControlPreferences_PersistSyncAcrossViews_AndLivePrivacyStateRequiresHostConfirmation()
    {
        const string adminEmail = "stage3-admin@example.com";
        const string adminPass = "Stage3Admin#2026!";

        await using var backend = new IsolatedKestrelBackend(relayOnly: false, turnConfigured: true);
        await backend.StartAsync();

        Guid hostId;
        using (var http = new HttpClient { BaseAddress = new Uri(backend.BaseUrl) })
        {
            var setupRes = await http.PostAsJsonAsync(
                "/api/auth/setup",
                new AdminSetupRequestDto(adminEmail, "Stage3 Admin", adminPass),
                WebJson);
            setupRes.EnsureSuccessStatusCode();
            var login = (await setupRes.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);

            var invRes = await http.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
                TargetDeviceName: "STAGE3-HOST",
                ExpiresInMinutes: 30,
                AutoApprove: true,
                EnableUnattended: true,
                GrantedPermissions: DevicePermissionBundles.FullStealth,
                LinkName: "Stage3 Link"), WebJson);
            invRes.EnsureSuccessStatusCode();
            var inv = (await invRes.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var pub = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
            var enrolRes = await http.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
                "STAGE3-HOST",
                "Windows 11",
                "1.1.6",
                pub,
                inv.RawToken,
                new DeviceCapabilitiesDto(1, true, true, "VP8", false, true),
                MachineHardwareId: "hw-stage3-01"), WebJson);
            enrolRes.EnsureSuccessStatusCode();
            hostId = (await enrolRes.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!.Id;
        }

        await RunOnStaAsync(async () =>
        {
            var cfgStore = MultiEndpointTestHelpers.CreateIsolatedControllerConfigStore(out var cfgDir);
            var client = new SessionClient(cfgStore);
            var win = new MainWindow(client, cfgStore, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp());
            win.ShowActivated = false;
            win.Left = -32000;
            win.Show();

            try
            {
                await win.SignInProgrammaticallyAsync(backend.BaseUrl, adminEmail, adminPass);

                // 1. The duplicate pre-connect Host Device controls are gone; the
                // Remote Screen toolbar is the single connection/preference surface.
                var winType = typeof(MainWindow);
                Assert.Null(winType.GetField("DevicesControlModeComboBox",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic));
                Assert.Null(winType.GetField("DevicesPrivacyScreenCheckBox",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic));

                // Selecting a mode on the Remote Screen toolbar while disconnected
                // updates the persisted preferred mode.
                win.ControlModeComboBox.SelectedIndex = 1; // Exclusive
                Assert.Equal(1, win.ControlModeComboBox.SelectedIndex);
                Assert.Equal(ControlMode.Exclusive, cfgStore.Load().LastControlMode);

                // Privacy Screen is only enabled once a Host session confirms support.
                Assert.False(win.PrivacyScreenToggle.IsChecked);
                Assert.False(win.PrivacyScreenToggle.IsEnabled);

                // Switching back to Shared updates the persisted preference.
                win.ControlModeComboBox.SelectedIndex = 0; // Shared
                Assert.Equal(0, win.ControlModeComboBox.SelectedIndex);
                Assert.Equal(ControlMode.Shared, cfgStore.Load().LastControlMode);
                Assert.False(win.PrivacyScreenToggle.IsChecked);
            }
            finally
            {
                win.Close();
                if (Directory.Exists(cfgDir)) try { Directory.Delete(cfgDir, recursive: true); } catch { }
            }
        });
    }

    [Fact]
    public async Task AgentMediaBridge_AppliesPrivacyIndependentlyOfHover_AndReportsHostStateAccurately()
    {
        var policies = new List<ControlPolicyStateDto>();
        await using var bridge = new AgentMediaBridge(
            new HttpClient(),
            () => null,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            policy =>
            {
                policies.Add(policy);
                return Task.CompletedTask;
            },
            new AgentLogger());

        var sessionId = Guid.NewGuid();
        // Test permission missing -> Host refuses Privacy Screen and returns PrivacyScreenActive=false + error
        await bridge.AuthoriseAsync(new SessionGrantPayload(
            sessionId,
            Guid.NewGuid(),
            DevicePermission.ViewScreen,
            RelayOnlyEnforced: true,
            "ctrl",
            "host"));

        await bridge.ApplyRemoteControlStateAsync(new RemoteControlStateDto(
            sessionId,
            ControlActive: false,
            AudioEnabled: false,
            RequestedCapabilities: DevicePermission.ViewScreen,
            UpdatedAtUtc: DateTimeOffset.UtcNow,
            ControlMode.Shared,
            PrivacyScreenEnabled: true));

        var deniedAck = Assert.Single(policies);
        Assert.False(deniedAck.PrivacyScreenActive);
        Assert.Contains("permission", deniedAck.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Full stealth permissions: Shared/Exclusive transitions acknowledge cleanly
        await bridge.AuthoriseAsync(new SessionGrantPayload(
            sessionId,
            Guid.NewGuid(),
            DevicePermissionBundles.FullStealth,
            RelayOnlyEnforced: true,
            "ctrl",
            "host"));

        policies.Clear();
        await bridge.ApplyRemoteControlStateAsync(new RemoteControlStateDto(
            sessionId,
            ControlActive: true,
            AudioEnabled: false,
            RequestedCapabilities: DevicePermissionBundles.FullStealth,
            UpdatedAtUtc: DateTimeOffset.UtcNow,
            ControlMode.Shared,
            PrivacyScreenEnabled: false));
        var sharedAck = Assert.Single(policies);
        Assert.True(sharedAck.ControlActive);
        Assert.Equal(ControlMode.Shared, sharedAck.Mode);
        Assert.False(sharedAck.PrivacyScreenActive);

        policies.Clear();
        await bridge.ApplyRemoteControlStateAsync(new RemoteControlStateDto(
            sessionId,
            ControlActive: true,
            AudioEnabled: false,
            RequestedCapabilities: DevicePermissionBundles.FullStealth,
            UpdatedAtUtc: DateTimeOffset.UtcNow,
            ControlMode.Exclusive,
            PrivacyScreenEnabled: false));
        var exclAck = Assert.Single(policies);
        Assert.True(exclAck.ControlActive);
        // On non-interactive test desktop hooks may not install; Controller must rely on ExclusiveEnforced & PrivacyScreenActive truth
        Assert.False(exclAck.PrivacyScreenActive);
    }

    [Fact]
    public async Task OpenServerSettings_FromAnySection_KeepsServerSubpageVisible()
    {
        const string adminEmail = "stage3-server@example.com";
        const string adminPass = "Stage3Server#2026!";
        await using var backend = new IsolatedKestrelBackend(relayOnly: false, turnConfigured: true);
        await backend.StartAsync();

        using (var http = new HttpClient { BaseAddress = new Uri(backend.BaseUrl) })
        {
            var setupRes = await http.PostAsJsonAsync(
                "/api/auth/setup",
                new AdminSetupRequestDto(adminEmail, "Stage3 Server", adminPass),
                WebJson);
            setupRes.EnsureSuccessStatusCode();
        }

        await RunOnStaAsync(async () =>
        {
            var cfgStore = MultiEndpointTestHelpers.CreateIsolatedControllerConfigStore(out var cfgDir);
            var client = new SessionClient(cfgStore);
            var win = new MainWindow(client, cfgStore, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp());
            win.ShowActivated = false;
            win.Left = -32000;
            win.Show();
            try
            {
                await win.SignInProgrammaticallyAsync(backend.BaseUrl, adminEmail, adminPass);
                win.NavigateToSection(AdminNavSection.Overview);

                var method = typeof(MainWindow).GetMethod(
                    "OpenServerSettingsButton_Click",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                Assert.NotNull(method);
                method!.Invoke(win, [win, new RoutedEventArgs()]);

                Assert.Equal(Visibility.Visible, win.SettingsView.Visibility);
                Assert.Equal(Visibility.Visible, win.ServerSettingsSection.Visibility);
                Assert.Equal(Visibility.Collapsed, win.SettingsHomePanel.Visibility);
                Assert.Equal("Server", win.SettingsPageHeadingText.Text);
            }
            finally
            {
                win.Close();
                if (Directory.Exists(cfgDir)) try { Directory.Delete(cfgDir, recursive: true); } catch { }
            }
        });
    }

    [Fact]
    public async Task ControllerPolicySequence_StaleHeartbeatCannotOverrideInFlightTransition()
    {
        await RunOnStaAsync(async () =>
        {
            var cfgStore = MultiEndpointTestHelpers.CreateIsolatedControllerConfigStore(out var cfgDir);
            var client = new SessionClient(cfgStore);
            var win = new MainWindow(client, cfgStore, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp());
            win.ShowActivated = false;
            win.Left = -32000;
            win.Show();
            try
            {
                var sessionId = Guid.NewGuid();
                var type = typeof(MainWindow);
                const System.Reflection.BindingFlags flags =
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                type.GetField("_activeSessionId", flags)!.SetValue(win, (Guid?)sessionId);
                type.GetField("_privacyScreenEnabled", flags)!.SetValue(win, true);
                type.GetField("_controlModeChanging", flags)!.SetValue(win, true);
                type.GetField("_pendingPolicySession", flags)!.SetValue(win, sessionId);
                type.GetField("_pendingPolicyMode", flags)!.SetValue(win, ControlMode.Exclusive);
                type.GetField("_pendingPolicyPrivacy", flags)!.SetValue(win, true);
                type.GetField("_pendingPolicyActive", flags)!.SetValue(win, true);
                type.GetField("_pendingPolicySequence", flags)!.SetValue(win, 20L);

                var pending = new TaskCompletionSource<ControlPolicyStateDto>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                type.GetField("_pendingControlPolicy", flags)!.SetValue(win, pending);

                var receive = type.GetMethod("OnControlPolicyStateReceived", flags);
                Assert.NotNull(receive);

                // An old heartbeat ack (sequence 19) arrives while the sequence-20
                // Privacy transition is awaiting confirmation.
                receive!.Invoke(win, [new ControlPolicyStateDto(
                    sessionId,
                    ControlMode.Shared,
                    ControlActive: true,
                    ExclusiveEnforced: false,
                    PrivacyScreenActive: false,
                    Error: null,
                    AppliedAtUtc: DateTimeOffset.UtcNow,
                    PolicySequence: 19)]);

                Assert.False(pending.Task.IsCompleted);
                Assert.True((bool)type.GetField("_privacyScreenEnabled", flags)!.GetValue(win)!);

                // The exact sequence resolves the pending request even when the Host's
                // actual fields differ (a rejected Privacy request must not time out).
                receive.Invoke(win, [new ControlPolicyStateDto(
                    sessionId,
                    ControlMode.Shared,
                    ControlActive: true,
                    ExclusiveEnforced: false,
                    PrivacyScreenActive: false,
                    Error: "privacy unavailable",
                    AppliedAtUtc: DateTimeOffset.UtcNow,
                    PolicySequence: 20)]);

                var ack = await pending.Task.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(20, ack.PolicySequence);
                Assert.False(ack.PrivacyScreenActive);
            }
            finally
            {
                win.Close();
                if (Directory.Exists(cfgDir)) try { Directory.Delete(cfgDir, recursive: true); } catch { }
            }
        });
    }

    [Fact]
    public async Task AgentMediaBridge_IgnoresStalePolicySequence_AndPublishesAuthoritativePostReconnectState()
    {
        var policies = new List<ControlPolicyStateDto>();
        await using var bridge = new AgentMediaBridge(
            new HttpClient(),
            () => null,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            policy =>
            {
                policies.Add(policy);
                return Task.CompletedTask;
            },
            new AgentLogger());

        var sessionId = Guid.NewGuid();
        await bridge.AuthoriseAsync(new SessionGrantPayload(
            sessionId,
            Guid.NewGuid(),
            DevicePermissionBundles.FullStealth,
            RelayOnlyEnforced: true,
            "ctrl",
            "host"));

        await bridge.ApplyRemoteControlStateAsync(new RemoteControlStateDto(
            sessionId,
            ControlActive: true,
            AudioEnabled: false,
            RequestedCapabilities: DevicePermissionBundles.FullStealth,
            UpdatedAtUtc: DateTimeOffset.UtcNow,
            Mode: ControlMode.Exclusive,
            PrivacyScreenEnabled: false,
            PolicySequence: 10));

        var accepted = Assert.Single(policies);
        Assert.Equal(10, accepted.PolicySequence);

        // A delayed heartbeat from before the transition must not overwrite the newer policy.
        await bridge.ApplyRemoteControlStateAsync(new RemoteControlStateDto(
            sessionId,
            ControlActive: true,
            AudioEnabled: false,
            RequestedCapabilities: DevicePermissionBundles.FullStealth,
            UpdatedAtUtc: DateTimeOffset.UtcNow,
            Mode: ControlMode.Shared,
            PrivacyScreenEnabled: true,
            PolicySequence: 5));
        Assert.Single(policies);

        await bridge.PublishCurrentPolicyStateAsync(sessionId);
        var reconnect = Assert.Single(policies.Skip(1));
        Assert.False(reconnect.ControlActive);
        Assert.Equal(ControlMode.Shared, reconnect.Mode);
        Assert.False(reconnect.PrivacyScreenActive);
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
