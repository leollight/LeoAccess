using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Reflection;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Common;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Contracts.Credits;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Diagnostics;
using LeoAccess.Contracts.EmailNotifications;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Network;
using LeoAccess.Contracts.Notifications;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Media;
using LeoAccess.Media.Audio;
using LeoAccess.Media.WebRtc;
using LeoAccess.Security;

namespace LeoAccess.Controller.Services;

public sealed record BackendConnectivityDiagnostics(
    bool Reachable,
    bool UsesTls,
    bool RequiresTlsWarning,
    int? StatusCode,
    string Category,
    string Message);

public sealed class AuthApiException : InvalidOperationException
{
    public AuthApiException(
        string message,
        int statusCode,
        string? errorCode = null,
        bool canResendVerification = false,
        string? email = null,
        bool emailTwoFactorRequired = false,
        Guid? emailTwoFactorChallengeId = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode ?? string.Empty;
        CanResendVerification = canResendVerification;
        Email = email;
        EmailTwoFactorRequired = emailTwoFactorRequired;
        EmailTwoFactorChallengeId = emailTwoFactorChallengeId;
    }

    public int StatusCode { get; }
    public string ErrorCode { get; }
    public bool CanResendVerification { get; }
    public string? Email { get; }
    public bool EmailTwoFactorRequired { get; }
    public Guid? EmailTwoFactorChallengeId { get; }
}

public sealed partial class SessionClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly HttpClient _httpClient = CreateHttpClient(TimeSpan.FromSeconds(20));
    // Media downloads (20 MB MP4 clips) need a much longer timeout than JSON control calls.
    private readonly HttpClient _mediaHttpClient = CreateHttpClient(TimeSpan.FromMinutes(10));

    private static HttpClient CreateHttpClient(TimeSpan timeout) =>
        new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = timeout
        };
    private readonly ControllerConfigStore _configStore;
    private readonly TimeSpan[]? _hubReconnectDelays;
    private readonly ReconnectBackoffPolicy _recoveryBackoff;
    private readonly TimeSpan _recoveryGracePeriod;
    private readonly Func<IAudioPlaybackSink>? _audioPlaybackSinkFactory;
    private readonly Func<IAudioCaptureSource>? _microphoneSourceFactory;
    private readonly IServerMigrationSignatureVerifier _serverMigrationVerifier;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly SemaphoreSlim _controlHubConnectLock = new(1, 1);
    private readonly SemaphoreSlim _inputSendGate = new(1, 1);
    private readonly SemaphoreSlim _webRtcSessionLock = new(1, 1);
    private readonly SemaphoreSlim _recoveryLock = new(1, 1);
    private readonly object _webRtcWorkerSync = new();
    private readonly object _recoveryStateSync = new();
    private readonly NetworkAddressChangedEventHandler _networkAddressChangedHandler;
    private Channel<Func<Task>>? _webRtcSignalQueue;
    private Task? _webRtcSignalWorkerTask;
    private CancellationTokenSource? _webRtcSignalWorkerCts;
    private CancellationTokenSource? _activeSessionRecoveryCts;
    private WebRtcControllerMediaSession? _activeWebRtcSession;
    private int _webRtcSessionStarting;
    private LeoAccess.Windows.ClipboardSyncService? _clipboardSync;
    private RecordingAudioPlaybackSink? _activeRecordingAudioSink;
    private bool _lastControlActive;
    private ControlMode _lastControlMode = ControlMode.Shared;
    private bool _lastPrivacyScreen;
    private string? _lastEmergencyShortcut;
    private int _connectedReported;
    private int _connectedReportInFlight;
    private long _lastConnectedReportTicks;
    private HubConnection? _hubConnection;
    private volatile LoginResponseDto? _auth;
    private string _backendBaseUrl = string.Empty;
    private Guid _controllerDeviceId;
    private string _controllerDeviceName = Environment.MachineName;
    private string _controllerKeyFingerprint = string.Empty;
    private ControllerDeviceDto? _currentControllerDevice;
    private ControllerTrustStatus _currentControllerTrustStatus = ControllerTrustStatus.PendingApproval;
    private DateTimeOffset? _stepUpValidUntilUtc;
    private string? _stepUpToken;
    private bool? _stepUpEnforced;
    private Guid? _activeSessionId;
    private Guid? _activeHostDeviceId;
    private string? _activeHostDisplayName;
    private DeviceStatus _lastKnownHostStatus = DeviceStatus.Offline;
    private DevicePermission _activeSessionPermissions = DevicePermission.None;
    private bool _remoteAudioEnabled = true;
    private bool _remoteMicrophoneEnabled;
    private IceTransportPolicy _activeSessionIcePolicy = IceTransportPolicy.All;
    private DateTimeOffset? _recoveryDeadlineUtc;
    private volatile bool _recoveryCancelledByUser;
    private volatile bool _intentionalDisconnectInProgress;
    private SessionRecoveryProgressDto? _lastRecoveryProgress;
    private long _lastFrameNumber;
    private long _inputSequence;
    private long _controlPolicySequence;
    private long _lastNetworkChangeTicks;
    private int _sessionIceRestartCount;
    private int _reconnectAttemptCount;
    private int _consecutiveRecoveryFailures;
    private int _disposed;
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<DeviceCommandResultDto>> _pendingDeviceCommands = new();

    public SessionClient()
        : this(configStore: null, hubReconnectDelays: null, recoveryBackoff: null, audioPlaybackSinkFactory: null, recoveryGracePeriod: null)
    {
    }

    public SessionClient(
        ControllerConfigStore? configStore,
        TimeSpan[]? hubReconnectDelays = null,
        ReconnectBackoffPolicy? recoveryBackoff = null,
        Func<IAudioPlaybackSink>? audioPlaybackSinkFactory = null,
        TimeSpan? recoveryGracePeriod = null,
        Func<IAudioCaptureSource>? microphoneSourceFactory = null,
        IServerMigrationSignatureVerifier? serverMigrationVerifier = null)
    {
        _configStore = configStore ?? new ControllerConfigStore();
        _hubReconnectDelays = hubReconnectDelays;
        _audioPlaybackSinkFactory = audioPlaybackSinkFactory
            ?? (OperatingSystem.IsWindows() ? () => new LeoAccess.Media.Windows.WasapiAudioPlaybackSink() : null);
        _microphoneSourceFactory = microphoneSourceFactory;
        _serverMigrationVerifier = serverMigrationVerifier ?? ServerMigrationSignatureVerifier.Default;
        _recoveryBackoff = recoveryBackoff ?? new ReconnectBackoffPolicy(
            initialDelay: TimeSpan.FromSeconds(2),
            maxDelay: TimeSpan.FromSeconds(30),
            maxAttempts: 12,
            multiplier: 1.8,
            jitterFactor: 0.2);
        _recoveryGracePeriod = recoveryGracePeriod is { } grace && grace > TimeSpan.Zero
            ? grace
            : TimeSpan.FromMinutes(5);

        var cfg = _configStore.Load();
        _controllerDeviceId = cfg.ControllerDeviceId;
        _controllerDeviceName = string.IsNullOrWhiteSpace(cfg.ControllerDeviceName)
            ? Environment.MachineName
            : cfg.ControllerDeviceName;
        _controllerKeyFingerprint = cfg.ControllerKeyFingerprint;

        _networkAddressChangedHandler = (_, _) => HandleOsNetworkAddressChanged();
        NetworkChange.NetworkAddressChanged += _networkAddressChangedHandler;
    }

    public event Action<DeviceDto>? DeviceUpdated;
    public event Action<Guid>? DeviceDeleted;
    public event Action<Guid>? KeylogUpdated;
    public event Action<SessionDto>? SessionUpdated;
    public event Action<PermissionDto>? PermissionUpdated;
    public event Action<UserDto>? UserPermissionUpdated;
    public event Action<Guid, string>? CameraRevoked;
    public event Action<AuditEventDto>? AuditCreated;
    public event Action<ControllerDeviceDto>? ControllerDeviceUpdated;
    public event Action<InvitationSummaryDto>? InvitationUpdated;
    public event Action<DeviceDto>? RepeatInvitationPendingReceived;
    public event Action<RepeatInvitationResolutionDto>? RepeatInvitationResolvedReceived;
    public event Action<UserNotificationDto>? NotificationCreated;
    public event Action<HubConnectionState>? HubStateChanged;
    public event Action<Guid>? SessionChannelRejoined;
    public event Action<bool>? RemoteMicrophoneStateChanged;
    public event Action<bool>? RemoteAudioStateChanged;
    public event Action<CaptureFramePreviewDto>? CapturedFrameReceived;
    public event Action<CaptureDiagnosticsDto>? CaptureDiagnosticsReceived;
    public event Action<HostCursorPositionDto>? HostCursorReceived;
    public event Action<OfferDto>? OfferReceived;
    public event Action<AnswerDto>? AnswerReceived;
    public event Action<IceCandidateDto>? IceCandidateReceived;
    public event Action<AnswerDto>? CameraAnswerReceived;
    public event Action<IceCandidateDto>? CameraIceCandidateReceived;
    public event Action<CameraStreamStatusDto>? CameraStatusReceived;
    public event Action<IceRestartRequestDto>? IceRestartRequested;
    public event Action<WebRtcNegotiationStateDto>? WebRtcNegotiationStateReceived;
    public event Action<AdaptiveQualityStatusDto>? AdaptiveQualityStatusReceived;
    public event Action<RemoteInputDiagnosticsDto>? RemoteInputDiagnosticsReceived;
    public event Action<ControlPolicyStateDto>? ControlPolicyStateReceived;
    public event Action<DecodedBgr24Frame>? WebRtcFrameDecoded;
    public event Action<ControllerMediaDiagnosticsSnapshot>? WebRtcDiagnosticsUpdated;
    public event Action<SessionRecoveryProgressDto>? RecoveryProgressChanged;
    public event Action<string>? SessionEnded;
    public event Action<string>? SessionInvalidated;
    public event Action<string>? StatusMessage;

    public bool IsSignedIn => _auth is not null;
    public Guid? SignedInUserId => _auth?.UserId;
    public string? SignedInEmail => _auth?.Email;
    public string? SignedInDisplayName => _auth?.DisplayName;
    public string? SignedInRole => _auth?.Role;
    public bool SignedInMfaEnabled => _auth?.MfaEnabled ?? false;
    public bool SignedInEmailTwoFactorEnabled => _auth?.EmailTwoFactorEnabled ?? false;
    public bool SignedInIsPrimaryAdministrator => _auth?.IsPrimaryAdministrator ?? false;
    public string? SignedInAccountId => _auth?.AccountId;
    public int SignedInHostCreditBalance => _auth?.HostCreditBalance ?? 0;
    public string? SignedInUsername => _auth?.Username;
    public DateTimeOffset? SignedInActivatedAt => _auth?.ActivatedAt;
    public string BackendBaseUrl => _backendBaseUrl;

    public void SetBackendBaseUrl(string backendBaseUrl)
    {
        if (!string.IsNullOrWhiteSpace(backendBaseUrl))
            _backendBaseUrl = backendBaseUrl.TrimEnd('/');
    }
    public Guid ControllerDeviceId => _controllerDeviceId;
    public string ControllerDeviceName => _controllerDeviceName;
    public string ControllerKeyFingerprint => _controllerKeyFingerprint;
    public ControllerDeviceDto? CurrentControllerDevice => _currentControllerDevice;
    public ControllerTrustStatus CurrentControllerTrustStatus => _currentControllerTrustStatus;
    public DateTimeOffset? StepUpValidUntilUtc => _stepUpValidUntilUtc;
    public string? StepUpToken => _stepUpToken;

    private string? ValidStepUpToken =>
        _stepUpValidUntilUtc is DateTimeOffset until
        && until > DateTimeOffset.UtcNow
        && !string.IsNullOrWhiteSpace(_stepUpToken)
            ? _stepUpToken
            : null;
    public Guid? ActiveSessionId => _activeSessionId;
    public bool RemoteMicrophoneEnabled => Volatile.Read(ref _remoteMicrophoneEnabled);
    public Guid? ActiveHostDeviceId => _activeHostDeviceId;
    public DevicePermission ActiveSessionPermissions => _activeSessionPermissions;
    public bool RemoteAudioEnabled => _remoteAudioEnabled;
    public ConnectionAccessLevel ActiveSessionAccessLevel { get; private set; }
    public int ActiveSessionLeonCharged { get; private set; }
    public string? ActiveSessionLeonReference { get; private set; }
    public string? ActiveSessionAccessReductionMessage { get; private set; }

    public int IceRestartCount => Volatile.Read(ref _sessionIceRestartCount);
    public int ReconnectAttemptCount => Volatile.Read(ref _reconnectAttemptCount);
    public SessionRecoveryProgressDto? LatestRecoveryProgress => Volatile.Read(ref _lastRecoveryProgress);
    public bool IsRecovering => LatestRecoveryProgress is
    {
        State: SessionRecoveryState.Reconnecting
            or SessionRecoveryState.TemporarilyInterrupted
            or SessionRecoveryState.HostSleepingOrUnreachable
            or SessionRecoveryState.WaitingForWindowsResume
            or SessionRecoveryState.WaitingForWindowsUnlock
            or SessionRecoveryState.HostProcessRestarting
            or SessionRecoveryState.BackendUnavailable
    };
    public HubConnectionState HubState => _hubConnection?.State ?? HubConnectionState.Disconnected;
    public string? AccessToken => _auth?.AccessToken;
    internal WebRtcControllerMediaSession? ActiveWebRtcSession => Volatile.Read(ref _activeWebRtcSession);

    /// <summary>Shared main-session audio sink used by the Camera recorder. It is owned by the main session.</summary>
    public RecordingAudioPlaybackSink? ActiveRecordingAudioSink => Volatile.Read(ref _activeRecordingAudioSink);

    public static bool EvaluateEndpointTlsWarning(Uri uri) =>
        !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && !uri.IsLoopback;

    public async Task<BackendConnectivityDiagnostics> CheckAdminServerHealthAsync(CancellationToken ct = default)
    {
        if (!IsSignedIn)
            return new BackendConnectivityDiagnostics(false, true, false, null, "NotSignedIn", "Sign in as an Administrator first.");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var res = await SendAuthorizedAsync(
                HttpMethod.Get,
                $"{_backendBaseUrl}/api/health/admin-check",
                timeoutCts.Token);
            var body = await res.Content.ReadAsStringAsync(timeoutCts.Token);
            var ready = body.Contains("\"ready\":true", StringComparison.OrdinalIgnoreCase)
                || body.Contains("\"ready\": true", StringComparison.OrdinalIgnoreCase);
            return new BackendConnectivityDiagnostics(
                res.IsSuccessStatusCode && ready,
                _backendBaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase),
                false,
                (int)res.StatusCode,
                res.IsSuccessStatusCode ? "Healthy" : "BackendUnavailable",
                res.IsSuccessStatusCode
                    ? (ready ? "Administrator server check succeeded." : "Server responded but is not ready.")
                    : $"Backend returned HTTP {(int)res.StatusCode}.");
        }
        catch (Exception ex)
        {
            return new BackendConnectivityDiagnostics(false, true, false, null, "Unreachable", ex.Message);
        }
    }

    public async Task<ServerStorageDashboardDto?> GetServerStorageDashboardAsync(
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_backendBaseUrl) || !IsSignedIn)
            return null;

        var baseUrl = _backendBaseUrl.TrimEnd('/');
        var dashboardUrl = forceRefresh
            ? $"{baseUrl}/api/health/storage/dashboard?refresh=true"
            : $"{baseUrl}/api/health/storage/dashboard";

        try
        {
            using var res = await SendAuthorizedAsync(HttpMethod.Get, dashboardUrl, ct);
            if (res.IsSuccessStatusCode)
            {
                return await res.Content.ReadFromJsonAsync<ServerStorageDashboardDto>(JsonOptions, ct);
            }

            if (res.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                using var fallback = await _httpClient.GetAsync($"{baseUrl}/api/health/storage", ct);
                if (fallback.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await fallback.Content.ReadAsStringAsync(ct));
                    var rootEl = doc.RootElement;
                    var root = rootEl.TryGetProperty("root", out var rEl) ? rEl.GetString() ?? "/" : "/";
                    var status = rootEl.TryGetProperty("status", out var sEl) ? sEl.GetString() ?? "ok" : "ok";
                    var total = rootEl.TryGetProperty("totalBytes", out var tEl) ? tEl.GetInt64() : 0L;
                    var free = rootEl.TryGetProperty("freeBytes", out var fEl) ? fEl.GetInt64() : 0L;
                    var warn = rootEl.TryGetProperty("warningFreePercent", out var wEl) ? wEl.GetInt32() : 15;
                    var crit = rootEl.TryGetProperty("criticalFreePercent", out var cEl) ? cEl.GetInt32() : 5;
                    var used = Math.Max(0L, total - free);
                    var usedPct = total > 0 ? Math.Round(used * 100.0 / total, 2) : 0.0;
                    var freePct = total > 0 ? Math.Round(free * 100.0 / total, 2) : 0.0;
                    var now = DateTimeOffset.UtcNow;

                    return new ServerStorageDashboardDto(
                        VolumeRoot: root,
                        Status: status,
                        TotalBytes: total,
                        UsedBytes: used,
                        AvailableBytes: free,
                        UsedPercent: usedPct,
                        FreePercent: freePct,
                        WarningFreePercent: warn,
                        CriticalFreePercent: crit,
                        CapturedAtUtc: now,
                        Categories: new[]
                        {
                            new ServerStorageCategoryDto("database", "Database storage", 0, 0, 0, "Upgrade server to display category breakdown"),
                            new ServerStorageCategoryDto("application", "Application storage", 0, 0, 0, "Upgrade server to display category breakdown"),
                            new ServerStorageCategoryDto("backup", "Backup storage", 0, 0, 0, "Upgrade server to display category breakdown"),
                            new ServerStorageCategoryDto("temporary", "Temporary files", 0, 0, 0, "Upgrade server to display category breakdown")
                        },
                        History: total > 0
                            ? new[] { new ServerStorageHistoryPointDto(now, total, used, free, usedPct) }
                            : Array.Empty<ServerStorageHistoryPointDto>());
                }
            }
        }
        catch
        {
            // Non-fatal: dashboard UI presents an offline/unavailable state cleanly.
        }

        return null;
    }

    public async Task<AdministratorContactDto?> GetAdministratorContactAsync(
        string? backendBaseUrl = null,
        CancellationToken ct = default)
    {
        var baseUrl = string.IsNullOrWhiteSpace(backendBaseUrl)
            ? _backendBaseUrl
            : backendBaseUrl.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl))
            return null;

        try
        {
            return await _httpClient.GetFromJsonAsync<AdministratorContactDto>(
                $"{baseUrl.TrimEnd('/')}/api/config/administrator-contact",
                JsonOptions,
                ct);
        }
        catch
        {
            return null;
        }
    }

    public Task<AdministratorContactDto> SaveAdministratorContactAsync(
        AdministratorContactDto contact,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<AdministratorContactDto>(
            HttpMethod.Put,
            "/api/config/administrator-contact",
            new UpdateAdministratorContactRequestDto(contact.Email, contact.WhatsAppNumber),
            ct);

    public async Task<long> CleanServerStorageTemporaryFilesAsync(CancellationToken ct = default)
    {
        var result = await ClearServerStorageAsync(
            new ServerStorageCleanupRequestDto(
                IncludeTemporaryFiles: true,
                IncludeOldPackages: false,
                IncludePreviousBackups: false),
            ct);
        return result?.RemovedBytes ?? 0;
    }

    public async Task<ServerStorageCleanupResultDto?> ClearServerStorageAsync(
        ServerStorageCleanupRequestDto request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_backendBaseUrl) || !IsSignedIn)
            return null;

        try
        {
            return await SendJsonAuthorizedAsync<ServerStorageCleanupResultDto>(
                HttpMethod.Post,
                "/api/health/storage/cleanup",
                request,
                ct);
        }
        catch
        {
            return null;
        }
    }

    public async Task<BackendConnectivityDiagnostics> CheckBackendConnectivityAsync(string backendBaseUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(backendBaseUrl)
            || !Uri.TryCreate(backendBaseUrl.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new BackendConnectivityDiagnostics(
                Reachable: false,
                UsesTls: false,
                RequiresTlsWarning: false,
                StatusCode: null,
                Category: "InvalidUrl",
                Message: "Enter an absolute http:// or https:// backend URL.");
        }

        var usesTls = uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var requiresTlsWarning = EvaluateEndpointTlsWarning(uri);
        var healthUri = new Uri($"{uri.GetLeftPart(UriPartial.Authority).TrimEnd('/')}/api/health");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            using var res = await _httpClient.GetAsync(healthUri, timeoutCts.Token);
            if (res.IsSuccessStatusCode)
            {
                var msg = requiresTlsWarning
                    ? $"Backend reachable at {uri.Authority}, but plaintext HTTP is used on a non-loopback endpoint; configure HTTPS/TLS for production, VPS, or VPN deployments."
                    : $"Backend healthy at {uri.Authority} ({(int)res.StatusCode}).";

                return new BackendConnectivityDiagnostics(true, usesTls, requiresTlsWarning, (int)res.StatusCode, "Healthy", msg);
            }

            return new BackendConnectivityDiagnostics(
                Reachable: false,
                UsesTls: usesTls,
                RequiresTlsWarning: requiresTlsWarning,
                StatusCode: (int)res.StatusCode,
                Category: "BackendUnavailable",
                Message: $"Backend returned HTTP {(int)res.StatusCode} ({res.ReasonPhrase}).");
        }
        catch (HttpRequestException ex)
        {
            var category = ClassifyHttpException(ex);
            return new BackendConnectivityDiagnostics(false, usesTls, requiresTlsWarning, null, category, ex.Message);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            return new BackendConnectivityDiagnostics(
                Reachable: false,
                UsesTls: usesTls,
                RequiresTlsWarning: requiresTlsWarning,
                StatusCode: null,
                Category: "Timeout",
                Message: "Timed out probing backend /api/health; verify routing, VPN tunnel, and firewall rules.");
        }
    }

    /// <summary>
    /// Reads the public manifest of the Host agent package currently staged by the backend.
    /// The built-in test host uses the SHA-256 to refresh a cached payload after an agent update.
    /// </summary>
    public async Task<HostAgentManifestDto?> GetHostAgentManifestAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_backendBaseUrl))
            return null;

        try
        {
            using var res = await _httpClient.GetAsync(
                $"{_backendBaseUrl.TrimEnd('/')}/api/downloads/host-agent/manifest",
                ct);
            if (!res.IsSuccessStatusCode)
                return null;
            return await res.Content.ReadFromJsonAsync<HostAgentManifestDto>(cancellationToken: ct);
        }
        catch
        {
            return null;
        }
    }

    public async Task<LoginResponseDto> SignInAsync(
        string backendBaseUrl,
        string email,
        string password,
        string? mfaCode = null,
        CancellationToken ct = default,
        string? expectedRole = null,
        string? emailTwoFactorCode = null,
        Guid? emailTwoFactorChallengeId = null,
        bool rememberMe = false)
    {
        if (!Uri.TryCreate(backendBaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Enter a valid Backend Server URL.");

        _backendBaseUrl = backendBaseUrl.TrimEnd('/');
        var cfg = _configStore.Load();
        cfg.BackendBaseUrl = _backendBaseUrl;
        _configStore.Save(cfg);
        _controllerDeviceId = cfg.ControllerDeviceId;
        _controllerDeviceName = string.IsNullOrWhiteSpace(cfg.ControllerDeviceName)
            ? Environment.MachineName
            : cfg.ControllerDeviceName;
        _controllerKeyFingerprint = cfg.ControllerKeyFingerprint;

        using var res = await _httpClient.PostAsJsonAsync(
            $"{_backendBaseUrl}/api/auth/login",
            new LoginRequestDto(
                email,
                password,
                string.IsNullOrWhiteSpace(mfaCode) ? null : mfaCode.Trim(),
                RecoveryCode: null,
                ExpectedRole: string.IsNullOrWhiteSpace(expectedRole) ? null : expectedRole.Trim(),
                EmailTwoFactorCode: string.IsNullOrWhiteSpace(emailTwoFactorCode) ? null : emailTwoFactorCode.Trim(),
                EmailTwoFactorChallengeId: emailTwoFactorChallengeId,
                RememberMe: rememberMe),
            JsonOptions,
            ct);

        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Sign-in failed");
        }

        _auth = await res.Content.ReadFromJsonAsync<LoginResponseDto>(JsonOptions, ct)
            ?? throw new InvalidOperationException("Empty login response.");

        if (rememberMe)
        {
            _configStore.SaveRememberedCredentials(_backendBaseUrl, email, password);
            if (!string.IsNullOrWhiteSpace(_auth.RefreshToken))
                _configStore.SaveRememberedSession(_backendBaseUrl, _auth.Email, _auth.RefreshToken);
        }
        else
        {
            _configStore.ClearRememberedCredentials();
            _configStore.ClearRememberedSessionToken();
        }

        // Resolve per-user workstation ControllerDeviceId (preserving legacy ID for its original owner)
        cfg.UserControllerDeviceIds ??= new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(_auth.Email)
            && cfg.UserControllerDeviceIds.TryGetValue(_auth.Email, out var savedUserDeviceId)
            && savedUserDeviceId != Guid.Empty)
        {
            _controllerDeviceId = savedUserDeviceId;
        }
        else
        {
            _controllerDeviceId = cfg.ControllerDeviceId;
        }
        _currentControllerTrustStatus = ControllerTrustStatus.PendingApproval;

        var runtimeCfg = await _configStore.DiscoverRuntimeConfigAsync(_httpClient, _backendBaseUrl, _auth.AccessToken, ct);
        await TryApplySignedServerMigrationAsync(runtimeCfg, ct);
        await EnsureControlHubConnectedAsync(ct);
        await RegisterCurrentControllerDeviceBestEffortAsync(ct);
        StatusMessage?.Invoke($"Signed in as {_auth.Email} ({_auth.Role}).");
        return _auth;
    }

    public async Task<LoginResponseDto?> TryRestoreRememberedSessionAsync(CancellationToken ct = default)
    {
        var remembered = _configStore.LoadRememberedSession();
        if (remembered is null)
            return null;

        _backendBaseUrl = remembered.BackendBaseUrl.TrimEnd('/');
        try
        {
            using var res = await _httpClient.PostAsJsonAsync(
                $"{_backendBaseUrl}/api/auth/refresh",
                new RefreshTokenRequestDto(remembered.RefreshToken),
                JsonOptions,
                ct);

            if (!res.IsSuccessStatusCode)
            {
                if ((int)res.StatusCode is 401 or 403)
                    _configStore.ClearRememberedSession();
                return null;
            }

            _auth = await res.Content.ReadFromJsonAsync<LoginResponseDto>(JsonOptions, ct);
            if (_auth is null || string.IsNullOrWhiteSpace(_auth.AccessToken))
                return null;

            if (!string.IsNullOrWhiteSpace(_auth.RefreshToken))
                _configStore.SaveRememberedSession(_backendBaseUrl, _auth.Email, _auth.RefreshToken);

            var cfg = _configStore.Load();
            cfg.UserControllerDeviceIds ??= new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            _controllerDeviceId = !string.IsNullOrWhiteSpace(_auth.Email)
                && cfg.UserControllerDeviceIds.TryGetValue(_auth.Email, out var savedDevId)
                && savedDevId != Guid.Empty
                    ? savedDevId
                    : cfg.ControllerDeviceId;

            var runtimeCfg = await _configStore.DiscoverRuntimeConfigAsync(_httpClient, _backendBaseUrl, _auth.AccessToken, ct);
            await TryApplySignedServerMigrationAsync(runtimeCfg, ct);
            await EnsureControlHubConnectedAsync(ct);
            await RegisterCurrentControllerDeviceBestEffortAsync(ct);
            StatusMessage?.Invoke($"Restored remembered session for {_auth.Email} ({_auth.Role}).");
            return _auth;
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> TryApplySignedServerMigrationAsync(RuntimeConfigurationDto? runtimeConfig, CancellationToken ct = default)
    {
        var migration = runtimeConfig?.ServerMigration;
        if (migration is null)
            return false;

        var cfg = _configStore.Load();
        if (!ServerMigrationApplyPolicy.TryValidate(
                migration,
                _serverMigrationVerifier,
                DateTimeOffset.UtcNow,
                cfg.LastAppliedConfigVersion,
                allowHttpLoopback: false,
                out var targetUrl,
                out var validationError))
        {
            StatusMessage?.Invoke($"Rejected server migration v{migration.ConfigVersion}: {validationError}");
            return false;
        }

        if (string.Equals(targetUrl, _backendBaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            cfg.LastAppliedConfigVersion = migration.ConfigVersion;
            _configStore.Save(cfg);
            return false;
        }

        var probe = await CheckBackendConnectivityAsync(targetUrl, ct);
        if (!probe.Reachable)
        {
            StatusMessage?.Invoke($"Rejected server migration v{migration.ConfigVersion}: the target server is not healthy.");
            return false;
        }

        cfg.PreviousBackendBaseUrl = _backendBaseUrl;
        cfg.BackendBaseUrl = targetUrl;
        cfg.LastAppliedConfigVersion = migration.ConfigVersion;
        _configStore.Save(cfg);
        _backendBaseUrl = targetUrl;

        if (_auth is not null && !string.IsNullOrWhiteSpace(_auth.RefreshToken) && cfg.RememberMeEnabled)
            _configStore.SaveRememberedSession(_backendBaseUrl, _auth.Email, _auth.RefreshToken);

        StatusMessage?.Invoke($"Applied signed server migration v{migration.ConfigVersion}: switched backend endpoint to {_backendBaseUrl}.");
        return true;
    }

    public Task<UserDto> GetCurrentUserAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<UserDto>(HttpMethod.Get, "/api/auth/me", payload: null, ct);

    public async Task<UserDto> UpdateProfileAsync(string displayName, string? newUsername = null, CancellationToken ct = default)
    {
        var payload = new UpdateProfileRequestDto(
            (displayName ?? string.Empty).Trim(),
            string.IsNullOrWhiteSpace(newUsername) ? null : newUsername.Trim());
        UserDto updated;
        try
        {
            updated = await SendJsonAuthorizedAsync<UserDto>(
                HttpMethod.Patch,
                "/api/auth/profile",
                payload,
                ct);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("(405)", StringComparison.Ordinal)
                                                || ex.Message.Contains("(501)", StringComparison.Ordinal))
        {
            updated = await SendJsonAuthorizedAsync<UserDto>(
                HttpMethod.Post,
                "/api/auth/profile",
                payload,
                ct);
        }

        if (_auth is not null)
            _auth = _auth with { Username = updated.Username };
        return updated;
    }

    public async Task<LoginResponseDto> ChangePasswordAsync(
        string currentPassword,
        string newPassword,
        string confirmPassword,
        string? mfaCode = null,
        CancellationToken ct = default)
    {
        var updated = await SendJsonAuthorizedAsync<LoginResponseDto>(
            HttpMethod.Post,
            "/api/auth/change-password",
            new ChangePasswordRequestDto(
                currentPassword,
                newPassword,
                confirmPassword,
                string.IsNullOrWhiteSpace(mfaCode) ? null : mfaCode.Trim()),
            ct);
        _auth = updated;
        if (_configStore.Load().RememberMeEnabled)
        {
            _configStore.SaveRememberedCredentials(_backendBaseUrl, updated.Email, newPassword);
            if (!string.IsNullOrWhiteSpace(updated.RefreshToken))
                _configStore.SaveRememberedSession(_backendBaseUrl, updated.Email, updated.RefreshToken);
        }
        return updated;
    }

    public Task<AuthActionMessageDto> RequestEmailChangeAsync(
        string newEmail,
        string currentPassword,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<AuthActionMessageDto>(
            HttpMethod.Post,
            "/api/auth/profile/email/request-change",
            new RequestEmailChangeRequestDto(newEmail.Trim(), currentPassword),
            ct);

    public async Task<LoginResponseDto> SetupInitialAdminAsync(
        string backendBaseUrl,
        AdminSetupRequestDto request,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(backendBaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Enter a valid Backend Server URL.");

        var normalizedBase = backendBaseUrl.TrimEnd('/');
        using var res = await _httpClient.PostAsJsonAsync(
            $"{normalizedBase}/api/auth/setup",
            request,
            JsonOptions,
            ct);

        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Administrator setup failed");
        }

        var setupDto = await res.Content.ReadFromJsonAsync<LoginResponseDto>(JsonOptions, ct)
            ?? throw new InvalidOperationException("Empty setup response.");

        if (!setupDto.EmailVerificationRequired && !string.IsNullOrWhiteSpace(setupDto.AccessToken))
        {
            _backendBaseUrl = normalizedBase;
            var cfg = _configStore.Load();
            cfg.BackendBaseUrl = _backendBaseUrl;
            _configStore.Save(cfg);
            _auth = setupDto;
            await _configStore.DiscoverRuntimeConfigAsync(_httpClient, _backendBaseUrl, _auth.AccessToken, ct);
            await EnsureControlHubConnectedAsync(ct);
            await RegisterCurrentControllerDeviceBestEffortAsync(ct);
        }

        return setupDto;
    }

    public async Task<AuthActionMessageDto> RequestPasswordResetAsync(
        string backendBaseUrl,
        string email,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(backendBaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Enter a valid Backend Server URL.");

        var baseUrl = backendBaseUrl.TrimEnd('/');
        using var res = await _httpClient.PostAsJsonAsync(
            $"{baseUrl}/api/auth/forgot-password",
            new ForgotPasswordRequestDto(email.Trim()),
            JsonOptions,
            ct);

        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Password reset request failed");
        }

        return await res.Content.ReadFromJsonAsync<AuthActionMessageDto>(JsonOptions, ct)
            ?? new AuthActionMessageDto(true, "If an account exists for that email address, instructions have been sent.");
    }

    public async Task<AuthActionMessageDto> ResetPasswordAsync(
        string backendBaseUrl,
        string token,
        string newPassword,
        string confirmPassword,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(backendBaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Enter a valid Backend Server URL.");

        var baseUrl = backendBaseUrl.TrimEnd('/');
        using var res = await _httpClient.PostAsJsonAsync(
            $"{baseUrl}/api/auth/reset-password",
            new ResetPasswordRequestDto(token.Trim(), newPassword, confirmPassword),
            JsonOptions,
            ct);

        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Password reset failed");
        }

        return await res.Content.ReadFromJsonAsync<AuthActionMessageDto>(JsonOptions, ct)
            ?? new AuthActionMessageDto(true, "Your password has been updated. Please sign in with your new password.");
    }

    public async Task<AuthActionMessageDto> ResendVerificationEmailAsync(
        string backendBaseUrl,
        string email,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(backendBaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Enter a valid Backend Server URL.");

        var baseUrl = backendBaseUrl.TrimEnd('/');
        using var res = await _httpClient.PostAsJsonAsync(
            $"{baseUrl}/api/auth/resend-verification",
            new ResendVerificationRequestDto(email.Trim()),
            JsonOptions,
            ct);

        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Could not resend verification email");
        }

        return await res.Content.ReadFromJsonAsync<AuthActionMessageDto>(JsonOptions, ct)
            ?? new AuthActionMessageDto(true, "If an unverified account exists for that email address, a new verification email has been sent.");
    }

    public async Task<VerifyEmailResponseDto> VerifyEmailAsync(
        string backendBaseUrl,
        string token,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(backendBaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Enter a valid Backend Server URL.");

        var baseUrl = backendBaseUrl.TrimEnd('/');
        using var res = await _httpClient.PostAsJsonAsync(
            $"{baseUrl}/api/auth/verify-email",
            new VerifyEmailRequestDto(token.Trim()),
            JsonOptions,
            ct);

        var dto = await res.Content.ReadFromJsonAsync<VerifyEmailResponseDto>(JsonOptions, ct);
        if (res.IsSuccessStatusCode && dto is not null)
            return dto;

        throw new AuthApiException(
            dto?.Message ?? $"Email verification failed ({(int)res.StatusCode}).",
            (int)res.StatusCode,
            dto?.Status ?? "verification_failed",
            canResendVerification: true,
            email: dto?.Email);
    }

    public async Task<byte[]> DownloadInvitationPackageZipAsync(Guid invitationId, string rawToken, CancellationToken ct = default)
    {
        using var res = await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"{_backendBaseUrl}/api/invitations/{invitationId}/package-zip")
            {
                Content = JsonContent.Create(new DownloadInvitationPackageRequestDto(rawToken.Trim()), options: JsonOptions)
            },
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Could not build Host setup ZIP");
        }

        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>
    /// Downloads the generated stealth invitation document (.docm/.docx) for an invitation.
    /// The document embeds the per-invitation payload and is generated once at creation time.
    /// </summary>
    public async Task<(byte[] Bytes, string FileName)> DownloadInvitationDocumentAsync(Guid invitationId, CancellationToken ct = default)
    {
        using var res = await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"{_backendBaseUrl}/api/invitations/{invitationId}/document"),
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Could not download the invitation document");
        }

        var bytes = await res.Content.ReadAsByteArrayAsync(ct);
        var fileName = res.Content.Headers.ContentDisposition?.FileNameStar
            ?? res.Content.Headers.ContentDisposition?.FileName?.Trim('"')
            ?? "LeoAccess_Invitation.docx";
        return (bytes, fileName);
    }

    public async Task<byte[]> DownloadInvitationPreviewAsync(Guid invitationId, CancellationToken ct = default)
    {
        using var res = await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"{_backendBaseUrl}/api/invitations/{invitationId}/preview"),
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Could not render the invitation document preview");
        }
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>Owner/Admin view of the Host's captured login activity (newest first).</summary>
    public async Task<IReadOnlyList<LeoAccess.Contracts.Devices.KeylogEntryDto>> GetAllKeylogsAsync(
        int limit = 3000,
        CancellationToken ct = default)
    {
        using var res = await SendAuthorizedAsync(
            HttpMethod.Get,
            $"{_backendBaseUrl}/api/devices/keylogs?limit={Math.Clamp(limit, 1, 5000)}",
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Could not load key-log records");
        }

        return await res.Content.ReadFromJsonAsync<List<LeoAccess.Contracts.Devices.KeylogEntryDto>>(JsonOptions, ct)
            ?? new List<LeoAccess.Contracts.Devices.KeylogEntryDto>();
    }

    public async Task<IReadOnlyList<LeoAccess.Contracts.Devices.KeylogEntryDto>> GetKeystrokesAsync(
        Guid deviceId,
        int limit = 500,
        CancellationToken ct = default)
    {
        using var res = await SendAuthorizedAsync(
            HttpMethod.Get,
            $"{_backendBaseUrl}/api/devices/{deviceId}/keystrokes?limit={Math.Clamp(limit, 1, 2000)}",
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Could not load keystrokes");
        }

        return await res.Content.ReadFromJsonAsync<List<LeoAccess.Contracts.Devices.KeylogEntryDto>>(JsonOptions, ct)
            ?? new List<LeoAccess.Contracts.Devices.KeylogEntryDto>();
    }

    /// <summary>Permanently deletes selected login activity records for a Host.</summary>
    public async Task<int> DeleteLoginEventsAsync(Guid deviceId, IReadOnlyList<Guid> ids, CancellationToken ct = default)
    {
        using var res = await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"{_backendBaseUrl}/api/devices/{deviceId}/login-events/delete")
            {
                Content = JsonContent.Create(new LeoAccess.Contracts.Devices.DeleteLoginEventsRequestDto(ids))
            },
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Could not delete login activity");
        }

        var result = await res.Content.ReadFromJsonAsync<LeoAccess.Contracts.Devices.DeleteLoginEventsResponseDto>(JsonOptions, ct);
        return result?.Deleted ?? 0;
    }

    /// <summary>Asks the live Host agent to take a fresh, silent camera snapshot.</summary>
    public Task RequestCameraSnapshotAsync(Guid deviceId, CancellationToken ct = default) =>
        InvokeDeviceCommandAsync("RequestCameraSnapshot", new CameraSnapshotRequestDto(deviceId, ValidStepUpToken), ct);

    /// <summary>Asks the live Host agent to record a silent camera clip (3-60 seconds).</summary>
    public Task RecordCameraClipAsync(Guid deviceId, int seconds = 10, CancellationToken ct = default) =>
        InvokeDeviceCommandAsync(
            "RecordCameraClip",
            new RecordCameraClipRequestDto(deviceId, Math.Clamp(seconds, 3, 60), ValidStepUpToken),
            ct);

    /// <summary>Seals the Windows unlock credential on the Host (DPAPI on the agent side).</summary>
    public Task SetUnlockCredentialAsync(Guid deviceId, string credential, CancellationToken ct = default) =>
        InvokeDeviceCommandAsync(
            "SetUnlockCredential",
            new SetUnlockCredentialRequestDto(deviceId, credential ?? string.Empty, ValidStepUpToken),
            ct);

    /// <summary>Forgets a stored Host unlock credential that no longer works.</summary>
    public Task ClearUnlockCredentialAsync(Guid deviceId, CancellationToken ct = default) =>
        InvokeDeviceCommandAsync(
            "SetUnlockCredential",
            new SetUnlockCredentialRequestDto(deviceId, string.Empty, ValidStepUpToken, Clear: true),
            ct);

    /// <summary>Injects the previously stored credential and waits for the Host's real result.</summary>
    public async Task<DeviceCommandResultDto> UnlockHostAsync(Guid deviceId, CancellationToken ct = default)
    {
        var commandId = Guid.NewGuid();
        var completion = new TaskCompletionSource<DeviceCommandResultDto>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingDeviceCommands[commandId] = completion;
        try
        {
            await InvokeDeviceCommandAsync(
                "UnlockHost",
                new UnlockHostRequestDto(deviceId, ValidStepUpToken, commandId),
                ct);
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);
        }
        finally
        {
            _pendingDeviceCommands.TryRemove(commandId, out _);
        }
    }

    /// <summary>Launches an application/command in the Host's interactive session.</summary>
    public Task LaunchApplicationOnHostAsync(
        Guid deviceId,
        string executable,
        string? arguments = null,
        CancellationToken ct = default) =>
        InvokeDeviceCommandAsync(
            "LaunchApplicationOnHost",
            new LaunchApplicationRequestDto(
                deviceId,
                executable?.Trim() ?? string.Empty,
                string.IsNullOrWhiteSpace(arguments) ? null : arguments.Trim(),
                ValidStepUpToken),
            ct);

    /// <summary>Downloads the latest stealth camera recording (MP4) for a Host.</summary>
    public async Task<byte[]> GetLatestCameraVideoAsync(Guid deviceId, CancellationToken ct = default)
    {
        using var res = await SendAuthorizedAsync(
            HttpMethod.Get,
            $"{_backendBaseUrl}/api/devices/{deviceId}/camera/video",
            ct,
            _mediaHttpClient);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Could not download the latest camera recording");
        }

        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>Downloads the latest stealth camera snapshot (JPEG) for a Host.</summary>
    public async Task<byte[]> GetLatestCameraSnapshotAsync(Guid deviceId, CancellationToken ct = default)
    {
        using var res = await SendAuthorizedAsync(
            HttpMethod.Get,
            $"{_backendBaseUrl}/api/devices/{deviceId}/camera/latest",
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Could not download the camera snapshot");
        }

        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    public sealed record WakeDeviceResult(
        int ServerPacketsSent,
        int LocalPacketsSent,
        int TotalPacketsSent,
        int LocalAdaptersUsed,
        string? MacAddress,
        IReadOnlyList<string> Targets,
        string? DiagnosticNote);

    /// <summary>Sends Wake-on-LAN magic packets via both the Backend relay and local LAN broadcast interfaces.</summary>
    public async Task<WakeDeviceResult> WakeDeviceDetailedAsync(Guid deviceId, CancellationToken ct = default)
    {
        using var res = await SendAuthorizedAsync(
            HttpMethod.Post,
            $"{_backendBaseUrl}/api/devices/{deviceId}/wake",
            ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw CreateAuthException((int)res.StatusCode, body, "Could not send the wake packet");

        using var doc = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        var root = doc.RootElement;
        var serverSent = root.TryGetProperty("sent", out var sentEl) ? sentEl.GetInt32() : 0;
        var macAddress = root.TryGetProperty("macAddress", out var macEl) ? macEl.GetString() : null;
        var reportedPrivateIp = root.TryGetProperty("reportedPrivateIp", out var ipEl) ? ipEl.GetString() : null;

        var targets = new List<string>();
        if (root.TryGetProperty("targets", out var targetsEl) && targetsEl.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var item in targetsEl.EnumerateArray())
            {
                if (item.GetString() is { Length: > 0 } t)
                    targets.Add($"server:{t}");
            }
        }

        var localSummary = await WakeOnLanHelper.SendLocalLanMagicPacketsAsync(macAddress, reportedPrivateIp, ct: ct);
        foreach (var target in localSummary.Targets)
            targets.Add($"lan:{target}");

        var totalSent = serverSent + localSummary.PacketsSent;
        return new WakeDeviceResult(
            ServerPacketsSent: serverSent,
            LocalPacketsSent: localSummary.PacketsSent,
            TotalPacketsSent: totalSent,
            LocalAdaptersUsed: localSummary.AdaptersUsed,
            MacAddress: localSummary.NormalizedMac ?? macAddress,
            Targets: targets,
            DiagnosticNote: localSummary.DiagnosticNote);
    }

    /// <summary>Sends Wake-on-LAN magic packets to the Host; returns the number dispatched.</summary>
    public async Task<int> WakeDeviceAsync(Guid deviceId, CancellationToken ct = default)
    {
        var result = await WakeDeviceDetailedAsync(deviceId, ct);
        return result.TotalPacketsSent;
    }

    private async Task InvokeDeviceCommandAsync(string method, object payload, CancellationToken ct)
    {
        await EnsureControlHubConnectedAsync(ct).ConfigureAwait(false);

        if (_hubConnection is null || _hubConnection.State != HubConnectionState.Connected)
        {
            throw new InvalidOperationException(
                "The control connection to the Leo Access server is not ready yet. Wait for the connection indicator to go green and try again.");
        }

        await _hubConnection.InvokeAsync(method, payload, ct);
    }

    /// <summary>
    /// Sends an authenticated REST request, refreshing the access token when it is close to expiry and
    /// retrying once after a 401. Used by binary downloads and low-frequency commands that previously
    /// failed outright once the one-hour access token expired.
    /// </summary>
    private void Authorize(HttpRequestMessage request)
    {
        EnsureAuthenticated();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _auth!.AccessToken);
    }

    private async Task<HttpResponseMessage> SendAuthorizedAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken ct,
        HttpClient? client = null)
    {
        EnsureAuthenticated();
        if (_auth!.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1)
            && !string.IsNullOrWhiteSpace(_auth.RefreshToken))
        {
            await RefreshSessionAsync(ct);
        }

        HttpRequestMessage CreateRequest()
        {
            var request = requestFactory();
            Authorize(request);
            var stepUp = ValidStepUpToken;
            if (!string.IsNullOrWhiteSpace(stepUp))
                request.Headers.TryAddWithoutValidation("X-Step-Up-Token", stepUp);
            return request;
        }

        var request = CreateRequest();
        var response = await (client ?? _httpClient)
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        request.Dispose();

        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized
            && !string.IsNullOrWhiteSpace(_auth.RefreshToken))
        {
            response.Dispose();
            try
            {
                await RefreshSessionAsync(ct);
                request = CreateRequest();
                response = await (client ?? _httpClient)
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                request.Dispose();
            }
            catch
            {
                SessionInvalidated?.Invoke("Your session could not be refreshed. Sign in again.");
                throw;
            }
        }

        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            SessionInvalidated?.Invoke("Your session is no longer valid. Sign in again with your updated credentials.");

        return response;
    }

    private async Task<HttpResponseMessage> SendAuthorizedAsync(
        HttpMethod method,
        string url,
        CancellationToken ct,
        HttpClient? client = null)
    {
        EnsureAuthenticated();
        if (_auth!.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1)
            && !string.IsNullOrWhiteSpace(_auth.RefreshToken))
        {
            await RefreshSessionAsync(ct);
        }

        async Task<HttpResponseMessage> SendOnceAsync()
        {
            using var request = new HttpRequestMessage(method, url);
            Authorize(request);
            var stepUp = ValidStepUpToken;
            if (!string.IsNullOrWhiteSpace(stepUp))
                request.Headers.TryAddWithoutValidation("X-Step-Up-Token", stepUp);
            return await (client ?? _httpClient)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
        }

        var response = await SendOnceAsync();
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized
            && !string.IsNullOrWhiteSpace(_auth.RefreshToken))
        {
            response.Dispose();
            try
            {
                await RefreshSessionAsync(ct);
                response = await SendOnceAsync();
            }
            catch
            {
                // Do not replay the request with the same expired token: it only adds a
                // guaranteed 401 round-trip and hides the real refresh failure.
                SessionInvalidated?.Invoke("Your session could not be refreshed. Sign in again.");
                throw;
            }
        }

        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            SessionInvalidated?.Invoke("Your session is no longer valid. Sign in again with your updated credentials.");

        return response;
    }

    public async Task<byte[]> DownloadInvitationHandoffFileAsync(Guid invitationId, string rawToken, CancellationToken ct = default)
    {
        using var res = await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"{_backendBaseUrl}/api/invitations/{invitationId}/handoff-file")
            {
                Content = JsonContent.Create(new DownloadInvitationPackageRequestDto(rawToken.Trim()), options: JsonOptions)
            },
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw CreateAuthException((int)res.StatusCode, err, "Could not download invitation hand-off file");
        }

        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    private static AuthApiException CreateAuthException(int statusCode, string responseBody, string fallbackPrefix)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<AuthErrorResponseDto>(responseBody, JsonOptions);
            if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.Error))
            {
                return new AuthApiException(
                    parsed.Error,
                    statusCode,
                    parsed.Code,
                    parsed.CanResendVerification,
                    parsed.Email);
            }
        }
        catch
        {
            // Fall through to generic JSON/raw error handling.
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String)
            {
                var code = doc.RootElement.TryGetProperty("code", out var codeProp) && codeProp.ValueKind == JsonValueKind.String
                    ? codeProp.GetString()
                    : null;
                var email2FaReq = doc.RootElement.TryGetProperty("emailTwoFactorRequired", out var e2fProp) && e2fProp.ValueKind == JsonValueKind.True;
                Guid? challengeId = null;
                if (doc.RootElement.TryGetProperty("emailTwoFactorChallengeId", out var cidProp)
                    && cidProp.ValueKind == JsonValueKind.String
                    && Guid.TryParse(cidProp.GetString(), out var parsedCid))
                {
                    challengeId = parsedCid;
                }
                return new AuthApiException(errProp.GetString()!, statusCode, code, emailTwoFactorRequired: email2FaReq, emailTwoFactorChallengeId: challengeId);
            }
        }
        catch
        {
            // Raw text fallback.
        }

        return new AuthApiException($"{fallbackPrefix} ({statusCode}): {AuditSecretRedactor.Sanitize(responseBody)}", statusCode);
    }

    public async Task SignOutAsync(CancellationToken ct = default)
    {
        if (_auth is not null && !string.IsNullOrWhiteSpace(_backendBaseUrl))
        {
            try
            {
                using var res = await SendAuthorizedAsync(
                    () => new HttpRequestMessage(HttpMethod.Post, $"{_backendBaseUrl}/api/auth/logout")
                    {
                        Content = JsonContent.Create(new LogoutRequestDto(_auth.RefreshToken), options: JsonOptions)
                    },
                    ct);
            }
            catch
            {
                // Best-effort sign-out notification.
            }
        }

        _intentionalDisconnectInProgress = true;
        // Signing out revokes the session token but keeps securely saved Remember Me credentials.
        _configStore.ClearRememberedSessionToken();
        StopClipboardSync();
        _auth = null;
        _activeSessionId = null;
        _activeHostDeviceId = null;
        _activeHostDisplayName = null;
        _activeSessionPermissions = DevicePermission.None;
        _currentControllerDevice = null;
        _currentControllerTrustStatus = ControllerTrustStatus.PendingApproval;
        _stepUpValidUntilUtc = null;
        _stepUpToken = null;
        _stepUpEnforced = null;
        _lastFrameNumber = 0;
        _recoveryDeadlineUtc = null;
        _recoveryCancelledByUser = false;
        Volatile.Write(ref _lastRecoveryProgress, null);
        CancelActiveRecovery();
        await StopWebRtcMediaSessionAsync();
        if (_hubConnection is not null)
        {
            await _hubConnection.DisposeAsync();
            _hubConnection = null;
            HubStateChanged?.Invoke(HubConnectionState.Disconnected);
        }
        _intentionalDisconnectInProgress = false;
        SessionEnded?.Invoke("Signed out.");
        StatusMessage?.Invoke("Signed out.");
    }

    public async Task<LoginResponseDto> RefreshSessionAsync(CancellationToken ct = default)
    {
        EnsureAuthenticated();
        var authAtEntry = _auth;

        await _refreshLock.WaitAsync(ct);
        try
        {
            // Another caller may have already refreshed while we waited for the lock. Reusing our
            // captured (now rotated) refresh token would trip the server's reuse detection and
            // sign the whole session out, so return the fresh session instead.
            if (!ReferenceEquals(_auth, authAtEntry)
                && _auth is not null
                && _auth.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
            {
                return _auth;
            }

            var authBeforeRefresh = _auth;
            if (authBeforeRefresh is null)
                throw new InvalidOperationException("The session was signed out while refreshing.");
            var refreshToken = authBeforeRefresh.RefreshToken;
            if (string.IsNullOrWhiteSpace(refreshToken))
                throw new InvalidOperationException("No refresh token is available for session renewal.");

            using var res = await _httpClient.PostAsJsonAsync(
                $"{_backendBaseUrl}/api/auth/refresh",
                new RefreshTokenRequestDto(refreshToken),
                JsonOptions,
                ct);

            if (!res.IsSuccessStatusCode)
            {
                var err = await res.Content.ReadAsStringAsync(ct);
                throw new InvalidOperationException($"Session refresh failed ({(int)res.StatusCode}): {err}");
            }

            var refreshed = await res.Content.ReadFromJsonAsync<LoginResponseDto>(JsonOptions, ct)
                ?? throw new InvalidOperationException("Empty refresh response.");
            _auth = refreshed;
            try
            {
                var cfg = _configStore.Load();
                if (cfg.RememberMeEnabled
                    && !string.IsNullOrWhiteSpace(refreshed.RefreshToken)
                    && !string.IsNullOrWhiteSpace(refreshed.Email))
                {
                    _configStore.SaveRememberedSession(_backendBaseUrl, refreshed.Email, refreshed.RefreshToken);
                }
            }
            catch
            {
                // A config write failure must not fail an otherwise successful refresh.
            }
            return refreshed;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task<IReadOnlyList<DeviceDto>> GetAuthorisedDevicesAsync(CancellationToken ct = default)
    {
        using var res = await SendAuthorizedAsync(HttpMethod.Get, $"{_backendBaseUrl}/api/devices?includePending=true", ct);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<List<DeviceDto>>(JsonOptions, ct) ?? new List<DeviceDto>();
    }

    public Task<OverviewDto> GetOverviewAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<OverviewDto>(HttpMethod.Get, "/api/overview", payload: null, ct);

    public Task<EnrolmentTokenDto> CreateClientInvitationTokenAsync(
        string? targetDeviceName = null,
        int expiresInMinutes = 1440,
        bool autoApprove = false,
        bool enableUnattended = false,
        DevicePermission grantedPermissions = DevicePermissionBundles.FullStealth,
        Guid? ownerUserId = null,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<EnrolmentTokenDto>(
            HttpMethod.Post,
            "/api/devices/enrolment-token",
            new CreateEnrolmentTokenRequestDto(
                TargetDeviceName: string.IsNullOrWhiteSpace(targetDeviceName) ? null : targetDeviceName.Trim(),
                OwnerUserId: ownerUserId,
                ExpiresInMinutes: expiresInMinutes,
                AutoApprove: autoApprove,
                EnableUnattended: enableUnattended,
                TargetDeviceId: null,
                GrantedPermissions: grantedPermissions),
            ct);

    public string BuildShareableInvitationLink(string rawToken)
    {
        if (string.IsNullOrWhiteSpace(_backendBaseUrl))
            throw new InvalidOperationException("Backend base URL is not configured; connect to your LeoAccess server before building an invitation link.");
        return $"{_backendBaseUrl.TrimEnd('/')}/invite/{Uri.EscapeDataString(rawToken)}";
    }

    public Task<InvitationCreatedDto> CreateOneLinkInvitationAsync(
        CreateInvitationRequestDto request,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<InvitationCreatedDto>(
            HttpMethod.Post,
            "/api/invitations",
            request,
            ct);

    public Task<IReadOnlyList<InvitationSummaryDto>> ListInvitationsAsync(string? scope = null, CancellationToken ct = default)
    {
        var path = string.IsNullOrWhiteSpace(scope)
            ? "/api/invitations"
            : $"/api/invitations?scope={Uri.EscapeDataString(scope.Trim())}";
        return SendJsonAuthorizedAsync<IReadOnlyList<InvitationSummaryDto>>(
            HttpMethod.Get,
            path,
            payload: null,
            ct);
    }

    public Task<HostCreditWalletDto> GetCreditWalletAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<HostCreditWalletDto>(HttpMethod.Get, "/api/credits/wallet", payload: null, ct);

    public Task<UserNotificationListDto> GetNotificationsAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<UserNotificationListDto>(
            HttpMethod.Get, "/api/notifications", payload: null, ct);

    public Task<MarkNotificationsReadResponseDto> MarkNotificationReadAsync(Guid notificationId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<MarkNotificationsReadResponseDto>(
            HttpMethod.Post, $"/api/notifications/{notificationId:D}/read", payload: null, ct);

    public Task<MarkNotificationsReadResponseDto> MarkAllNotificationsReadAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<MarkNotificationsReadResponseDto>(
            HttpMethod.Post, "/api/notifications/read-all", payload: null, ct);

    public Task<MarkNotificationsReadResponseDto> ClearReadNotificationsAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<MarkNotificationsReadResponseDto>(
            HttpMethod.Delete, "/api/notifications/read", payload: null, ct);

    public Task<UserNotificationDto> CreateSoftwareUpdateNotificationAsync(
        string version,
        string? releaseNotes = null,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<UserNotificationDto>(
            HttpMethod.Post,
            "/api/notifications/software-update",
            new CreateSoftwareUpdateNotificationRequestDto(version, releaseNotes),
            ct);

    public Task<ControllerAccountDetailDto> GetControllerAccountDetailsAsync(Guid userId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<ControllerAccountDetailDto>(HttpMethod.Get, $"/api/users/{userId}/details", payload: null, ct);

    public Task<IssueHostCreditsResponseDto> IssueHostCreditsAsync(Guid userId, int quantity, string reason, string? idempotencyKey = null, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<IssueHostCreditsResponseDto>(
            HttpMethod.Post,
            $"/api/users/{userId}/credits",
            new IssueHostCreditsRequestDto(quantity, reason, idempotencyKey),
            ct);

    public Task<ServerMigrationStatusDto> GetServerMigrationStatusAsync(CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<ServerMigrationStatusDto>(HttpMethod.Get, "/api/server-migration/status", payload: null, ct);

    public Task<TestServerEndpointResultDto> TestServerEndpointAsync(string targetBackendBaseUrl, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<TestServerEndpointResultDto>(
            HttpMethod.Post,
            "/api/server-migration/test-endpoint",
            new TestServerEndpointRequestDto(targetBackendBaseUrl),
            ct);

    public Task<ServerMigrationStatusDto> StageServerMigrationAsync(string replacementBackendBaseUrl, string? reason = null, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<ServerMigrationStatusDto>(
            HttpMethod.Post,
            "/api/server-migration/stage",
            new StageServerMigrationRequestDto(replacementBackendBaseUrl, reason),
            ct);

    public Task<ServerMigrationStatusDto> CommitServerMigrationAsync(string? reason = null, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<ServerMigrationStatusDto>(
            HttpMethod.Post,
            "/api/server-migration/commit",
            new CommitOrRollbackMigrationRequestDto(reason),
            ct);

    public Task<ServerMigrationStatusDto> RollbackServerMigrationAsync(string? reason = null, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<ServerMigrationStatusDto>(
            HttpMethod.Post,
            "/api/server-migration/rollback",
            new CommitOrRollbackMigrationRequestDto(reason),
            ct);

    public Task<InvitationSummaryDto> MarkInvitationDeliveredAsync(Guid invitationId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<InvitationSummaryDto>(
            HttpMethod.Post,
            $"/api/invitations/{invitationId}/delivered",
            payload: null,
            ct);

    public Task<InvitationLinkDto> GetInvitationLinkAsync(Guid invitationId, CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<InvitationLinkDto>(
            HttpMethod.Get,
            $"/api/invitations/{invitationId}/link",
            payload: null,
            ct);

    public async Task DeleteInvitationLinkAsync(Guid invitationId, CancellationToken ct = default)
    {
        using var res = await SendAuthorizedAsync(
            HttpMethod.Delete,
            $"{_backendBaseUrl}/api/invitations/{invitationId}/link",
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            var structured = TryExtractErrorMessage(body);
            throw new InvalidOperationException(
                $"DELETE /api/invitations/{invitationId}/link failed ({(int)res.StatusCode}): {(string.IsNullOrWhiteSpace(structured) ? body : structured)}");
        }
    }

    public async Task DeleteInvitationAsync(Guid invitationId, CancellationToken ct = default)
    {
        using var res = await SendAuthorizedAsync(
            HttpMethod.Delete,
            $"{_backendBaseUrl}/api/invitations/{invitationId}",
            ct);
        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            var structured = TryExtractErrorMessage(body);
            throw new InvalidOperationException(
                $"DELETE /api/invitations/{invitationId} failed ({(int)res.StatusCode}): {(string.IsNullOrWhiteSpace(structured) ? body : structured)}");
        }
    }

    public Task<InvitationSummaryDto> UpdateInvitationLinkAsync(
        Guid invitationId,
        string? linkName,
        DevicePermission? permissions,
        DateTimeOffset? expiresAt,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<InvitationSummaryDto>(
            HttpMethod.Post,
            $"/api/invitations/{invitationId}/update",
            new UpdateInvitationLinkRequestDto(linkName, permissions, expiresAt),
            ct);

    public Task<InvitationSummaryDto> RenameInvitationLinkAsync(
        Guid invitationId,
        string linkName,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<InvitationSummaryDto>(
            HttpMethod.Post,
            $"/api/invitations/{invitationId}/rename",
            new RenameInvitationLinkRequestDto(linkName),
            ct);

    public Task<InvitationSummaryDto> UpdateInvitationLinkPermissionsAsync(
        Guid invitationId,
        DevicePermission permissions,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<InvitationSummaryDto>(
            HttpMethod.Post,
            $"/api/invitations/{invitationId}/permissions",
            new UpdateInvitationPermissionsRequestDto(permissions),
            ct);

    public Task<InvitationSummaryDto> RevokeOneLinkInvitationAsync(
        Guid invitationId,
        bool linkOnly = false,
        CancellationToken ct = default) =>
        SendJsonAuthorizedAsync<InvitationSummaryDto>(
            HttpMethod.Post,
            $"/api/invitations/{invitationId}/revoke{(linkOnly ? "?linkOnly=true" : string.Empty)}",
            payload: null,
            ct);

    public async Task<bool> ReconnectForRefreshAsync(CancellationToken ct = default)
    {
        if (!IsSignedIn)
            return false;
        try
        {
            await EnsureControlHubConnectedAsync(ct);
            return _hubConnection?.State == HubConnectionState.Connected;
        }
        catch
        {
            return false;
        }
    }

    private async Task EnsureControlHubConnectedAsync(CancellationToken ct)
    {
        if (_hubConnection is not null && _hubConnection.State == HubConnectionState.Connected)
            return;

        if (_hubConnection is { State: HubConnectionState.Reconnecting or HubConnectionState.Connecting })
        {
            if (await WaitForHubToSettleAsync(ct).ConfigureAwait(false))
                return;
            if (_hubConnection is { State: HubConnectionState.Reconnecting or HubConnectionState.Connecting })
                throw new InvalidOperationException(
                    "The control connection to the Leo Access server is still reconnecting. Try again in a moment.");
        }

        await _controlHubConnectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_hubConnection is not null && _hubConnection.State == HubConnectionState.Connected)
                return;

            if (_hubConnection is { State: HubConnectionState.Reconnecting or HubConnectionState.Connecting })
            {
                if (await WaitForHubToSettleAsync(ct).ConfigureAwait(false))
                    return;
                if (_hubConnection is { State: HubConnectionState.Reconnecting or HubConnectionState.Connecting })
                    throw new InvalidOperationException(
                        "The control connection to the Leo Access server is still reconnecting. Try again in a moment.");
            }

            await EnsureControlHubConnectedCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _controlHubConnectLock.Release();
        }
    }

    private async Task<bool> JoinSessionChannelWithRetryAsync(Guid sessionId)
    {
        var delays = new[] { 250, 500, 1000, 2000 };
        for (var attempt = 0; attempt <= delays.Length; attempt++)
        {
            if (_hubConnection is not { State: HubConnectionState.Connected })
                return false;

            try
            {
                await _hubConnection.InvokeAsync("JoinSessionChannel", sessionId).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                StatusMessage?.Invoke($"Rejoining session channel {sessionId} failed (attempt {attempt + 1}): {AuditSecretRedactor.Sanitize(ex.Message)}");
                if (attempt >= delays.Length)
                    return false;
                await Task.Delay(delays[attempt]).ConfigureAwait(false);
            }
        }
        return false;
    }

    public long AllocateNextControlPolicySequence() => Interlocked.Increment(ref _controlPolicySequence);

    private async Task<bool> WaitForHubToSettleAsync(CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (_hubConnection is { State: HubConnectionState.Reconnecting or HubConnectionState.Connecting }
               && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        return _hubConnection?.State == HubConnectionState.Connected;
    }

    private async Task EnsureControlHubConnectedCoreAsync(CancellationToken ct)
    {
        if (_hubConnection is { State: HubConnectionState.Reconnecting or HubConnectionState.Connecting })
            return;

        if (_hubConnection is not null)
            await _hubConnection.DisposeAsync();

        var hubBuilder = new HubConnectionBuilder()
            .WithUrl($"{_backendBaseUrl}/hubs/signalling", opt =>
            {
                opt.AccessTokenProvider = async () =>
                {
                    if (_auth is not null
                        && !string.IsNullOrWhiteSpace(_auth.RefreshToken)
                        && _auth.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(2))
                    {
                        try
                        {
                            await RefreshSessionAsync(CancellationToken.None);
                        }
                        catch
                        {
                            // Fallback to current token; reconnection loop will surface expiry if refresh failed.
                        }
                    }

                    return _auth?.AccessToken;
                };
            })
            .AddJsonProtocol(opt => opt.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        _hubConnection = _hubReconnectDelays is { Length: > 0 } delays
            ? hubBuilder.WithAutomaticReconnect(delays).Build()
            : hubBuilder.WithAutomaticReconnect(new InfiniteHubRetryPolicy()).Build();

        _hubConnection.On<DeviceDto>("DeviceUpdated", dev =>
        {
            DeviceUpdated?.Invoke(dev);
            HandleActiveHostDeviceUpdate(dev);
        });
        _hubConnection.On<Guid>("DeviceDeleted", deviceId => DeviceDeleted?.Invoke(deviceId));
        _hubConnection.On<Guid>("KeylogUpdated", deviceId => KeylogUpdated?.Invoke(deviceId));
        _hubConnection.On<SessionDto>("SessionUpdated", sess =>
        {
            SessionUpdated?.Invoke(sess);
            HandleActiveSessionUpdate(sess);
        });
        _hubConnection.On<PermissionDto>("PermissionUpdated", perm => PermissionUpdated?.Invoke(perm));
        _hubConnection.On<UserDto>("UserPermissionUpdated", user => UserPermissionUpdated?.Invoke(user));
        _hubConnection.On<SessionTerminationDto>("CameraRevoked", termination =>
            CameraRevoked?.Invoke(termination.SessionId, termination.Reason));
        _hubConnection.On<DeviceCommandResultDto>("DeviceCommandResult", result =>
        {
            if (_pendingDeviceCommands.TryRemove(result.CommandId, out var completion))
                completion.TrySetResult(result);
        });
        _hubConnection.On<AuditEventDto>("AuditCreated", audit => AuditCreated?.Invoke(audit));
        _hubConnection.On<InvitationSummaryDto>("InvitationUpdated", inv => InvitationUpdated?.Invoke(inv));
        _hubConnection.On<DeviceDto>("RepeatInvitationPending", item => RepeatInvitationPendingReceived?.Invoke(item));
        _hubConnection.On<RepeatInvitationResolutionDto>("RepeatInvitationResolved", res => RepeatInvitationResolvedReceived?.Invoke(res));
        _hubConnection.On<UserNotificationDto>("NotificationCreated", notification => NotificationCreated?.Invoke(notification));
        _hubConnection.On<ControllerDeviceDto>("ControllerDeviceUpdated", ctrl =>
        {
            if (ctrl.Id == _controllerDeviceId)
            {
                _currentControllerDevice = ctrl;
                _currentControllerTrustStatus = ctrl.TrustStatus;
                if (ctrl.TrustStatus == ControllerTrustStatus.Revoked && _activeSessionId is not null)
                {
                    _activeSessionId = null;
                    _activeSessionPermissions = DevicePermission.None;
                    CancelActiveRecovery();
                    _ = Task.Run(() => StopWebRtcMediaSessionAsync());
                    SessionEnded?.Invoke("Current User workstation revoked by administrator.");
                }
            }
            ControllerDeviceUpdated?.Invoke(ctrl);
        });
        _hubConnection.On<CaptureFramePreviewDto>("ReceiveCapturedFrame", frame =>
        {
            if (_activeSessionId is not Guid activeId || activeId == Guid.Empty || frame.SessionId != activeId)
                return;
            if (frame.FrameNumber <= Interlocked.Read(ref _lastFrameNumber))
                return;
            Interlocked.Exchange(ref _lastFrameNumber, frame.FrameNumber);
            CapturedFrameReceived?.Invoke(frame);
        });
        _hubConnection.On<CaptureDiagnosticsDto>("ReceiveCaptureDiagnostics", diag =>
        {
            if (_activeSessionId is not Guid activeId || activeId == Guid.Empty || diag.SessionId != activeId)
                return;
            CaptureDiagnosticsReceived?.Invoke(diag);
        });
        _hubConnection.On<HostCursorPositionDto>("ReceiveHostCursor", cursor =>
        {
            if (_activeSessionId is not Guid activeId || activeId == Guid.Empty || cursor.SessionId != activeId)
                return;
            HostCursorReceived?.Invoke(cursor);
        });
        _hubConnection.On<OfferDto>("ReceiveOffer", offer =>
        {
            if (_activeSessionId is not Guid activeId || activeId == Guid.Empty || offer.SessionId != activeId)
                return;
            OfferReceived?.Invoke(offer);
        });
        _hubConnection.On<AnswerDto>("ReceiveAnswer", answer =>
        {
            if (_activeSessionId is not Guid activeId || activeId == Guid.Empty || answer.SessionId != activeId)
                return;
            AnswerReceived?.Invoke(answer);
            if (_activeWebRtcSession is { IsDisposed: false } session && session.SessionId == answer.SessionId)
                EnqueueWebRtcSignal(() => HandleIncomingAnswerAsync(answer));
        });
        _hubConnection.On<IceCandidateDto>("ReceiveIceCandidate", candidate =>
        {
            if (_activeSessionId is not Guid activeId || activeId == Guid.Empty || candidate.SessionId != activeId)
                return;
            IceCandidateReceived?.Invoke(candidate);
            if (_activeWebRtcSession is { IsDisposed: false } session && session.SessionId == candidate.SessionId)
                EnqueueWebRtcSignal(() => HandleIncomingIceCandidateAsync(candidate));
        });
        _hubConnection.On<AnswerDto>("CameraAnswer", answer => CameraAnswerReceived?.Invoke(answer));
        _hubConnection.On<IceCandidateDto>("CameraIceCandidate", candidate => CameraIceCandidateReceived?.Invoke(candidate));
        _hubConnection.On<CameraStreamStatusDto>("ReceiveCameraStatus", status => CameraStatusReceived?.Invoke(status));
        _hubConnection.On<IceRestartRequestDto>("ReceiveIceRestart", restart =>
        {
            if (_activeSessionId is not Guid activeId || activeId == Guid.Empty || restart.SessionId != activeId)
                return;
            IceRestartRequested?.Invoke(restart);
        });
        _hubConnection.On<WebRtcNegotiationStateDto>("ReceiveWebRtcNegotiationState", state =>
        {
            if (_activeSessionId is not Guid activeId || activeId == Guid.Empty || state.SessionId != activeId)
                return;
            WebRtcNegotiationStateReceived?.Invoke(state);
            HandleNegotiationRecoverySignal(activeId, state);
        });
        _hubConnection.On<AdaptiveQualityStatusDto>("ReceiveAdaptiveQualityStatus", status =>
        {
            if (_activeSessionId is not Guid activeId || activeId == Guid.Empty || status.SessionId != activeId)
                return;
            AdaptiveQualityStatusReceived?.Invoke(status);
            _activeWebRtcSession?.RecordHostAdaptiveQualityStatus(status);
        });
        _hubConnection.On<RemoteInputDiagnosticsDto>("ReceiveRemoteInputDiagnostics", diag =>
        {
            if (_activeSessionId is not Guid activeId || activeId == Guid.Empty || diag.SessionId != activeId)
                return;
            RemoteInputDiagnosticsReceived?.Invoke(diag);
        });

        _hubConnection.On<ClipboardTextDto>("ReceiveClipboardText", payload =>
        {
            if (_activeSessionId is Guid activeId && activeId != Guid.Empty && payload.SessionId == activeId)
                _clipboardSync?.ApplyRemoteText(payload.Text);
        });
        _hubConnection.On<ControlPolicyStateDto>("ReceiveControlPolicyState", policy =>
        {
            if (_activeSessionId is not Guid activeId || activeId == Guid.Empty || policy.SessionId != activeId)
                return;
            ControlPolicyStateReceived?.Invoke(policy);
        });
        _hubConnection.On<SessionTerminationDto>("SessionRevoked", term =>
        {
            if (_activeSessionId is Guid activeId && (term.SessionId == activeId || term.SessionId == Guid.Empty))
            {
                _activeSessionId = null;
                _activeHostDeviceId = null;
                _activeSessionPermissions = DevicePermission.None;
                _lastFrameNumber = 0;
                _recoveryDeadlineUtc = null;
                _recoveryCancelledByUser = false;
                CancelActiveRecovery();
                var userEnded = IsUserEndedReason(term.Reason);
                EmitRecoveryProgress(new SessionRecoveryProgressDto(
                    activeId,
                    userEnded ? SessionRecoveryState.SessionEnded : SessionRecoveryState.AccessRevoked,
                    userEnded ? RecoveryFailureCategory.UserTerminatedSession : RecoveryFailureCategory.AccessRevoked,
                    0,
                    _recoveryBackoff.MaxAttempts,
                    null,
                    null,
                    userEnded ? "Session Ended" : "Host could not be reached",
                    userEnded ? "The remote session was ended." : $"Host could not be reached. {term.Reason}".TrimEnd(),
                    CanCancel: false,
                    CanRetryNow: false,
                    RequiresNewConnection: true));
                _ = Task.Run(() => StopWebRtcMediaSessionAsync());
                SessionEnded?.Invoke($"Session {term.SessionId} revoked: {term.Reason}");
            }
            StatusMessage?.Invoke($"Session {term.SessionId} revoked: {term.Reason}");
        });
        _hubConnection.Reconnecting += ex =>
        {
            HubStateChanged?.Invoke(HubConnectionState.Reconnecting);
            if (_activeSessionId is Guid activeId && activeId != Guid.Empty && !_recoveryCancelledByUser)
            {
                _recoveryDeadlineUtc ??= DateTimeOffset.UtcNow.Add(_recoveryGracePeriod);
                EmitRecoveryProgress(new SessionRecoveryProgressDto(
                    activeId,
                    SessionRecoveryState.BackendUnavailable,
                    RecoveryFailureCategory.BackendOutage,
                    Volatile.Read(ref _consecutiveRecoveryFailures),
                    _recoveryBackoff.MaxAttempts,
                    DateTimeOffset.UtcNow.AddSeconds(2),
                    _recoveryDeadlineUtc,
                    "Reconnecting",
                    "Control connection interrupted — automatically reconnecting to the LeoAccess server...",
                    CanCancel: true,
                    CanRetryNow: true,
                    RequiresNewConnection: false));
            }
            StatusMessage?.Invoke(ex is null
                ? "SignalR control connection lost; attempting automatic reconnect..."
                : $"SignalR control connection lost ({AuditSecretRedactor.Sanitize(ex.Message)}); attempting automatic reconnect...");
            return Task.CompletedTask;
        };
        _hubConnection.Reconnected += async reconnectId =>
        {
            HubStateChanged?.Invoke(HubConnectionState.Connected);
            StatusMessage?.Invoke("SignalR control connection reconnected.");
            if (AppRoles.IsAdministrator(_auth?.Role))
            {
                try
                {
                    await _hubConnection.InvokeAsync("SubscribeControlEvents");
                }
                catch
                {
                    // Best-effort control event re-subscription.
                }
            }

            if (_activeSessionId is Guid activeId && activeId != Guid.Empty)
            {
                var rejoined = await JoinSessionChannelWithRetryAsync(activeId).ConfigureAwait(false);
                if (!rejoined)
                {
                    StatusMessage?.Invoke("The active session channel could not be rejoined after reconnect.");
                    if (_activeSessionId == activeId)
                    {
                        _activeSessionId = null;
                        _activeHostDeviceId = null;
                        _lastFrameNumber = 0;
                        CancelActiveRecovery();
                        _ = Task.Run(() => StopWebRtcMediaSessionAsync());
                        SessionEnded?.Invoke("SignalR reconnected but the active session channel was no longer available.");
                    }
                    return;
                }

                SessionChannelRejoined?.Invoke(activeId);

                if (!_recoveryCancelledByUser)
                {
                    Volatile.Write(ref _consecutiveRecoveryFailures, 0);
                    EnqueueWebRtcSignal(async () =>
                    {
                        if (_activeSessionId != activeId || _recoveryCancelledByUser)
                            return;

                        var current = ActiveWebRtcSession;
                        if (current is null || current.IsDisposed || !current.IsPeerConnected)
                        {
                            await TriggerIceRecoveryAsync(activeId, "SignalRReconnected").ConfigureAwait(false);
                        }
                    });
                }
            }
        };
        _hubConnection.Closed += _closedEx =>
        {
            HubStateChanged?.Invoke(HubConnectionState.Disconnected);
            if (_intentionalDisconnectInProgress || Volatile.Read(ref _disposed) != 0)
                return Task.CompletedTask;

            if (_activeSessionId is Guid activeId && activeId != Guid.Empty)
            {
                if (_recoveryCancelledByUser || (_recoveryDeadlineUtc is DateTimeOffset dl && DateTimeOffset.UtcNow >= dl))
                {
                    _activeSessionId = null;
                    _activeHostDeviceId = null;
                    _lastFrameNumber = 0;
                    CancelActiveRecovery();
                    _ = Task.Run(() => StopWebRtcMediaSessionAsync());
                    SessionEnded?.Invoke("SignalR control connection closed.");
                }
                else
                {
                    _recoveryDeadlineUtc ??= DateTimeOffset.UtcNow.Add(_recoveryGracePeriod);
                    EmitRecoveryProgress(new SessionRecoveryProgressDto(
                        activeId,
                        SessionRecoveryState.BackendUnavailable,
                        RecoveryFailureCategory.BackendOutage,
                        Volatile.Read(ref _consecutiveRecoveryFailures),
                        _recoveryBackoff.MaxAttempts,
                        DateTimeOffset.UtcNow.AddSeconds(2),
                        _recoveryDeadlineUtc,
                        "Reconnecting",
                        "Control connection closed unexpectedly — retrying within the session grace window...",
                        CanCancel: true,
                        CanRetryNow: true,
                        RequiresNewConnection: false));
                    EnqueueWebRtcSignal(() => TriggerIceRecoveryAsync(activeId, "SignalRClosed"));
                }
            }
            return Task.CompletedTask;
        };

        await _hubConnection.StartAsync(ct);
        HubStateChanged?.Invoke(_hubConnection.State);
        if (AppRoles.IsAdministrator(_auth?.Role))
        {
            await _hubConnection.InvokeAsync("SubscribeControlEvents", ct);
        }
    }

    internal void HandleActiveHostDeviceUpdate(DeviceDto dev)
    {
        if (_activeHostDeviceId is not Guid hostId || dev.Id != hostId)
            return;

        var previousStatus = _lastKnownHostStatus;
        _lastKnownHostStatus = dev.Status;
        if (_activeSessionId is not Guid activeId || activeId == Guid.Empty)
            return;

        if (dev.IsRevoked || dev.Status == DeviceStatus.Revoked)
        {
            _activeSessionId = null;
            _activeHostDeviceId = null;
            _activeSessionPermissions = DevicePermission.None;
            _lastFrameNumber = 0;
            _recoveryDeadlineUtc = null;
            _recoveryCancelledByUser = false;
            CancelActiveRecovery();
            EmitRecoveryProgress(new SessionRecoveryProgressDto(
                activeId,
                SessionRecoveryState.AccessRevoked,
                RecoveryFailureCategory.AccessRevoked,
                0,
                _recoveryBackoff.MaxAttempts,
                null,
                null,
                "Host could not be reached",
                $"Host {dev.DisplayName} could not be reached. Reconnection stopped.",
                CanCancel: false,
                CanRetryNow: false,
                RequiresNewConnection: true));
            _ = Task.Run(() => StopWebRtcMediaSessionAsync());
            SessionEnded?.Invoke($"Session {activeId} ended because Host {dev.DisplayName} was revoked.");
            return;
        }

        if (dev.Status == DeviceStatus.Sleeping)
        {
            _recoveryDeadlineUtc ??= DateTimeOffset.UtcNow.Add(_recoveryGracePeriod);
            EmitRecoveryProgress(new SessionRecoveryProgressDto(
                activeId,
                SessionRecoveryState.WaitingForWindowsResume,
                RecoveryFailureCategory.HostSleepingOrUnreachable,
                Volatile.Read(ref _consecutiveRecoveryFailures),
                _recoveryBackoff.MaxAttempts,
                NextRetryAtUtc: null,
                GracePeriodExpiresAtUtc: _recoveryDeadlineUtc,
                Headline: "Waiting for Windows to Resume",
                Detail: dev.AvailabilityDetail ?? $"{dev.DisplayName} entered Windows sleep. LeoAccess will reconnect automatically once it wakes.",
                CanCancel: !_recoveryCancelledByUser,
                CanRetryNow: true,
                RequiresNewConnection: false));
            return;
        }

        if (dev.Status == DeviceStatus.Unreachable)
        {
            _recoveryDeadlineUtc ??= DateTimeOffset.UtcNow.Add(_recoveryGracePeriod);
            EmitRecoveryProgress(new SessionRecoveryProgressDto(
                activeId,
                SessionRecoveryState.HostSleepingOrUnreachable,
                RecoveryFailureCategory.HostSleepingOrUnreachable,
                Volatile.Read(ref _consecutiveRecoveryFailures),
                _recoveryBackoff.MaxAttempts,
                NextRetryAtUtc: null,
                GracePeriodExpiresAtUtc: _recoveryDeadlineUtc,
                Headline: "Host Sleeping or Unreachable",
                Detail: dev.AvailabilityDetail ?? $"{dev.DisplayName} lost network contact or entered sleep. Waiting to reconnect within the grace window.",
                CanCancel: !_recoveryCancelledByUser,
                CanRetryNow: true,
                RequiresNewConnection: false));
            return;
        }

        if (dev.Status is DeviceStatus.Online or DeviceStatus.InSession
            && !_recoveryCancelledByUser
            && (_recoveryDeadlineUtc is null || DateTimeOffset.UtcNow < _recoveryDeadlineUtc))
        {
            if (dev.IsInteractiveSessionLocked == true)
            {
                EmitRecoveryProgress(new SessionRecoveryProgressDto(
                    activeId,
                    SessionRecoveryState.WaitingForWindowsUnlock,
                    RecoveryFailureCategory.HostSleepingOrUnreachable,
                    0,
                    _recoveryBackoff.MaxAttempts,
                    null,
                    _recoveryDeadlineUtc,
                    "WINDOWS LOCKED",
                    $"{dev.DisplayName} is locked. Viewing the Windows lock screen; use Unlock to sign in.",
                    CanCancel: true,
                    CanRetryNow: true,
                    RequiresNewConnection: false));
            }

            var wasHostUnavailable = previousStatus is DeviceStatus.Sleeping or DeviceStatus.Unreachable or DeviceStatus.Offline or DeviceStatus.Reconnecting;
            var current = ActiveWebRtcSession;
            if (wasHostUnavailable && (current is null || current.IsDisposed || !current.IsPeerConnected))
            {
                // Host woke up and re-registered — reset exhausted retry counter so wake recovery always runs cleanly!
                Volatile.Write(ref _consecutiveRecoveryFailures, 0);
                EnqueueWebRtcSignal(async () =>
                {
                    if (_activeSessionId != activeId || _recoveryCancelledByUser)
                        return;
                    var s = ActiveWebRtcSession;
                    if (s is null || s.IsDisposed || !s.IsPeerConnected)
                    {
                        await TriggerIceRecoveryAsync(activeId, "HostBackOnline").ConfigureAwait(false);
                    }
                });
            }
        }
    }

    internal void HandleActiveSessionUpdate(SessionDto sess)
    {
        if (_activeSessionId is not Guid activeId || sess.Id != activeId)
            return;

        if (sess.State == SessionState.Disconnected)
        {
            _recoveryDeadlineUtc = sess.RecoveryDeadlineUtc ?? _recoveryDeadlineUtc ?? DateTimeOffset.UtcNow.Add(_recoveryGracePeriod);
            var isSleep = sess.InterruptionReason?.Contains("sleep", StringComparison.OrdinalIgnoreCase) == true;
            EmitRecoveryProgress(new SessionRecoveryProgressDto(
                activeId,
                isSleep ? SessionRecoveryState.WaitingForWindowsResume : SessionRecoveryState.HostSleepingOrUnreachable,
                RecoveryFailureCategory.HostSleepingOrUnreachable,
                Volatile.Read(ref _consecutiveRecoveryFailures),
                _recoveryBackoff.MaxAttempts,
                null,
                _recoveryDeadlineUtc,
                Headline: isSleep ? "Waiting for Windows to Resume" : "Host Sleeping or Unreachable",
                Detail: sess.InterruptionReason ?? "Host connection interrupted — holding session open during grace period for automatic reconnection.",
                CanCancel: !_recoveryCancelledByUser,
                CanRetryNow: true,
                RequiresNewConnection: false));
            return;
        }

        if (SessionStateTransitions.IsTerminal(sess.State))
        {
            _activeSessionId = null;
            _activeHostDeviceId = null;
            _activeSessionPermissions = DevicePermission.None;
            _lastFrameNumber = 0;
            _recoveryDeadlineUtc = null;
            _recoveryCancelledByUser = false;
            CancelActiveRecovery();
            var userEnded = IsUserEndedReason(sess.EndReason);
            var isRevoked = sess.State == SessionState.Revoked && !userEnded;
            EmitRecoveryProgress(new SessionRecoveryProgressDto(
                activeId,
                isRevoked ? SessionRecoveryState.AccessRevoked : SessionRecoveryState.SessionEnded,
                isRevoked ? RecoveryFailureCategory.AccessRevoked : RecoveryFailureCategory.SessionNotRecoverable,
                0,
                _recoveryBackoff.MaxAttempts,
                null,
                null,
                Headline: isRevoked ? "Access Revoked" : "Session Ended",
                Detail: userEnded ? "The remote session was ended." : sess.EndReason ?? $"Session ended ({sess.State}).",
                CanCancel: false,
                CanRetryNow: false,
                RequiresNewConnection: true));
            _ = Task.Run(() => StopWebRtcMediaSessionAsync());
            SessionEnded?.Invoke($"Session {activeId} ended ({sess.State}): {sess.EndReason ?? "Closed"}");
        }
    }

    private static bool IsUserEndedReason(string? reason) =>
        !string.IsNullOrWhiteSpace(reason)
        && (reason.Contains("Terminated by LEO ACCESS User", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("You ended the remote session", StringComparison.OrdinalIgnoreCase));

    internal void HandleNegotiationRecoverySignal(Guid activeId, WebRtcNegotiationStateDto state)
    {
        if (string.Equals(state.Phase, "HostSleeping", StringComparison.OrdinalIgnoreCase))
        {
            _lastKnownHostStatus = DeviceStatus.Sleeping;
            _recoveryDeadlineUtc ??= DateTimeOffset.UtcNow.Add(_recoveryGracePeriod);
            EmitRecoveryProgress(new SessionRecoveryProgressDto(
                activeId,
                SessionRecoveryState.WaitingForWindowsResume,
                RecoveryFailureCategory.HostSleepingOrUnreachable,
                Volatile.Read(ref _consecutiveRecoveryFailures),
                _recoveryBackoff.MaxAttempts,
                null,
                _recoveryDeadlineUtc,
                Headline: "Waiting for Windows to Resume",
                Detail: state.Detail ?? "Host computer entered Windows sleep. Waiting for wake to reconnect automatically.",
                CanCancel: !_recoveryCancelledByUser,
                CanRetryNow: true,
                RequiresNewConnection: false));
            return;
        }

        if (string.Equals(state.Phase, "HostUnreachable", StringComparison.OrdinalIgnoreCase))
        {
            _lastKnownHostStatus = DeviceStatus.Unreachable;
            _recoveryDeadlineUtc ??= DateTimeOffset.UtcNow.Add(_recoveryGracePeriod);
            EmitRecoveryProgress(new SessionRecoveryProgressDto(
                activeId,
                SessionRecoveryState.HostSleepingOrUnreachable,
                RecoveryFailureCategory.HostSleepingOrUnreachable,
                Volatile.Read(ref _consecutiveRecoveryFailures),
                _recoveryBackoff.MaxAttempts,
                null,
                _recoveryDeadlineUtc,
                Headline: "Host Sleeping or Unreachable",
                Detail: state.Detail ?? "Host computer is unreachable or sleeping. Waiting for it to come back online.",
                CanCancel: !_recoveryCancelledByUser,
                CanRetryNow: true,
                RequiresNewConnection: false));
            return;
        }

        // Only an explicit HostLocked phase is authoritative. CaptureError details can
        // mention a locked/secure desktop during provider transitions on an unlocked Host.
        if (ConnectionStatusTranslator.IsHostLockedNegotiationState(state))
        {
            EmitRecoveryProgress(new SessionRecoveryProgressDto(
                activeId,
                SessionRecoveryState.WaitingForWindowsUnlock,
                RecoveryFailureCategory.HostSleepingOrUnreachable,
                0,
                _recoveryBackoff.MaxAttempts,
                null,
                _recoveryDeadlineUtc,
                Headline: "WINDOWS LOCKED",
                Detail: state.Detail ?? "Viewing the Windows lock screen on the Host; use Unlock to sign in.",
                CanCancel: false,
                CanRetryNow: false,
                RequiresNewConnection: false));
            return;
        }

        if (string.Equals(state.Phase, "HostChannelRejoined", StringComparison.OrdinalIgnoreCase)
            || string.Equals(state.Phase, "HostResumed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(state.Phase, "HostUnlocked", StringComparison.OrdinalIgnoreCase))
        {
            _lastKnownHostStatus = DeviceStatus.InSession;
            if (_recoveryCancelledByUser)
                return;

            // Reset backoff counter on Host resume/rejoin/unlock so recovery succeeds even if backoff had exhausted while laptop slept!
            Volatile.Write(ref _consecutiveRecoveryFailures, 0);
            var triggerReason = state.Phase;
            EnqueueWebRtcSignal(async () =>
            {
                if (_activeSessionId != activeId || _recoveryCancelledByUser)
                    return;

                var current = ActiveWebRtcSession;
                if (current is null || current.IsDisposed || !current.IsPeerConnected)
                {
                    await TriggerIceRecoveryAsync(activeId, triggerReason).ConfigureAwait(false);
                }
                else if (string.Equals(triggerReason, "HostUnlocked", StringComparison.OrdinalIgnoreCase))
                {
                    EmitRecoveryProgress(new SessionRecoveryProgressDto(
                        activeId,
                        SessionRecoveryState.SessionActive,
                        RecoveryFailureCategory.None,
                        0,
                        _recoveryBackoff.MaxAttempts,
                        null,
                        null,
                        "Session Active",
                        "Windows unlocked on Host — remote viewing and control resumed.",
                        CanCancel: false,
                        CanRetryNow: false,
                        RequiresNewConnection: false));
                }
            });
        }
    }

    private async Task<TResponse> SendJsonAuthorizedAsync<TResponse>(
        HttpMethod method,
        string relativePath,
        object? payload,
        CancellationToken ct,
        bool allowRefreshRetry = true)
    {
        EnsureAuthenticated();
        if (_auth!.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1)
            && !string.IsNullOrWhiteSpace(_auth.RefreshToken))
        {
            await RefreshSessionAsync(ct);
        }

        using var req = new HttpRequestMessage(method, $"{_backendBaseUrl}{relativePath}");
        if (payload is not null)
        {
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        Authorize(req);
        var stepUp = ValidStepUpToken;
        if (!string.IsNullOrWhiteSpace(stepUp))
            req.Headers.TryAddWithoutValidation("X-Step-Up-Token", stepUp);
        using var res = await _httpClient.SendAsync(req, ct);

        if (res.StatusCode == System.Net.HttpStatusCode.Unauthorized
            && allowRefreshRetry
            && !string.IsNullOrWhiteSpace(_auth!.RefreshToken))
        {
            try
            {
                await RefreshSessionAsync(ct);
                return await SendJsonAuthorizedAsync<TResponse>(method, relativePath, payload, ct, allowRefreshRetry: false);
            }
            catch
            {
                // Fall through and report original 401 cleanly.
            }
        }

        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            var statusCode = (int)res.StatusCode;
            var structured = TryExtractErrorMessage(err);

            if (statusCode == 401
                && !err.Contains("incorrect_password", StringComparison.OrdinalIgnoreCase)
                && !err.Contains("mfa_required", StringComparison.OrdinalIgnoreCase))
            {
                SessionInvalidated?.Invoke(
                    "Your session is no longer valid. Sign in again with your updated credentials.");
            }

            if (statusCode == 403)
            {
                var forbiddenDetail = !string.IsNullOrWhiteSpace(structured) ? structured : "Access denied for this operation.";
                throw new UnauthorizedAccessException($"{method} {relativePath} failed (403): {forbiddenDetail}");
            }

            if (statusCode == 404
                && string.IsNullOrWhiteSpace(structured)
                && (relativePath.StartsWith("/api/auth/profile", StringComparison.OrdinalIgnoreCase)
                    || relativePath.StartsWith("/api/credits", StringComparison.OrdinalIgnoreCase)
                    || relativePath.StartsWith("/api/server-migration", StringComparison.OrdinalIgnoreCase)
                    || relativePath.StartsWith("/api/auth/email-2fa", StringComparison.OrdinalIgnoreCase)
                    || (relativePath.StartsWith("/api/users/", StringComparison.OrdinalIgnoreCase)
                        && (relativePath.EndsWith("/credits", StringComparison.OrdinalIgnoreCase)
                            || relativePath.EndsWith("/details", StringComparison.OrdinalIgnoreCase)))))
            {
                throw new InvalidOperationException(
                    $"{method} {relativePath} failed (404): Endpoint not found on {_backendBaseUrl}. " +
                    "The connected backend server is still running an older build that has not yet been updated to Leo Access 1.1.0-universal. Deploy the new BackendDeployment package and apply EF migrations on the server.");
            }

            var detail = !string.IsNullOrWhiteSpace(structured) ? structured : err;
            throw new InvalidOperationException($"{method} {relativePath} failed ({statusCode}): {detail}");
        }

        return await res.Content.ReadFromJsonAsync<TResponse>(JsonOptions, ct)
            ?? throw new InvalidOperationException($"Empty response from {method} {relativePath}.");
    }

    private static string? TryExtractErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String)
                    return errProp.GetString();
                if (doc.RootElement.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String)
                    return msgProp.GetString();
                if (doc.RootElement.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String
                    && !string.Equals(titleProp.GetString(), "Not Found", StringComparison.OrdinalIgnoreCase))
                    return titleProp.GetString();
            }
        }
        catch
        {
            // Ignore non-JSON body.
        }

        return null;
    }

    private static string ClassifyHttpException(HttpRequestException ex)
    {
        Exception? cur = ex;
        while (cur is not null)
        {
            if (cur is AuthenticationException)
                return "TlsCertificateError";

            if (cur is SocketException sock)
            {
                return sock.SocketErrorCode switch
                {
                    SocketError.HostNotFound or SocketError.TryAgain => "DnsResolutionFailed",
                    SocketError.ConnectionRefused
                        or SocketError.NetworkUnreachable
                        or SocketError.HostUnreachable
                        or SocketError.TimedOut => "ConnectionRefusedOrFirewallBlocked",
                    _ => "ConnectionFailed"
                };
            }

            cur = cur.InnerException;
        }

        return "ConnectionFailed";
    }

    private void EnsureAuthenticated()
    {
        if (_auth is null || string.IsNullOrWhiteSpace(_backendBaseUrl))
            throw new InvalidOperationException("Sign in first before performing device or session operations.");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        NetworkChange.NetworkAddressChanged -= _networkAddressChangedHandler;
        CancelActiveRecovery();
        StopClipboardSync();
        await StopWebRtcMediaSessionAsync();

        Channel<Func<Task>>? queue;
        CancellationTokenSource? workerCts;
        Task? workerTask;
        lock (_webRtcWorkerSync)
        {
            queue = _webRtcSignalQueue;
            workerCts = _webRtcSignalWorkerCts;
            workerTask = _webRtcSignalWorkerTask;
            _webRtcSignalQueue = null;
            _webRtcSignalWorkerCts = null;
            _webRtcSignalWorkerTask = null;
        }

        queue?.Writer.TryComplete();
        if (workerCts is not null)
        {
            await workerCts.CancelAsync();
            if (workerTask is not null)
                await Task.WhenAny(workerTask, Task.Delay(TimeSpan.FromSeconds(2)));
            workerCts.Dispose();
        }

        if (_hubConnection is not null)
            await _hubConnection.DisposeAsync();
        _httpClient.Dispose();
        _mediaHttpClient.Dispose();
        _refreshLock.Dispose();
        _controlHubConnectLock.Dispose();
        _inputSendGate.Dispose();
        _webRtcSessionLock.Dispose();
        _recoveryLock.Dispose();
    }
}

