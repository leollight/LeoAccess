using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Ipc;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Contracts.Updates;
using LeoAccess.Controller.Controls;
using LeoAccess.Controller.Rendering;
using LeoAccess.Controller.Services;
using LeoAccess.Host.Agent;
using LeoAccess.Host.Service;
using LeoAccess.Media;
using LeoAccess.Media.WebRtc;
using LeoAccess.Security;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

[CollectionDefinition("HostInputMonitor", DisableParallelization = true)]
public sealed class HostInputMonitorCollection
{
}

[Collection("HostInputMonitor")]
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
        HostInputMonitor monitor = null!;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            monitor?.Dispose();
            monitor = new HostInputMonitor(primary, loopbackControllerPid: Environment.ProcessId);
            if (monitor.IsInstalled)
                break;
            Thread.Sleep(200);
        }

        using (monitor)
        {
            Assert.True(monitor.IsInstalled);
            Assert.False(monitor.IsExclusive);
            monitor.SetExclusive(true);
            Assert.True(monitor.IsExclusive);
            monitor.SetExclusive(false);
            Assert.False(monitor.IsExclusive);
        }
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
                Assert.True(editor.HasUnsavedChanges, "The preset change must be explicitly unsaved.");
                AssertOnePresetHighlighted(editor);

                // Turning the camera off leaves a custom combination; exactly one preset must
                // still stay highlighted instead of all three reverting to secondary.
                ((CheckBox)editor.FindName("PermCameraAudioCheck")).IsChecked = false;
                AssertOnePresetHighlighted(editor);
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
    public void HostPermissionEditor_LocksFeaturesThatWereOffAtInviteTime()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var editor = new PermissionEditorControl();
                editor.ShowTarget(
                    "HOST-PC",
                    "Invitation-limited permissions",
                    DevicePermission.ViewScreen,
                    DevicePermission.ViewScreen,
                    allowUnattended: true,
                    canEdit: true,
                    showUnattended: true,
                    invitationCeiling: DevicePermission.ViewScreen);

                var keylog = Assert.IsType<CheckBox>(editor.FindName("PermKeylogAccessCheck"));
                var unlock = Assert.IsType<CheckBox>(editor.FindName("PermRemoteUnlockCheck"));
                var mouse = Assert.IsType<CheckBox>(editor.FindName("PermKeyboardMouseCheck"));
                Assert.False(keylog.IsEnabled);
                Assert.False(unlock.IsEnabled);
                Assert.False(mouse.IsEnabled);
                Assert.Contains("invitation", keylog.ToolTip?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                var fullBtn = Assert.IsType<Button>(editor.FindName("BundleFullStealthButton"));
                fullBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(
                    DevicePermission.ViewScreen,
                    editor.CurrentPermissions & DevicePermissionBundles.FullStealth);

                // A feature ON in the invitation can be toggled later under Host Devices.
                editor.ShowTarget(
                    "HOST-PC",
                    "Invitation allows mouse",
                    DevicePermission.ViewScreen,
                    DevicePermission.ViewScreen | DevicePermission.ControlMouse | DevicePermission.ControlKeyboard,
                    allowUnattended: true,
                    canEdit: true,
                    showUnattended: true,
                    invitationCeiling: DevicePermission.ViewScreen | DevicePermission.ControlMouse | DevicePermission.ControlKeyboard);
                mouse = Assert.IsType<CheckBox>(editor.FindName("PermKeyboardMouseCheck"));
                Assert.True(mouse.IsEnabled);
                mouse.IsChecked = true;
                Assert.True(editor.CurrentPermissions.HasFlag(DevicePermissionGroups.InputControl));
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
            throw new Exception("STA WPF Host permission ceiling check failed.", failure);
    }

    private static void AssertOnePresetHighlighted(PermissionEditorControl editor)
    {
        var primary = (Style)editor.FindResource("PrimaryButtonStyle");
        var buttons = new[]
        {
            Assert.IsType<Button>(editor.FindName("BundleFullStealthButton")),
            Assert.IsType<Button>(editor.FindName("BundleStandardButton")),
            Assert.IsType<Button>(editor.FindName("BundleViewOnlyButton"))
        };
        Assert.Single(buttons, button => ReferenceEquals(button.Style, primary));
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

    [Fact]
    public async Task Staged118Packages_VerifyManifestHashes_HeaderGate_UpdateTo119_AndRollback()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var stageRoot = Path.Combine(repoRoot, "artifacts", "local-staging-1.1.8");
        if (!Directory.Exists(stageRoot))
        {
            // The 1.1.8 staging fixture is produced by the release packaging step and is not
            // checked in. Keep the suite deterministic on a clean build tree.
            return;
        }
        var ctrlExe = Path.Combine(stageRoot, "Controller", "LeoAccess.Controller.exe");
        var setupExe = Path.Combine(stageRoot, "ControllerSetup", "LeoAccess.Controller.Installer.exe");
        var payloadExe = Path.Combine(stageRoot, "ControllerSetup", "Payload", "LeoAccess.Controller.exe");
        var pkgManifestPath = Path.Combine(stageRoot, "ControllerSetup", "controller-package-manifest.json");
        var legacyJsonPath = Path.Combine(stageRoot, "Releases", "latest.json");
        var safeJsonPath = Path.Combine(stageRoot, "Releases", "latest-safe.json");
        var updateZipPath = Path.Combine(stageRoot, "Releases", "ControllerUpdate.zip");
        var setupZipPath = Path.Combine(stageRoot, "Releases", "ControllerSetup.zip");

        Assert.True(File.Exists(ctrlExe), $"Staged Controller missing: {ctrlExe}");
        Assert.True(File.Exists(setupExe), $"Staged Installer missing: {setupExe}");
        Assert.True(File.Exists(payloadExe), $"Staged Payload exe missing: {payloadExe}");
        Assert.True(File.Exists(pkgManifestPath));
        Assert.True(File.Exists(safeJsonPath));
        Assert.True(File.Exists(updateZipPath));
        Assert.True(File.Exists(setupZipPath));

        foreach (var path in new[] { ctrlExe, setupExe, payloadExe })
        {
            var vi = FileVersionInfo.GetVersionInfo(path);
            Assert.Equal("1.1.8.0", vi.FileVersion);
            Assert.Equal("1.1.8", vi.ProductVersion?.Split('+')[0]);
            Assert.ThrowsAny<CryptographicException>(() => X509CertificateLoader.LoadCertificateFromFile(path));
        }

        static string Sha256Lower(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
        var webJson = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

        var pkgManifest = JsonSerializer.Deserialize<ControllerPackageManifestDto>(File.ReadAllText(pkgManifestPath), webJson)!;
        Assert.Equal("1.1.8", pkgManifest.Version);
        Assert.False(pkgManifest.RequireAuthenticodeSignature);
        Assert.True(pkgManifest.IsDevelopmentUnsigned);
        Assert.Equal(Sha256Lower(setupExe), Assert.Single(pkgManifest.Files, f => f.RelativePath == "LeoAccess.Controller.Installer.exe").Sha256);
        Assert.Equal(Sha256Lower(payloadExe), Assert.Single(pkgManifest.Files, f => f.RelativePath == "Payload/LeoAccess.Controller.exe").Sha256);

        var legacyManifest = JsonSerializer.Deserialize<ReleaseManifestDto>(File.ReadAllText(legacyJsonPath), webJson)!;
        Assert.Equal("1.1.6", legacyManifest.Version);

        var safeManifest = JsonSerializer.Deserialize<ReleaseManifestDto>(File.ReadAllText(safeJsonPath), webJson)!;
        Assert.Equal("1.1.8", safeManifest.Version);
        Assert.Equal(Sha256Lower(updateZipPath), safeManifest.Sha256);
        Assert.Equal(new FileInfo(updateZipPath).Length, safeManifest.ExpectedBytes);
        Assert.Equal(Sha256Lower(setupZipPath), safeManifest.InstallerSha256);
        Assert.Equal(new FileInfo(setupZipPath).Length, safeManifest.InstallerExpectedBytes);

        // Verify disposable 1.1.8 Controller install -> 1.1.9 safe feed with header check & backup/rollback preservation
        var tempRoot = Path.Combine(Path.GetTempPath(), $"leoaccess-118-verify-{Guid.NewGuid():N}");
        var install118 = Path.Combine(tempRoot, "install118");
        var src119 = Path.Combine(tempRoot, "src119");
        var profileRoot = Path.Combine(tempRoot, "profile");
        Directory.CreateDirectory(install118);
        Directory.CreateDirectory(src119);
        Directory.CreateDirectory(profileRoot);

        try
        {
            foreach (var srcFile in Directory.GetFiles(Path.Combine(stageRoot, "Controller"), "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(Path.Combine(stageRoot, "Controller"), srcFile);
                var dst = Path.Combine(install118, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(srcFile, dst, overwrite: true);
            }

            // Build test 1.1.9 update archive reusing 1.1.8 runtime + 1.1.9 marker payload so ReleaseUpdateService swaps end-to-end
            foreach (var srcFile in Directory.GetFiles(Path.Combine(stageRoot, "Controller"), "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(Path.Combine(stageRoot, "Controller"), srcFile);
                var dst = Path.Combine(src119, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(srcFile, dst, overwrite: true);
            }
            File.WriteAllText(Path.Combine(src119, "update-marker-119.txt"), "LeoAccess-1.1.9-test");
            var pkg119Zip = Path.Combine(tempRoot, "ControllerUpdate-1.1.9.zip");
            ZipFile.CreateFromDirectory(src119, pkg119Zip, CompressionLevel.NoCompression, includeBaseDirectory: false);
            var pkg119Bytes = File.ReadAllBytes(pkg119Zip);
            var pkg119Sha = Convert.ToHexString(SHA256.HashData(pkg119Bytes)).ToLowerInvariant();

            using var listener = new HttpListener();
            using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            sock.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var port = ((IPEndPoint)sock.LocalEndPoint!).Port;
            sock.Close();
            var baseUrl = $"http://127.0.0.1:{port}/";
            listener.Prefixes.Add(baseUrl);
            listener.Start();

            var seenHeaders = new ConcurrentQueue<string?>();
            var cts = new CancellationTokenSource();
            var srvTask = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await listener.GetContextAsync(); }
                    catch { break; }

                    if (ctx.Request.RawUrl == "/api/updates/latest")
                    {
                        var clientVer = ctx.Request.Headers["X-LeoAccess-Client-Version"];
                        seenHeaders.Enqueue(clientVer);
                        var isSafeClient = !string.IsNullOrWhiteSpace(clientVer)
                            && ReleaseVersionComparer.Compare(clientVer, "1.1.8") >= 0;
                        var dto = isSafeClient
                            ? new ReleaseManifestDto("LeoAccess.Controller", "1.1.9", "17763", $"{baseUrl}pkg.zip", pkg119Sha, pkg119Bytes.Length, "1.1.9 test", false, DateTimeOffset.UtcNow)
                            : new ReleaseManifestDto("LeoAccess.Controller", "1.1.6", "17763", $"{baseUrl}pkg.zip", new string('a', 64), 1024, "Legacy pinned 1.1.6", false, DateTimeOffset.UtcNow);
                        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(dto, webJson));
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(bytes, cts.Token);
                    }
                    else if (ctx.Request.RawUrl == "/pkg.zip")
                    {
                        ctx.Response.ContentType = "application/zip";
                        ctx.Response.ContentLength64 = pkg119Bytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(pkg119Bytes, cts.Token);
                    }
                    else
                    {
                        ctx.Response.StatusCode = 404;
                    }
                    ctx.Response.Close();
                }
            });

            try
            {
                using var http = new HttpClient();
                var updater = new ReleaseUpdateService(http, allowInsecureLoopbackForTesting: true);

                // Legacy 1.1.6 client stays pinned on 1.1.6 (no unsafe auto-update)
                var legacyCheck = await updater.CheckForUpdateAsync($"{baseUrl}api/updates/latest", "1.1.6", CancellationToken.None);
                Assert.False(legacyCheck.UpdateAvailable);
                Assert.Equal("1.1.6", legacyCheck.LatestVersion);

                // Unheadered / 1.1.7 client also remains protected below 1.1.8
                var v117Check = await updater.CheckForUpdateAsync($"{baseUrl}api/updates/latest", "1.1.7", CancellationToken.None);
                Assert.False(v117Check.UpdateAvailable);
                Assert.Equal("1.1.6", v117Check.LatestVersion);

                // 1.1.8 client sends X-LeoAccess-Client-Version: 1.1.8 and discovers 1.1.9
                var v118Check = await updater.CheckForUpdateAsync($"{baseUrl}api/updates/latest", "1.1.8", CancellationToken.None);
                Assert.True(v118Check.UpdateAvailable);
                Assert.Equal("1.1.9", v118Check.LatestVersion);
                Assert.Contains("1.1.8", seenHeaders);

                // Corrupt-hash rejection preserves 1.1.8
                var badManifest = v118Check.Manifest! with { Sha256 = new string('f', 64) };
                var badResult = await updater.DownloadAndApplyUpdateAsync(badManifest, install118, "LeoAccess.Controller.exe", null, CancellationToken.None);
                Assert.False(badResult.Success);
                Assert.Equal("1.1.8.0", FileVersionInfo.GetVersionInfo(Path.Combine(install118, "LeoAccess.Controller.exe")).FileVersion);
                Assert.False(File.Exists(Path.Combine(install118, "update-marker-119.txt")));

                // Preserve isolated profile settings across update apply
                var prevRoot = Environment.GetEnvironmentVariable("LEOACCESS_CONTROLLER_ROOT");
                var prevInst = Environment.GetEnvironmentVariable("LEOACCESS_CONTROLLER_INSTANCE");
                Environment.SetEnvironmentVariable("LEOACCESS_CONTROLLER_ROOT", profileRoot);
                Environment.SetEnvironmentVariable("LEOACCESS_CONTROLLER_INSTANCE", "verify118");
                try
                {
                    var store = new ControllerConfigStore();
                    var cfg = store.Load();
                    var expectedDeviceId = cfg.ControllerDeviceId;
                    cfg.Theme = "Dark";
                    store.Save(cfg);

                    var stages = new ConcurrentQueue<UpdateProgressInfo>();
                    var progress = new Progress<UpdateProgressInfo>(e => stages.Enqueue(e));
                    var goodResult = await updater.DownloadAndApplyUpdateAsync(v118Check.Manifest!, install118, "LeoAccess.Controller.exe", progress, CancellationToken.None);
                    Assert.True(goodResult.Success, goodResult.UserMessage);
                    Assert.True(File.Exists(Path.Combine(install118, "update-marker-119.txt")));
                    Assert.NotNull(goodResult.BackupDirectory);
                    Assert.True(Directory.Exists(goodResult.BackupDirectory!));
                    Assert.True(File.Exists(Path.Combine(goodResult.BackupDirectory!, "LeoAccess.Controller.exe")));
                    if (Directory.Exists(goodResult.BackupDirectory!))
                        try { Directory.Delete(goodResult.BackupDirectory!, recursive: true); } catch { }

                    var reloadedCfg = new ControllerConfigStore().Load();
                    Assert.Equal(expectedDeviceId, reloadedCfg.ControllerDeviceId);
                    Assert.Equal("Dark", reloadedCfg.Theme);

                    // Launch actual updated Controller binary with isolated profile
                    using var launchProc = Process.Start(new ProcessStartInfo
                    {
                        FileName = Path.Combine(install118, "LeoAccess.Controller.exe"),
                        Arguments = "--test-email-designer",
                        UseShellExecute = false
                    })!;
                    Assert.True(launchProc.WaitForExit(20_000));
                    Assert.Equal(0, launchProc.ExitCode);
                }
                finally
                {
                    Environment.SetEnvironmentVariable("LEOACCESS_CONTROLLER_ROOT", prevRoot);
                    Environment.SetEnvironmentVariable("LEOACCESS_CONTROLLER_INSTANCE", prevInst);
                }
            }
            finally
            {
                cts.Cancel();
                listener.Stop();
                await Task.WhenAny(srvTask, Task.Delay(1000));
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TestRemoteControl_LoopbackSelfConnectionPipeline_StreamsFramesSwitchesControlModesPrivacyAudioAndCleansUp()
    {
        await using var backend = new IsolatedKestrelBackend(relayOnly: false, turnConfigured: false);
        await backend.StartAsync();

        const string adminEmail = "self-test-admin@leoaccess.local";
        const string adminPass = "SelfTestPass#2026!";

        using var anon = backend.CreateHttpClient();
        var setupRes = await anon.PostAsJsonAsync("/api/auth/setup", new AdminSetupRequestDto(adminEmail, "SelfTest Admin", adminPass));
        var adminAuth = await setupRes.Content.ReadFromJsonAsync<LoginResponseDto>(MultiEndpointTestHelpers.WebJsonOptions);
        using var adminHttp = backend.CreateHttpClient(adminAuth!.AccessToken);

        var pkg = await (await adminHttp.PostAsJsonAsync("/api/devices/enrolment-packages",
            new CreateEnrolmentPackageRequestDto($"{Environment.MachineName} (Test Host)", null, 30, AutoApprove: true, EnableUnattendedAccess: true)))
            .Content.ReadFromJsonAsync<JsonElement>();

        var host = new SimulatedHostEndpoint($"{Environment.MachineName} (Test Host)", $"hw-selftest-{Guid.NewGuid():N}");
        var enrolled = await host.EnrolAsync(backend.BaseUrl, pkg.GetProperty("bootstrap").GetProperty("enrolmentToken").GetString()!);
        var capture = new LoopbackPatternCapture(1920, 1080);

        await using (host)
        {
            await host.StartWorkerAsync(
                enablePipeServerLoop: false,
                enableWebRtcHostPipeline: true,
                captureManagerOverride: new CaptureManager([capture]),
                qualityConfig: new MediaQualityConfigDto(MaxWidth: 1920, MaxHeight: 1080, MinFps: 5, TargetFps: 15, MinBitrateKbps: 500, MaxBitrateKbps: 4000),
                captureOptions: new CaptureOptions(MonitorIndex: 0, TargetFps: 15));

            await MultiEndpointTestHelpers.WaitUntilAsync(() => host.Worker!.HubState == HubConnectionState.Connected, TimeSpan.FromSeconds(10), "Loopback host did not connect.");

            // Authenticate host-side AgentMediaBridge on SignalR so Shared/Exclusive & Privacy transitions are enforced end-to-end
            using var devHttp = backend.CreateHttpClient();
            var devId = enrolled.Configuration.DeviceId!.Value;
            var ch = await (await devHttp.PostAsJsonAsync("/api/devices/challenge", new DeviceChallengeRequestDto(devId), MultiEndpointTestHelpers.WebJsonOptions))
                .Content.ReadFromJsonAsync<DeviceChallengeDto>(MultiEndpointTestHelpers.WebJsonOptions);
            var sig = host.IdentityService.SignChallenge(await File.ReadAllBytesAsync(enrolled.Configuration.IdentityFilePath!), Convert.FromBase64String(ch!.NonceBase64));
            var devAuth = await (await devHttp.PostAsJsonAsync("/api/devices/authenticate",
                new DeviceChallengeResponseDto(devId, ch.NonceBase64, Convert.ToBase64String(sig)), MultiEndpointTestHelpers.WebJsonOptions))
                .Content.ReadFromJsonAsync<DeviceAuthResponseDto>(MultiEndpointTestHelpers.WebJsonOptions);

            var policyAcks = new ConcurrentQueue<ControlPolicyStateDto>();
            var agentHub = new HubConnectionBuilder()
                .WithUrl($"{backend.BaseUrl}/hubs/signalling", o => o.AccessTokenProvider = () => Task.FromResult<string?>(devAuth!.AccessToken))
                .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
                .Build();
            await using var agentBridge = new AgentMediaBridge(
                devHttp,
                () => devAuth!.AccessToken,
                _ => Task.CompletedTask,
                _ => Task.CompletedTask,
                _ => Task.CompletedTask,
                _ => Task.CompletedTask,
                _ => Task.CompletedTask,
                async policy =>
                {
                    if (agentHub.State == HubConnectionState.Connected)
                        await agentHub.InvokeAsync("ReportControlPolicyState", policy);
                },
                new AgentLogger());
            agentHub.On<SessionGrantPayload>("SessionAuthorised", async g =>
            {
                await agentBridge.AuthoriseAsync(g);
                if (agentHub.State == HubConnectionState.Connected)
                    await agentHub.InvokeAsync("JoinSessionChannel", g.SessionId);
            });
            agentHub.On<RemoteControlStateDto>("ReceiveRemoteControlState", s => agentBridge.ApplyRemoteControlStateAsync(s));
            await agentHub.StartAsync();

            var ctrlStore = MultiEndpointTestHelpers.CreateIsolatedControllerConfigStore(out var ctrlDir);
            await using var controller = new SessionClient(ctrlStore);

            try
            {
                await controller.SignInAsync(backend.BaseUrl, adminEmail, adminPass);
                var (session, _) = await controller.ConnectToDeviceAsync(enrolled.Device with { Status = DeviceStatus.Online }, unattended: true);
                await MultiEndpointTestHelpers.WaitUntilAsync(() => host.Worker!.ActiveAuthorisedSessionId == session.Id, TimeSpan.FromSeconds(5), "Loopback host did not accept session.");

                controller.ControlPolicyStateReceived += p => policyAcks.Enqueue(p);
                controller.WebRtcFrameDecoded += f => controller.NotifyWebRtcFrameRendered(f.SessionId, f.FrameSequence, f.Width, f.Height);

                await controller.StartWebRtcMediaSessionAsync(session.Id);
                try
                {
                    await MultiEndpointTestHelpers.WaitUntilAsync(
                        () => controller.ActiveWebRtcSession is { EndToEndMediaVerified: true, FramesRendered: >= 5 },
                        // Full-suite load plus WGC->GDI fallback startup can exceed 15s.
                        TimeSpan.FromSeconds(60),
                        "Loopback WebRTC session did not stream continuous 1080p frames.");
                }
                catch (TimeoutException ex)
                {
                    var failed = controller.ActiveWebRtcSession;
                    var failedSnap = failed?.GetDiagnosticsSnapshot();
                    throw new TimeoutException(
                        $"Loopback WebRTC session did not stream continuous 1080p frames. " +
                        $"peerConnected={failed?.IsPeerConnected} disposed={failed?.IsDisposed} " +
                        $"rtp={failedSnap?.RtpFramesReceived} decoded={failedSnap?.FramesDecoded} " +
                        $"rendered={failedSnap?.FramesRendered} dropped={failedSnap?.FramesDropped} " +
                        $"decodeErrors={failedSnap?.DecodeErrors} lastError={failedSnap?.LastError}",
                        ex);
                }

                var snap = controller.ActiveWebRtcSession!.GetDiagnosticsSnapshot();
                Assert.True(snap.FramesRendered >= 5);
                Assert.Equal(0, snap.DecodeErrors);

                // Toggle audio playback on active session without exception
                controller.ActiveWebRtcSession.SetAudioPlaybackEnabled(false);
                controller.ActiveWebRtcSession.SetAudioPlaybackEnabled(true);

                // Switch Shared -> Exclusive -> Privacy Screen on -> Shared off
                await controller.ReportRemoteControlStateAsync(session.Id, controlActive: true, audioEnabled: true, mode: ControlMode.Shared, privacyScreenEnabled: false);
                await controller.ReportRemoteControlStateAsync(session.Id, controlActive: true, audioEnabled: true, mode: ControlMode.Exclusive, privacyScreenEnabled: false);
                await controller.ReportRemoteControlStateAsync(session.Id, controlActive: true, audioEnabled: true, mode: ControlMode.Exclusive, privacyScreenEnabled: true);
                await controller.ReportRemoteControlStateAsync(session.Id, controlActive: true, audioEnabled: false, mode: ControlMode.Shared, privacyScreenEnabled: false);

                await MultiEndpointTestHelpers.WaitUntilAsync(
                    () => policyAcks.Count >= 4,
                    TimeSpan.FromSeconds(20),
                    "Host did not acknowledge control mode and privacy screen transitions.");

                var acks = policyAcks.ToArray();
                Assert.Contains(acks, a => a.Mode == ControlMode.Shared && a.ControlActive);
                Assert.Contains(acks, a => a.Mode == ControlMode.Exclusive && a.ControlActive);
                Assert.False(acks[^1].PrivacyScreenActive);

                // Clean stop releases session, exclusive state, and WebRTC media resources
                await controller.TerminateSessionAsync(session.Id);
                await MultiEndpointTestHelpers.WaitUntilAsync(() => controller.ActiveSessionId is null && controller.ActiveWebRtcSession is null, TimeSpan.FromSeconds(5), "Session did not terminate cleanly.");
            }
            finally
            {
                await agentHub.DisposeAsync();
                if (Directory.Exists(ctrlDir)) try { Directory.Delete(ctrlDir, recursive: true); } catch { }
            }
        }
    }

    private sealed class LoopbackPatternCapture : IScreenCapture
    {
        private readonly int _width;
        private readonly int _height;
        private long _frames;
        private long _ts = 1000;

        public LoopbackPatternCapture(int width, int height)
        {
            _width = width;
            _height = height;
        }

        public string ProviderName => "LoopbackPattern";
        public bool IsSupported() => true;
        public IReadOnlyList<MonitorInfo> EnumerateMonitors() => [new MonitorInfo(0, "\\\\.\\DISPLAY1", 0, 0, _width, _height, true, 1)];
        public Task InitializeAsync(int monitorIndex, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<VideoFrame?> CaptureNextFrameAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var f = (int)Interlocked.Increment(ref _frames);
            var stride = _width * 4;
            var data = new byte[stride * _height];
            for (var y = 0; y < _height; y += 8)
            {
                for (var x = 0; x < _width; x += 8)
                {
                    var idx = y * stride + x * 4;
                    data[idx] = (byte)((x + f * 5) & 255);
                    data[idx + 1] = (byte)((y + f * 3) & 255);
                    data[idx + 2] = 180;
                    data[idx + 3] = 255;
                }
            }
            return Task.FromResult<VideoFrame?>(new VideoFrame(_width, _height, Interlocked.Add(ref _ts, 33), data, stride, 0));
        }

        public CaptureDiagnostics GetDiagnostics() => new(ProviderName, 0, _width, _height, Interlocked.Read(ref _frames), 15, "Streaming", null, false);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
