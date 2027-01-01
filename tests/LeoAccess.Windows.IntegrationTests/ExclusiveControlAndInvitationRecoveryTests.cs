using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Ipc;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;
using LeoAccess.Host.Agent;
using LeoAccess.Media;
using LeoAccess.Media.Input;
using LeoAccess.Windows;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

[SupportedOSPlatform("windows")]
[Collection("HostInputMonitor")]
public sealed class ExclusiveControlAndInvitationRecoveryTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly MonitorInfo PrimaryMonitor = new(0, "PRIMARY", 0, 0, 1920, 1080, true, 1);

    // =========================================================================
    // ISSUE 1 REGRESSION TESTS — CONTROLLER STATUS MAPPING & AGENT REPORTER
    // =========================================================================

    [Fact]
    public void MapInvitationSummary_AccuratelyDistinguishes_Progress_ConnectionLoss_Cancel_Failure_Completed_AndActive()
    {
        var now = new DateTimeOffset(2026, 12, 16, 19, 0, 0, TimeSpan.Zero);

        InvitationSummaryDto Make(
            InvitationLifecycleState state,
            DateTimeOffset? installStartedAt = null,
            DateTimeOffset? lifecycleUpdatedAt = null,
            string? lastError = null,
            Guid? deviceId = null,
            DeviceStatus? deviceStatus = null,
            DateTimeOffset? revokedAt = null,
            DateTimeOffset? usedAt = null,
            DateTimeOffset? lastConnectedAt = null) => new(
                Id: Guid.NewGuid(),
                MaskedPreview: "INV_TEST...",
                IssuedByEmail: "admin@leoaccess.local",
                ControllerDeviceName: "CTRL",
                OrganisationName: "Leo Access",
                ConfiguredBackendUrl: "https://example.test",
                TargetDeviceName: "TARGET-PC",
                OwnerUserId: Guid.NewGuid(),
                GrantedPermissions: DevicePermissionBundles.FullStealth,
                AutoApprove: true,
                EnableUnattended: true,
                LifecycleState: state,
                CreatedAt: now.AddMinutes(-10),
                ExpiresAt: now.AddHours(1),
                DeliveredAt: now.AddMinutes(-9),
                OpenedAt: now.AddMinutes(-8),
                DownloadedAt: now.AddMinutes(-7),
                DownloadCount: 1,
                ConsentPromptedAt: null,
                InstallationStartedAt: installStartedAt,
                UsedAt: usedAt,
                RevokedAt: revokedAt,
                EnrolledDeviceId: deviceId,
                EnrolledDeviceStatus: deviceStatus,
                LastLifecycleError: lastError,
                LifecycleUpdatedAt: lifecycleUpdatedAt,
                EnrolledDeviceLastConnectedAt: lastConnectedAt);

        // 1. Fresh InstallationStarted
        var fresh = ControllerAdminViewModel.MapInvitationSummary(
            Make(InvitationLifecycleState.InstallationStarted, installStartedAt: now.AddSeconds(-15), lifecycleUpdatedAt: now.AddSeconds(-5), lastError: "Progress: Installing Host Agent files"),
            now);
        Assert.Equal("Installation Started", fresh.Status);
        Assert.True(fresh.HasResponded);

        // 2. Genuinely slow but actively progressing installation (>45s elapsed, recent heartbeat)
        var slow = ControllerAdminViewModel.MapInvitationSummary(
            Make(InvitationLifecycleState.InstallationStarted, installStartedAt: now.AddSeconds(-75), lifecycleUpdatedAt: now.AddSeconds(-10), lastError: "Progress: Registering Host device"),
            now);
        Assert.Equal("Installation Started — Registering Host device", slow.Status);

        // 3. Unconfirmed connection loss (>=3 min without update or Connection lost: marker)
        var lost = ControllerAdminViewModel.MapInvitationSummary(
            Make(InvitationLifecycleState.InstallationStarted, installStartedAt: now.AddMinutes(-6), lifecycleUpdatedAt: now.AddMinutes(-5), lastError: "Connection lost: No installation progress update received from Host."),
            now);
        Assert.Equal("Installation Started (No Response)", lost.Status);
        Assert.DoesNotContain("Completed", lost.Status);
        Assert.DoesNotContain("Cancelled", lost.Status);

        // 4. Confirmed UAC cancellation (AwaitingHostConsent after InstallationStartedAt with cancel reason)
        var uacCancel = ControllerAdminViewModel.MapInvitationSummary(
            Make(InvitationLifecycleState.AwaitingHostConsent, installStartedAt: now.AddMinutes(-2), lifecycleUpdatedAt: now.AddMinutes(-1), lastError: "Administrator approval (UAC) was cancelled by the user."),
            now);
        Assert.Equal("Installation Cancelled", uacCancel.Status);

        // 5. Confirmed recipient cancellation (Failed with cancel/decline reason)
        var cancelled = ControllerAdminViewModel.MapInvitationSummary(
            Make(InvitationLifecycleState.Failed, installStartedAt: now.AddMinutes(-2), lifecycleUpdatedAt: now.AddMinutes(-1), lastError: "Host declined or cancelled installation."),
            now);
        Assert.Equal("Installation Cancelled", cancelled.Status);

        // 6. Confirmed technical installation failure (distinguished from cancellation and connection loss)
        var failed = ControllerAdminViewModel.MapInvitationSummary(
            Make(InvitationLifecycleState.Failed, installStartedAt: now.AddMinutes(-2), lifecycleUpdatedAt: now.AddMinutes(-1), lastError: "Host registration rejected (403)."),
            now);
        Assert.Equal("Installation Failed", failed.Status);

        // 7. Enrolled, waiting for Host to connect online -> Installation Completed
        var completed = ControllerAdminViewModel.MapInvitationSummary(
            Make(InvitationLifecycleState.Approved, installStartedAt: now.AddMinutes(-3), lifecycleUpdatedAt: now.AddSeconds(-20), deviceId: Guid.NewGuid(), deviceStatus: DeviceStatus.Offline, usedAt: now.AddSeconds(-20)),
            now);
        Assert.Equal("Installation Completed", completed.Status);
        Assert.True(completed.CanConnect);
        Assert.False(completed.CanDelete);
        Assert.True(completed.RequiresRevokeBeforeDelete);

        // 8. Enrolled and Host Online -> Connected
        var active = ControllerAdminViewModel.MapInvitationSummary(
            Make(InvitationLifecycleState.Active, installStartedAt: now.AddMinutes(-3), lifecycleUpdatedAt: now.AddSeconds(-5), deviceId: Guid.NewGuid(), deviceStatus: DeviceStatus.Online, usedAt: now.AddSeconds(-30)),
            now);
        Assert.Equal("Connected", active.Status);
        Assert.True(active.CanConnect);
        Assert.False(active.CanDelete);
        Assert.True(active.RequiresRevokeBeforeDelete);

        // 8b. A Host that connected once stays Connected after going offline.
        var previouslyConnected = ControllerAdminViewModel.MapInvitationSummary(
            Make(InvitationLifecycleState.Approved, deviceId: Guid.NewGuid(), deviceStatus: DeviceStatus.Offline, usedAt: now.AddSeconds(-60), lastConnectedAt: now.AddMinutes(-2)),
            now);
        Assert.Equal("Connected", previouslyConnected.Status);
        Assert.False(previouslyConnected.CanDelete);
        Assert.True(previouslyConnected.RequiresRevokeBeforeDelete);

        // 8c. A failed/cancelled installation that never connected may be deleted directly.
        Assert.True(cancelled.CanDelete);
        Assert.False(cancelled.RequiresRevokeBeforeDelete);

        // 9. Revoked
        var revoked = ControllerAdminViewModel.MapInvitationSummary(
            Make(InvitationLifecycleState.Revoked, revokedAt: now.AddSeconds(-10)),
            now);
        Assert.Equal("Revoked", revoked.Status);
        Assert.True(revoked.CanDelete);
    }

    [Fact]
    public async Task AgentLifecycleReporter_AndPermanentStatusClassifier_ReportProgressAndFailuresCleanly()
    {
        Assert.True(AgentRuntime.IsPermanentEnrolmentStatus(HttpStatusCode.BadRequest));
        Assert.True(AgentRuntime.IsPermanentEnrolmentStatus(HttpStatusCode.Forbidden));
        Assert.True(AgentRuntime.IsPermanentEnrolmentStatus(HttpStatusCode.NotFound));
        Assert.True(AgentRuntime.IsPermanentEnrolmentStatus(HttpStatusCode.Conflict));
        Assert.True(AgentRuntime.IsPermanentEnrolmentStatus(HttpStatusCode.Gone));
        Assert.False(AgentRuntime.IsPermanentEnrolmentStatus(HttpStatusCode.InternalServerError));
        Assert.False(AgentRuntime.IsPermanentEnrolmentStatus(HttpStatusCode.ServiceUnavailable));
        Assert.False(AgentRuntime.IsPermanentEnrolmentStatus(null));

        await using var backend = new IsolatedKestrelBackend(relayOnly: false, turnConfigured: true);
        await backend.StartAsync();

        using var adminHttp = new HttpClient { BaseAddress = new Uri(backend.BaseUrl) };
        var setupRes = await adminHttp.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto("agent-reporter@leoaccess.local", "Reporter Admin", "StrongPass#2026!"),
            WebJson);
        setupRes.EnsureSuccessStatusCode();
        var auth = (await setupRes.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        adminHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        var invRes = await adminHttp.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "AGENT-REPORTER-HOST",
            ExpiresInMinutes: 30,
            AutoApprove: true,
            EnableUnattended: true,
            GrantedPermissions: DevicePermissionBundles.FullStealth,
            LinkName: "Agent Reporter Test"), WebJson);
        invRes.EnsureSuccessStatusCode();
        var inv = (await invRes.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        using var anonHttp = new HttpClient { BaseAddress = new Uri(backend.BaseUrl) };
        Assert.True(await InvitationLifecycleReporter.ReportAsync(
            anonHttp,
            backend.BaseUrl,
            inv.RawToken,
            InvitationLifecycleState.InstallationStarted,
            "Installing Host Agent files"));

        Assert.True(await InvitationLifecycleReporter.ReportAsync(
            anonHttp,
            backend.BaseUrl,
            inv.RawToken,
            InvitationLifecycleState.Failed,
            "Host registration rejected (403)."));

        var list = await adminHttp.GetFromJsonAsync<List<InvitationSummaryDto>>("/api/invitations", WebJson);
        var updated = Assert.Single(list!, i => i.Id == inv.Invitation.Id);
        Assert.Equal(InvitationLifecycleState.Failed, updated.LifecycleState);
        Assert.Contains("403", updated.LastLifecycleError);
    }

    // =========================================================================
    // ISSUE 2 REGRESSION TESTS — EMERGENCY RELEASE (INDEPENDENT OF SIGNALR & UI)
    // =========================================================================

    [Fact]
    public void HostInputMonitor_SwallowedModifiers_StillTriggerAltX_AndCtrlAltShiftEsc_AndUnhookImmediately()
    {
        var channel = $@"Local\LeoAccess.Test.Emergency.{Guid.NewGuid():N}";
        using var monitor = new HostInputMonitor(
            PrimaryMonitor,
            loopbackControllerPid: null,
            emergencyShortcut: "Alt+X",
            exclusiveLeaseDuration: TimeSpan.FromSeconds(15),
            emergencySignalChannelName: channel);

        Assert.True(monitor.IsInstalled, "Host low-level hooks must be installable on interactive desktop.");
        // Shared mode installs ZERO suppression hooks!
        Assert.False(monitor.IsExclusive);
        Assert.False(monitor.AreSuppressionHooksActive);

        var emergencyReasons = new List<string>();
        var emergencySignal = new ManualResetEventSlim(false);
        monitor.EmergencyReleaseWithReason += reason =>
        {
            lock (emergencyReasons) emergencyReasons.Add(reason);
            emergencySignal.Set();
        };

        // 1. Enter Exclusive Control -> hooks installed & active
        Assert.True(monitor.SetExclusive(true, TimeSpan.FromSeconds(15)));
        Assert.True(monitor.IsExclusive);
        Assert.True(monitor.AreSuppressionHooksActive);

        // 2. Simulate physical Alt (VK_LMENU) down while suppressed (GetAsyncKeyState(VK_MENU) remains 0!),
        //    then X (0x58) down -> MUST immediately release Exclusive Control and unhook ALL hooks!
        Assert.True(monitor.ProcessPhysicalKeyForTest(ControlShortcutParser.VkLMenu, isKeyDown: true, flags: 0));
        Assert.True(monitor.ProcessPhysicalKeyForTest(ControlShortcutParser.VkX, isKeyDown: true, flags: 0));

        Assert.False(monitor.IsExclusive);
        Assert.False(monitor.AreSuppressionHooksActive);
        Assert.True(emergencySignal.Wait(TimeSpan.FromSeconds(2)), "EmergencyReleaseWithReason must fire on Alt+X.");
        Assert.Contains(emergencyReasons, r => r.Contains("Alt+X", StringComparison.OrdinalIgnoreCase));

        // 3. Re-enter Exclusive Control and verify Ctrl+Alt+Shift+Esc also works even when all 3 modifiers were suppressed!
        emergencySignal.Reset();
        Assert.True(monitor.SetExclusive(true, TimeSpan.FromSeconds(15)));
        Assert.True(monitor.IsExclusive);
        Assert.True(monitor.AreSuppressionHooksActive);

        Assert.True(monitor.ProcessPhysicalKeyForTest(ControlShortcutParser.VkLControl, isKeyDown: true, flags: 0));
        Assert.True(monitor.ProcessPhysicalKeyForTest(ControlShortcutParser.VkLMenu, isKeyDown: true, flags: 0));
        Assert.True(monitor.ProcessPhysicalKeyForTest(ControlShortcutParser.VkLShift, isKeyDown: true, flags: 0));
        Assert.True(monitor.ProcessPhysicalKeyForTest(ControlShortcutParser.VkEscape, isKeyDown: true, flags: 0));

        Assert.False(monitor.IsExclusive);
        Assert.False(monitor.AreSuppressionHooksActive);
        Assert.True(emergencySignal.Wait(TimeSpan.FromSeconds(2)), "EmergencyReleaseWithReason must fire on Ctrl+Alt+Shift+Esc.");
        Assert.Contains(emergencyReasons, r => r.Contains("Ctrl+Alt+Shift+Esc", StringComparison.OrdinalIgnoreCase));

        // 4. Verify a custom two-key shortcut (Ctrl+F12) also works with suppressed modifiers.
        monitor.SetEmergencyShortcut("Ctrl+F12");
        emergencySignal.Reset();
        Assert.True(monitor.SetExclusive(true, TimeSpan.FromSeconds(15)));
        Assert.True(monitor.IsExclusive);

        Assert.True(monitor.ProcessPhysicalKeyForTest(ControlShortcutParser.VkLControl, isKeyDown: true, flags: 0));
        Assert.True(monitor.ProcessPhysicalKeyForTest(0x7B /* F12 */, isKeyDown: true, flags: 0));

        Assert.False(monitor.IsExclusive);
        Assert.False(monitor.AreSuppressionHooksActive);
        Assert.True(emergencySignal.Wait(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void EmergencyRelease_WorksWithoutSignalR_WithoutForegroundFocus_AndWhileUiThreadIsFrozen()
    {
        var channel = $@"Local\LeoAccess.Test.OutOfBand.{Guid.NewGuid():N}";
        using var hostMonitor = new HostInputMonitor(
            PrimaryMonitor,
            loopbackControllerPid: null,
            emergencyShortcut: "Alt+X",
            exclusiveLeaseDuration: TimeSpan.FromSeconds(30),
            emergencySignalChannelName: channel);
        using var shortcutMonitor = new RemoteShortcutMonitor("Alt+X", emergencySignalChannelName: channel);

        var hostReleased = new ManualResetEventSlim(false);
        hostMonitor.EmergencyReleaseRequested += () => hostReleased.Set();

        var controllerEmergencyFired = new ManualResetEventSlim(false);
        shortcutMonitor.EmergencyReleaseRequested += _ => controllerEmergencyFired.Set();

        // Simulate a completely frozen/deadlocked Controller WPF UI thread.
        using var unfreezeUi = new ManualResetEventSlim(false);
        using var uiFrozen = new ManualResetEventSlim(false);
        var fakeUiThread = new Thread(() =>
        {
            uiFrozen.Set();
            unfreezeUi.Wait(TimeSpan.FromSeconds(10));
        })
        {
            IsBackground = true
        };
        fakeUiThread.SetApartmentState(ApartmentState.STA);
        fakeUiThread.Start();
        Assert.True(uiFrozen.Wait(TimeSpan.FromSeconds(2)));

        try
        {
            Assert.True(hostMonitor.SetExclusive(true, TimeSpan.FromSeconds(30)));
            Assert.True(hostMonitor.IsExclusive);
            Assert.True(hostMonitor.AreSuppressionHooksActive);

            shortcutMonitor.SetEnabled(true);
            shortcutMonitor.SetExclusiveMode(true);

            // Foreground is NOT Leo Access (isForegroundOverride: false), UI thread is frozen, and ZERO SignalR exists!
            shortcutMonitor.ProcessPhysicalKeyForTest(ControlShortcutParser.VkLMenu, isKeyDown: true, flags: 0, isForegroundOverride: false);
            var handled = shortcutMonitor.ProcessPhysicalKeyForTest(ControlShortcutParser.VkX, isKeyDown: true, flags: 0, isForegroundOverride: false);

            Assert.True(handled);
            Assert.True(controllerEmergencyFired.Wait(TimeSpan.FromSeconds(2)), "RemoteShortcutMonitor must fire EmergencyReleaseRequested off UI thread.");
            Assert.True(hostReleased.Wait(TimeSpan.FromSeconds(2)), "HostInputMonitor must release immediately via local EmergencyReleaseSignal.");
            Assert.False(hostMonitor.IsExclusive);
            Assert.False(hostMonitor.AreSuppressionHooksActive);
            Assert.False(shortcutMonitor.IsExclusiveModeActive);
        }
        finally
        {
            unfreezeUi.Set();
            fakeUiThread.Join(TimeSpan.FromSeconds(2));
        }
    }

    // =========================================================================
    // ISSUE 2 REGRESSION TESTS — MANDATORY FAIL-SAFE LEASE & CRASH RESTORATION
    // =========================================================================

    [Fact]
    public async Task HostInputMonitor_IndependentLeaseWatchdog_RestoresInputAutomaticallyWhenLeaseExpires()
    {
        var channel = $@"Local\LeoAccess.Test.Lease.{Guid.NewGuid():N}";
        using var monitor = new HostInputMonitor(
            PrimaryMonitor,
            loopbackControllerPid: null,
            emergencyShortcut: "Alt+X",
            exclusiveLeaseDuration: TimeSpan.FromMilliseconds(700),
            emergencySignalChannelName: channel);

        var leaseExpired = new ManualResetEventSlim(false);
        string? expiryReason = null;
        monitor.LeaseExpired += reason =>
        {
            expiryReason = reason;
            leaseExpired.Set();
        };

        Assert.True(monitor.SetExclusive(true, null));
        Assert.True(monitor.IsExclusive);
        Assert.True(monitor.AreSuppressionHooksActive);

        // Renew once at 350ms -> must remain active past initial 700ms!
        await Task.Delay(350);
        monitor.RenewLease();
        await Task.Delay(450);
        Assert.True(monitor.IsExclusive, "Renewed lease must keep Exclusive Control active.");

        // Stop renewing -> independent watchdog MUST release hooks automatically within ~1s!
        Assert.True(leaseExpired.Wait(TimeSpan.FromSeconds(2)), "Independent lease watchdog must expire and release Exclusive Control.");
        Assert.False(monitor.IsExclusive);
        Assert.False(monitor.AreSuppressionHooksActive);
        Assert.Contains("lease expired", expiryReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HostInputMonitor_LoopbackControllerForcedTermination_AutomaticallyRestoresInputWithinOneSecond()
    {
        var channel = $@"Local\LeoAccess.Test.KillPid.{Guid.NewGuid():N}";
        using var dummyController = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        })!;

        try
        {
            // Give a long 30-second lease to prove restoration comes from dead-PID detection, NOT lease expiry.
            using var monitor = new HostInputMonitor(
                PrimaryMonitor,
                loopbackControllerPid: dummyController.Id,
                emergencyShortcut: "Alt+X",
                exclusiveLeaseDuration: TimeSpan.FromSeconds(30),
                emergencySignalChannelName: channel);

            var leaseExpired = new ManualResetEventSlim(false);
            string? reason = null;
            monitor.LeaseExpired += r =>
            {
                reason = r;
                leaseExpired.Set();
            };

            Assert.True(monitor.SetExclusive(true, null));
            Assert.True(monitor.IsExclusive);
            Assert.True(monitor.AreSuppressionHooksActive);

            // Forcibly terminate the simulated Controller process (equivalent to crash / taskkill /f).
            dummyController.Kill(entireProcessTree: true);
            dummyController.WaitForExit(3000);

            Assert.True(leaseExpired.Wait(TimeSpan.FromSeconds(2)), "Host must restore local input immediately when loopback Controller process is forcibly terminated.");
            Assert.False(monitor.IsExclusive);
            Assert.False(monitor.AreSuppressionHooksActive);
            Assert.Contains(dummyController.Id.ToString(), reason ?? string.Empty);

            // Refuses to re-enter Exclusive Control once loopback Controller PID is dead!
            Assert.False(monitor.SetExclusive(true, null));
            Assert.False(monitor.IsExclusive);
        }
        finally
        {
            try
            {
                if (!dummyController.HasExited)
                    dummyController.Kill(entireProcessTree: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void HostInputMonitor_ReleaseAndEmergencyCleanup_AreStrictlyIdempotent()
    {
        var channel = $@"Local\LeoAccess.Test.Idem.{Guid.NewGuid():N}";
        using var monitor = new HostInputMonitor(
            PrimaryMonitor,
            emergencySignalChannelName: channel);

        Assert.True(monitor.SetExclusive(true, null));
        Assert.True(monitor.IsExclusive);

        for (var i = 0; i < 5; i++)
        {
            monitor.SetExclusive(false);
            monitor.TriggerEmergencyRelease("Repeated idempotent release");
            Assert.False(monitor.IsExclusive);
            Assert.False(monitor.AreSuppressionHooksActive);
        }

        monitor.Dispose();
        monitor.Dispose(); // Second Dispose must be safe.
        Assert.False(monitor.IsExclusive);
        Assert.False(monitor.AreSuppressionHooksActive);
    }

    [Fact]
    public async Task EmergencyRelease_ClearsAllHooksHotKeysHeldPhysicalAndRemoteKeysAndMouseButtons_AndHandlesWmHotKey()
    {
        var channel = $@"Local\LeoAccess.Test.WmHotKey.{Guid.NewGuid():N}";
        using var hostMonitor = new HostInputMonitor(
            PrimaryMonitor,
            loopbackControllerPid: null,
            emergencyShortcut: "Alt+X",
            exclusiveLeaseDuration: TimeSpan.FromSeconds(15),
            emergencySignalChannelName: channel);

        Assert.False(hostMonitor.IsExclusive);
        Assert.False(hostMonitor.AreSuppressionHooksActive);
        Assert.False(hostMonitor.IsEmergencyHotKeyRegistered);

        // 1. Enter Exclusive Control and verify both hooks AND Win32 RegisterHotKey are active.
        Assert.True(hostMonitor.SetExclusive(true, TimeSpan.FromSeconds(15)));
        Assert.True(hostMonitor.IsExclusive);
        Assert.True(hostMonitor.AreSuppressionHooksActive);
        Assert.True(hostMonitor.IsEmergencyHotKeyRegistered, "Win32 RegisterHotKey backup must register on the Host hook thread.");

        // 2. Simulate multiple held physical keys (Ctrl, Shift, A) and held physical mouse buttons (Left, Right).
        const uint WmLButtonDown = 0x0201;
        const uint WmRButtonDown = 0x0204;
        Assert.True(hostMonitor.ProcessPhysicalKeyForTest(ControlShortcutParser.VkLControl, isKeyDown: true));
        Assert.True(hostMonitor.ProcessPhysicalKeyForTest(ControlShortcutParser.VkLShift, isKeyDown: true));
        Assert.True(hostMonitor.ProcessPhysicalKeyForTest(0x41 /* A */, isKeyDown: true));
        hostMonitor.ProcessPhysicalMouseButtonForTest(WmLButtonDown);
        hostMonitor.ProcessPhysicalMouseButtonForTest(WmRButtonDown);
        Assert.Equal(3, hostMonitor.TrackedPhysicalKeyCount);
        Assert.Equal(2, hostMonitor.TrackedPhysicalButtonCount);
        Assert.True(hostMonitor.HasTrackedModifiers);

        // 3. Deliver a real Win32 WM_HOTKEY message (HotKeyIdAltX) to the live STA hook thread!
        var hotKeyReleased = new ManualResetEventSlim(false);
        var hotKeyCallbackCompleted = new ManualResetEventSlim(false);
        string? hotKeyReason = null;
        hostMonitor.EmergencyReleaseWithReason += reason =>
        {
            hotKeyReason = reason;
            hotKeyReleased.Set();
        };
        // EmergencyReleaseWithReason and EmergencyReleaseRequested are invoked back-to-back
        // on the ThreadPool. Wait for both so a late Requested callback cannot satisfy the
        // step-4 signal before the second exclusive session is actually released.
        hostMonitor.EmergencyReleaseRequested += () => hotKeyCallbackCompleted.Set();
        Assert.True(hostMonitor.PostEmergencyHotKeyForTest());
        Assert.True(hotKeyReleased.Wait(TimeSpan.FromSeconds(2)), "Host hook thread must process WM_HOTKEY and release Exclusive Control.");
        Assert.True(hotKeyCallbackCompleted.Wait(TimeSpan.FromSeconds(2)), "Emergency release callback must complete.");
        Assert.Contains("Alt+X", hotKeyReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Confirm ZERO hooks, ZERO hotkeys, ZERO held keys, ZERO held buttons, ZERO stuck modifiers remain!
        Assert.False(hostMonitor.IsExclusive);
        Assert.False(hostMonitor.AreSuppressionHooksActive);
        Assert.False(hostMonitor.IsEmergencyHotKeyRegistered);
        Assert.Equal(0, hostMonitor.TrackedPhysicalKeyCount);
        Assert.Equal(0, hostMonitor.TrackedPhysicalButtonCount);
        Assert.False(hostMonitor.HasTrackedModifiers);

        // 4. Verify Controller's RemoteShortcutMonitor WM_HOTKEY also fires off the UI thread and releases Host via local signal!
        using var shortcutMonitor = new RemoteShortcutMonitor("Alt+X", emergencySignalChannelName: channel);
        var hostSignalReleased = new ManualResetEventSlim(false);
        hostMonitor.EmergencyReleaseRequested += () => hostSignalReleased.Set();

        Assert.True(hostMonitor.SetExclusive(true, TimeSpan.FromSeconds(15)));
        shortcutMonitor.SetEnabled(true);
        shortcutMonitor.SetExclusiveMode(true);
        await Task.Delay(150);

        Assert.True(shortcutMonitor.PostEmergencyHotKeyForTest());
        Assert.True(hostSignalReleased.Wait(TimeSpan.FromSeconds(2)), "Controller WM_HOTKEY must trigger local EmergencyReleaseSignal and release Host.");
        Assert.False(hostMonitor.IsExclusive);
        Assert.False(hostMonitor.AreSuppressionHooksActive);
        Assert.False(hostMonitor.IsEmergencyHotKeyRegistered);
        Assert.False(shortcutMonitor.IsExclusiveModeActive);
        Assert.False(shortcutMonitor.HasTrackedModifiers);

        // 5. Verify RemoteInputSessionGuard.ReleaseAllHeldInputs immediately releases all held remote synthetic keys & mouse buttons!
        var recordedCalls = new List<string>();
        await using var guard = new RemoteInputSessionGuard(new RecordingInputExecutor(recordedCalls));
        var sessionId = Guid.NewGuid();
        guard.BeginSession(sessionId, DevicePermissionBundles.FullStealth);
        Assert.True(guard.Execute(new RemoteInputEventDto(sessionId, 1, RemoteInputEventKind.KeyDown, VirtualKeyCode: 0x10 /* Shift */)).Accepted);
        Assert.True(guard.Execute(new RemoteInputEventDto(sessionId, 2, RemoteInputEventKind.KeyDown, VirtualKeyCode: 0x42 /* B */)).Accepted);
        Assert.True(guard.Execute(new RemoteInputEventDto(sessionId, 3, RemoteInputEventKind.MouseButtonDown, MouseButton: RemoteMouseButton.Left)).Accepted);
        var heldBefore = guard.GetDiagnosticsSnapshot();
        Assert.Equal(2, heldBefore.HeldKeysCount);
        Assert.Equal(1, heldBefore.HeldMouseButtonsCount);

        guard.ReleaseAllHeldInputs("EmergencyRelease");

        var heldAfter = guard.GetDiagnosticsSnapshot();
        Assert.Equal(0, heldAfter.HeldKeysCount);
        Assert.Equal(0, heldAfter.HeldMouseButtonsCount);
        Assert.Contains("KeyUp:16", recordedCalls);
        Assert.Contains("KeyUp:66", recordedCalls);
        Assert.Contains("MouseButtonUp:Left", recordedCalls);
    }

    // =========================================================================
    // ISSUE 2 END-TO-END: SHARED <-> EXCLUSIVE SWITCHING, REMOTE INPUT & CRASH
    // =========================================================================

    [Fact]
    public async Task EndToEnd_SharedExclusiveSwitching_OrdinaryRemoteInput_AndControllerDisconnectFailSafe()
    {
        const string adminEmail = "excl-e2e@leoaccess.local";
        const string adminPass = "StrongPass#2026!";

        await using var backend = new IsolatedKestrelBackend(relayOnly: false, turnConfigured: true);
        await backend.StartAsync();

        using var adminHttp = new HttpClient { BaseAddress = new Uri(backend.BaseUrl) };
        var setupRes = await adminHttp.PostAsJsonAsync(
            "/api/auth/setup",
            new AdminSetupRequestDto(adminEmail, "E2E Admin", adminPass),
            WebJson);
        setupRes.EnsureSuccessStatusCode();
        var adminAuth = (await setupRes.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
        adminHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);

        // Enrol a Host device and authenticate it.
        var invRes = await adminHttp.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
            TargetDeviceName: "E2E-HOST",
            ExpiresInMinutes: 30,
            AutoApprove: true,
            EnableUnattended: true,
            GrantedPermissions: DevicePermissionBundles.FullStealth,
            LinkName: "E2E Invite"), WebJson);
        invRes.EnsureSuccessStatusCode();
        var inv = (await invRes.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pub = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var enrolRes = await adminHttp.PostAsJsonAsync("/api/devices/enrol", new DeviceRegistrationDto(
            "E2E-HOST",
            "Windows 11",
            "1.1.8",
            pub,
            inv.RawToken,
            new DeviceCapabilitiesDto(1, true, true, "VP8", false, true),
            MachineHardwareId: "hw-e2e-excl-01"), WebJson);
        enrolRes.EnsureSuccessStatusCode();
        var hostDevice = (await enrolRes.Content.ReadFromJsonAsync<DeviceDto>(WebJson))!;

        var chRes = await adminHttp.PostAsJsonAsync("/api/devices/challenge", new DeviceChallengeRequestDto(hostDevice.Id), WebJson);
        chRes.EnsureSuccessStatusCode();
        var ch = (await chRes.Content.ReadFromJsonAsync<DeviceChallengeDto>(WebJson))!;
        var sig = key.SignData(Convert.FromBase64String(ch.NonceBase64), HashAlgorithmName.SHA256);
        var hostAuthRes = await adminHttp.PostAsJsonAsync(
            "/api/devices/authenticate",
            new DeviceChallengeResponseDto(hostDevice.Id, ch.NonceBase64, Convert.ToBase64String(sig)),
            WebJson);
        hostAuthRes.EnsureSuccessStatusCode();
        var hostAuth = (await hostAuthRes.Content.ReadFromJsonAsync<DeviceAuthResponseDto>(WebJson))!;

        var hubUrl = $"{backend.BaseUrl.TrimEnd('/')}/hubs/signalling";
        var receivedPolicies = new System.Collections.Concurrent.ConcurrentQueue<ControlPolicyStateDto>();
        var policyArrived = new SemaphoreSlim(0);

        // Connect Controller hub + Host hub + real AgentMediaBridge!
        HubConnection? hostHub = null;
        await using var bridge = new AgentMediaBridge(
            new HttpClient { BaseAddress = new Uri(backend.BaseUrl) },
            () => hostAuth.AccessToken,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            async policy =>
            {
                if (hostHub is not null && hostHub.State == HubConnectionState.Connected)
                    await hostHub.InvokeAsync("ReportControlPolicyState", policy);
            },
            new AgentLogger());

        hostHub = new HubConnectionBuilder()
            .WithUrl(hubUrl, o => o.AccessTokenProvider = () => Task.FromResult<string?>(hostAuth.AccessToken))
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .Build();

        var sessionAuthTcs = new TaskCompletionSource<SessionGrantPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controllerDisconnectedTcs = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        hostHub.On<SessionGrantPayload>("SessionAuthorised", async grant =>
        {
            await hostHub.InvokeAsync("JoinSessionChannel", grant.SessionId);
            await bridge.AuthoriseAsync(grant);
            sessionAuthTcs.TrySetResult(grant);
        });
        hostHub.On<RemoteControlStateDto>("ReceiveRemoteControlState", async state =>
        {
            await bridge.ApplyRemoteControlStateAsync(state);
        });
        hostHub.On<Guid>("ControllerDisconnected", sid =>
        {
            bridge.OnSignallingDisconnected();
            controllerDisconnectedTcs.TrySetResult(sid);
        });

        await hostHub.StartAsync();

        var controllerHub = new HubConnectionBuilder()
            .WithUrl(hubUrl, o => o.AccessTokenProvider = () => Task.FromResult<string?>(adminAuth.AccessToken))
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .Build();
        controllerHub.On<ControlPolicyStateDto>("ReceiveControlPolicyState", policy =>
        {
            receivedPolicies.Enqueue(policy);
            policyArrived.Release();
        });
        await controllerHub.StartAsync();

        try
        {
            var sessionRes = await adminHttp.PostAsJsonAsync(
                "/api/sessions",
                new SessionRequestDto(hostDevice.Id, null, "CTRL-TEST", RequestUnattended: true),
                WebJson);
            sessionRes.EnsureSuccessStatusCode();
            var session = (await sessionRes.Content.ReadFromJsonAsync<SessionDto>(WebJson))!;

            await controllerHub.InvokeAsync("JoinSessionChannel", session.Id);
            await sessionAuthTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 1. Switch to Shared Control -> confirmed Shared, not Exclusive
            await controllerHub.InvokeAsync("ReportRemoteControlState", new RemoteControlStateDto(
                session.Id, true, false, DevicePermissionBundles.FullStealth, DateTimeOffset.UtcNow, ControlMode.Shared, false, "Alt+X"));
            Assert.True(await policyArrived.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(receivedPolicies.TryDequeue(out var sharedAck));
            Assert.Equal(ControlMode.Shared, sharedAck.Mode);
            Assert.False(sharedAck.ExclusiveEnforced);

            // 2. Switch Shared -> Exclusive Control -> confirmed ExclusiveEnforced == true
            await controllerHub.InvokeAsync("ReportRemoteControlState", new RemoteControlStateDto(
                session.Id, true, false, DevicePermissionBundles.FullStealth, DateTimeOffset.UtcNow, ControlMode.Exclusive, false, "Alt+X"));
            Assert.True(await policyArrived.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(receivedPolicies.TryDequeue(out var exclAck));
            Assert.Equal(ControlMode.Exclusive, exclAck.Mode);
            Assert.True(exclAck.ExclusiveEnforced);
            Assert.True(bridge.ControlActive);

            // 3. Switch Exclusive -> Shared Control -> confirmed Shared & ExclusiveEnforced == false immediately!
            await controllerHub.InvokeAsync("ReportRemoteControlState", new RemoteControlStateDto(
                session.Id, true, false, DevicePermissionBundles.FullStealth, DateTimeOffset.UtcNow, ControlMode.Shared, false, "Alt+X"));
            Assert.True(await policyArrived.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(receivedPolicies.TryDequeue(out var backToSharedAck));
            Assert.Equal(ControlMode.Shared, backToSharedAck.Mode);
            Assert.False(backToSharedAck.ExclusiveEnforced);

            // 4. Verify ordinary remote input pipeline (mouse move, button down/up, drag, scroll, key down/up, release)
            //    still passes validation & execution cleanly without breaking legitimate remote control!
            var recordedCalls = new List<string>();
            await using var guard = new RemoteInputSessionGuard(new RecordingInputExecutor(recordedCalls));
            guard.BeginSession(session.Id, DevicePermissionBundles.FullStealth);
            long seq = 1;
            Assert.True(guard.TryEnqueue(new RemoteInputEventDto(session.Id, seq++, RemoteInputEventKind.MouseMoveAbsolute, NormalizedX: 0.4, NormalizedY: 0.5, SentAtUtc: DateTimeOffset.UtcNow)));
            Assert.True(guard.TryEnqueue(new RemoteInputEventDto(session.Id, seq++, RemoteInputEventKind.MouseButtonDown, MouseButton: RemoteMouseButton.Left, SentAtUtc: DateTimeOffset.UtcNow)));
            Assert.True(guard.TryEnqueue(new RemoteInputEventDto(session.Id, seq++, RemoteInputEventKind.MouseMoveAbsolute, NormalizedX: 0.6, NormalizedY: 0.5, SentAtUtc: DateTimeOffset.UtcNow)));
            Assert.True(guard.TryEnqueue(new RemoteInputEventDto(session.Id, seq++, RemoteInputEventKind.MouseButtonUp, MouseButton: RemoteMouseButton.Left, SentAtUtc: DateTimeOffset.UtcNow)));
            Assert.True(guard.TryEnqueue(new RemoteInputEventDto(session.Id, seq++, RemoteInputEventKind.MouseWheel, WheelDelta: 120, SentAtUtc: DateTimeOffset.UtcNow)));
            Assert.True(guard.TryEnqueue(new RemoteInputEventDto(session.Id, seq++, RemoteInputEventKind.KeyDown, VirtualKeyCode: 0x41, SentAtUtc: DateTimeOffset.UtcNow)));
            Assert.True(guard.TryEnqueue(new RemoteInputEventDto(session.Id, seq++, RemoteInputEventKind.KeyUp, VirtualKeyCode: 0x41, SentAtUtc: DateTimeOffset.UtcNow)));
            Assert.True(guard.TryEnqueue(new RemoteInputEventDto(session.Id, seq++, RemoteInputEventKind.ReleaseAll, SentAtUtc: DateTimeOffset.UtcNow)));

            // The queue worker and the synchronous release path both append to the shared list.
            // Take a locked snapshot and wait for every expected event instead of relying on a
            // racy Count read (which made this test flaky under full-suite load).
            string[] expectedCalls =
            [
                "MouseMoveAbsolute",
                "MouseButtonDown:Left",
                "MouseButtonUp:Left",
                "MouseWheel:120",
                "KeyDown:65",
                "KeyUp:65"
            ];
            var deadline = DateTime.UtcNow.AddSeconds(10);
            List<string> snapshot;
            do
            {
                await Task.Delay(25);
                lock (recordedCalls)
                    snapshot = recordedCalls.ToList();
            }
            while (!expectedCalls.All(snapshot.Contains) && DateTime.UtcNow < deadline);

            Assert.Contains("MouseMoveAbsolute", snapshot);
            Assert.Contains("MouseButtonDown:Left", snapshot);
            Assert.Contains("MouseButtonUp:Left", snapshot);
            Assert.Contains("MouseWheel:120", snapshot);
            Assert.Contains("KeyDown:65", snapshot);
            Assert.Contains("KeyUp:65", snapshot);

            // 5. Re-enter Exclusive Control, then abruptly disconnect the Controller (simulating crash / network drop)!
            await controllerHub.InvokeAsync("ReportRemoteControlState", new RemoteControlStateDto(
                session.Id, true, false, DevicePermissionBundles.FullStealth, DateTimeOffset.UtcNow, ControlMode.Exclusive, false, "Alt+X"));
            Assert.True(await policyArrived.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(receivedPolicies.TryDequeue(out var exclAgainAck));
            Assert.True(exclAgainAck.ExclusiveEnforced);

            // Abruptly disconnect Controller hub!
            await controllerHub.DisposeAsync();
            controllerHub = null;

            // SignallingHub.OnDisconnectedAsync MUST immediately notify Host to restore Shared Control & local input!
            var disconnectedSessionId = await controllerDisconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(session.Id, disconnectedSessionId);
            Assert.False(bridge.ControlActive);
        }
        finally
        {
            if (controllerHub is not null)
                await controllerHub.DisposeAsync();
            await hostHub.DisposeAsync();
        }
    }

    // =========================================================================
    // LIVE MULTI-PROCESS LOOPBACK VERIFICATION (REAL LeoAccess.Host.Agent.exe)
    // =========================================================================

    private static string ResolveCompiledHostAgentExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidateDebug = Path.Combine(dir.FullName, "src", "LeoAccess.Host.Agent", "bin", "Debug", "net10.0-windows10.0.19041.0", "LeoAccess.Host.Agent.exe");
            if (File.Exists(candidateDebug))
                return candidateDebug;
            var candidateRelease = Path.Combine(dir.FullName, "src", "LeoAccess.Host.Agent", "bin", "Release", "net10.0-windows10.0.19041.0", "LeoAccess.Host.Agent.exe");
            if (File.Exists(candidateRelease))
                return candidateRelease;
            dir = dir.Parent;
        }
        return Path.Combine(AppContext.BaseDirectory, "LeoAccess.Host.Agent.exe");
    }

    [Fact]
    public async Task LiveLoopbackHostAgent_RealProcess_InvitationToActive_ExclusiveSwitching_EmergencyRelease_AndForcedControllerKill()
    {
        var agentExe = ResolveCompiledHostAgentExe();
        Assert.True(File.Exists(agentExe), $"Compiled Host Agent executable not found at {agentExe}");

        var tempRoot = Path.Combine(Path.GetTempPath(), $"leoaccess-live-loopback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        Process? agentProcess = null;
        Process? simulatedController = null;

        try
        {
            const string adminEmail = "live-loopback@leoaccess.local";
            const string adminPass = "StrongPass#2026!";

            await using var backend = new IsolatedKestrelBackend(relayOnly: false, turnConfigured: true);
            await backend.StartAsync();

            using var adminHttp = new HttpClient { BaseAddress = new Uri(backend.BaseUrl) };
            var setupRes = await adminHttp.PostAsJsonAsync(
                "/api/auth/setup",
                new AdminSetupRequestDto(adminEmail, "Loopback Admin", adminPass),
                WebJson);
            setupRes.EnsureSuccessStatusCode();
            var adminAuth = (await setupRes.Content.ReadFromJsonAsync<LoginResponseDto>(WebJson))!;
            adminHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminAuth.AccessToken);

            // 1. Create a real invitation and mark InstallationStarted (simulating installer download)
            var invRes = await adminHttp.PostAsJsonAsync("/api/invitations", new CreateInvitationRequestDto(
                TargetDeviceName: "LIVE-LOOPBACK-HOST",
                ExpiresInMinutes: 30,
                AutoApprove: true,
                EnableUnattended: true,
                GrantedPermissions: DevicePermissionBundles.FullStealth,
                LinkName: "Live Loopback Invite"), WebJson);
            invRes.EnsureSuccessStatusCode();
            var inv = (await invRes.Content.ReadFromJsonAsync<InvitationCreatedDto>(WebJson))!;

            using var anonHttp = new HttpClient { BaseAddress = new Uri(backend.BaseUrl) };
            var startReport = await anonHttp.PostAsJsonAsync(
                "/api/invitations/lifecycle",
                new InvitationLifecycleReportDto(inv.RawToken, InvitationLifecycleState.InstallationStarted, "Downloading Host package"),
                WebJson);
            startReport.EnsureSuccessStatusCode();

            // Spawn a real dummy Controller process whose PID we will later forcibly kill to test crash fail-safe.
            simulatedController = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 >nul")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            })!;

            // 2. Launch the REAL compiled LeoAccess.Host.Agent.exe in an isolated per-test root!
            var startInfo = new ProcessStartInfo(agentExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(agentExe) ?? AppContext.BaseDirectory
            };
            startInfo.Environment["LEOACCESS_AGENT_ROOT"] = tempRoot;
            startInfo.Environment["LEOACCESS_AGENT_INSTANCE"] = "LiveTest" + Guid.NewGuid().ToString("N")[..8];
            startInfo.Environment["LEOACCESS_LOOPBACK_CONTROLLER_PID"] = simulatedController.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            startInfo.Environment["LEOACCESS_EMERGENCY_SHORTCUT"] = "Alt+X";
            startInfo.Environment["LEOACCESS_EXCLUSIVE_LEASE_MS"] = "15000";
            startInfo.ArgumentList.Add("--server");
            startInfo.ArgumentList.Add(backend.BaseUrl);
            startInfo.ArgumentList.Add("--enrol");
            startInfo.ArgumentList.Add(inv.RawToken);

            agentProcess = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start real LeoAccess.Host.Agent.exe.");

            // 3. Verify Issue 1 LIVE: invitation automatically progresses from InstallationStarted -> Active!
            InvitationSummaryDto? activeInv = null;
            var enrollDeadline = DateTime.UtcNow.AddSeconds(25);
            while (DateTime.UtcNow < enrollDeadline)
            {
                var list = await adminHttp.GetFromJsonAsync<List<InvitationSummaryDto>>("/api/invitations", WebJson);
                var current = list?.FirstOrDefault(x => x.Id == inv.Invitation.Id);
                if (current is { LifecycleState: InvitationLifecycleState.Active, EnrolledDeviceId: not null })
                {
                    activeInv = current;
                    break;
                }
                await Task.Delay(250);
            }
            Assert.NotNull(activeInv);
            Assert.Equal(InvitationLifecycleState.Active, activeInv!.LifecycleState);
            Assert.Equal(DeviceStatus.Online, activeInv.EnrolledDeviceStatus);
            Assert.Null(activeInv.LastLifecycleError);

            var hostDeviceId = activeInv.EnrolledDeviceId!.Value;

            // Wait deterministically until the real Host Agent has finished connecting to SignalR hub.
            var agentLogPath = Path.Combine(tempRoot, "logs", "agent.log");
            var hubDeadline = DateTime.UtcNow.AddSeconds(15);
            var hubConnected = false;
            var lastAgentLog = "<no log file>";
            while (DateTime.UtcNow < hubDeadline)
            {
                if (File.Exists(agentLogPath))
                {
                    using var fs = new FileStream(agentLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var sr = new StreamReader(fs);
                    lastAgentLog = await sr.ReadToEndAsync();
                    if (lastAgentLog.Contains("Connected to the control-plane hub.", StringComparison.Ordinal))
                    {
                        hubConnected = true;
                        break;
                    }
                }
                await Task.Delay(150);
            }
            Assert.True(hubConnected, $"Real Host Agent did not connect to SignalR hub within 15s (HasExited={agentProcess.HasExited}). Log:\n{lastAgentLog}");

            // 4. Connect Controller SignalR hub and open a real session with the live Host Agent.
            var hubUrl = $"{backend.BaseUrl.TrimEnd('/')}/hubs/signalling";
            var policies = new System.Collections.Concurrent.ConcurrentQueue<ControlPolicyStateDto>();
            var policySignal = new SemaphoreSlim(0);

            await using var controllerHub = new HubConnectionBuilder()
                .WithUrl(hubUrl, o => o.AccessTokenProvider = () => Task.FromResult<string?>(adminAuth.AccessToken))
                .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
                .Build();
            controllerHub.On<ControlPolicyStateDto>("ReceiveControlPolicyState", p =>
            {
                policies.Enqueue(p);
                policySignal.Release();
            });
            await controllerHub.StartAsync();

            var sessionRes = await adminHttp.PostAsJsonAsync(
                "/api/sessions",
                new SessionRequestDto(hostDeviceId, null, "LIVE-LOOPBACK-CTRL", RequestUnattended: true),
                WebJson);
            sessionRes.EnsureSuccessStatusCode();
            var session = (await sessionRes.Content.ReadFromJsonAsync<SessionDto>(WebJson))!;
            await controllerHub.InvokeAsync("JoinSessionChannel", session.Id);

            // Wait briefly for the real Host Agent to receive SessionAuthorised & join channel.
            await Task.Delay(600);

            async Task<ControlPolicyStateDto> WaitPolicyAsync(Func<ControlPolicyStateDto, bool> predicate, string description)
            {
                var deadline = DateTime.UtcNow.AddSeconds(8);
                while (DateTime.UtcNow < deadline)
                {
                    while (policies.TryDequeue(out var next))
                    {
                        if (predicate(next))
                            return next;
                    }
                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                        break;
                    await policySignal.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(250, remaining.TotalMilliseconds)));
                }
                throw new TimeoutException($"Timed out waiting for Host policy confirmation: {description}");
            }

            // 5. Shared Control -> confirmed Shared, ExclusiveEnforced == false
            await controllerHub.InvokeAsync("ReportRemoteControlState", new RemoteControlStateDto(
                session.Id, true, false, DevicePermissionBundles.FullStealth, DateTimeOffset.UtcNow, ControlMode.Shared, false, "Alt+X"));
            var sharedAck = await WaitPolicyAsync(p => p.Mode == ControlMode.Shared && !p.ExclusiveEnforced, "Shared Control");
            Assert.True(sharedAck.ControlActive);

            // 6. Switch to Exclusive Control -> confirmed ExclusiveEnforced == true on real desktop!
            await controllerHub.InvokeAsync("ReportRemoteControlState", new RemoteControlStateDto(
                session.Id, true, false, DevicePermissionBundles.FullStealth, DateTimeOffset.UtcNow, ControlMode.Exclusive, false, "Alt+X"));
            var exclAck = await WaitPolicyAsync(p => p.Mode == ControlMode.Exclusive && p.ExclusiveEnforced, "Exclusive Control");
            Assert.True(exclAck.ExclusiveEnforced);

            // 7. Trigger out-of-band local EmergencyReleaseSignal (same local channel Alt+X fires without SignalR!)
            Assert.True(EmergencyReleaseSignal.Trigger());
            var emergencyAck = await WaitPolicyAsync(p => p.Mode == ControlMode.Shared && !p.ExclusiveEnforced && !p.ControlActive, "Emergency Release");
            Assert.False(emergencyAck.ExclusiveEnforced);
            Assert.Contains("emergency", emergencyAck.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // 8. Re-enter Exclusive Control, then FORCIBLY KILL the loopback Controller process!
            await controllerHub.InvokeAsync("ReportRemoteControlState", new RemoteControlStateDto(
                session.Id, true, false, DevicePermissionBundles.FullStealth, DateTimeOffset.UtcNow, ControlMode.Exclusive, false, "Alt+X"));
            var excl2Ack = await WaitPolicyAsync(p => p.Mode == ControlMode.Exclusive && p.ExclusiveEnforced, "Re-enter Exclusive Control");
            Assert.True(excl2Ack.ExclusiveEnforced);

            simulatedController.Kill(entireProcessTree: true);
            simulatedController.WaitForExit(3000);

            // Real Host Agent MUST detect dead loopback Controller PID and restore local input within ~2s (far before 15s lease)!
            var killRecoveryAck = await WaitPolicyAsync(p => p.Mode == ControlMode.Shared && !p.ExclusiveEnforced && !p.ControlActive, "Forced Controller Kill Fail-Safe");
            Assert.False(killRecoveryAck.ExclusiveEnforced);
            Assert.Contains(simulatedController.Id.ToString(), killRecoveryAck.Error ?? string.Empty);
        }
        finally
        {
            // Guaranteed fail-safe cleanup so zero hooks or processes can ever remain.
            EmergencyReleaseSignal.Trigger();
            try
            {
                if (simulatedController is { HasExited: false })
                {
                    simulatedController.Kill(entireProcessTree: true);
                    simulatedController.WaitForExit(3000);
                }
            }
            catch { }
            simulatedController?.Dispose();

            try
            {
                if (agentProcess is { HasExited: false })
                {
                    agentProcess.Kill(entireProcessTree: true);
                    agentProcess.WaitForExit(5000);
                }
            }
            catch { }
            agentProcess?.Dispose();

            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch { }
        }
    }

    private sealed class RecordingInputExecutor : IWin32InputExecutor
    {
        private readonly List<string> _calls;
        public RecordingInputExecutor(List<string> calls) => _calls = calls;

        public bool IsInputDesktopAccessible(out string diagnosticReason)
        {
            diagnosticReason = "Interactive";
            return true;
        }

        public IReadOnlyList<MonitorInfo> GetMonitors() => [PrimaryMonitor];

        public void SendKeyboard(ushort virtualKeyCode, ushort scanCode, bool isKeyUp, bool isExtendedKey)
        {
            lock (_calls) _calls.Add($"{(isKeyUp ? "KeyUp" : "KeyDown")}:{virtualKeyCode}");
        }

        public void SendMouseAbsolute(int sendInputNormalizedX, int sendInputNormalizedY)
        {
            lock (_calls) _calls.Add("MouseMoveAbsolute");
        }

        public void SendMouseRelative(int deltaX, int deltaY)
        {
            lock (_calls) _calls.Add("MouseMoveRelative");
        }

        public void SendMouseButton(RemoteMouseButton button, bool isButtonUp, int sendInputNormalizedX, int sendInputNormalizedY)
        {
            lock (_calls) _calls.Add($"{(isButtonUp ? "MouseButtonUp" : "MouseButtonDown")}:{button}");
        }

        public void SendMouseWheel(int wheelDelta, bool isHorizontal)
        {
            lock (_calls) _calls.Add($"MouseWheel:{wheelDelta}");
        }
    }
}
