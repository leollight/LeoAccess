using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Diagnostics;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Contracts.Updates;
using LeoAccess.Media.WebRtc;
using LeoAccess.Security;
using LeoAccess.Windows;
using Microsoft.Win32;

namespace LeoAccess.Controller.Services;

public enum ComprehensiveDiagStatus
{
    Passed,
    Warning,
    Failed,
    NotTested,
    NotAvailable
}

public sealed record DiagnosticLogEntry(
    DateTimeOffset TimestampUtc,
    string Level,
    string Source,
    string Message,
    string? ExceptionType = null,
    string? Details = null,
    string? CorrelationId = null);

public static class DiagnosticLogBuffer
{
    private const int MaxEntries = 200;
    private static readonly object Sync = new();
    private static readonly List<DiagnosticLogEntry> Entries = new(MaxEntries);

    public static void RecordInfo(string source, string message, string? correlationId = null) =>
        Add("Info", source, message, null, null, correlationId);

    public static void RecordWarning(string source, string message, string? details = null, string? correlationId = null) =>
        Add("Warning", source, message, null, details, correlationId);

    public static void RecordError(string source, string message, Exception? exception = null, string? correlationId = null)
    {
        var details = exception is null
            ? null
            : TrimStack(AuditSecretRedactor.Sanitize(exception.ToString()));
        Add("Error", source, message, exception?.GetType().Name, details, correlationId);
    }

    public static IReadOnlyList<DiagnosticLogEntry> Snapshot()
    {
        lock (Sync)
        {
            return Entries.OrderByDescending(e => e.TimestampUtc).ToList();
        }
    }

    private static void Add(
        string level,
        string source,
        string message,
        string? exceptionType,
        string? details,
        string? correlationId)
    {
        var sanitizedMessage = AuditSecretRedactor.Sanitize(message ?? string.Empty);
        if (string.IsNullOrWhiteSpace(sanitizedMessage))
            return;

        var entry = new DiagnosticLogEntry(
            DateTimeOffset.UtcNow,
            level,
            string.IsNullOrWhiteSpace(source) ? "Controller" : source.Trim(),
            sanitizedMessage,
            exceptionType,
            details is null ? null : AuditSecretRedactor.Sanitize(details),
            correlationId);

        lock (Sync)
        {
            if (Entries.Count >= MaxEntries)
                Entries.RemoveAt(0);
            Entries.Add(entry);
        }
    }

    private static string TrimStack(string value)
    {
        var lines = value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return lines.Length <= 8 ? value : string.Join(Environment.NewLine, lines.Take(8));
    }
}

public sealed record DiagnosticCheckItem(
    string Area,
    string Name,
    ComprehensiveDiagStatus Status,
    string Summary,
    string? Detail = null,
    string? Remediation = null,
    bool RequiresActiveHost = false);

public sealed record ControllerDiagnosticReportBundle(
    Guid CorrelationRunId,
    DateTimeOffset GeneratedAtUtc,
    string AppVersion,
    string BackendUrl,
    bool IsSignedIn,
    string? SignedInRole,
    Guid ControllerDeviceId,
    Guid? ActiveSessionId,
    Guid? ActiveHostDeviceId,
    IReadOnlyDictionary<string, object?> Sections,
    IReadOnlyList<DiagnosticCheckItem> ClientChecks,
    DiagnosticRunDto? BackendRun,
    IReadOnlyList<DiagnosticLogEntry> RecentLogs);

public sealed class ControllerDiagnosticsContext
{
    public required string AppVersion { get; init; }
    public required ControllerConfiguration Config { get; init; }
    public required string LiveBackendUrl { get; init; }
    public required bool IsSignedIn { get; init; }
    public string? SignedInRole { get; init; }
    public string? SignedInAccountId { get; init; }
    public required string HubState { get; init; }
    public string? LastHubError { get; init; }
    public LiveConnectionStatusSnapshot? LiveStatus { get; init; }
    public Guid? ActiveSessionId { get; init; }
    public DeviceDto? ActiveHost { get; init; }
    public DevicePermission ActiveSessionPermissions { get; init; }
    public bool LoopbackSession { get; init; }
    public bool TestHostRunning { get; init; }
    public bool RemoteControlActive { get; init; }
    public ControlMode ControlMode { get; init; }
    public bool PrivacyScreenActive { get; init; }
    public string ViewportSummary { get; init; } = "Unknown";
    public string? CameraLastStatus { get; init; }
    public CaptureDiagnosticsDto? LastCaptureDiag { get; init; }
    public RemoteInputDiagnosticsDto? LastInputDiag { get; init; }
    public ControllerMediaDiagnosticsSnapshot? WebRtcSnapshot { get; init; }
    public int TotalDevices { get; init; }
    public int OnlineDevices { get; init; }
    public int OfflineDevices { get; init; }
    public int PendingDevices { get; init; }
    public int TotalUsers { get; init; }
    public string? UpdateFeedUrl { get; init; }
    public string? DetectedUpdateVersion { get; init; }
    public string? LastUpdateStatus { get; init; }
    public int DpiX { get; init; } = 96;
    public int DpiY { get; init; } = 96;
}

public static class ControllerDiagnosticsCollector
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<ControllerDiagnosticReportBundle> CollectAsync(
        ControllerDiagnosticsContext ctx,
        DiagnosticRunDto? backendRun,
        IProgress<(int Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        var runId = backendRun?.RunId ?? Guid.NewGuid();
        var checks = new List<DiagnosticCheckItem>();

        progress?.Report((10, "Collecting application and OS hardware telemetry…"));
        var appInfo = CollectApplicationSection(ctx, checks);
        var osInfo = await Task.Run(() => CollectOsHardwareSection(ctx, checks), ct);

        progress?.Report((30, "Probing backend reachability, DNS, and STUN/TURN configuration…"));
        var connectivityInfo = await CollectConnectivitySectionAsync(ctx, checks, ct);

        progress?.Report((50, "Inspecting remote desktop, audio, and camera subsystems…"));
        var mediaInfo = await CollectMediaSectionAsync(ctx, checks, ct);

        progress?.Report((65, "Inspecting remote input and Host session correlation…"));
        var inputInfo = CollectRemoteInputSection(ctx, checks);
        var hostInfo = CollectHostAndSessionSection(ctx, checks);

        progress?.Report((80, "Checking software update feed and package manifest…"));
        var updateInfo = await CollectUpdatesSectionAsync(ctx, checks, ct);

        progress?.Report((90, "Consolidating redacted error logs and correlation events…"));
        var logs = DiagnosticLogBuffer.Snapshot();
        var errorCount = logs.Count(l => string.Equals(l.Level, "Error", StringComparison.OrdinalIgnoreCase));
        var warnCount = logs.Count(l => string.Equals(l.Level, "Warning", StringComparison.OrdinalIgnoreCase));
        checks.Add(new DiagnosticCheckItem(
            "H. Logs & Errors",
            "Controller Runtime Log Buffer",
            errorCount > 0 ? ComprehensiveDiagStatus.Warning : ComprehensiveDiagStatus.Passed,
            $"{logs.Count} buffered event(s): {errorCount} error(s), {warnCount} warning(s).",
            logs.Count > 0 ? $"Latest: [{logs[0].Level}] {logs[0].Source}: {logs[0].Message}" : "No runtime errors or warnings recorded.",
            errorCount > 0 ? "Review Section H below for full sanitized exception details." : null));

        var sections = new Dictionary<string, object?>
        {
            ["A_Application"] = appInfo,
            ["B_OperatingSystemAndComputer"] = osInfo,
            ["C_BackendAndConnectivity"] = connectivityInfo,
            ["D_RemoteDesktopAndMedia"] = mediaInfo,
            ["E_RemoteInput"] = inputInfo,
            ["F_HostAndSession"] = hostInfo,
            ["G_Updates"] = updateInfo,
            ["H_LogsSummary"] = new
            {
                TotalBufferedEvents = logs.Count,
                Errors = errorCount,
                Warnings = warnCount
            }
        };

        return new ControllerDiagnosticReportBundle(
            CorrelationRunId: runId,
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            AppVersion: ctx.AppVersion,
            BackendUrl: ctx.LiveBackendUrl,
            IsSignedIn: ctx.IsSignedIn,
            SignedInRole: ctx.SignedInRole,
            ControllerDeviceId: ctx.Config.ControllerDeviceId,
            ActiveSessionId: ctx.ActiveSessionId,
            ActiveHostDeviceId: ctx.ActiveHost?.Id,
            Sections: sections,
            ClientChecks: checks,
            BackendRun: backendRun,
            RecentLogs: logs);
    }

    private static object CollectApplicationSection(ControllerDiagnosticsContext ctx, List<DiagnosticCheckItem> checks)
    {
        var proc = Process.GetCurrentProcess();
        var uptime = DateTimeOffset.UtcNow - proc.StartTime.ToUniversalTime();
        var elevated = false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { }

        var infoVersion = typeof(ControllerDiagnosticsCollector).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? ctx.AppVersion;

        checks.Add(new DiagnosticCheckItem(
            "A. Application",
            "Controller Runtime & Process",
            ComprehensiveDiagStatus.Passed,
            $"Leo Access Controller v{ctx.AppVersion} (PID {proc.Id}, uptime {uptime:hh\\:mm\\:ss}).",
            $"WorkingSet={proc.WorkingSet64 / (1024 * 1024)} MB, Threads={proc.Threads.Count}, Elevated={elevated}, Mode={ctx.Config.LastControlMode}, PrivacyPref={ctx.Config.LastPrivacyScreenEnabled}, Shortcut={ctx.Config.ControlModeShortcut}, TestHostRunning={ctx.TestHostRunning}"));

        return new
        {
            AppVersion = ctx.AppVersion,
            InformationalVersion = infoVersion,
            ProcessId = proc.Id,
            ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            StartedAtUtc = proc.StartTime.ToUniversalTime(),
            UptimeSeconds = Math.Round(uptime.TotalSeconds, 1),
            WorkingSetMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1),
            ThreadCount = proc.Threads.Count,
            IsElevatedAdministrator = elevated,
            Preferences = new
            {
                Theme = ctx.Config.Theme,
                PreferredControlMode = ctx.Config.LastControlMode.ToString(),
                PreferredPrivacyScreen = ctx.Config.LastPrivacyScreenEnabled,
                ControlModeShortcut = ctx.Config.ControlModeShortcut,
                LoopbackTestHostRunning = ctx.TestHostRunning
            }
        };
    }

    private static object CollectOsHardwareSection(ControllerDiagnosticsContext ctx, List<DiagnosticCheckItem> checks)
    {
        string osProduct = Environment.OSVersion.VersionString;
        string displayVer = "Unknown";
        int ubr = 0;
        try
        {
            using var nt = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (nt is not null)
            {
                osProduct = nt.GetValue("ProductName")?.ToString() ?? osProduct;
                displayVer = nt.GetValue("DisplayVersion")?.ToString()
                    ?? nt.GetValue("ReleaseId")?.ToString()
                    ?? "Unknown";
                if (int.TryParse(nt.GetValue("UBR")?.ToString(), out var parsedUbr))
                    ubr = parsedUbr;
            }
        }
        catch { }

        string cpuName = "Unknown";
        try
        {
            using var cpuKey = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            cpuName = cpuKey?.GetValue("ProcessorNameString")?.ToString()?.Trim() ?? cpuName;
        }
        catch { }

        var (totalRamMb, availRamMb) = ReadMemoryStatusMb();
        var gpus = EnumerateGpuAdapters();
        var adapters = EnumerateNetworkAdapters();
        var compat = WindowsPlatformCompatibility.Assess();
        var scalePct = Math.Round(ctx.DpiX / 96.0 * 100.0);

        checks.Add(new DiagnosticCheckItem(
            "B. OS & Hardware",
            "Windows Build, CPU, RAM & GPU",
            compat.SupportsWindowsGraphicsCapture || compat.SupportsDxgiDesktopDuplication
                ? ComprehensiveDiagStatus.Passed
                : ComprehensiveDiagStatus.Warning,
            $"{osProduct} ({displayVer}, Build {Environment.OSVersion.Version.Build}.{ubr}) | {cpuName} ({Environment.ProcessorCount} threads) | RAM {availRamMb}/{totalRamMb} MB free",
            $"GPUs: {(gpus.Count == 0 ? "None detected" : string.Join("; ", gpus))} | DPI={ctx.DpiX}x{ctx.DpiY} ({scalePct}%) | WGC={compat.SupportsWindowsGraphicsCapture}, DXGI={compat.SupportsDxgiDesktopDuplication}"));

        return new
        {
            WindowsEdition = osProduct,
            DisplayVersion = displayVer,
            Build = $"{Environment.OSVersion.Version.Build}.{ubr}",
            OSArchitecture = RuntimeInformation.OSArchitecture.ToString(),
            Cpu = cpuName,
            LogicalCores = Environment.ProcessorCount,
            TotalRamMb = totalRamMb,
            AvailableRamMb = availRamMb,
            GpuAdapters = gpus,
            DpiX = ctx.DpiX,
            DpiY = ctx.DpiY,
            ScalePercent = scalePct,
            CaptureCapabilities = new
            {
                compat.SupportsWindowsGraphicsCapture,
                compat.SupportsDxgiDesktopDuplication,
                Notes = compat.UnavailableFeatures
            },
            NetworkAdapters = adapters
        };
    }

    private static async Task<object> CollectConnectivitySectionAsync(
        ControllerDiagnosticsContext ctx,
        List<DiagnosticCheckItem> checks,
        CancellationToken ct)
    {
        string? dnsStatus = null;
        string? resolvedIps = null;
        long? healthRttMs = null;
        int? healthHttpCode = null;
        string? healthError = null;
        var backendUrl = ctx.LiveBackendUrl;

        if (Uri.TryCreate(backendUrl, UriKind.Absolute, out var uri))
        {
            try
            {
                var ips = await Dns.GetHostAddressesAsync(uri.Host, ct);
                dnsStatus = ips.Length > 0 ? "Resolved" : "Empty";
                resolvedIps = string.Join(", ", ips.Take(4).Select(ip => AuditSecretRedactor.RedactIpAddresses(ip.ToString())));
            }
            catch (Exception ex)
            {
                dnsStatus = $"Failed ({AuditSecretRedactor.Sanitize(ex.Message)})";
            }

            var sw = Stopwatch.StartNew();
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                using var res = await http.GetAsync(new Uri(uri, "/health"), ct);
                sw.Stop();
                healthRttMs = sw.ElapsedMilliseconds;
                healthHttpCode = (int)res.StatusCode;
                if (!res.IsSuccessStatusCode)
                    healthError = $"HTTP {(int)res.StatusCode}";
            }
            catch (Exception ex)
            {
                sw.Stop();
                healthRttMs = sw.ElapsedMilliseconds;
                healthError = AuditSecretRedactor.Sanitize(ex.Message);
            }
        }
        else
        {
            dnsStatus = "Invalid Backend URL";
            healthError = "Backend URL is empty or invalid.";
        }

        checks.Add(new DiagnosticCheckItem(
            "C. Connectivity",
            "Backend API & DNS Reachability",
            healthHttpCode is >= 200 and < 300 ? ComprehensiveDiagStatus.Passed : ComprehensiveDiagStatus.Failed,
            healthHttpCode is >= 200 and < 300
                ? $"Backend /health returned HTTP {healthHttpCode} in {healthRttMs} ms (DNS: {dnsStatus})."
                : $"Backend probe failed: {healthError ?? "unreachable"} (DNS: {dnsStatus}).",
            $"Endpoint={backendUrl} | Resolved={resolvedIps ?? "n/a"} | AuthSignedIn={ctx.IsSignedIn} | Role={ctx.SignedInRole ?? "None"}"));

        checks.Add(new DiagnosticCheckItem(
            "C. Connectivity",
            "SignalR Real-Time Control Channel",
            string.Equals(ctx.HubState, "Connected", StringComparison.OrdinalIgnoreCase)
                ? ComprehensiveDiagStatus.Passed
                : (ctx.IsSignedIn ? ComprehensiveDiagStatus.Warning : ComprehensiveDiagStatus.NotTested),
            $"SignalR State={ctx.HubState}" + (string.IsNullOrWhiteSpace(ctx.LastHubError) ? string.Empty : $" | LastError={AuditSecretRedactor.Sanitize(ctx.LastHubError)}")));

        if (ctx.WebRtcSnapshot is { } rtc)
        {
            var iceOk = string.Equals(rtc.ConnectionState, "connected", StringComparison.OrdinalIgnoreCase);
            checks.Add(new DiagnosticCheckItem(
                "C. Connectivity",
                "WebRTC & ICE/TURN Path",
                iceOk ? ComprehensiveDiagStatus.Passed : ComprehensiveDiagStatus.Warning,
                $"ICE={rtc.ConnectionState}, Policy={rtc.IcePolicy}, Candidate={rtc.SelectedLocalCandidateType ?? "?"}->{rtc.SelectedRemoteCandidateType ?? "?"} ({rtc.SelectedTransportProtocol ?? "?"})",
                $"Relay={AuditSecretRedactor.RedactIpAddresses(rtc.SelectedRelayServerAddress ?? "direct/unknown")}, RTT={rtc.MeasuredRttMs?.ToString("F1") ?? "n/a"} ms, Loss={rtc.MeasuredPacketLossPercent?.ToString("F2") ?? "n/a"}%, Restarts={rtc.IceRestartCount}",
                RequiresActiveHost: true));
        }
        else
        {
            checks.Add(new DiagnosticCheckItem(
                "C. Connectivity",
                "WebRTC & ICE/TURN Path",
                ComprehensiveDiagStatus.NotTested,
                "Not Tested (requires an active Host session).",
                RequiresActiveHost: true));
        }

        return new
        {
            BackendUrl = backendUrl,
            DnsStatus = dnsStatus,
            HealthStatusCode = healthHttpCode,
            HealthRttMs = healthRttMs,
            HealthError = healthError,
            IsSignedIn = ctx.IsSignedIn,
            SignalRState = ctx.HubState,
            LastSignalRError = ctx.LastHubError is null ? null : AuditSecretRedactor.Sanitize(ctx.LastHubError),
            LiveStatusSummary = ctx.LiveStatus is null ? null : new
            {
                State = ctx.LiveStatus.State.ToString(),
                ctx.LiveStatus.Label,
                ctx.LiveStatus.Detail
            }
        };
    }

    private static async Task<object> CollectMediaSectionAsync(
        ControllerDiagnosticsContext ctx,
        List<DiagnosticCheckItem> checks,
        CancellationToken ct)
    {
        var waveOutCount = 0;
        var waveInCount = 0;
        try
        {
            waveOutCount = waveOutGetNumDevs();
            waveInCount = waveInGetNumDevs();
        }
        catch { }

        var cameraNames = new List<string>();
        string? cameraEnumError = null;
        try
        {
            var cams = await global::Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(
                global::Windows.Devices.Enumeration.DeviceClass.VideoCapture).AsTask(ct);
            foreach (var cam in cams)
                cameraNames.Add($"{cam.Name} (Enabled={cam.IsEnabled})");
        }
        catch (Exception ex)
        {
            cameraEnumError = AuditSecretRedactor.Sanitize(ex.Message);
        }

        checks.Add(new DiagnosticCheckItem(
            "D. Remote Media",
            "Local Audio & Camera Devices",
            (waveOutCount > 0 || cameraNames.Count > 0) ? ComprehensiveDiagStatus.Passed : ComprehensiveDiagStatus.Warning,
            $"Audio outputs={waveOutCount}, Audio inputs={waveInCount}, Local cameras={cameraNames.Count}.",
            $"Cameras: {(cameraNames.Count == 0 ? (cameraEnumError ?? "None detected") : string.Join("; ", cameraNames))} | LastCameraState: {ctx.CameraLastStatus ?? "Not opened"}"));

        if (ctx.WebRtcSnapshot is { } rtc)
        {
            var renderOk = rtc.FramesRendered > 0;
            checks.Add(new DiagnosticCheckItem(
                "D. Remote Media",
                "Remote Video & Opus Audio Stream",
                renderOk ? ComprehensiveDiagStatus.Passed : ComprehensiveDiagStatus.Warning,
                $"Capture={ctx.LastCaptureDiag?.ProviderName ?? "Unknown"}, Video={rtc.VideoWidth}x{rtc.VideoHeight}, DecFPS={rtc.DecodedFps:F1}, RendFPS={rtc.RenderedFps:F1}, Bitrate={rtc.EstimatedBitrateKbps:F0} kbps",
                $"Frames Rcv={rtc.RtpFramesReceived}/Dec={rtc.FramesDecoded}/Rnd={rtc.FramesRendered}/Drop={rtc.FramesDropped} | Decode={rtc.DecodeProcessingMs?.ToString("F1") ?? "n/a"} ms | E2E={rtc.EndToEndLatencyMs?.ToString("F1") ?? "n/a"} ms | Audio ({rtc.AudioCodecName})={rtc.AudioStatus} Rcv={rtc.AudioFramesReceived}/Play={rtc.AudioFramesPlayed}/Lost={rtc.AudioPacketsLost} | {ctx.ViewportSummary}",
                RequiresActiveHost: true));
        }
        else
        {
            checks.Add(new DiagnosticCheckItem(
                "D. Remote Media",
                "Remote Video & Opus Audio Stream",
                ComprehensiveDiagStatus.NotTested,
                "Not Tested (requires an active Host session).",
                RequiresActiveHost: true));
        }

        return new
        {
            LocalAudioOutputDevices = waveOutCount,
            LocalAudioInputDevices = waveInCount,
            LocalCameraDevices = cameraNames,
            CameraEnumerationError = cameraEnumError,
            LastCameraStatus = ctx.CameraLastStatus ?? "Not opened",
            ViewportSummary = ctx.ViewportSummary,
            CaptureDiagnostics = ctx.LastCaptureDiag,
            WebRtcMedia = ctx.WebRtcSnapshot
        };
    }

    private static object CollectRemoteInputSection(ControllerDiagnosticsContext ctx, List<DiagnosticCheckItem> checks)
    {
        if (ctx.ActiveSessionId is null)
        {
            checks.Add(new DiagnosticCheckItem(
                "E. Remote Input",
                "Mouse, Keyboard & Control Mode",
                ComprehensiveDiagStatus.NotTested,
                $"Not Tested (no active Host connection). Preferred mode={ctx.Config.LastControlMode}, PrivacyPref={ctx.Config.LastPrivacyScreenEnabled}.",
                RequiresActiveHost: true));
            return new
            {
                ActiveSession = false,
                PreferredControlMode = ctx.Config.LastControlMode.ToString(),
                PreferredPrivacyScreen = ctx.Config.LastPrivacyScreenEnabled
            };
        }

        var inp = ctx.LastInputDiag;
        var accessible = inp?.InputDesktopAccessible ?? true;
        checks.Add(new DiagnosticCheckItem(
            "E. Remote Input",
            "Mouse, Keyboard & Control Mode",
            accessible ? ComprehensiveDiagStatus.Passed : ComprehensiveDiagStatus.Warning,
            $"ControlActive={ctx.RemoteControlActive}, Mode={ctx.ControlMode}, PrivacyActive={ctx.PrivacyScreenActive}, DesktopAccessible={accessible}",
            inp is null
                ? "Awaiting first Host input diagnostic event."
                : $"Status={inp.Status}, SessionLocked={inp.IsSessionLocked}, Injected={inp.InjectedEvents}, Rejected={inp.RejectedEvents}, Error={inp.LastError ?? "none"}",
            RequiresActiveHost: true));

        return new
        {
            ActiveSession = true,
            ctx.RemoteControlActive,
            ControlMode = ctx.ControlMode.ToString(),
            ctx.PrivacyScreenActive,
            ctx.ViewportSummary,
            HostInputDiagnostics = inp
        };
    }

    private static object CollectHostAndSessionSection(ControllerDiagnosticsContext ctx, List<DiagnosticCheckItem> checks)
    {
        var host = ctx.ActiveHost;
        var summary = $"Inventory: {ctx.TotalDevices} Host(s) ({ctx.OnlineDevices} online, {ctx.OfflineDevices} offline, {ctx.PendingDevices} awaiting approval).";
        if (host is not null && ctx.ActiveSessionId is Guid sid)
        {
            var compat = VersionCompatibilityHelper.Evaluate(ctx.AppVersion, host.AppVersion);
            checks.Add(new DiagnosticCheckItem(
                "F. Host & Session",
                "Active Host & Version Compatibility",
                compat.IsCompatible ? ComprehensiveDiagStatus.Passed : ComprehensiveDiagStatus.Warning,
                $"Connected Host '{host.DisplayName}' v{host.AppVersion} ({host.HostStateDisplay}) — Compat={compat.IsCompatible}",
                $"Correlation SessionId={sid}, DeviceId={host.Id}, OS={host.OperatingSystem}, Permissions={ctx.ActiveSessionPermissions}, Approved={host.IsApproved}",
                RequiresActiveHost: true));
        }
        else
        {
            checks.Add(new DiagnosticCheckItem(
                "F. Host & Session",
                "Active Host & Version Compatibility",
                ComprehensiveDiagStatus.NotTested,
                $"{summary} Active session: None (Not Tested — connect to a Host to verify session state).",
                RequiresActiveHost: true));
        }

        return new
        {
            Inventory = new { ctx.TotalDevices, ctx.OnlineDevices, ctx.OfflineDevices, ctx.PendingDevices, ctx.TotalUsers },
            ActiveSessionId = ctx.ActiveSessionId,
            ControllerDeviceId = ctx.Config.ControllerDeviceId,
            Host = host is null ? null : new
            {
                host.Id,
                host.DisplayName,
                host.OperatingSystem,
                host.AppVersion,
                Status = host.Status.ToString(),
                HostState = host.HostState.ToString(),
                host.IsApproved,
                EffectivePermissions = ctx.ActiveSessionPermissions.ToString(),
                ctx.LoopbackSession
            }
        };
    }

    private static async Task<object> CollectUpdatesSectionAsync(
        ControllerDiagnosticsContext ctx,
        List<DiagnosticCheckItem> checks,
        CancellationToken ct)
    {
        var feedUrl = ctx.UpdateFeedUrl?.Trim() ?? string.Empty;
        string feedReachable = "Not configured";
        string? latestFeedVersion = ctx.DetectedUpdateVersion;
        string? manifestShaPrefix = null;

        if (Uri.TryCreate(feedUrl, UriKind.Absolute, out var feedUri))
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                using var res = await http.GetAsync(feedUri, ct);
                if (res.IsSuccessStatusCode)
                {
                    var json = await res.Content.ReadAsStringAsync(ct);
                    var manifest = JsonSerializer.Deserialize<ReleaseManifestDto>(json, JsonOptions);
                    latestFeedVersion = manifest?.Version ?? latestFeedVersion;
                    manifestShaPrefix = string.IsNullOrWhiteSpace(manifest?.Sha256)
                        ? null
                        : manifest.Sha256[..Math.Min(16, manifest.Sha256.Length)] + "…";
                    feedReachable = $"HTTP {(int)res.StatusCode} OK (v{latestFeedVersion ?? "?"})";
                }
                else
                {
                    feedReachable = $"HTTP {(int)res.StatusCode}";
                }
            }
            catch (Exception ex)
            {
                feedReachable = $"Failed ({AuditSecretRedactor.Sanitize(ex.Message)})";
            }
        }

        checks.Add(new DiagnosticCheckItem(
            "G. Updates",
            "Software Update Feed & Installed Version",
            feedReachable.StartsWith("HTTP 200", StringComparison.Ordinal) ? ComprehensiveDiagStatus.Passed : ComprehensiveDiagStatus.Warning,
            $"Installed v{ctx.AppVersion} | Feed={feedReachable} | LastUpdateStatus={ctx.LastUpdateStatus ?? "Idle"}",
            $"FeedUrl={feedUrl} | DetectedVersion={latestFeedVersion ?? "None"} | PackageSha256={manifestShaPrefix ?? "n/a"}"));

        return new
        {
            InstalledVersion = ctx.AppVersion,
            FeedUrl = feedUrl,
            FeedCheck = feedReachable,
            LatestDetectedVersion = latestFeedVersion,
            ManifestSha256Preview = manifestShaPrefix,
            LastUpdateStatus = ctx.LastUpdateStatus ?? "Idle"
        };
    }

    public static string FormatReadableText(ControllerDiagnosticReportBundle bundle)
    {
        var sb = new StringBuilder();
        sb.AppendLine("========================================================================");
        sb.AppendLine("LeoAccess Diagnostics Report (Sensitive fields and secrets are automatically redacted)");
        sb.AppendLine("========================================================================");
        sb.AppendLine($"Correlation Run ID : {bundle.CorrelationRunId}");
        sb.AppendLine($"Generated          : {DisplayTime.Format(bundle.GeneratedAtUtc, "dd/MM/yyyy HH:mm:ss")}");
        sb.AppendLine($"Controller Version : {bundle.AppVersion}");
        sb.AppendLine($"Backend URL        : {bundle.BackendUrl}");
        sb.AppendLine($"Signed In / Role   : {(bundle.IsSignedIn ? bundle.SignedInRole ?? "Signed in" : "Signed out")}");
        sb.AppendLine($"Controller Device  : {bundle.ControllerDeviceId}");
        sb.AppendLine($"Active Session ID  : {(bundle.ActiveSessionId?.ToString() ?? "None")}");
        sb.AppendLine($"Active Host ID     : {(bundle.ActiveHostDeviceId?.ToString() ?? "None")}");
        sb.AppendLine();

        sb.AppendLine("[CLIENT DIAGNOSTIC CHECKS (AREAS A-H)]");
        sb.AppendLine(new string('-', 72));
        foreach (var c in bundle.ClientChecks)
        {
            var hostNote = c.RequiresActiveHost ? " [Active Host Check]" : string.Empty;
            sb.AppendLine($"[{c.Status}] {c.Area} :: {c.Name}{hostNote}");
            sb.AppendLine($"  Summary: {c.Summary}");
            if (!string.IsNullOrWhiteSpace(c.Detail))
                sb.AppendLine($"  Detail : {c.Detail}");
            if (!string.IsNullOrWhiteSpace(c.Remediation))
                sb.AppendLine($"  Action : {c.Remediation}");
        }
        sb.AppendLine();

        if (bundle.BackendRun is { } run)
        {
            sb.AppendLine($"[BACKEND DIAGNOSTIC CHECKS ({run.Scope} Scope — {run.Status})]");
            sb.AppendLine($"Run ID: {run.RunId} | Started: {DisplayTime.Format(run.StartedAtUtc, "dd/MM/yyyy HH:mm:ss")} | Duration: {run.TotalDurationMs} ms");
            sb.AppendLine($"Summary: {run.OverallSummary}");
            sb.AppendLine(new string('-', 72));
            foreach (var c in run.Checks)
            {
                var dur = c.DurationMs.HasValue ? $"{c.DurationMs} ms" : "pending";
                sb.AppendLine($"[{c.Status}] {c.Name} ({c.AffectedService}) — {dur}");
                sb.AppendLine($"  Summary: {c.Summary}");
                if (!string.IsNullOrWhiteSpace(c.Detail))
                    sb.AppendLine($"  Detail : {AuditSecretRedactor.Sanitize(c.Detail)}");
                if (!string.IsNullOrWhiteSpace(c.Remediation))
                    sb.AppendLine($"  Action : {c.Remediation}");
            }
            sb.AppendLine();
        }

        sb.AppendLine("[TECHNICAL TELEMETRY SNAPSHOT (AREAS A-G)]");
        sb.AppendLine(new string('-', 72));
        sb.AppendLine(AuditSecretRedactor.Sanitize(JsonSerializer.Serialize(bundle.Sections, JsonOptions)));
        sb.AppendLine();

        sb.AppendLine("[RECENT LOGS & ERRORS (AREA H)]");
        sb.AppendLine(new string('-', 72));
        if (bundle.RecentLogs.Count == 0)
        {
            sb.AppendLine("No application warnings or errors recorded in this session.");
        }
        else
        {
            foreach (var log in bundle.RecentLogs.Take(50))
            {
                var corr = string.IsNullOrWhiteSpace(log.CorrelationId) ? string.Empty : $" [corr={log.CorrelationId}]";
                sb.AppendLine($"{DisplayTime.Format(log.TimestampUtc, "dd/MM/yyyy HH:mm:ss")} [{log.Level}] {log.Source}{corr}: {log.Message}");
                if (!string.IsNullOrWhiteSpace(log.Details))
                    sb.AppendLine($"    {log.Details.Replace("\n", "\n    ")}");
            }
        }

        return AuditSecretRedactor.Sanitize(sb.ToString());
    }

    public static string SerializeJson(ControllerDiagnosticReportBundle bundle) =>
        AuditSecretRedactor.Sanitize(JsonSerializer.Serialize(bundle, JsonOptions));

    private static (long TotalMb, long AvailMb) ReadMemoryStatusMb()
    {
        try
        {
            var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref ms))
                return ((long)(ms.ullTotalPhys / (1024 * 1024)), (long)(ms.ullAvailPhys / (1024 * 1024)));
        }
        catch { }
        return (0, 0);
    }

    private static IReadOnlyList<string> EnumerateGpuAdapters()
    {
        var list = new List<string>();
        try
        {
            using var videoRoot = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (videoRoot is not null)
            {
                foreach (var sub in videoRoot.GetSubKeyNames())
                {
                    if (!int.TryParse(sub, out _))
                        continue;
                    using var adapterKey = videoRoot.OpenSubKey(sub);
                    var desc = adapterKey?.GetValue("DriverDesc")?.ToString()?.Trim();
                    var ver = adapterKey?.GetValue("DriverVersion")?.ToString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(desc))
                        list.Add(string.IsNullOrWhiteSpace(ver) ? desc : $"{desc} (Driver {ver})");
                }
            }
        }
        catch { }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IReadOnlyList<object> EnumerateNetworkAdapters()
    {
        var result = new List<object>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                var props = nic.GetIPProperties();
                var ipv4 = props.UnicastAddresses
                    .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(u => u.Address.ToString())
                    .ToList();
                var dns = props.DnsAddresses
                    .Where(d => d.AddressFamily == AddressFamily.InterNetwork)
                    .Select(d => d.ToString())
                    .ToList();
                result.Add(new
                {
                    nic.Name,
                    Type = nic.NetworkInterfaceType.ToString(),
                    Status = nic.OperationalStatus.ToString(),
                    SpeedMbps = nic.Speed > 0 ? Math.Round(nic.Speed / 1_000_000.0, 1) : 0,
                    IPv4 = ipv4,
                    DnsServers = dns
                });
            }
        }
        catch { }
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("winmm.dll")]
    private static extern int waveOutGetNumDevs();

    [DllImport("winmm.dll")]
    private static extern int waveInGetNumDevs();
}
