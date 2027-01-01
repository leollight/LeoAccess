using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Win32;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Ipc;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Host.Service.Configuration;
using LeoAccess.Media;
using LeoAccess.Media.Audio;
using LeoAccess.Media.Input;
using LeoAccess.Media.WebRtc;
using LeoAccess.Security;
using LeoAccess.Windows;

namespace LeoAccess.Host.Service;

public sealed partial class HostWorker : BackgroundService
{
    private readonly ILogger<HostWorker> _logger;
    private readonly DeviceConfiguration _config;
    private readonly PortableDeviceConfigStore _configStore;
    private readonly IDeviceIdentityService _identityService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly HostWorkerOptions _options;
    private readonly IHostSessionSupervisor _sessionSupervisor;
    private readonly IHostPipeClientVerifier _pipeVerifier;
    private readonly IHostApplicationLifetime? _lifetime;
    private readonly IServerMigrationSignatureVerifier _serverMigrationVerifier;

    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt;
    private HubConnection? _hubConnection;
    private NamedPipeServerStream? _activeAgentPipe;
    private string _ipcSecret = string.Empty;
    private long _outboundSeq;
    private readonly SemaphoreSlim _pipeWriteLock = new(1, 1);
    private readonly SemaphoreSlim _webRtcSessionLock = new(1, 1);
    private readonly Channel<Func<Task>> _webRtcSignalQueue = Channel.CreateUnbounded<Func<Task>>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly object _sessionStateLock = new();
    private readonly NetworkAddressChangedEventHandler _networkAddressChangedHandler;
    private readonly WindowsSuspendResumeWatcher? _powerWatcher;
    private CancellationTokenSource _controlLoopWakeCts = new();
    private readonly object _wakeLock = new();
    private WebRtcHostMediaSession? _activeWebRtcSession;
    private Guid? _activeAuthorisedSessionId;
    private Guid _activeAuthorisedControllerUserId;
    private string? _activeAuthorisedControllerIdentity;
    private string? _activeAuthorisedControllerRole;
    private Guid? _cumulativeRestartSessionId;
    private int _cumulativeIceRestartCount;
    private long _lastNetworkChangeTicks;
    private volatile bool _isSystemSuspended;
    private volatile bool _isInteractiveSessionLocked;
    private volatile bool _forceHubReconnectAfterResume;
    private DateTimeOffset? _lastSuspendedAtUtc;
    private DateTimeOffset? _lastResumedAtUtc;
    private DevicePermission _activeAuthorisedPermissions = DevicePermission.None;
    private bool _activeAuthorisedViewScreen;
    private bool _activeAuthorisedRelayOnly;
    private int _successfulAuthCount;
    private int _failedBackendAttempts;
    private int _agentLaunchAttempts;
    private int _rejectedIpcClients;
    private DateTimeOffset? _agentNotConnectedSince;
    private int _powerResumeCount;

    public event Action<OfferDto>? OfferReceived;
    public event Action<IceCandidateDto>? IceCandidateReceived;
    public event Action<IceRestartRequestDto>? IceRestartRequested;
    public event Action<WebRtcNegotiationStateDto>? WebRtcNegotiationStateReceived;
    public event Action<ControllerMediaAcknowledgementDto>? ControllerMediaAcknowledgementReceived;
    public event Action<AdaptiveQualityStatusDto>? AdaptiveQualityStatusUpdated;
    public event Action<RemoteInputEventDto>? RemoteInputReceived;

    public HostWorker(
        ILogger<HostWorker> logger,
        DeviceConfiguration config,
        PortableDeviceConfigStore configStore,
        IDeviceIdentityService identityService,
        IHttpClientFactory httpClientFactory)
        : this(
            logger,
            config,
            configStore,
            identityService,
            httpClientFactory,
            new HostWorkerOptions { RequireStrictAgentBinaryVerification = config.RequireStrictAgentBinaryVerification },
            new WindowsSessionAgentSupervisor(),
            new WindowsPipeClientVerifier(),
            lifetime: null)
    {
    }

    public HostWorker(
        ILogger<HostWorker> logger,
        DeviceConfiguration config,
        PortableDeviceConfigStore configStore,
        IDeviceIdentityService identityService,
        IHttpClientFactory httpClientFactory,
        HostWorkerOptions? options,
        IHostSessionSupervisor? sessionSupervisor = null,
        IHostPipeClientVerifier? pipeVerifier = null,
        IHostApplicationLifetime? lifetime = null,
        IServerMigrationSignatureVerifier? serverMigrationVerifier = null)
    {
        _logger = logger;
        _config = config;
        _configStore = configStore;
        _identityService = identityService;
        _httpClientFactory = httpClientFactory;
        _options = options ?? new HostWorkerOptions();
        _sessionSupervisor = sessionSupervisor ?? new WindowsSessionAgentSupervisor();
        _pipeVerifier = pipeVerifier ?? new WindowsPipeClientVerifier();
        _lifetime = lifetime;
        _serverMigrationVerifier = serverMigrationVerifier ?? ServerMigrationSignatureVerifier.Default;
        _networkAddressChangedHandler = (_, _) => HandleOsNetworkAddressChanged();
        NetworkChange.NetworkAddressChanged += _networkAddressChangedHandler;
        if (OperatingSystem.IsWindows())
        {
            _powerWatcher = new WindowsSuspendResumeWatcher(evt =>
            {
                _ = HandlePowerEventAsync(evt, CancellationToken.None);
            });
        }
    }

    public int CumulativeIceRestartCount => Volatile.Read(ref _cumulativeIceRestartCount);
    public int PowerResumeCount => Volatile.Read(ref _powerResumeCount);
    public bool IsSystemSuspended => _isSystemSuspended;
    public bool IsInteractiveSessionLocked => _isInteractiveSessionLocked;

    public HostServiceRuntimeState State { get; private set; } = HostServiceRuntimeState.Created;
    public int SuccessfulAuthCount => Volatile.Read(ref _successfulAuthCount);
    public int FailedBackendAttempts => Volatile.Read(ref _failedBackendAttempts);
    public int AgentLaunchAttempts => Volatile.Read(ref _agentLaunchAttempts);
    public int RejectedIpcClients => Volatile.Read(ref _rejectedIpcClients);
    public bool IsIpcClientConnected => _activeAgentPipe?.IsConnected == true;
    internal HubConnectionState HubState => _hubConnection?.State ?? HubConnectionState.Disconnected;
    internal WebRtcHostMediaSession? ActiveWebRtcSession => Volatile.Read(ref _activeWebRtcSession);
    internal Guid? ActiveAuthorisedSessionId
    {
        get
        {
            lock (_sessionStateLock)
            {
                return _activeAuthorisedSessionId;
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        State = HostServiceRuntimeState.Starting;
        _logger.LogInformation(
            "Zaccess Service starting for DeviceId={DeviceId}, Backend={Backend}, Pipe={PipeName}.",
            _config.DeviceId,
            _config.BackendBaseUrl,
            _options.PipeName);

        // Rotate ephemeral per-service-boot IPC key so stale secrets from prior runs are invalidated.
        _ipcSecret = PortableDeviceConfigStore.GetOrCreateIpcSharedSecret(
            rotate: true,
            secretPathOverride: _options.IpcSecretFilePathOverride,
            applyRestrictedWindowsAcl: _options.ApplyRestrictedIpcFileAcl);

        using var workerCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var tasks = new List<Task>();

        if (_options.EnablePipeServerLoop)
            tasks.Add(RunAgentIpcServerLoopAsync(workerCts.Token));
        if (_options.EnableBackendLoop)
        {
            tasks.Add(RunBackendAuthAndSignallingLoopAsync(workerCts.Token));
            tasks.Add(RunWebRtcSignallingWorkerLoopAsync(workerCts.Token));
        }
        if (_options.EnableConsoleAgentSupervision)
            tasks.Add(RunConsoleAgentSupervisorLoopAsync(workerCts.Token));
        if (_options.CustomWorkerLoopOverride is not null)
            tasks.Add(_options.CustomWorkerLoopOverride(workerCts.Token));

        if (tasks.Count == 0)
        {
            State = HostServiceRuntimeState.Running;
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return;
        }

        State = HostServiceRuntimeState.Running;

        var firstCompleted = await Task.WhenAny(tasks);
        if (!stoppingToken.IsCancellationRequested)
        {
            State = HostServiceRuntimeState.Faulted;
            await workerCts.CancelAsync();
            await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(TimeSpan.FromSeconds(5)));

            if (firstCompleted.IsFaulted && firstCompleted.Exception is not null)
            {
                var baseEx = firstCompleted.Exception.GetBaseException();
                _logger.LogCritical(
                    baseEx,
                    "Fatal Host Service worker loop error; initiating controlled exit for SCM recovery.");
                _lifetime?.StopApplication();
                throw baseEx;
            }

            _logger.LogCritical("A Host Service background worker loop exited unexpectedly while service was running.");
            _lifetime?.StopApplication();
            throw new InvalidOperationException("Host Service background worker terminated unexpectedly.");
        }

        await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        NetworkChange.NetworkAddressChanged -= _networkAddressChangedHandler;
        _powerWatcher?.Dispose();
        State = HostServiceRuntimeState.Stopping;
        _logger.LogInformation("Zaccess Service stopping gracefully...");

        using var boundedShutdownCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        boundedShutdownCts.CancelAfter(_options.ShutdownStatusTimeout);

        _webRtcSignalQueue.Writer.TryComplete();

        try
        {
            await DisposeActiveWebRtcSessionAsync(null);
        }
        catch
        {
            // Ignore WebRTC session teardown errors during service shutdown.
        }

        try
        {
            await BroadcastToAgentAsync(
                AgentIpcMessageType.SessionRevocationCommand,
                new SessionRevokePayload(Guid.Empty, "Host Service shutting down cleanly."),
                boundedShutdownCts.Token);
        }
        catch
        {
            // Best-effort shutdown notice to interactive agent.
        }

        try
        {
            await ReportDeviceStatusAsync(DeviceStatus.Offline, boundedShutdownCts.Token);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to report Offline status during graceful service shutdown.");
        }

        if (_hubConnection is not null)
        {
            try
            {
                await _hubConnection.DisposeAsync();
            }
            catch
            {
                // Ignore shutdown disposal errors.
            }
            _hubConnection = null;
        }

        await base.StopAsync(cancellationToken);

        var pipe = Interlocked.Exchange(ref _activeAgentPipe, null);
        if (pipe is not null)
        {
            try
            {
                await pipe.DisposeAsync();
            }
            catch
            {
                // Ignore pipe cleanup errors during shutdown.
            }
        }

        if (State != HostServiceRuntimeState.Faulted)
            State = HostServiceRuntimeState.Stopped;

        _logger.LogInformation("Zaccess Service stopped cleanly (State={State}).", State);
    }

    public override void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= _networkAddressChangedHandler;
        _powerWatcher?.Dispose();
        lock (_wakeLock)
        {
            _controlLoopWakeCts.Dispose();
        }
        _pipeWriteLock.Dispose();
        _webRtcSessionLock.Dispose();
        base.Dispose();
    }

    private void SignalControlLoopWake()
    {
        lock (_wakeLock)
        {
            try
            {
                _controlLoopWakeCts.Cancel();
            }
            catch
            {
                // Ignore if already disposed.
            }
        }
    }

    private async Task WaitControlLoopDelayAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        CancellationToken wakeToken;
        lock (_wakeLock)
        {
            if (_controlLoopWakeCts.IsCancellationRequested)
            {
                _controlLoopWakeCts.Dispose();
                _controlLoopWakeCts = new CancellationTokenSource();
            }
            wakeToken = _controlLoopWakeCts.Token;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, wakeToken);
        try
        {
            await Task.Delay(delay, linked.Token);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            // Woken early due to OS resume or network recovery.
        }
    }

    internal async Task HandlePowerEventAsync(string powerEvent, CancellationToken ct)
    {
        if (State is HostServiceRuntimeState.Stopping or HostServiceRuntimeState.Stopped or HostServiceRuntimeState.Revoked)
            return;

        if (string.Equals(powerEvent, "Suspend", StringComparison.OrdinalIgnoreCase))
        {
            if (_isSystemSuspended)
                return;
            _isSystemSuspended = true;
            _lastSuspendedAtUtc = DateTimeOffset.UtcNow;
            _logger.LogInformation("Windows power suspend detected (lid close / sleep). Reporting Sleeping status before suspend.");

            try
            {
                if (ActiveAuthorisedSessionId is Guid activeSid && activeSid != Guid.Empty && _hubConnection is { State: HubConnectionState.Connected })
                {
                    await ReportWebRtcNegotiationStateAsync(
                        new WebRtcNegotiationStateDto(
                            activeSid,
                            "HostSleeping",
                            ActiveAuthorisedRelayOnly ? "relay" : "all",
                            _activeWebRtcSession?.ObservedCandidatePair?.LocalCandidateType,
                            false,
                            HasSystemBattery()
                                ? "Host laptop lid closed ? Host may be sleeping."
                                : "Host entered Windows Sleep/Suspend (power policy).",
                            DateTimeOffset.UtcNow),
                        ct);
                }
            }
            catch
            {
                // Best-effort notification before OS freezes network interfaces.
            }

            try
            {
                await ReportDeviceStatusAsync(
                    DeviceStatus.Sleeping,
                    ct,
                    powerState: "Suspend",
                    isSessionLocked: _isInteractiveSessionLocked,
                    reason: HasSystemBattery()
                        ? "Host laptop lid closed ? Host may be sleeping."
                        : "Windows entered Sleep/Suspend mode.");
            }
            catch
            {
                // Best-effort before NIC powers down.
            }

            try
            {
                // Cleanly pause active WebRTC media while preserving ActiveAuthorisedSessionId for wake recovery.
                await DisposeActiveWebRtcSessionAsync(null);
            }
            catch
            {
                // Best-effort teardown before sleep.
            }
        }
        else if (string.Equals(powerEvent, "Resume", StringComparison.OrdinalIgnoreCase))
        {
            var wasSuspended = _isSystemSuspended;
            _isSystemSuspended = false;
            _lastResumedAtUtc = DateTimeOffset.UtcNow;
            _forceHubReconnectAfterResume = true;
            Interlocked.Increment(ref _powerResumeCount);
            _logger.LogInformation(
                "Windows power resume detected (WasSuspended={WasSuspended}, SuspendedAt={SuspendedAt}). Triggering immediate backend reauthentication and session recovery.",
                wasSuspended,
                _lastSuspendedAtUtc);

            // Force immediate re-auth & fresh SignalR connection instead of waiting on a half-open socket or long backoff!
            _tokenExpiresAt = DateTimeOffset.MinValue;
            SignalControlLoopWake();

            // Re-sync active grant to interactive Agent if it is still connected over IPC.
            await TryResendActiveSessionGrantToAgentAsync(ct);
        }
    }

    internal async Task RunSingleSupervisorIterationForTestAsync(CancellationToken ct)
    {
        uint prev = 0;
        DateTimeOffset nextLaunch = DateTimeOffset.MinValue;
        var failures = 0;
        await EvaluateConsoleAgentSupervisionStepAsync(
            () => prev,
            v => prev = v,
            () => nextLaunch,
            v => nextLaunch = v,
            () => failures,
            v => failures = v,
            ct);
    }


























    internal DevicePermission ActiveAuthorisedPermissions
    {
        get
        {
            lock (_sessionStateLock)
            {
                return _activeAuthorisedPermissions;
            }
        }
    }


    internal bool ActiveAuthorisedRelayOnly
    {
        get
        {
            lock (_sessionStateLock)
            {
                return _activeAuthorisedRelayOnly;
            }
        }
    }


    private static TimeSpan NextBackoffWithJitter(TimeSpan current, TimeSpan max)
    {
        var maxMs = Math.Max(1.0, max.TotalMilliseconds);
        var minMs = Math.Min(Math.Max(1.0, current.TotalMilliseconds), maxMs);
        var doubledMs = Math.Min(current.TotalMilliseconds * 2.0, maxMs);
        var jitterFactor = 0.85 + (Random.Shared.NextDouble() * 0.30);
        return TimeSpan.FromMilliseconds(Math.Clamp(doubledMs * jitterFactor, minMs, maxMs));
    }

    private static TimeSpan ScaleBackoff(TimeSpan initial, TimeSpan max, int failures)
    {
        var multiplier = Math.Pow(2, Math.Clamp(failures, 0, 5));
        return TimeSpan.FromMilliseconds(Math.Min(initial.TotalMilliseconds * multiplier, max.TotalMilliseconds));
    }

    private static string ResolveExpectedAgentExecutablePath()
    {
        var baseDir = AppContext.BaseDirectory;
        foreach (var candidate in new[]
        {
            Path.Combine(baseDir, "LeoAccess.Host.Agent.exe"),
            Path.Combine(baseDir, "Microsoft Zaccess.exe"),
            Path.Combine(baseDir, "Agent", "LeoAccess.Host.Agent.exe"),
            Path.Combine(baseDir, "Agent", "Microsoft Zaccess.exe")
        })
        {
            if (File.Exists(candidate))
                return candidate;
        }

        return Path.Combine(baseDir, "LeoAccess.Host.Agent.exe");
    }
    private static bool HasSystemBattery()
    {
        try
        {
            return GetSystemPowerStatus(out var status) && (status.BatteryFlag & 0x80) == 0;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

}
