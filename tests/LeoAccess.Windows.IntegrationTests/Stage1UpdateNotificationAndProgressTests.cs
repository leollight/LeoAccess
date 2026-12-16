using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Notifications;
using LeoAccess.Contracts.Updates;
using LeoAccess.Controller;
using LeoAccess.Controller.Dialogs;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;
using LeoAccess.Security;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed class Stage1UpdateNotificationAndProgressTests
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
            Task.FromResult(new StepUpPromptResult(true, "Stage1Admin#2026!"));
    }

    private static string CreateControllerUpdateZip(string tempDir, string version, out string sha256, out long sizeBytes)
    {
        var srcDir = Path.Combine(tempDir, $"src-{version}");
        Directory.CreateDirectory(srcDir);
        // Include ~256 KB incompressible-ish payload so real streaming download progress fires multiple percentage steps.
        var payloadBytes = new byte[256 * 1024];
        RandomNumberGenerator.Fill(payloadBytes);
        File.WriteAllBytes(Path.Combine(srcDir, "payload.bin"), payloadBytes);
        File.WriteAllText(Path.Combine(srcDir, "LeoAccess.Controller.exe"), $"CTRL-{version}");

        var zipPath = Path.Combine(tempDir, $"ControllerUpdate-{version}.zip");
        ZipFile.CreateFromDirectory(srcDir, zipPath, CompressionLevel.NoCompression, includeBaseDirectory: false);
        sizeBytes = new FileInfo(zipPath).Length;
        sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zipPath))).ToLowerInvariant();
        return zipPath;
    }

    [Fact]
    public async Task ReleaseUpdateService_ReportsRealByteDownloadProgress_AndRecoversOnShaMismatch()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"leoaccess-s1-prog-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var zipPath = CreateControllerUpdateZip(tempRoot, "9.9.1", out var goodSha, out var sizeBytes);
            var zipBytes = await File.ReadAllBytesAsync(zipPath);

            using var listener = new HttpListener();
            var port = GetFreeTcpPort();
            var baseUrl = $"http://127.0.0.1:{port}/";
            listener.Prefixes.Add(baseUrl);
            listener.Start();

            var cts = new CancellationTokenSource();
            var serverTask = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await listener.GetContextAsync(); }
                    catch { break; }

                    if (ctx.Request.RawUrl == "/pkg.zip")
                    {
                        ctx.Response.ContentType = "application/zip";
                        ctx.Response.ContentLength64 = zipBytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(zipBytes, cts.Token);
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
                var svc = new ReleaseUpdateService(http, allowInsecureLoopbackForTesting: true);

                var events = new List<UpdateProgressInfo>();
                var progress = new SyncProgress<UpdateProgressInfo>(e => events.Add(e));
                var validManifest = new ReleaseManifestDto(
                    "LeoAccess.Controller",
                    "9.9.1",
                    "17763",
                    $"{baseUrl}pkg.zip",
                    goodSha,
                    sizeBytes,
                    "Crisp performance release",
                    RequireAuthenticodeSignature: false,
                    DateTimeOffset.UtcNow);

                var staged = await svc.DownloadAndStageUpdateAsync(validManifest, "LeoAccess.Controller.exe", progress, CancellationToken.None);
                Assert.True(staged.Success, staged.Message);
                Assert.NotNull(staged.StagingRoot);
                try { Directory.Delete(staged.StagingRoot!, recursive: true); } catch { }

                var downloadEvents = events.Where(e => e.Stage == "Downloading").ToList();
                Assert.True(downloadEvents.Count >= 3, $"Expected byte-level download progress events, got {downloadEvents.Count}.");
                Assert.Contains(downloadEvents, e => e.PlainEnglishMessage.Contains('%'));
                Assert.Contains(events, e => e.Stage == "VerifyingHash");
                Assert.Contains(events, e => e.Stage == "Staged");
                for (var idx = 1; idx < events.Count; idx++)
                    Assert.True(events[idx].PercentComplete >= events[idx - 1].PercentComplete, $"Stage progress moved backwards: {events[idx - 1]} -> {events[idx]}");

                // Also verify DownloadAndApplyUpdateAsync progress is strictly monotonic across all stages
                var applyEvents = new List<UpdateProgressInfo>();
                var applyTargetDir = Path.Combine(tempRoot, "apply-target");
                Directory.CreateDirectory(applyTargetDir);
                File.WriteAllText(Path.Combine(applyTargetDir, "LeoAccess.Controller.exe"), "CTRL-1.1.6");
                var applied = await svc.DownloadAndApplyUpdateAsync(
                    validManifest,
                    applyTargetDir,
                    "LeoAccess.Controller.exe",
                    new SyncProgress<UpdateProgressInfo>(e => applyEvents.Add(e)),
                    CancellationToken.None);
                Assert.True(applied.Success, applied.UserMessage);
                if (!string.IsNullOrWhiteSpace(applied.BackupDirectory) && Directory.Exists(applied.BackupDirectory))
                    Directory.Delete(applied.BackupDirectory, recursive: true);
                Assert.Contains(applyEvents, e => e.Stage == "VerifyingHash");
                Assert.Contains(applyEvents, e => e.Stage == "Extracting");
                Assert.Contains(applyEvents, e => e.Stage == "VerifyingSignature");
                Assert.Contains(applyEvents, e => e.Stage == "Applying");
                Assert.Contains(applyEvents, e => e.Stage == "Complete" && e.PercentComplete == 100);
                for (var idx = 1; idx < applyEvents.Count; idx++)
                    Assert.True(applyEvents[idx].PercentComplete >= applyEvents[idx - 1].PercentComplete, $"Apply progress moved backwards: {applyEvents[idx - 1]} -> {applyEvents[idx]}");

                // Bad SHA-256 must fail cleanly and clean up
                var badManifest = validManifest with { Sha256 = new string('0', 64) };
                var failed = await svc.DownloadAndStageUpdateAsync(badManifest, "LeoAccess.Controller.exe", progress: null, CancellationToken.None);
                Assert.False(failed.Success);
                Assert.Contains("SHA-256 mismatch", failed.Message, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                cts.Cancel();
                listener.Stop();
                await Task.WhenAny(serverTask, Task.Delay(1000));
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    [Fact]
    public async Task WpfUpdateBanner_NotificationsDeduplication_Navigation_AndFailedInstallReset_WorkEndToEnd()
    {
        const string adminEmail = "stage1-admin@example.com";
        const string adminPass = "Stage1Admin#2026!";

        var tempRoot = Path.Combine(Path.GetTempPath(), $"leoaccess-s1-wpf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var zipPath = CreateControllerUpdateZip(tempRoot, "9.9.2", out var sha992, out var size992);
            var zipBytes = await File.ReadAllBytesAsync(zipPath);

            using var feedListener = new HttpListener();
            var feedPort = GetFreeTcpPort();
            var feedBase = $"http://127.0.0.1:{feedPort}/";
            feedListener.Prefixes.Add(feedBase);
            feedListener.Start();

            var feedVersion = "9.9.2";
            var feedSha = sha992;
            var feedBytesLen = size992;
            var feedCts = new CancellationTokenSource();
            var feedTask = Task.Run(async () =>
            {
                while (!feedCts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await feedListener.GetContextAsync(); }
                    catch { break; }

                    if (ctx.Request.RawUrl == "/latest.json")
                    {
                        var dto = new ReleaseManifestDto(
                            "LeoAccess.Controller",
                            feedVersion,
                            "17763",
                            $"{feedBase}pkg.zip",
                            feedSha,
                            feedBytesLen,
                            $"Release notes for {feedVersion}",
                            RequireAuthenticodeSignature: false,
                            DateTimeOffset.UtcNow);
                        var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(dto, WebJson));
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(json, feedCts.Token);
                    }
                    else if (ctx.Request.RawUrl == "/pkg.zip")
                    {
                        ctx.Response.ContentType = "application/zip";
                        ctx.Response.ContentLength64 = zipBytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(zipBytes, feedCts.Token);
                    }
                    else
                    {
                        ctx.Response.StatusCode = 404;
                    }
                    ctx.Response.Close();
                }
            });

            await using var backend = new IsolatedKestrelBackend(relayOnly: false, turnConfigured: true);
            await backend.StartAsync();

            using (var http = new HttpClient { BaseAddress = new Uri(backend.BaseUrl) })
            {
                var setupRes = await http.PostAsJsonAsync(
                    "/api/auth/setup",
                    new AdminSetupRequestDto(adminEmail, "Stage1 Admin", adminPass),
                    WebJson);
                setupRes.EnsureSuccessStatusCode();
            }

            try
            {
                await RunOnStaAsync(async () =>
                {
                    var cfgStore = MultiEndpointTestHelpers.CreateIsolatedControllerConfigStore(out var cfgDir);
                    var cfg = cfgStore.Load();
                    cfg.UpdateManifestUrl = $"{feedBase}latest.json";
                    cfgStore.Save(cfg);

                    var client = new SessionClient(cfgStore);
                    var win = new MainWindow(client, cfgStore, new NoopClipboard(), new AlwaysConfirm(), new StubStepUp());
                    win.ShowActivated = false;
                    win.Left = -32000;
                    win.Show();

                    try
                    {
                        await win.SignInProgrammaticallyAsync(backend.BaseUrl, adminEmail, adminPass);

                        // Wait for startup check to show top update banner and persist single notification
                        await MultiEndpointTestHelpers.WaitUntilAsync(
                            () => win.ApplicationUpdateBanner.Visibility == Visibility.Visible
                                  && win.AdminViewModel.Notifications.Any(n => n.EventType == NotificationEventTypes.SoftwareUpdate),
                            TimeSpan.FromSeconds(10),
                            "Startup update banner and permanent notification were not created.");

                        Assert.Equal(1, win.AdminViewModel.Notifications.Count(n => n.EventType == NotificationEventTypes.SoftwareUpdate && n.Message.Contains("9.9.2")));

                        // Clarifications check 1: Navigating pages must NOT clear ApplicationUpdateBanner
                        win.NavigateToSection(AdminNavSection.Devices);
                        win.NavigateToSection(AdminNavSection.Overview);
                        Assert.Equal(Visibility.Visible, win.ApplicationUpdateBanner.Visibility);

                        // Repeated check must NOT duplicate notification entry
                        win.CheckUpdatesButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        await MultiEndpointTestHelpers.WaitUntilAsync(
                            () => win.CheckUpdatesButton.IsEnabled && win.ApplyUpdateButton.IsEnabled,
                            TimeSpan.FromSeconds(10),
                            "Manual CheckUpdatesButton did not finish.");
                        Assert.Equal(1, win.AdminViewModel.Notifications.Count(n => n.EventType == NotificationEventTypes.SoftwareUpdate && n.Message.Contains("9.9.2")));

                        // Clicking Later dismisses temporary banner, remembers 9.9.2, and leaves permanent notification untouched
                        win.BannerUpdateLaterButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        Assert.Equal(Visibility.Collapsed, win.ApplicationUpdateBanner.Visibility);
                        Assert.Equal("9.9.2", cfgStore.Load().DismissedUpdateVersion);
                        Assert.Equal(1, win.AdminViewModel.Notifications.Count(n => n.EventType == NotificationEventTypes.SoftwareUpdate && n.Message.Contains("9.9.2")));

                        // Re-checking same version keeps banner hidden, while a newer version 9.9.3 shows banner again
                        Assert.False(MainWindow.ShouldShowUpdateBannerForVersion("9.9.2", MainWindow.GetCurrentAppVersion(), "9.9.2"));
                        feedVersion = "9.9.3";
                        feedSha = new string('f', 64); // invalid SHA so Update Now error recovery is tested
                        win.CheckUpdatesButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        await MultiEndpointTestHelpers.WaitUntilAsync(
                            () => win.CheckUpdatesButton.IsEnabled && win.ApplicationUpdateBanner.Visibility == Visibility.Visible,
                            TimeSpan.FromSeconds(10),
                            "Newer version 9.9.3 did not re-show banner.");

                        // Clicking Update banner button dismisses temporary banner and navigates to Settings -> Software Updates
                        win.BannerUpdateNowButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        Assert.Equal(Visibility.Collapsed, win.ApplicationUpdateBanner.Visibility);
                        Assert.Equal(AdminNavSection.Settings, win.AdminViewModel.CurrentSection);
                        Assert.Equal(Visibility.Visible, win.SettingsView.Visibility);

                        // Clicking Update Now with tampered SHA fails cleanly and resets ApplyUpdateButton / _updateApplyInProgress (allowing immediate retry)
                        win.ApplyUpdateButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        await MultiEndpointTestHelpers.WaitUntilAsync(
                            () => win.ApplyUpdateButton.IsEnabled && win.UpdateStatusText.Text.Contains("SHA-256 mismatch", StringComparison.OrdinalIgnoreCase),
                            TimeSpan.FromSeconds(10),
                            "Failed Update Now did not recover cleanly or report SHA-256 error.");

                        // Retryable immediately after failure (proves _updateApplyInProgress was reset)
                        Assert.True(win.CheckUpdatesButton.IsEnabled);
                        Assert.True(win.ApplyUpdateButton.IsEnabled);
                    }
                    finally
                    {
                        win.Close();
                        if (Directory.Exists(cfgDir)) try { Directory.Delete(cfgDir, recursive: true); } catch { }
                    }
                });
            }
            finally
            {
                feedCts.Cancel();
                feedListener.Stop();
                await Task.WhenAny(feedTask, Task.Delay(1000));
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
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
