using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Controller.Dialogs;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;
using LeoAccess.Host.Agent;
using LeoAccess.Media;
using LeoAccess.Media.WebRtc;
using SIPSorcery.Net;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class StageBCameraLifecycleTests
{
    [Fact]
    public async Task CameraWebRtcSession_BuffersPreOfferIce_AnswersOffer_AndFiltersRelayOnlyCandidates()
    {
        var sessionId = Guid.NewGuid();
        var iceConfig = new IceServerConfigDto(
            [],
            ["turn:127.0.0.1:3478?transport=udp"],
            "u",
            "p",
            DateTimeOffset.UtcNow.AddMinutes(5),
            "relay");

        AnswerDto? sentAnswer = null;
        var sentCandidates = new List<IceCandidateDto>();

        await using var camSession = new CameraWebRtcSession(
            sessionId,
            iceConfig,
            IceTransportPolicy.RelayOnly,
            sendAnswer: a => { sentAnswer = a; return Task.CompletedTask; },
            sendIce: c => { sentCandidates.Add(c); return Task.CompletedTask; },
            logInfo: _ => { },
            logWarning: _ => { },
            microphone: null,
            grantedPermissions: DevicePermissionBundles.StandardRemoteControl);

        // Pre-offer ICE candidate must buffer rather than fail.
        await camSession.AddIceCandidateAsync(new IceCandidateDto(
            sessionId,
            "candidate:1 1 UDP 2130706431 192.0.2.10 50000 typ host",
            "0",
            0,
            "host"));

        // RelayOnly local ICE callback must suppress non-relay host/srflx candidates.
        var onLocalIce = typeof(CameraWebRtcSession)
            .GetMethod("OnLocalIceCandidate", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("OnLocalIceCandidate not found.");
        var hostCandidate = RTCIceCandidate.Parse("candidate:1 1 UDP 2130706431 192.0.2.10 50001 typ host");
        onLocalIce.Invoke(camSession, [hostCandidate]);
        await Task.Delay(50);
        Assert.Empty(sentCandidates);

        // Create a matching offer via WebRtcControllerMediaSession and confirm CameraWebRtcSession answers cleanly.
        await using var controllerPeer = new WebRtcControllerMediaSession(
            sessionId,
            iceConfig,
            IceTransportPolicy.All,
            sendOfferAsync: (offer, _) => camSession.HandleOfferAsync(offer, CancellationToken.None),
            sendIceCandidateAsync: (_, _) => Task.CompletedTask,
            reportControllerAckAsync: (_, _) => Task.CompletedTask,
            reportStateAsync: (_, _) => Task.CompletedTask,
            onDecodedFrame: _ => { },
            enableAudioReceive: true);

        await controllerPeer.StartAndSendOfferAsync();
        Assert.NotNull(sentAnswer);
        Assert.Equal(sessionId, sentAnswer!.SessionId);
        Assert.Contains("v=0", sentAnswer.Sdp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentRuntime_BuffersEarlyCameraIce_AndSynchronizesCameraDisposal()
    {
        var log = new AgentLogger();
        var options = new AgentOptions { ServerUrl = "http://127.0.0.1:5000" };
        var runtime = new AgentRuntime(options, log);

        var sessionId = Guid.NewGuid();
        var candidate = new IceCandidateDto(
            sessionId,
            "candidate:1 1 UDP 16777215 198.51.100.2 3478 typ relay raddr 10.0.0.2 rport 5555",
            "0",
            0,
            "relay");

        var handleIce = typeof(AgentRuntime)
            .GetMethod("HandleCameraIceCandidateAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("HandleCameraIceCandidateAsync not found.");
        await (Task)handleIce.Invoke(runtime, [candidate])!;

        var pendingListField = typeof(AgentRuntime)
            .GetField("_pendingCameraIceCandidates", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("_pendingCameraIceCandidates field not found.");
        var pendingList = (List<IceCandidateDto>)pendingListField.GetValue(runtime)!;
        Assert.Single(pendingList);
        Assert.Equal(sessionId, pendingList[0].SessionId);

        var disposeCam = typeof(AgentRuntime)
            .GetMethod("DisposeCameraSessionAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("DisposeCameraSessionAsync not found.");
        await (Task)disposeCam.Invoke(runtime, [sessionId, "test cleanup"])!;
        Assert.Empty(pendingList);
    }

    [Fact]
    public async Task CameraWindow_ReflectsHostUnavailableStatus_AndSignalsCloseCleanupTask()
    {
        await RunOnStaAsync(async () =>
        {
            var temp = Path.Combine(Path.GetTempPath(), $"leoaccess-camwin-{Guid.NewGuid():N}.json");
            var store = new ControllerConfigStore(temp);
            var client = new SessionClient(store);
            var sessionId = Guid.NewGuid();
            var device = new DeviceDto(
                Id: Guid.NewGuid(),
                DisplayName: "CAM-TEST-PC",
                OperatingSystem: "Windows 11",
                AppVersion: "1.1.6",
                PublicKeyFingerprint: "fp-test",
                Status: DeviceStatus.InSession,
                IsApproved: true,
                IsRevoked: false,
                UnattendedAccessEnabled: true,
                RegisteredAt: DateTimeOffset.UtcNow,
                LastOnlineAt: DateTimeOffset.UtcNow,
                Capabilities: new DeviceCapabilitiesDto(1, true, true, "VP8", false, true),
                OwnerUserId: Guid.NewGuid(),
                OwnerEmail: "owner@example.com",
                MachineHardwareId: "hw-1",
                EffectivePermissions: DevicePermissionBundles.StandardRemoteControl,
                ConsentedPermissions: DevicePermissionBundles.StandardRemoteControl);

            SetField(client, "_activeSessionId", (Guid?)sessionId);
            SetField(client, "_activeHostDeviceId", (Guid?)device.Id);
            SetField(client, "_activeSessionPermissions", DevicePermissionBundles.StandardRemoteControl);

            var vm = new ControllerAdminViewModel(
                client,
                new NoopClipboard(),
                new AlwaysConfirm(),
                new StubStepUp(),
                a => _ = Dispatcher.CurrentDispatcher.BeginInvoke(a));

            var camWindow = new CameraWindow(vm, device, enableLiveAudio: false);
            var cameraMic = (System.Windows.Controls.Button)camWindow.FindName("MicrophoneButton")!;
            try
            {
                var onStatus = typeof(CameraWindow)
                    .GetMethod("OnCameraStatusReceived", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("OnCameraStatusReceived not found.");
                onStatus.Invoke(camWindow, [new CameraStreamStatusDto(sessionId, "Unavailable", "No camera device was found on the Host PC.", DateTimeOffset.UtcNow)]);
                await Task.Delay(50);

                var err = (string?)typeof(CameraWindow)
                    .GetField("_hostTerminalError", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(camWindow);
                Assert.Equal("No camera device was found on the Host PC.", err);
            }
            finally
            {
                camWindow.Close();
                await camWindow.CloseCleanupTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(camWindow.CloseCleanupTask.IsCompleted);
                try { File.Delete(temp); } catch { }
                try { File.Delete(temp + ".key.dat"); } catch { }
            }
        });
    }

    [Fact]
    public async Task CameraWindow_FloatingPreviewReusesSameWindow_AndRestoresControlSurface()
    {
        await RunOnStaAsync(async () =>
        {
            var temp = Path.Combine(Path.GetTempPath(), $"leoaccess-camfloat-{Guid.NewGuid():N}.json");
            var store = new ControllerConfigStore(temp);
            var client = new SessionClient(store);
            var device = new DeviceDto(
                Id: Guid.NewGuid(),
                DisplayName: "CAM-FLOAT-PC",
                OperatingSystem: "Windows 11",
                AppVersion: "1.1.9.5",
                PublicKeyFingerprint: "fp-test",
                Status: DeviceStatus.InSession,
                IsApproved: true,
                IsRevoked: false,
                UnattendedAccessEnabled: true,
                RegisteredAt: DateTimeOffset.UtcNow,
                LastOnlineAt: DateTimeOffset.UtcNow,
                Capabilities: new DeviceCapabilitiesDto(1, true, true, "VP8", false, true),
                OwnerUserId: Guid.NewGuid(),
                OwnerEmail: "owner@example.com",
                MachineHardwareId: "hw-float",
                EffectivePermissions: DevicePermissionBundles.StandardRemoteControl,
                ConsentedPermissions: DevicePermissionBundles.StandardRemoteControl);
            var vm = new ControllerAdminViewModel(
                client,
                new NoopClipboard(),
                new AlwaysConfirm(),
                new StubStepUp(),
                a => _ = Dispatcher.CurrentDispatcher.BeginInvoke(a));
            var camWindow = new CameraWindow(vm, device, enableLiveAudio: false);
            try
            {
                var micButton = (System.Windows.Controls.Button)camWindow.FindName("MicrophoneButton")!;
                Assert.Equal(Visibility.Visible, micButton.Visibility);
                Assert.IsType<LeoAccess.Controller.Controls.AudioStateIcon>(micButton.Content);
                var setMicVisual = typeof(CameraWindow).GetMethod(
                    "SetMicrophoneVisual", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("SetMicrophoneVisual not found.");
                var cameraMicIcon = (LeoAccess.Controller.Controls.AudioStateIcon)camWindow.FindName("CameraMicrophoneIcon")!;
                setMicVisual.Invoke(camWindow, [true]);
                Assert.Same(camWindow.FindResource("DangerButtonStyle"), micButton.Style);
                Assert.True(cameraMicIcon.IsOn);
                setMicVisual.Invoke(camWindow, [false]);
                Assert.Same(camWindow.FindResource("SecondaryButtonStyle"), micButton.Style);
                Assert.False(cameraMicIcon.IsOn);

                var setAudioVisual = typeof(CameraWindow).GetMethod(
                    "UpdateAudioVisual", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException("UpdateAudioVisual not found.");
                var speakerButton = (System.Windows.Controls.Button)camWindow.FindName("SpeakerButton")!;
                var cameraSpeakerIcon = (LeoAccess.Controller.Controls.AudioStateIcon)camWindow.FindName("CameraSpeakerIcon")!;
                setAudioVisual.Invoke(camWindow, [true]);
                Assert.True(cameraSpeakerIcon.IsOn);
                Assert.Same(camWindow.FindResource("PrimaryButtonStyle"), speakerButton.Style);
                setAudioVisual.Invoke(camWindow, [false]);
                Assert.False(cameraSpeakerIcon.IsOn);
                Assert.Same(camWindow.FindResource("SecondaryButtonStyle"), speakerButton.Style);

                var enter = typeof(CameraWindow).GetMethod(
                    "EnterFloatingPreview", BindingFlags.Instance | BindingFlags.NonPublic,
                    binder: null, types: Type.EmptyTypes, modifiers: null)
                    ?? throw new InvalidOperationException("EnterFloatingPreview not found.");
                enter.Invoke(camWindow, null);
                Assert.True(camWindow.IsFloatingPreview);
                Assert.True(camWindow.Topmost);
                Assert.Equal(WindowStyle.None, camWindow.WindowStyle);
                Assert.Equal(Visibility.Collapsed, ((FrameworkElement)camWindow.FindName("HeaderPanel")!).Visibility);
                Assert.Equal(Visibility.Visible, ((FrameworkElement)camWindow.FindName("CameraToolbarPanel")!).Visibility);
                var floatingToolbar = (FrameworkElement)camWindow.FindName("FloatingToolbarPanel")!;
                Assert.Equal(Visibility.Collapsed, floatingToolbar.Visibility);
                foreach (var name in new[] { "PhotoModeButton", "VideoModeButton", "GalleryModeButton", "SpeakerButton", "MicrophoneButton", "CameraMaximizeButton", "CameraCloseButton" })
                {
                    var button = (System.Windows.Controls.Button)camWindow.FindName(name)!;
                    Assert.Equal(Visibility.Visible, button.Visibility);
                }
                Assert.Equal(Visibility.Collapsed, ((System.Windows.Controls.Button)camWindow.FindName("CameraMinimizeButton")!).Visibility);

                camWindow.RestoreToMainWindow();
                Assert.False(camWindow.IsFloatingPreview);
                Assert.False(camWindow.Topmost);
                Assert.Equal(WindowStyle.None, camWindow.WindowStyle);
                Assert.Equal(Visibility.Collapsed, ((FrameworkElement)camWindow.FindName("HeaderPanel")!).Visibility);
                Assert.Equal(Visibility.Visible, ((FrameworkElement)camWindow.FindName("CameraToolbarPanel")!).Visibility);
                Assert.Equal(Visibility.Collapsed, ((FrameworkElement)camWindow.FindName("FloatingToolbarPanel")!).Visibility);
                Assert.Equal(1080, camWindow.Width);
            }
            finally
            {
                camWindow.Close();
                await camWindow.CloseCleanupTask.WaitAsync(TimeSpan.FromSeconds(5));
                try { File.Delete(temp); } catch { }
                try { File.Delete(temp + ".key.dat"); } catch { }
            }
        });
    }

    [Fact]
    public async Task CameraWindow_RestoresPersistedFloatingBounds()
    {
        await RunOnStaAsync(() =>
        {
            var temp = Path.Combine(Path.GetTempPath(), $"leoaccess-cambounds-{Guid.NewGuid():N}.json");
            var store = new ControllerConfigStore(temp);
            var client = new SessionClient(store);
            var device = new DeviceDto(
                Id: Guid.NewGuid(),
                DisplayName: "CAM-BOUNDS-PC",
                OperatingSystem: "Windows 11",
                AppVersion: "1.1.9.5",
                PublicKeyFingerprint: "fp-bounds",
                Status: DeviceStatus.InSession,
                IsApproved: true,
                IsRevoked: false,
                UnattendedAccessEnabled: true,
                RegisteredAt: DateTimeOffset.UtcNow,
                LastOnlineAt: DateTimeOffset.UtcNow,
                Capabilities: new DeviceCapabilitiesDto(1, true, true, "VP8", false, true),
                OwnerUserId: Guid.NewGuid(),
                OwnerEmail: "owner@example.com",
                MachineHardwareId: "hw-bounds",
                EffectivePermissions: DevicePermissionBundles.StandardRemoteControl,
                ConsentedPermissions: DevicePermissionBundles.StandardRemoteControl);
            var vm = new ControllerAdminViewModel(
                client,
                new NoopClipboard(),
                new AlwaysConfirm(),
                new StubStepUp(),
                a => _ = Dispatcher.CurrentDispatcher.BeginInvoke(a));

            var saved = new Rect(160, 120, 480, 360);
            var camWindow = new CameraWindow(
                vm,
                device,
                enableLiveAudio: false,
                savedFloatingBounds: saved,
                persistFloatingBounds: _ => { });
            try
            {
                Assert.True(camWindow.IsFloatingPreview);
                Assert.Equal(saved.Width, camWindow.Width);
                Assert.Equal(saved.Height, camWindow.Height);
                Assert.Equal(saved.Left, camWindow.Left);
                Assert.Equal(saved.Top, camWindow.Top);
            }
            finally
            {
                camWindow.Close();
                try { File.Delete(temp); } catch { }
                try { File.Delete(temp + ".key.dat"); } catch { }
            }

            return Task.CompletedTask;
        });
    }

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
