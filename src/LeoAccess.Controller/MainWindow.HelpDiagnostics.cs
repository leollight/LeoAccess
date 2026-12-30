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
    private void RunHelpDiagnosticsButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(ExecuteDiagnosticsRunAsync, "RunHelpDiagnostics");

    internal async Task ExecuteDiagnosticsRunAsync()
    {
        if (_activeDiagnosticsRunId.HasValue || _localDiagnosticsRunning)
            return;

        _localDiagnosticsRunning = true;
        RunHelpDiagnosticsButton.IsEnabled = false;
        CancelHelpDiagnosticsButton.Visibility = Visibility.Visible;
        HelpDiagnosticsProgressBar.Visibility = Visibility.Visible;
        HelpDiagnosticsProgressBar.IsIndeterminate = false;
        HelpDiagnosticsProgressBar.Value = 5;
        HelpDiagnosticsProgressText.Text = "Starting comprehensive client + backend diagnostics (Areas A-H)…";

        _diagnosticsPollCts?.Cancel();
        _diagnosticsPollCts = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = _diagnosticsPollCts.Token;

        DiagnosticRunDto? backendRun = null;
        try
        {
            if (_sessionClient.IsSignedIn && _adminVm.IsAdmin)
            {
                try
                {
                    HelpDiagnosticsProgressBar.Value = 10;
                    HelpDiagnosticsProgressText.Text = "Running server-side service health diagnostics…";
                    var started = await _sessionClient.StartDiagnosticsRunAsync(ct);
                    _activeDiagnosticsRunId = started.RunId;
                    _latestDiagnosticsRun = started;
                    RenderDiagnosticsRunToHelpUi(started);

                    while (started.Status == DiagnosticRunStatus.Running && !ct.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(450), ct);
                        started = await _sessionClient.GetDiagnosticsRunAsync(started.RunId, ct);
                        _latestDiagnosticsRun = started;
                        RenderDiagnosticsRunToHelpUi(started);
                    }

                    backendRun = started;
                    await _adminVm.RefreshLiveStatusAsync(CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception backendEx)
                {
                    DiagnosticLogBuffer.RecordError("Diagnostics.Backend", backendEx.Message, backendEx);
                }
            }

            var progress = new Progress<(int Percent, string Status)>(p =>
            {
                HelpDiagnosticsProgressBar.Value = Math.Clamp(Math.Max((int)HelpDiagnosticsProgressBar.Value, p.Percent), 0, 100);
                HelpDiagnosticsProgressText.Text = p.Status;
            });

            var ctx = BuildDiagnosticsContext();
            var bundle = await ControllerDiagnosticsCollector.CollectAsync(ctx, backendRun, progress, ct);
            _latestDiagnosticsBundle = bundle;

            HelpDiagnosticsOutputBox.Text = ControllerDiagnosticsCollector.FormatReadableText(bundle);
            HelpDiagnosticsProgressBar.Value = 100;

            var failedCount = bundle.ClientChecks.Count(c => c.Status == ComprehensiveDiagStatus.Failed) + (backendRun?.FailedCount ?? 0);
            var warnCount = bundle.ClientChecks.Count(c => c.Status == ComprehensiveDiagStatus.Warning) + (backendRun?.WarningCount ?? 0);
            var passedCount = bundle.ClientChecks.Count(c => c.Status == ComprehensiveDiagStatus.Passed) + (backendRun?.PassedCount ?? 0);
            var notTestedCount = bundle.ClientChecks.Count(c => c.Status == ComprehensiveDiagStatus.NotTested);

            HelpDiagnosticsProgressText.Text =
                $"Diagnostics complete (Run {bundle.CorrelationRunId:N}): {passedCount} passed, {warnCount} warnings, {failedCount} failed, {notTestedCount} not tested.";
            SetActivityStatus(HelpDiagnosticsProgressText.Text);
        }
        catch (OperationCanceledException)
        {
            HelpDiagnosticsProgressText.Text = "Diagnostics run was cancelled or timed out.";
            SetActivityStatus("Diagnostics run stopped.");
        }
        catch (Exception ex)
        {
            DiagnosticLogBuffer.RecordError("Diagnostics.Runner", ex.Message, ex);
            var friendly = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            HelpDiagnosticsProgressText.Text = $"Diagnostics could not run: {friendly}";
            HelpDiagnosticsOutputBox.Text =
                $"Diagnostics failed: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}\n\n" +
                _adminVm.BuildRedactedDiagnosticsReport(GetCurrentAppVersion());
            SetActivityStatus(friendly);
        }
        finally
        {
            _localDiagnosticsRunning = false;
            _activeDiagnosticsRunId = null;
            CancelHelpDiagnosticsButton.Visibility = Visibility.Collapsed;
            RunHelpDiagnosticsButton.IsEnabled = true;
            if (HelpDiagnosticsProgressBar.Value < 100 && _latestDiagnosticsRun?.Status != DiagnosticRunStatus.Running)
                HelpDiagnosticsProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private ControllerDiagnosticsContext BuildDiagnosticsContext()
    {
        var cfg = _configStore.Load();
        var dpi = VisualTreeHelper.GetDpi(this);
        var vpSize = ViewportBorder is null
            ? "0x0"
            : $"{ViewportBorder.ActualWidth:F0}x{ViewportBorder.ActualHeight:F0} (Video={_remoteVideoWidth}x{_remoteVideoHeight})";

        return new ControllerDiagnosticsContext
        {
            AppVersion = GetCurrentAppVersion(),
            Config = cfg,
            LiveBackendUrl = _sessionClient.BackendBaseUrl ?? cfg.BackendBaseUrl,
            IsSignedIn = _sessionClient.IsSignedIn,
            SignedInRole = _sessionClient.SignedInRole,
            SignedInAccountId = _sessionClient.SignedInAccountId,
            HubState = _sessionClient.HubState.ToString(),
            LastHubError = _sessionClient.LatestRecoveryProgress?.Detail,
            LiveStatus = _adminVm.LiveStatusSnapshot,
            ActiveSessionId = _activeSessionId,
            ActiveHost = _activeRemoteHost,
            ActiveSessionPermissions = _sessionClient.ActiveSessionPermissions,
            LoopbackSession = _loopbackSession,
            TestHostRunning = _testHostManager.IsAgentRunning,
            RemoteControlActive = _remoteControlActive,
            ControlMode = _controlMode,
            PrivacyScreenActive = _privacyScreenEnabled,
            ViewportSummary = vpSize,
            CameraLastStatus = _activeCameraWindow is { IsVisible: true } ? "Active live camera window open" : (_activeCameraCleanupTask is { IsCompleted: false } ? "Releasing camera hardware" : "Closed / idle"),
            LastCaptureDiag = _lastCaptureDiag,
            LastInputDiag = _lastInputDiag,
            WebRtcSnapshot = _sessionClient.ActiveWebRtcSession?.GetDiagnosticsSnapshot(),
            TotalDevices = _adminVm.TotalDevicesCount,
            OnlineDevices = _adminVm.OnlineDevicesCount,
            OfflineDevices = _adminVm.OfflineDevicesCount,
            PendingDevices = _adminVm.PendingDevicesCount,
            TotalUsers = _adminVm.AllUsers.Count,
            UpdateFeedUrl = ResolveEffectiveUpdateFeedUrl(),
            DetectedUpdateVersion = _pendingUpdateManifest?.Version ?? _availableBannerVersion,
            LastUpdateStatus = UpdateStatusText?.Text,
            DpiX = (int)Math.Round(dpi.PixelsPerInchX),
            DpiY = (int)Math.Round(dpi.PixelsPerInchY)
        };
    }



    private void CancelHelpDiagnosticsButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => CancelHelpDiagnosticsButton_ClickCoreAsync(sender, e), "CancelHelpDiagnosticsButton_Click");

    private async Task CancelHelpDiagnosticsButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {

        var runId = _activeDiagnosticsRunId;

        _diagnosticsPollCts?.Cancel();

        if (runId.HasValue && _sessionClient.IsSignedIn)

        {

            try

            {

                var cancelled = await _sessionClient.CancelDiagnosticsRunAsync(runId.Value);

                _latestDiagnosticsRun = cancelled;

                RenderDiagnosticsRunToHelpUi(cancelled);

            }

            catch

            {

                // Best-effort server cancel.

            }

        }

    }



    private void RenderDiagnosticsRunToHelpUi(DiagnosticRunDto run)

    {

        HelpDiagnosticsProgressBar.Visibility = Visibility.Visible;

        HelpDiagnosticsProgressBar.Value = Math.Clamp(run.ProgressPercent, 0, 100);

        HelpDiagnosticsProgressText.Text = run.Status == DiagnosticRunStatus.Running

            ? $"Running ({run.CompletedChecks}/{run.TotalChecks}): {run.CurrentCheckName ?? "Checking services "} ({run.ProgressPercent}%)"

            : $"{run.OverallSummary} — {run.PassedCount} passed, {run.WarningCount} warnings, {run.FailedCount} failed, {run.SkippedCount} skipped ({run.TotalDurationMs} ms)";



        var sb = new StringBuilder();

        sb.AppendLine($"Leo Access System Diagnostics ({run.Scope} Scope)");

        sb.AppendLine($"Run ID      : {run.RunId}");

        sb.AppendLine($"Status      : {run.Status}");

        sb.AppendLine($"Started UTC : {DisplayTime.Format(run.StartedAtUtc)}");

        if (run.CompletedAtUtc.HasValue)

            sb.AppendLine($"Completed   : {DisplayTime.Format(run.CompletedAtUtc.Value)} ({run.TotalDurationMs} ms)");

        sb.AppendLine($"Summary     : {run.OverallSummary}");

        sb.AppendLine(new string('-', 72));

        foreach (var c in run.Checks)

        {

            var dur = c.DurationMs.HasValue ? $"{c.DurationMs} ms" : "pending";

            sb.AppendLine($"[{c.Status.ToString().ToUpperInvariant()}] {c.Name} ({c.AffectedService}) — {dur}");

            sb.AppendLine($"  {c.Summary}");

            if (!string.IsNullOrWhiteSpace(c.Detail))

                sb.AppendLine($"  Detail: {AuditSecretRedactor.Sanitize(c.Detail)}");

            if (!string.IsNullOrWhiteSpace(c.Remediation))

                sb.AppendLine($"  Action: {c.Remediation}");

        }

        sb.AppendLine(new string('-', 72));

        sb.AppendLine(_adminVm.BuildRedactedDiagnosticsReport(GetCurrentAppVersion()));



        HelpDiagnosticsOutputBox.Text = AuditSecretRedactor.Sanitize(sb.ToString());

    }



    private void CopyHelpDiagnosticsButton_Click(object sender, RoutedEventArgs e)
    {
        var report = !string.IsNullOrWhiteSpace(HelpDiagnosticsOutputBox.Text)
            ? AuditSecretRedactor.Sanitize(HelpDiagnosticsOutputBox.Text)
            : _adminVm.BuildRedactedDiagnosticsReport(GetCurrentAppVersion());

        HelpDiagnosticsOutputBox.Text = report;
        if (sender is Button button)
            CopyTextWithFeedback(button, report);
        else
            CopyTextWithFeedback(CopyHelpDiagnosticsButton, report);
    }

    private void ExportHelpDiagnosticsButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => ExportHelpDiagnosticsButton_ClickCoreAsync(sender, e), "ExportHelpDiagnosticsButton_Click");

    private async Task ExportHelpDiagnosticsButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        try
        {
            var bundle = _latestDiagnosticsBundle
                ?? await ControllerDiagnosticsCollector.CollectAsync(BuildDiagnosticsContext(), _latestDiagnosticsRun);
            _latestDiagnosticsBundle = bundle;

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export Leo Access Diagnostic Report",
                FileName = $"leoaccess-diagnostics-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}",
                Filter = "Readable Diagnostic Report (*.txt)|*.txt|Structured JSON Diagnostics (*.json)|*.json"
            };
            if (dialog.ShowDialog(this) != true)
                return;

            var content = string.Equals(Path.GetExtension(dialog.FileName), ".json", StringComparison.OrdinalIgnoreCase)
                ? ControllerDiagnosticsCollector.SerializeJson(bundle)
                : ControllerDiagnosticsCollector.FormatReadableText(bundle);
            await File.WriteAllTextAsync(dialog.FileName, content);
            SetActivityStatus($"Diagnostic report exported to {dialog.FileName}.");
        }
        catch (Exception ex)
        {
            ShowTemporaryGlobalError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }



}
