using System.Runtime.Versioning;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Media;
using LeoAccess.Media.Input;
using LeoAccess.Media.Windows;
using LeoAccess.Windows;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Single host-side authority for remote input and physical input policy.
///
/// Every remote mouse/keyboard event is accepted or rejected by the RemoteInputSessionGuard and
/// every physical event is classified by the HostInputMonitor.  The two are paired here so the
/// bridge cannot apply an exclusive mode to one without applying it to the other.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HostInputController : IAsyncDisposable
{
    private readonly AgentLogger _log;
    private readonly RemoteInputSessionGuard _remoteInput;
    private readonly TimeSpan? _leaseOverride;
    private HostInputMonitor? _monitor;
    private DevicePermission _permissions;
    private Guid _sessionId;
    private HostPhysicalPointerSample? _lastPointer;
    private string _emergencyShortcut;
    private int _disposed;

    public HostInputController(AgentLogger log, TimeSpan? exclusiveLeaseDuration = null)
    {
        _log = log;
        _leaseOverride = exclusiveLeaseDuration;
        _remoteInput = new RemoteInputSessionGuard(new SecureDesktopAwareInputExecutor());
        _emergencyShortcut = ResolveInitialEmergencyShortcut();
    }

    public event Action<HostPhysicalPointerSample>? PointerMoved;
    public event Action<DateTimeOffset>? PhysicalActivity;
    public event Action? EmergencyReleaseRequested;
    public event Action<string>? EmergencyReleaseWithReason;
    public event Action<string>? LeaseExpired;

    public bool IsInstalled => _monitor?.IsInstalled == true;
    public bool IsExclusive => _monitor?.IsExclusive == true;
    public bool AreSuppressionHooksActive => _monitor?.AreSuppressionHooksActive == true;
    public HostPhysicalPointerSample? LastPointer => _lastPointer;
    public long InjectedEvents => _remoteInput.InjectedEvents;
    public long RejectedEvents => _remoteInput.RejectedEvents;

    public void BeginSession(Guid sessionId, DevicePermission permissions)
    {
        _sessionId = sessionId;
        _permissions = permissions;
        _remoteInput.BeginSession(sessionId, permissions);
        StartMonitor();
    }

    public bool TryEnqueue(RemoteInputEventDto input) => _remoteInput.TryEnqueue(input);

    public void SetEmergencyShortcut(string? shortcut)
    {
        if (string.IsNullOrWhiteSpace(shortcut) || !ControlShortcutParser.TryParse(shortcut, out _))
            return;

        _emergencyShortcut = shortcut.Trim();
        _monitor?.SetEmergencyShortcut(_emergencyShortcut);
    }

    /// <summary>Applies the mode atomically to the physical-input hook and reports enforcement.</summary>
    public bool SetExclusive(bool exclusive)
    {
        var monitor = _monitor;
        if (!exclusive)
        {
            _remoteInput.ReleaseAllHeldInputs("ExclusiveReleased");
            monitor?.SetExclusive(false);
            return true;
        }

        if (monitor is null)
            return false;

        return monitor.SetExclusive(true, _leaseOverride);
    }

    public void RenewLease() => _monitor?.RenewLease(_leaseOverride);

    public HostPhysicalPointerSample? GetCurrentPointer() =>
        _monitor?.GetCurrentSample() ?? _lastPointer;

    public void UpdateCaptureMonitor(MonitorInfo monitor) =>
        _monitor?.UpdateCaptureMonitor(monitor);

    public void RevokeSession()
    {
        _remoteInput.RevokeSession();
        StopMonitor();
        _sessionId = Guid.Empty;
        _permissions = DevicePermission.None;
        _lastPointer = null;
    }

    private void StartMonitor()
    {
        StopMonitor();
        if (_sessionId == Guid.Empty || !_permissions.HasFlag(DevicePermission.ViewScreen))
            return;

        try
        {
            var loopbackPidRaw = Environment.GetEnvironmentVariable("LEOACCESS_LOOPBACK_CONTROLLER_PID");
            int? loopbackPid = int.TryParse(loopbackPidRaw, out var parsedPid) && parsedPid > 0 ? parsedPid : null;
            var leaseDuration = _leaseOverride ?? ResolveConfiguredLeaseDuration();

            var monitor = new HostInputMonitor(
                Win32MonitorEnumerator.ResolveMonitor(0),
                loopbackPid,
                _emergencyShortcut,
                leaseDuration);
            if (!monitor.IsInstalled)
            {
                _log.Warn("Host input hook did not install; Exclusive Control and cursor tracking are unavailable.");
                monitor.Dispose();
                return;
            }

            monitor.PhysicalPointerMoved += OnPointerMoved;
            monitor.PhysicalActivity += OnPhysicalActivity;
            monitor.EmergencyReleaseRequested += OnEmergencyReleaseRequested;
            monitor.EmergencyReleaseWithReason += OnEmergencyReleaseWithReason;
            monitor.LeaseExpired += OnLeaseExpired;
            _monitor = monitor;
            _lastPointer = monitor.LastSample ?? monitor.GetCurrentSample();
            _log.Info($"Host input authority ready; hook installed={monitor.IsInstalled}, shortcut={monitor.EmergencyShortcut}, lease={leaseDuration.TotalSeconds:F1}s, loopbackPid={loopbackPid?.ToString() ?? "none"}.");
        }
        catch (Exception ex)
        {
            _log.Warn($"Host input authority unavailable: {ex.Message}");
        }
    }

    private void StopMonitor()
    {
        var monitor = _monitor;
        _monitor = null;
        if (monitor is null)
            return;

        monitor.PhysicalPointerMoved -= OnPointerMoved;
        monitor.PhysicalActivity -= OnPhysicalActivity;
        monitor.EmergencyReleaseRequested -= OnEmergencyReleaseRequested;
        monitor.EmergencyReleaseWithReason -= OnEmergencyReleaseWithReason;
        monitor.LeaseExpired -= OnLeaseExpired;
        try { monitor.Dispose(); } catch { }
    }

    private static string ResolveInitialEmergencyShortcut()
    {
        var fromEnv = Environment.GetEnvironmentVariable("LEOACCESS_EMERGENCY_SHORTCUT");
        return ControlShortcutParser.TryParse(fromEnv, out _)
            ? fromEnv!.Trim()
            : ControlShortcutParser.DefaultControlShortcut;
    }

    private static TimeSpan ResolveConfiguredLeaseDuration()
    {
        var raw = Environment.GetEnvironmentVariable("LEOACCESS_EXCLUSIVE_LEASE_MS");
        if (int.TryParse(raw, out var ms) && ms is >= 500 and <= 60000)
            return TimeSpan.FromMilliseconds(ms);

        return HostInputMonitor.DefaultExclusiveLeaseDuration;
    }

    private void OnPointerMoved(HostPhysicalPointerSample sample)
    {
        _lastPointer = sample;
        PointerMoved?.Invoke(sample);
    }

    private void OnPhysicalActivity(DateTimeOffset when)
    {
        PhysicalActivity?.Invoke(when);
    }

    private void OnEmergencyReleaseRequested()
    {
        EmergencyReleaseRequested?.Invoke();
    }

    private void OnEmergencyReleaseWithReason(string reason)
    {
        try { _remoteInput.ReleaseAllHeldInputs("EmergencyRelease"); } catch { }
        EmergencyReleaseWithReason?.Invoke(reason);
    }

    private void OnLeaseExpired(string reason)
    {
        try { _remoteInput.ReleaseAllHeldInputs("ExclusiveLeaseExpired"); } catch { }
        LeaseExpired?.Invoke(reason);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        RevokeSession();
        await _remoteInput.DisposeAsync();
    }
}
