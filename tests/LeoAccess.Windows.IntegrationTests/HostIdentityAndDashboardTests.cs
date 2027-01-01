using System.Reflection;
using System.Windows.Threading;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Controller;
using LeoAccess.Controller.Dialogs;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class HostIdentityAndDashboardTests
{
    private static DeviceDto Device(
        Guid id,
        string name,
        string hardwareId,
        bool online = false,
        bool revoked = false,
        bool approved = true,
        DateTimeOffset? lastSeen = null) =>
        new(
            Id: id,
            DisplayName: name,
            OperatingSystem: "Windows 11",
            AppVersion: "1.3.114",
            PublicKeyFingerprint: "fp-" + id.ToString("N"),
            Status: revoked ? DeviceStatus.Revoked : online ? DeviceStatus.Online : DeviceStatus.Offline,
            IsApproved: approved,
            IsRevoked: revoked,
            UnattendedAccessEnabled: false,
            RegisteredAt: DateTimeOffset.UtcNow.AddDays(-10),
            LastOnlineAt: lastSeen ?? DateTimeOffset.UtcNow.AddMinutes(-5),
            Capabilities: new DeviceCapabilitiesDto(1, true, true, "VP8", false, true),
            MachineHardwareId: hardwareId,
            LastSeenAt: lastSeen ?? DateTimeOffset.UtcNow.AddMinutes(-5),
            EffectivePermissions: DevicePermissionBundles.FullStealth,
            ConsentedPermissions: DevicePermissionBundles.FullStealth);

    private sealed class NoopClipboard : IClipboardService
    {
        public void SetText(string text)
        {
        }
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

    [Fact]
    public void MainWindowOverview_ShowsTwoSavedHosts_WhenOnlyOneIsTheLocalTestPc()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var configPath = Path.Combine(
                Path.GetTempPath(),
                $"leo-dashboard-{Guid.NewGuid():N}",
                "controller-config.json");
            try
            {
                var window = new MainWindow(
                    sessionClient: null,
                    configStore: new ControllerConfigStore(configPath),
                    clipboardService: new NoopClipboard(),
                    confirmationService: new AlwaysConfirm(),
                    stepUpAuthPrompt: new StubStepUp());
                try
                {
                    var viewModel = (ControllerAdminViewModel)typeof(MainWindow)
                        .GetField("_adminVm", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(window)!;
                    viewModel.LocalMachineHardwareId = "hw-local";

                    var devices = new[]
                    {
                        Device(Guid.NewGuid(), "BROWNSKNDAMMY", "hw-brown"),
                        Device(Guid.NewGuid(), "DESKTOP-619J3PN", "hw-remote"),
                        Device(Guid.NewGuid(), "DAVINCI-1", "hw-local", online: true)
                    };
                    var allDevices = (List<DeviceDto>)typeof(ControllerAdminViewModel)
                        .GetField("_allDevices", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(viewModel)!;
                    allDevices.AddRange(devices);
                    foreach (var device in devices)
                        viewModel.AllDevices.Add(device);

                    typeof(MainWindow)
                        .GetMethod("SyncChromeFromViewModel", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(window, null);

                    Assert.Equal("2", window.KpiTotalDevicesText.Text);
                    Assert.Equal("0", window.KpiOnlineDevicesText.Text);
                    Assert.Equal("2", window.KpiOfflineDevicesText.Text);
                    Assert.Equal("2", window.KpiActiveSessionsText.Text);
                    Assert.Equal("AwaitingApproval", window.KpiAwaitingApprovalCard.Tag);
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
            throw new Exception("Overview KPI check failed.", failure);
    }

    [Fact]
    public void SavedHosts_CountsPhysicalMachines_AndExcludesTheLocalTestHost()
    {
        var localHardwareId = "hw-local";
        var devices = new[]
        {
            Device(Guid.NewGuid(), "BROWNSKNDAMMY", "hw-brown"),
            Device(Guid.NewGuid(), "DAVINCI-1", "hw-davinci", online: true),
            Device(Guid.NewGuid(), "DESKTOP-619J3PN", localHardwareId, online: true),
            Device(Guid.NewGuid(), "DESKTOP-619J3PN", "hw-brown", revoked: true)
        };

        Assert.Equal(2, HostDashboardMetrics.SavedHostsCount(devices, localHardwareId));
        Assert.Equal(1, HostDashboardMetrics.OnlineHostsCount(devices, localHardwareId));
        Assert.Equal(1, HostDashboardMetrics.OfflineHostsCount(devices, localHardwareId));
        Assert.Equal(2, HostDashboardMetrics.ActiveConnectionsCount(devices, localHardwareId));
    }

    [Fact]
    public void SavedHosts_CollapseReenrolmentRowsWithTheSameHardwareId()
    {
        var hardwareId = "hw-shared";
        var activeId = Guid.NewGuid();
        var devices = new[]
        {
            Device(activeId, "DESKTOP-619J3PN", hardwareId, online: true),
            Device(Guid.NewGuid(), "DESKTOP-619J3PN", hardwareId, revoked: true)
        };

        var saved = HostDashboardMetrics.SavedHosts(devices, localMachineHardwareId: null);
        var host = Assert.Single(saved);
        Assert.Equal(activeId, host.Id);
    }

    [Fact]
    public void HostIdentityRegistry_ResolvesRenamedAndReenrolledHostsToTheSameMachine()
    {
        var path = Path.Combine(Path.GetTempPath(), $"leo-host-identity-{Guid.NewGuid():N}", "aliases.json");
        try
        {
            var registry = new HostIdentityRegistry(path);
            var activeId = Guid.NewGuid();
            var retiredId = Guid.NewGuid();
            var legacyLocalId = Guid.Parse("56bacfe0-e452-4a91-9156-1acbe21fb29c");
            var now = DateTimeOffset.UtcNow;

            var devices = new[]
            {
                Device(activeId, "DESKTOP-619J3PN", "hw-shared", online: true),
                Device(retiredId, "DESKTOP-619J3PN", "hw-shared", revoked: true,
                    lastSeen: now.AddDays(-2))
            };
            var locals = new[]
            {
                new HostStorageIdentity(legacyLocalId, "TEE", now.AddDays(-3)),
                new HostStorageIdentity(legacyLocalId, "TEE MI", now.AddDays(-2)),
                new HostStorageIdentity(legacyLocalId, "DESKTOP-8T17KSF", now.AddDays(-1)),
                new HostStorageIdentity(legacyLocalId, "DESKTOP-619J3PN", now)
            };

            registry.Refresh(devices, locals);

            var resolved = registry.Resolve(legacyLocalId, "TEE MI");
            Assert.Equal(activeId, resolved.HostId);
            Assert.Equal("DESKTOP-619J3PN", resolved.HostName);

            var aliasIds = registry.GetAliasIds(activeId);
            Assert.Contains(retiredId, aliasIds);
            Assert.Contains(legacyLocalId, aliasIds);

            var aliasNames = registry.GetAliasNames(activeId);
            Assert.Contains("TEE", aliasNames);
            Assert.Contains("TEE MI", aliasNames);
            Assert.Contains("DESKTOP-8T17KSF", aliasNames);

            // The persisted map survives a Controller restart while the Host is offline.
            var reloaded = new HostIdentityRegistry(path);
            reloaded.Refresh([], locals);
            Assert.Equal(activeId, reloaded.Resolve(legacyLocalId, "TEE MI").HostId);
        }
        finally
        {
            try
            {
                Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void LocalHostStorage_MergesLegacyNameQualifiedFolders_IntoOneHostFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), $"leo-host-folders-{Guid.NewGuid():N}");
        const string suffix = "56bacfe0";
        try
        {
            foreach (var source in new[] { "TEE", "TEE MI", "DESKTOP-8T17KSF", "DESKTOP-619J3PN" })
            {
                var folder = Path.Combine(root, $"{source}_{suffix}", "Gallery");
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, $"{source}.jpg"), source);
            }

            Directory.CreateDirectory(Path.Combine(root, $"TEE MI_{suffix}", "Keylogs"));
            File.WriteAllText(Path.Combine(root, $"TEE MI_{suffix}", "Keylogs", "keylog.txt"), "login");

            var moved = LocalHostStorage.MergeNameQualifiedFolders(root);

            Assert.Equal(5, moved);
            var target = Path.Combine(root, $"Host_{suffix}");
            Assert.True(File.Exists(Path.Combine(target, "Gallery", "TEE.jpg")));
            Assert.True(File.Exists(Path.Combine(target, "Gallery", "TEE MI.jpg")));
            Assert.True(File.Exists(Path.Combine(target, "Gallery", "DESKTOP-8T17KSF.jpg")));
            Assert.True(File.Exists(Path.Combine(target, "Gallery", "DESKTOP-619J3PN.jpg")));
            Assert.True(File.Exists(Path.Combine(target, "Keylogs", "keylog.txt")));
            Assert.False(Directory.Exists(Path.Combine(root, $"TEE_{suffix}")));
            Assert.False(Directory.Exists(Path.Combine(root, $"TEE MI_{suffix}")));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void LocalHostStorage_FolderIsIdOnly_SoRenamingDoesNotSplitFiles()
    {
        var hostId = Guid.NewGuid();
        var first = LocalHostStorage.HostFolder("ACC001", hostId, "TEE");
        var renamed = LocalHostStorage.HostFolder("ACC001", hostId, "TEE MI");
        var reenrolledName = LocalHostStorage.HostFolder("ACC001", hostId, "DESKTOP-619J3PN");

        Assert.Equal(first, renamed);
        Assert.Equal(first, reenrolledName);
        Assert.Contains(hostId.ToString("N")[..8], first, StringComparison.Ordinal);
        Assert.DoesNotContain("TEE", Path.GetFileName(first), StringComparison.OrdinalIgnoreCase);
    }
}
