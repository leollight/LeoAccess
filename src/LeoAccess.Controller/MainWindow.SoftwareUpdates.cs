using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.AspNetCore.SignalR.Client;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Credits;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Diagnostics;
using LeoAccess.Contracts.EmailNotifications;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Notifications;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Contracts.Updates;
using LeoAccess.Controller.Dialogs;
using LeoAccess.Controller.Controls;
using LeoAccess.Controller.Rendering;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;
using LeoAccess.Media;
using LeoAccess.Media.Input;
using LeoAccess.Media.WebRtc;
using LeoAccess.Security;
using LeoAccess.Windows;


namespace LeoAccess.Controller;

public partial class MainWindow
{
    private static readonly HttpClient SharedUpdateHttpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private ReleaseUpdateService.StagedUpdateResult? _stagedUpdate;

    private const string StagedControllerExecutableName = "LeoAccess.Controller.exe";

    /// <summary>
    /// Rehydrates a verified download that was staged before the last Controller exit.
    /// "Restart Later" must never force a second download.
    /// </summary>
    private bool TryRestoreStagedUpdateFromConfig(out ReleaseUpdateService.StagedUpdateResult staged, out ReleaseManifestDto manifest)
    {
        staged = null!;
        manifest = null!;
        var cfg = _configStore.Load();
        if (string.IsNullOrWhiteSpace(cfg.StagedUpdateVersion)
            || string.IsNullOrWhiteSpace(cfg.StagedUpdateSha256)
            || string.IsNullOrWhiteSpace(cfg.StagedPayloadDirectory)
            || string.IsNullOrWhiteSpace(cfg.StagedRootDirectory))
            return false;

        var payloadDir = cfg.StagedPayloadDirectory.Trim();
        var rootDir = cfg.StagedRootDirectory.Trim();
        var exe = Path.Combine(payloadDir, StagedControllerExecutableName);
        if (!File.Exists(exe) || !Directory.Exists(rootDir))
        {
            ClearStagedUpdateConfig(deleteFiles: false);
            return false;
        }

        manifest = new ReleaseManifestDto(
            Product: "LEO ACCESS",
            Version: cfg.StagedUpdateVersion.Trim(),
            MinimumOsBuild: string.Empty,
            DownloadUrl: string.Empty,
            Sha256: cfg.StagedUpdateSha256.Trim(),
            ExpectedBytes: 0,
            ReleaseNotes: string.Empty,
            RequireAuthenticodeSignature: false,
            PublishedAtUtc: DateTimeOffset.UtcNow);
        staged = new ReleaseUpdateService.StagedUpdateResult(
            Success: true,
            Message: $"Version {manifest.Version} is downloaded and ready to install.",
            PayloadDirectory: payloadDir,
            StagingRoot: rootDir,
            Manifest: manifest);
        return true;
    }

    private void PersistStagedUpdate(ReleaseUpdateService.StagedUpdateResult staged)
    {
        if (!staged.Success
            || string.IsNullOrWhiteSpace(staged.PayloadDirectory)
            || string.IsNullOrWhiteSpace(staged.StagingRoot)
            || staged.Manifest is null)
            return;

        var cfg = _configStore.Load();
        cfg.StagedUpdateVersion = staged.Manifest.Version;
        cfg.StagedUpdateSha256 = staged.Manifest.Sha256;
        cfg.StagedPayloadDirectory = staged.PayloadDirectory;
        cfg.StagedRootDirectory = staged.StagingRoot;
        _configStore.Save(cfg);
    }

    private void ClearStagedUpdateConfig(bool deleteFiles)
    {
        var cfg = _configStore.Load();
        if (deleteFiles && !string.IsNullOrWhiteSpace(cfg.StagedRootDirectory))
        {
            try
            {
                if (Directory.Exists(cfg.StagedRootDirectory))
                    Directory.Delete(cfg.StagedRootDirectory, recursive: true);
            }
            catch
            {
                // A locked temp folder is harmless; the updater retries cleanup.
            }
        }

        cfg.StagedUpdateVersion = null;
        cfg.StagedUpdateSha256 = null;
        cfg.StagedPayloadDirectory = null;
        cfg.StagedRootDirectory = null;
        _configStore.Save(cfg);
        _stagedUpdate = null;
    }

    private bool StagedUpdateMatches(ReleaseManifestDto manifest)
    {
        if (_stagedUpdate is not { Success: true } staged
            || staged.Manifest is null
            || string.IsNullOrWhiteSpace(staged.PayloadDirectory))
            return false;
        return string.Equals(staged.Manifest.Version?.Trim(), manifest.Version?.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(staged.Manifest.Sha256?.Trim(), manifest.Sha256?.Trim(), StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(staged.PayloadDirectory, StagedControllerExecutableName));
    }

    private void RestoreStagedUpdateState()
    {
        if (_stagedUpdate is not null)
            return;
        if (TryRestoreStagedUpdateFromConfig(out var staged, out var manifest))
        {
            _stagedUpdate = staged;
            _pendingUpdateManifest ??= manifest;
        }
    }

    internal void InitializePersistedUpdateState()
    {
        var cfg = _configStore.Load();
        if (!string.IsNullOrWhiteSpace(cfg.StagedUpdateVersion)
            && ReleaseVersionComparer.Compare(cfg.StagedUpdateVersion, GetCurrentAppVersion()) <= 0)
        {
            // The restart already applied this payload. Clear the stale reference before
            // it can masquerade as a pending update.
            ClearStagedUpdateConfig(deleteFiles: true);
        }

        RestoreStagedUpdateState();
        UpdateApplyButtonPresentation();
    }

    internal void ShowPostUpdateConfirmation(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return;

        // Keep the "updated successfully" confirmation visible long enough to read.
        _lastActivityToastText = null;
        _activityToastTimer?.Stop();
        SetActivityStatus($"App updated successfully to v{version.Trim()} and is up to date.");
        if (_activityToastTimer is not null)
        {
            _activityToastTimer.Stop();
            _activityToastTimer.Interval = TimeSpan.FromSeconds(7);
            _activityToastTimer.Start();
        }
    }

    private void UpdateApplyButtonPresentation()
    {
        if (ApplyUpdateButton is null)
            return;
        var stagedReady = _pendingUpdateManifest is not null && StagedUpdateMatches(_pendingUpdateManifest);
        ApplyUpdateButton.Content = stagedReady ? "Restart to Update" : "Download Update";
    }

    private void ShowStagedUpdateReady(ReleaseManifestDto manifest)
    {
        _pendingUpdateManifest = manifest;
        SetApplyUpdateAvailability(true);
        UpdateApplyButtonPresentation();
        UpdateProgressBar.Value = 100;
        UpdateStatusText.Text = $"Update v{manifest.Version} is downloaded and ready. Restart to apply.";
        UpdateReleaseNotesText.Text = manifest.ReleaseNotes ?? string.Empty;
    }

    private void StartPeriodicUpdateChecks()
    {
        if (_updatePollTimer is null)
        {
            _updatePollTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMinutes(15)
            };
            _updatePollTimer.Tick += async (_, _) => await CheckForUpdatesOnStartupAsync();
        }
        _updatePollTimer.Start();
    }

    private string? ResolveEffectiveUpdateFeedUrl(string? explicitUrl = null)
    {
        var trimmedExplicit = explicitUrl?.Trim();
        if (!string.IsNullOrWhiteSpace(trimmedExplicit))
            return trimmedExplicit;

        var cfg = _configStore.Load();
        if (!string.IsNullOrWhiteSpace(cfg.UpdateManifestUrl))
            return cfg.UpdateManifestUrl.Trim();

        if (!string.IsNullOrWhiteSpace(cfg.BackendBaseUrl)
            && Uri.TryCreate(cfg.BackendBaseUrl.Trim(), UriKind.Absolute, out var backendUri)
            && (backendUri.Scheme == Uri.UriSchemeHttps || backendUri.Scheme == Uri.UriSchemeHttp))
        {
            return $"{cfg.BackendBaseUrl.Trim().TrimEnd('/')}/api/updates/latest";
        }

        return null;
    }

    private static bool IsLoopbackUrl(string? rawUrl) =>
        Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsed) && parsed.IsLoopback;

    internal static bool ShouldShowUpdateBannerForVersion(
        string? latestVersion,
        string? currentVersion,
        string? dismissedVersion)
    {
        if (string.IsNullOrWhiteSpace(latestVersion) || string.IsNullOrWhiteSpace(currentVersion))
            return false;

        if (ReleaseVersionComparer.Compare(latestVersion, currentVersion) <= 0)
            return false;

        if (!string.IsNullOrWhiteSpace(dismissedVersion)
            && ReleaseVersionComparer.Compare(latestVersion, dismissedVersion) <= 0)
        {
            return false;
        }

        return true;
    }

    private void ShowApplicationUpdateBanner(ReleaseManifestDto manifest)
    {
        _availableBannerVersion = manifest.Version;
        var size = manifest.ExpectedBytes > 0
            ? $" \u00B7 {FormatStorageBytes(manifest.ExpectedBytes)}"
            : string.Empty;
        ApplicationUpdateBannerDetailText.Text = $"Version {manifest.Version}{size}";
        ApplicationUpdateBanner.Visibility = Visibility.Visible;
    }

    private void HideApplicationUpdateBanner()
    {
        _availableBannerVersion = null;
        if (ApplicationUpdateBanner is not null)
            ApplicationUpdateBanner.Visibility = Visibility.Collapsed;
    }

    private void SetApplyUpdateAvailability(bool available)
    {
        if (ApplyUpdateButton is null)
            return;
        ApplyUpdateButton.IsEnabled = available;
        ApplyUpdateButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
    }

    internal async Task HandleDiscoveredReleaseUpdateAsync(UpdateCheckResult check, bool isBackgroundCheck)
    {
        var currentVersion = GetCurrentAppVersion();
        if (!check.UpdateAvailable || check.Manifest is null || string.IsNullOrWhiteSpace(check.LatestVersion)
            || ReleaseVersionComparer.Compare(check.LatestVersion, currentVersion) <= 0)
        {
            if (_stagedUpdate is not null
                && (string.IsNullOrWhiteSpace(check.LatestVersion)
                    || ReleaseVersionComparer.Compare(check.LatestVersion, currentVersion) <= 0))
            {
                ClearStagedUpdateConfig(deleteFiles: true);
            }
            _pendingUpdateManifest = null;
            if (!isBackgroundCheck)
            {
                SetApplyUpdateAvailability(false);
                UpdateProgressBar.Value = 0;
                ShowLatestVersionNotice(currentVersion);
            }
            HideApplicationUpdateBanner();
            return;
        }

        RestoreStagedUpdateState();
        var stagedMatches = StagedUpdateMatches(check.Manifest);
        if (!stagedMatches && _stagedUpdate is not null)
            ClearStagedUpdateConfig(deleteFiles: true);

        _pendingUpdateManifest = check.Manifest;
        SetApplyUpdateAvailability(true);
        if (stagedMatches)
        {
            ShowStagedUpdateReady(check.Manifest);
        }
        else
        {
            UpdateApplyButtonPresentation();
            UpdateStatusText.Text = $"Update available: v{check.Manifest.Version} (installed: v{currentVersion}). Click Download Update to install.";
            UpdateReleaseNotesText.Text = check.Manifest.ReleaseNotes ?? string.Empty;
            if (!isBackgroundCheck)
                UpdateProgressBar.Value = 0;
        }

        if (_adminVm.IsSignedIn && _recordedUpdateNotificationVersions.Add(check.LatestVersion))
        {
            try
            {
                await _adminVm.CreateSoftwareUpdateNotificationAsync(
                    check.LatestVersion,
                    check.Manifest.ReleaseNotes);
            }
            catch
            {
                // Keep discovery usable even if notification persistence fails transiently; allow retry next check.
                _recordedUpdateNotificationVersions.Remove(check.LatestVersion);
            }
        }

        var cfg = _configStore.Load();
        if (ShouldShowUpdateBannerForVersion(check.LatestVersion, currentVersion, cfg.DismissedUpdateVersion))
        {
            ShowApplicationUpdateBanner(check.Manifest);
        }
        else if (!string.Equals(_availableBannerVersion, check.LatestVersion, StringComparison.OrdinalIgnoreCase))
        {
            HideApplicationUpdateBanner();
        }
    }

    private void BannerUpdateNowButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => BannerUpdateNowButton_ClickCoreAsync(sender, e), "BannerUpdateNowButton_Click");

    private async Task BannerUpdateNowButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        NavigateToSoftwareUpdates(checkIfMissing: false);
        await Dispatcher.Yield(DispatcherPriority.Background);
        if (_pendingUpdateManifest is not null && !_updateApplyInProgress)
            ApplyUpdateButton_Click(ApplyUpdateButton, new RoutedEventArgs());
    }

    private void BannerUpdateLaterButton_Click(object sender, RoutedEventArgs e)
    {
        var version = _availableBannerVersion ?? _pendingUpdateManifest?.Version;
        if (!string.IsNullOrWhiteSpace(version))
        {
            var cfg = _configStore.Load();
            cfg.DismissedUpdateVersion = version.Trim();
            _configStore.Save(cfg);
        }
        HideApplicationUpdateBanner();
    }

    internal void NavigateToSoftwareUpdates(bool checkIfMissing = true)
    {
        HideApplicationUpdateBanner();
        NavigateToSection(AdminNavSection.Settings);
        Dispatcher.BeginInvoke(() => SoftwareUpdatesCard?.BringIntoView(), DispatcherPriority.Background);
        RestoreStagedUpdateState();
        if (checkIfMissing && !_updateCheckInProgress && !_updateApplyInProgress)
            _ = CheckUpdatesAsync(explicitUrl: UpdateFeedUrlBox.Text);
        else if (_pendingUpdateManifest is not null)
        {
            SetApplyUpdateAvailability(true); ApplyUpdateButton.IsEnabled = !_updateApplyInProgress;
            if (StagedUpdateMatches(_pendingUpdateManifest))
            {
                ShowStagedUpdateReady(_pendingUpdateManifest);
            }
            else
            {
                UpdateApplyButtonPresentation();
                UpdateStatusText.Text = $"Update available: v{_pendingUpdateManifest.Version}. Click Download Update to install.";
                UpdateReleaseNotesText.Text = _pendingUpdateManifest.ReleaseNotes ?? string.Empty;
            }
        }
    }

    private async Task CheckForUpdatesOnStartupAsync()
    {
        if (!_adminVm.IsSignedIn || _updateCheckInProgress || _updateApplyInProgress)
            return;

        var feedUrl = ResolveEffectiveUpdateFeedUrl();
        if (string.IsNullOrWhiteSpace(feedUrl))
            return;

        try
        {
            var http = SharedUpdateHttpClient;
            var service = new ReleaseUpdateService(http, allowInsecureLoopbackForTesting: IsLoopbackUrl(feedUrl));
            using var checkCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var check = await service.CheckForUpdateAsync(feedUrl, GetCurrentAppVersion(), checkCts.Token);
            await HandleDiscoveredReleaseUpdateAsync(check, isBackgroundCheck: true);
        }
        catch
        {
            // Startup and background checks are best-effort; Settings -> Check for Updates reports precise errors.
        }
    }

    private void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => CheckUpdatesAsync(explicitUrl: UpdateFeedUrlBox.Text), "CheckUpdates");

    private async Task CheckUpdatesAsync(string? explicitUrl)
    {
        if (_updateCheckInProgress || _updateApplyInProgress)
            return;
        _updateCheckInProgress = true;
        RestoreStagedUpdateState();

        var trimmedBox = explicitUrl?.Trim() ?? string.Empty;
        var cfg = _configStore.Load();
        cfg.UpdateManifestUrl = trimmedBox;
        _configStore.Save(cfg);

        var url = ResolveEffectiveUpdateFeedUrl(trimmedBox) ?? string.Empty;

        CheckUpdatesButton.IsEnabled = false;
        CheckUpdatesButton.Style = (Style)FindResource("PrimaryButtonStyle");
        SetApplyUpdateAvailability(false);
        UpdateProgressBar.Value = 0;
        _updateStatusClearTimer?.Stop();
        UpdateStatusText.Text = "Checking for updates...";

        try
        {
            var http = SharedUpdateHttpClient;
            var service = new ReleaseUpdateService(http, allowInsecureLoopbackForTesting: IsLoopbackUrl(url));
            using var checkCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var check = await service.CheckForUpdateAsync(url, GetCurrentAppVersion(), checkCts.Token);
            var currentVersion = GetCurrentAppVersion();

            if (!check.UpdateAvailable)
            {
                if (_stagedUpdate is not null
                    && (string.IsNullOrWhiteSpace(check.LatestVersion)
                        || ReleaseVersionComparer.Compare(check.LatestVersion, currentVersion) <= 0))
                {
                    ClearStagedUpdateConfig(deleteFiles: true);
                }
                _pendingUpdateManifest = null;
                SetApplyUpdateAvailability(false);
                UpdateApplyButtonPresentation();
                UpdateProgressBar.Value = 0;
                if (!string.IsNullOrWhiteSpace(check.LatestVersion)
                    && ReleaseVersionComparer.Compare(currentVersion, check.LatestVersion) >= 0)
                {
                    ShowLatestVersionNotice(currentVersion);
                }
                else
                {
                    UpdateStatusText.Text = check.UserMessage;
                    UpdateReleaseNotesText.Text = check.Manifest?.ReleaseNotes ?? string.Empty;
                }
                HideApplicationUpdateBanner();
            }
            else
            {
                await HandleDiscoveredReleaseUpdateAsync(check, isBackgroundCheck: false);
            }
        }
        catch (Exception ex)
        {
            UpdateProgressBar.Value = 0;
            var friendly = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            UpdateStatusText.Text = friendly;
            UpdateReleaseNotesText.Text = string.Empty;
            ShowTemporaryGlobalError(friendly);
        }
        finally
        {
            CheckUpdatesButton.IsEnabled = true;
            CheckUpdatesButton.Style = (Style)FindResource("SecondaryButtonStyle");
            SetApplyUpdateAvailability(_pendingUpdateManifest is not null);
            UpdateApplyButtonPresentation();
            ApplyUpdateButton.Style = (Style)FindResource("SecondaryButtonStyle");
            _updateCheckInProgress = false;
        }
    }

    private void ShowLatestVersionNotice(string version)
    {
        UpdateReleaseNotesText.Text = string.Empty;
        UpdateStatusText.Text = $"Up to date (v{version}). You are running the latest version of Leo Access.";
        _updateStatusClearTimer?.Stop();
        _updateStatusClearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _updateStatusClearTimer.Tick += (_, _) =>
        {
            _updateStatusClearTimer?.Stop();
            UpdateStatusText.Text = string.Empty;
        };
        _updateStatusClearTimer.Start();
    }

    private void ApplyUpdateButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => ApplyUpdateButton_ClickCoreAsync(sender, e), "ApplyUpdateButton_Click");

    private async Task ApplyUpdateButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (_updateApplyInProgress || _updateCheckInProgress)
            return;

        RestoreStagedUpdateState();
        if (_pendingUpdateManifest is null)
            return;

        if (_stagedUpdate is { Success: true } stagedReady && StagedUpdateMatches(_pendingUpdateManifest))
        {
            ShowStagedUpdateReady(_pendingUpdateManifest);
            if (RestartUpdateDialog.Show(this, _pendingUpdateManifest.Version))
                ApplyStagedUpdateAndShutdown(stagedReady, _pendingUpdateManifest.Version);
            return;
        }

        _updateApplyInProgress = true;
        CheckUpdatesButton.IsEnabled = false;
        SetApplyUpdateAvailability(false);
        ApplyUpdateButton.Style = (Style)FindResource("PrimaryButtonStyle");
        UpdateProgressBar.Value = 0;
        UpdateStatusText.Text = $"Downloading Leo Access {_pendingUpdateManifest.Version} (0%)...";

        try
        {
            var allowLoopback = IsLoopbackUrl(_pendingUpdateManifest.DownloadUrl);
            var http = SharedUpdateHttpClient;
            var service = new ReleaseUpdateService(http, allowInsecureLoopbackForTesting: allowLoopback);
            var progress = new Progress<UpdateProgressInfo>(p =>
            {
                UpdateProgressBar.Value = Math.Clamp(p.PercentComplete, 0, 100);
                UpdateStatusText.Text = p.PlainEnglishMessage;
            });

            var targetDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            using var downloadCts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            var staged = await service.DownloadAndStageUpdateAsync(
                _pendingUpdateManifest,
                "LeoAccess.Controller.exe",
                progress,
                downloadCts.Token);

            if (!staged.Success || string.IsNullOrWhiteSpace(staged.PayloadDirectory) || string.IsNullOrWhiteSpace(staged.StagingRoot))
            {
                UpdateProgressBar.Value = 0;
                UpdateStatusText.Text = staged.Message;
                ShowTemporaryGlobalError(staged.Message);
                return;
            }

            _stagedUpdate = staged;
            PersistStagedUpdate(staged);
            ShowStagedUpdateReady(_pendingUpdateManifest);
            if (RestartUpdateDialog.Show(this, _pendingUpdateManifest.Version))
                ApplyStagedUpdateAndShutdown(staged, _pendingUpdateManifest.Version);
        }
        catch (Exception ex)
        {
            UpdateProgressBar.Value = 0;
            var friendly = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            UpdateStatusText.Text = friendly;
            ShowTemporaryGlobalError(friendly);
        }
        finally
        {
            _updateApplyInProgress = false;
            CheckUpdatesButton.IsEnabled = true;
            CheckUpdatesButton.Style = (Style)FindResource("SecondaryButtonStyle");
            SetApplyUpdateAvailability(_pendingUpdateManifest is not null);
            UpdateApplyButtonPresentation();
            ApplyUpdateButton.Style = (Style)FindResource("SecondaryButtonStyle");
        }
    }

    private void ApplyStagedUpdateAndShutdown(ReleaseUpdateService.StagedUpdateResult staged, string version)
    {
        var targetDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        UpdateStatusText.Text = $"Installing v{version} and restarting Leo Access...";
        UpdateLauncher.Launch(
            staged.PayloadDirectory!,
            staged.StagingRoot!,
            targetDir,
            "LeoAccess.Controller.exe",
            Environment.ProcessId,
            version);
        SetActivityStatus($"Installing v{version}. Leo Access will restart now.");
        Application.Current.Shutdown();
    }

    private Task EnsureEmailDesignerAsync()
    {
        if (_emailDesignerReady)
            return Task.CompletedTask;

        if (_emailDesignerInitTask is { IsCompleted: false } inFlight)
            return inFlight;

        _emailDesignerInitTask = EnsureEmailDesignerCoreAsync();
        return _emailDesignerInitTask;
    }

}
