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

        _pendingUpdateManifest = check.Manifest;
        SetApplyUpdateAvailability(true);
        UpdateStatusText.Text = $"Update available: v{check.Manifest.Version} (installed: v{currentVersion}). Click Update Now to install.";
        UpdateReleaseNotesText.Text = check.Manifest.ReleaseNotes ?? string.Empty;
        if (!isBackgroundCheck)
            UpdateProgressBar.Value = 0;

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
        if (checkIfMissing && _pendingUpdateManifest is null && !_updateCheckInProgress && !_updateApplyInProgress)
            _ = CheckUpdatesAsync(explicitUrl: UpdateFeedUrlBox.Text);
        else if (_pendingUpdateManifest is not null)
        {
            SetApplyUpdateAvailability(true); ApplyUpdateButton.IsEnabled = !_updateApplyInProgress;
            UpdateStatusText.Text = $"Update available: v{_pendingUpdateManifest.Version}. Click Update Now to install.";
            UpdateReleaseNotesText.Text = _pendingUpdateManifest.ReleaseNotes ?? string.Empty;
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
                _pendingUpdateManifest = null;
                SetApplyUpdateAvailability(false);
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
        if (_updateApplyInProgress || _updateCheckInProgress || _pendingUpdateManifest is null)
            return;

        if (_stagedUpdate is { Success: true } stagedReady
            && string.Equals(
                stagedReady.Manifest?.Version,
                _pendingUpdateManifest.Version,
                StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(stagedReady.PayloadDirectory))
        {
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
            UpdateProgressBar.Value = 100;
            UpdateStatusText.Text = $"Update {_pendingUpdateManifest.Version} downloaded. Restart to apply.";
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
