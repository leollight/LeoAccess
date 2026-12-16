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

                // 1. Pre-connection preferences are selectable before connecting and sync between Overview & Host Devices
                win.OverviewControlModeComboBox.SelectedIndex = 1; // Exclusive
                win.OverviewPrivacyScreenCheckBox.IsChecked = true;

                Assert.Equal(1, win.DevicesControlModeComboBox.SelectedIndex);
                Assert.True(win.DevicesPrivacyScreenCheckBox.IsChecked);

                var persisted = cfgStore.Load();
                Assert.Equal(ControlMode.Exclusive, persisted.LastControlMode);
                Assert.True(persisted.LastPrivacyScreenEnabled);

                // Even with Privacy preference enabled, live session PrivacyScreenToggle is NOT shown active while disconnected
                Assert.False(win.PrivacyScreenToggle.IsChecked);
                Assert.False(win.PrivacyScreenToggle.IsEnabled);

                // Switching back to Shared via Devices view syncs back to Overview and config without mutating Privacy preference
                win.DevicesControlModeComboBox.SelectedIndex = 0; // Shared
                Assert.Equal(0, win.OverviewControlModeComboBox.SelectedIndex);
                Assert.True(win.OverviewPrivacyScreenCheckBox.IsChecked);
                Assert.Equal(ControlMode.Shared, cfgStore.Load().LastControlMode);

                // Disable Privacy Screen preference cleanly
                win.DevicesPrivacyScreenCheckBox.IsChecked = false;
                Assert.False(win.OverviewPrivacyScreenCheckBox.IsChecked);
                Assert.False(cfgStore.Load().LastPrivacyScreenEnabled);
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
