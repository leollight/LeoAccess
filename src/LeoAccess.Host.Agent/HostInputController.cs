using System.Runtime.Versioning;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Media;
using LeoAccess.Media.Input;
using LeoAccess.Media.Windows;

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
    private HostInputMonitor? _monitor;
    private DevicePermission _permissions;
    private Guid _sessionId;
    private HostPhysicalPointerSample? _lastPointer;
    private int _disposed;

    public HostInputController(AgentLogger log)
    {
        _log = log;
        _remoteInput = new RemoteInputSessionGuard(new Win32SendInputExecutor());
    }

    public event Action<HostPhysicalPointerSample>? PointerMoved;
    public event Action<DateTimeOffset>? PhysicalActivity;
    public event Action? EmergencyReleaseRequested;

    public bool IsInstalled => _monitor?.IsInstalled == true;
    public bool IsExclusive => _monitor?.IsExclusive == true;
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

    /// <summary>Applies the mode atomically to the physical-input hook and reports enforcement.</summary>
    public bool SetExclusive(bool exclusive)
    {
        var monitor = _monitor;
        monitor?.SetExclusive(exclusive);
        return !exclusive || monitor?.IsExclusive == true;
    }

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
            var monitor = new HostInputMonitor(Win32MonitorEnumerator.ResolveMonitor(0), loopbackPid);
            if (!monitor.IsInstalled)
            {
                _log.Warn("Host input hook did not install; Exclusive Control and cursor tracking are unavailable.");
                monitor.Dispose();
                return;
            }

            monitor.PhysicalPointerMoved += OnPointerMoved;
            monitor.PhysicalActivity += OnPhysicalActivity;
            monitor.EmergencyReleaseRequested += OnEmergencyReleaseRequested;
            _monitor = monitor;
            _lastPointer = monitor.LastSample ?? monitor.GetCurrentSample();
            _log.Info($"Host input authority ready; hook installed={monitor.IsInstalled}.");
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
        try { monitor.Dispose(); } catch { }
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

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        RevokeSession();
        await _remoteInput.DisposeAsync();
    }
}
