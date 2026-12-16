using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Controller.Controls;
using LeoAccess.Controller.Services;
using LeoAccess.Host.Agent;
using LeoAccess.Media;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed class NextUpdateFeatureTests
{
    [Fact]
    public async Task WakeOnLanHelper_ParsesMac_BuildsMagicPacket_AndDispatchesUdpToListener()
    {
        var parsedColon = WakeOnLanHelper.ParseMacAddress("AA:BB:CC:DD:EE:FF");
        var parsedDash = WakeOnLanHelper.ParseMacAddress("aa-bb-cc-dd-ee-ff");
        Assert.NotNull(parsedColon);
        Assert.NotNull(parsedDash);
        Assert.Equal(parsedColon, parsedDash);
        Assert.Null(WakeOnLanHelper.ParseMacAddress("not-a-mac"));

        var packet = WakeOnLanHelper.BuildMagicPacket(parsedColon!);
        Assert.Equal(102, packet.Length);
        for (var i = 0; i < 6; i++)
            Assert.Equal(0xFF, packet[i]);
        for (var r = 0; r < 16; r++)
            Assert.Equal(parsedColon, packet.AsSpan(6 + r * 6, 6).ToArray());

        var activeIpv4 = NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up
                && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback
                && nic.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
            .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
            .Select(u => u.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);

        if (activeIpv4 is not null)
        {
            using var listener = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            var port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
            var summary = await WakeOnLanHelper.SendLocalLanMagicPacketsAsync(
                "AA:BB:CC:DD:EE:FF",
                activeIpv4.ToString(),
                extraTargets: [new IPEndPoint(activeIpv4, port)]);

            Assert.True(summary.PacketsSent >= 1);
            Assert.Equal("AA-BB-CC-DD-EE-FF", summary.NormalizedMac);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var received = await listener.ReceiveAsync(cts.Token);
            Assert.Equal(102, received.Buffer.Length);
            Assert.Equal(packet, received.Buffer);
        }
    }

    [Fact]
    public async Task ControllerDiagnosticsCollector_CoversAreasAToH_RedactsSecrets_AndExportsTxtAndJson()
    {
        const string sampleJwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c";
        DiagnosticLogBuffer.RecordInfo("UnitTest", $"Sample diagnostic event with Bearer {sampleJwt}");
        DiagnosticLogBuffer.RecordError("UnitTest", "Sample failure with password=UltraSecretValue123", new InvalidOperationException("Boom"));

        var ctx = new ControllerDiagnosticsContext
        {
            AppVersion = "1.1.7",
            Config = new ControllerConfiguration(),
            LiveBackendUrl = "http://127.0.0.1:9", // unreachable probe to verify non-blocking failure capture
            IsSignedIn = true,
            SignedInRole = "Administrator",
            SignedInAccountId = "ADMIN01",
            HubState = "Disconnected",
            RemoteControlActive = false,
            ControlMode = ControlMode.Shared,
            PrivacyScreenActive = false,
            ViewportSummary = "1920x1080 (No active remote session)",
            DpiX = 96,
            DpiY = 96
        };

        var bundle = await ControllerDiagnosticsCollector.CollectAsync(ctx, backendRun: null);

        Assert.Equal("1.1.7", bundle.AppVersion);
        Assert.Contains("A_Application", bundle.Sections.Keys);
        Assert.Contains("B_OperatingSystemAndComputer", bundle.Sections.Keys);
        Assert.Contains("C_BackendAndConnectivity", bundle.Sections.Keys);
        Assert.Contains("D_RemoteDesktopAndMedia", bundle.Sections.Keys);
        Assert.Contains("E_RemoteInput", bundle.Sections.Keys);
        Assert.Contains("F_HostAndSession", bundle.Sections.Keys);
        Assert.Contains("G_Updates", bundle.Sections.Keys);
        Assert.Contains("H_LogsSummary", bundle.Sections.Keys);

        Assert.Contains(bundle.ClientChecks, c => c.Status == ComprehensiveDiagStatus.Passed);
        Assert.Contains(bundle.ClientChecks, c => c.Status == ComprehensiveDiagStatus.NotTested && c.RequiresActiveHost);

        var textReport = ControllerDiagnosticsCollector.FormatReadableText(bundle);
        var jsonReport = ControllerDiagnosticsCollector.SerializeJson(bundle);

        Assert.Contains("[CLIENT DIAGNOSTIC CHECKS (AREAS A-H)]", textReport, StringComparison.Ordinal);
        Assert.Contains("[RECENT LOGS & ERRORS (AREA H)]", textReport, StringComparison.Ordinal);
        Assert.DoesNotContain("UltraSecretValue123", textReport, StringComparison.Ordinal);
        Assert.DoesNotContain("UltraSecretValue123", jsonReport, StringComparison.Ordinal);
        Assert.DoesNotContain(sampleJwt, textReport, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(jsonReport);
        Assert.Equal("1.1.7", doc.RootElement.GetProperty("appVersion").GetString());
    }

    [Fact]
    public void HostInputMonitor_AcceptsLoopbackControllerPid_AndReleasesExclusiveStateCleanly()
    {
        var primary = new MonitorInfo(0, "PRIMARY", 0, 0, 1920, 1080, true, 1);
        using var monitor = new HostInputMonitor(primary, loopbackControllerPid: Environment.ProcessId);

        Assert.True(monitor.IsInstalled);
        Assert.False(monitor.IsExclusive);
        monitor.SetExclusive(true);
        Assert.True(monitor.IsExclusive);
        monitor.SetExclusive(false);
        Assert.False(monitor.IsExclusive);
    }

    [Fact]
    public void PermissionEditorControl_RemovesDeprecatedPermissions_AndPreservesCorePresets()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var editor = new PermissionEditorControl();
                editor.ShowTarget(
                    "HOST-PC",
                    "Test permissions",
                    DevicePermission.ViewScreen,
                    DevicePermissionBundles.All,
                    allowUnattended: true,
                    canEdit: true);

                var fullBtn = Assert.IsType<Button>(editor.FindName("BundleFullStealthButton"));
                fullBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var full = editor.CurrentPermissions;
                Assert.True(full.HasFlag(DevicePermission.ViewScreen | DevicePermission.ControlMouse | DevicePermission.ControlKeyboard | DevicePermissionGroups.CameraAudio));
                Assert.False(full.HasFlag(DevicePermission.ApplicationLaunch));
                Assert.False(full.HasFlag(DevicePermission.DeviceManage));
                Assert.False(full.HasFlag(DevicePermission.SessionManage));
                Assert.Null(editor.FindName("PermApplicationLaunchCheck"));
                Assert.Null(editor.FindName("PermDeviceManageCheck"));
                Assert.Null(editor.FindName("PermSessionManageCheck"));
                Assert.Null(editor.FindName("PermUnattendedCheck"));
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
            throw new Exception("STA WPF PermissionEditorControl check failed.", failure);
    }

    [Fact]
    public void EmailDesignerScript_PostsStructuredObjects_MatchingControllerWebMessageHandler()
    {
        var designerJsPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "..",
            "src", "LeoAccess.Controller", "Assets", "EmailDesigner", "designer.js"));
        Assert.True(File.Exists(designerJsPath), $"Missing {designerJsPath}");
        var js = File.ReadAllText(designerJsPath);
        Assert.Contains("postMessage(", js, StringComparison.Ordinal);

        var mainCsPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "..",
            "src", "LeoAccess.Controller", "MainWindow.xaml.cs"));
        var cs = File.ReadAllText(mainCsPath);
        Assert.Contains("e.WebMessageAsJson", cs, StringComparison.Ordinal);
        Assert.Contains("await ExecuteDiagnosticsRunAsync();", cs, StringComparison.Ordinal);
    }
}
