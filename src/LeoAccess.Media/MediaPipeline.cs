using System.Diagnostics;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Signalling;

namespace LeoAccess.Media;

public enum IceTransportPolicy
{
    RelayOnly = 0,
    All = 1
}

public static class TurnRelayConfiguration
{
    public static bool IsCandidateAllowed(string candidateLine, IceTransportPolicy policy)
    {
        if (string.IsNullOrWhiteSpace(candidateLine))
            return false;

        var tokens = candidateLine.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < tokens.Length - 1; i++)
        {
            if (tokens[i].Equals("typ", StringComparison.OrdinalIgnoreCase))
            {
                var candidateType = tokens[i + 1].ToLowerInvariant();
                return policy switch
                {
                    IceTransportPolicy.RelayOnly => candidateType == "relay",
                    IceTransportPolicy.All => candidateType is "host" or "srflx" or "prflx" or "relay",
                    _ => false
                };
            }
        }

        return false;
    }

    public static RelayVerificationResultDto VerifySelectedCandidatePair(
        SelectedCandidatePairDto? pair,
        IceTransportPolicy policy)
    {
        if (pair is null)
            return new RelayVerificationResultDto(false, "Selected ICE candidate pair statistics were not provided.");

        if (!pair.PairState.Equals("succeeded", StringComparison.OrdinalIgnoreCase))
            return new RelayVerificationResultDto(false, $"Selected ICE candidate pair state '{pair.PairState}' is not succeeded.");

        var local = (pair.LocalCandidateType ?? string.Empty).Trim().ToLowerInvariant();
        var remote = (pair.RemoteCandidateType ?? string.Empty).Trim().ToLowerInvariant();

        if (policy == IceTransportPolicy.RelayOnly)
        {
            if (local != "relay" || remote != "relay")
            {
                return new RelayVerificationResultDto(
                    false,
                    $"Relay-only policy rejected selected pair (local='{pair.LocalCandidateType}', remote='{pair.RemoteCandidateType}').");
            }

            return new RelayVerificationResultDto(true, string.IsNullOrWhiteSpace(pair.RelayServerAddress)
                ? $"Verified relay-only candidate pair ({pair.TransportProtocol}; TURN server address was not reported by the ICE stack)."
                : $"Verified relay-only candidate pair via {pair.RelayServerAddress} ({pair.TransportProtocol}).");
        }

        if (policy != IceTransportPolicy.All)
            return new RelayVerificationResultDto(false, "Unsupported ICE transport policy.");

        if (local is not ("host" or "srflx" or "prflx" or "relay")
            || remote is not ("host" or "srflx" or "prflx" or "relay"))
        {
            return new RelayVerificationResultDto(
                false,
                $"Unrecognised ICE candidate type in selected pair (local='{pair.LocalCandidateType}', remote='{pair.RemoteCandidateType}').");
        }

        var relayServer = string.IsNullOrWhiteSpace(pair.RelayServerAddress)
            ? "TURN server address not reported by the ICE stack"
            : pair.RelayServerAddress;
        var transportKind = local == "relay" || remote == "relay"
            ? $"TURN relay ({relayServer})"
            : local is "srflx" or "prflx" || remote is "srflx" or "prflx"
                ? "STUN/reflexive NAT traversal"
                : "direct peer-to-peer";

        return new RelayVerificationResultDto(true, $"Verified {transportKind} candidate pair (local='{local}', remote='{remote}', {pair.TransportProtocol}).");
    }
}

public sealed record MediaPipelineCapabilities(
    bool CaptureImplemented,
    bool AudioImplemented,
    bool InputInjectionImplemented,
    bool WebRtcMediaEngineImplemented,
    string StatusNote)
{
    public static MediaPipelineCapabilities Current { get; } = new(
#if WINDOWS10_0_19041_0_OR_GREATER
        CaptureImplemented: OperatingSystem.IsWindows(),
        AudioImplemented: OperatingSystem.IsWindows(),
        InputInjectionImplemented: OperatingSystem.IsWindows(),
#else
        CaptureImplemented: false,
        AudioImplemented: false,
        InputInjectionImplemented: false,
#endif
        WebRtcMediaEngineImplemented: true,
        StatusNote: "Windows Graphics Capture, DXGI Desktop Duplication, managed VP8/Opus WebRTC streaming, WASAPI playback audio loopback/render, Win32 SendInput executor, and WPF Controller UI are implemented; external Coturn and interactive hardware verification remain pending.");
}

public sealed record MonitorInfo(
    int Index,
    string DeviceName,
    int Left,
    int Top,
    int Width,
    int Height,
    bool IsPrimary,
    long HandleValue);

public sealed record CaptureOptions(
    int MonitorIndex = 0,
    int TargetFps = 15,
    bool IncludeCursor = true)
{
    public int NormalizedFps => Math.Clamp(TargetFps, 1, 60);
}

public sealed record CaptureDiagnostics(
    string ProviderName,
    int MonitorIndex,
    int Width,
    int Height,
    long CapturedFrames,
    double ActualFps,
    string Status,
    string? LastError,
    bool IsSessionUnavailable);

public sealed record VideoFrame(
    int Width,
    int Height,
    long TimestampMs,
    ReadOnlyMemory<byte> BgraData,
    int Stride = 0,
    int MonitorIndex = 0,
    bool ResolutionChanged = false)
{
    public int EffectiveStride => Stride > 0 ? Stride : Width * 4;
}

public sealed class CaptureSessionUnavailableException : Exception
{
    public CaptureSessionUnavailableException(string message, Exception? inner = null) : base(message, inner) { }
}

public interface IScreenCapture : IAsyncDisposable
{
    string ProviderName { get; }
    bool IsSupported();
    IReadOnlyList<MonitorInfo> EnumerateMonitors();
    Task InitializeAsync(int monitorIndex, CancellationToken cancellationToken);
    Task InitializeAsync(CaptureOptions options, CancellationToken cancellationToken) =>
        InitializeAsync(options.MonitorIndex, cancellationToken);
    Task<VideoFrame?> CaptureNextFrameAsync(CancellationToken cancellationToken);
    CaptureDiagnostics GetDiagnostics();
}

public sealed class CaptureManager
{
    private static readonly TimeSpan ProviderInitTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan FrameCallTimeout = TimeSpan.FromSeconds(3);
    private readonly IReadOnlyList<IScreenCapture> _providers;

    public CaptureManager(IEnumerable<IScreenCapture> providers) =>
        _providers = providers?.ToList() ?? throw new ArgumentNullException(nameof(providers));

    public static IReadOnlyList<IScreenCapture> CreateDefaultWindowsProviders()
    {
#if WINDOWS10_0_19041_0_OR_GREATER
        if (OperatingSystem.IsWindows())
        {
            // DXGI Desktop Duplication is preferred because it has no capture indicator.
            // It composites the Host cursor itself and honours WDA_EXCLUDEFROMCAPTURE,
            // so the privacy overlay stays out of the capture.
            var providers = new List<IScreenCapture>
            {
                // The SYSTEM helper reads the complete active secure desktop, including the
                // LogonUI password prompt. PrintWindow is a fallback for Hosts where the
                // helper service is unavailable.
                new Windows.WinlogonFrameFileCaptureProvider(),
                new Windows.LockScreenPrintCaptureProvider(),
                new Windows.DxgiDesktopDuplicationProvider()
            };

            // WGC draws a yellow border until Windows 11 build 20348, and Windows 10
            // cannot disable it. On those builds use the borderless CPU fallback before
            // WGC; WGC remains last so fallback capture still works when GDI cannot.
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
            {
                providers.Add(new Windows.WindowsGraphicsCaptureProvider());
                providers.Add(new Windows.GdiScreenCaptureProvider());
            }
            else
            {
                providers.Add(new Windows.GdiScreenCaptureProvider());
                providers.Add(new Windows.WindowsGraphicsCaptureProvider());
            }

            return providers;
        }
#endif
        return Array.Empty<IScreenCapture>();
    }

    public IReadOnlyList<MonitorInfo> EnumerateMonitors()
    {
        foreach (var provider in _providers)
        {
            if (!provider.IsSupported()) continue;
            var monitors = provider.EnumerateMonitors();
            if (monitors.Count > 0)
                return monitors;
        }
        return Array.Empty<MonitorInfo>();
    }

    public async Task<IScreenCapture> SelectCaptureProviderAsync(int monitorIndex, CancellationToken cancellationToken) =>
        await SelectCaptureProviderAsync(new CaptureOptions(monitorIndex), cancellationToken);

    public async Task<IScreenCapture> SelectCaptureProviderAsync(CaptureOptions options, CancellationToken cancellationToken) =>
        await SelectCaptureProviderAsync(options, excluded: null, cancellationToken);

    public async Task<IScreenCapture> SelectCaptureProviderAsync(
        CaptureOptions options,
        ISet<IScreenCapture>? excluded,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        CaptureSessionUnavailableException? sessionUnavailableEx = null;

        foreach (var provider in _providers)
        {
            if (!provider.IsSupported())
                continue;
            if (excluded is not null && excluded.Contains(provider))
                continue;

            try
            {
                // A wedged GPU driver can block D3D11CreateDevice/GraphicsCaptureItem creation
                // forever. The providers do their blocking work synchronously before returning
                // a Task, so run the call on the pool and bound the wait; otherwise WaitAsync
                // cannot observe the timeout. The abandoned task is harmless and the loop
                // rotates to the next provider.
                await Task.Run(async () => await provider.InitializeAsync(options, cancellationToken), cancellationToken)
                    .WaitAsync(ProviderInitTimeout, cancellationToken);

#if WINDOWS10_0_19041_0_OR_GREATER
                // WGC draws a coloured privacy border unless the app is allowed to
                // suppress it. When the policy/consent is missing the border cannot be
                // turned off through IGraphicsCaptureSession3, so do not accept WGC at
                // all: fall through to the borderless GDI provider instead of leaving
                // yellow lines around the Host screen for the whole session.
                if (provider is Windows.WindowsGraphicsCaptureProvider wgc
                    && !wgc.IsCaptureBorderSuppressed)
                {
                    await SafeDisposeProviderAsync(provider);
                    errors.Add($"{provider.ProviderName}: capture border could not be suppressed; using a borderless provider.");
                    continue;
                }
#endif
                return provider;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await SafeDisposeProviderAsync(provider);
                throw;
            }
            catch (TimeoutException)
            {
                await SafeDisposeProviderAsync(provider);
                errors.Add($"{provider.ProviderName}: initialization timed out after {ProviderInitTimeout.TotalSeconds:0}s.");
            }
            catch (CaptureSessionUnavailableException ex)
            {
                await SafeDisposeProviderAsync(provider);
                sessionUnavailableEx ??= ex;
                errors.Add($"{provider.ProviderName}: {ex.Message}");
            }
            catch (Exception ex)
            {
                await SafeDisposeProviderAsync(provider);
                errors.Add($"{provider.ProviderName}: {ex.Message}");
            }
        }

        if (sessionUnavailableEx is not null)
        {
            throw new CaptureSessionUnavailableException(
                $"Interactive Windows desktop is locked or unavailable ({string.Join(" | ", errors)}).",
                sessionUnavailableEx);
        }

        var detail = errors.Count > 0 ? $" Details: {string.Join(" | ", errors)}" : string.Empty;
        throw new PlatformNotSupportedException($"No screen capture provider is currently available on this host.{detail}");
    }

    private static async Task SafeDisposeProviderAsync(IScreenCapture provider)
    {
        try
        {
            await Task.Run(async () => await provider.DisposeAsync())
                .WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore cleanup errors or a hung provider on failed initialization.
        }
    }

    public async Task RunCaptureLoopAsync(
        CaptureOptions options,
        Func<VideoFrame, CaptureDiagnostics, CancellationToken, Task> onFrame,
        Action<CaptureDiagnostics>? onDiagnostics,
        CancellationToken cancellationToken,
        Func<bool>? isPaused = null)
    {
        var minIntervalMs = 1000.0 / options.NormalizedFps;
        var sw = Stopwatch.StartNew();
        long fpsWindowFrames = 0;
        var fpsWindowStart = sw.ElapsedMilliseconds;
        double measuredFps = 0;
        var excludedProviders = new HashSet<IScreenCapture>();

        while (!cancellationToken.IsCancellationRequested)
        {
            IScreenCapture? active = null;
            VideoFrame? lastFrame = null;
            CaptureDiagnostics? lastDiag = null;
            long lastSourceTimestampMs = 0;
            long lastSourceWallMs = 0;
            long lastEmitWallMs = 0;
            long providerStartMs = 0;
            var providerYieldedFrame = false;
            const int idleKeepAliveMs = 500;
            const int firstFrameWatchdogMs = 2500;
            try
            {
                active = await SelectCaptureProviderAsync(options, excludedProviders, cancellationToken);
                providerStartMs = sw.ElapsedMilliseconds;
                lastDiag = active.GetDiagnostics();
                onDiagnostics?.Invoke(lastDiag);

                while (!cancellationToken.IsCancellationRequested)
                {
                    while (isPaused?.Invoke() == true && !cancellationToken.IsCancellationRequested)
                        await Task.Delay(100, cancellationToken).ConfigureAwait(false);

                    var frameStartMs = sw.ElapsedMilliseconds;
                    VideoFrame? frame;
                    try
                    {
                        frame = await active.CaptureNextFrameAsync(cancellationToken)
                            .WaitAsync(FrameCallTimeout, cancellationToken);
                    }
                    catch (TimeoutException)
                    {
                        onDiagnostics?.Invoke(new CaptureDiagnostics(
                            active.ProviderName,
                            options.MonitorIndex,
                            0,
                            0,
                            0,
                            measuredFps,
                            "Reinitializing",
                            $"{active.ProviderName} capture call timed out after {FrameCallTimeout.TotalSeconds:0}s; trying the next capture provider.",
                            IsSessionUnavailable: false));
                        break;
                    }
                    var nowMs = sw.ElapsedMilliseconds;

                    // When Windows locks, DXGI can keep returning the dimmed desktop or null
                    // without throwing. Rotate immediately to the lock-screen providers so the
                    // Controller sees the real lock screen instead of a frozen/black frame.
#if WINDOWS10_0_19041_0_OR_GREATER
                    if (Windows.LockScreenCaptureState.IsLockDesktopActive
                        && active.ProviderName is not ("LockScreenPrintWindow" or "WinlogonFrameFile"))
                    {
                        onDiagnostics?.Invoke(new CaptureDiagnostics(
                            active.ProviderName,
                            options.MonitorIndex,
                            0,
                            0,
                            0,
                            measuredFps,
                            "Reinitializing",
                            "Windows lock detected; switching to lock-screen capture.",
                            IsSessionUnavailable: false));
                        break;
                    }
#endif

                    if (frame is not null)
                    {
                        providerYieldedFrame = true;
                        fpsWindowFrames++;
                        var windowElapsed = nowMs - fpsWindowStart;
                        if (windowElapsed >= 1000)
                        {
                            measuredFps = fpsWindowFrames * 1000.0 / windowElapsed;
                            fpsWindowFrames = 0;
                            fpsWindowStart = nowMs;
                        }

                        var rawDiag = active.GetDiagnostics();
                        var diag = rawDiag with { ActualFps = Math.Round(measuredFps, 1) };
                        lastFrame = frame;
                        lastSourceTimestampMs = frame.TimestampMs;
                        lastSourceWallMs = nowMs;
                        lastEmitWallMs = nowMs;
                        lastDiag = diag;
                        await onFrame(frame, diag, cancellationToken);
                        onDiagnostics?.Invoke(diag);
                    }
                    else if (lastFrame is not null && nowMs - lastEmitWallMs >= idleKeepAliveMs)
                    {
                        // Windows.Graphics.Capture / DXGI only produce frames when the desktop changes.
                        // On an idle (static) Host screen that meant the Controller received nothing and
                        // stayed black; re-emit the last frame at a low rate so the picture stays live.
                        lastEmitWallMs = nowMs;
                        var repeat = lastFrame with
                        {
                            TimestampMs = lastSourceTimestampMs + Math.Max(1, nowMs - lastSourceWallMs)
                        };
                        var diag = (lastDiag
                            ?? new CaptureDiagnostics(active.ProviderName, options.MonitorIndex, repeat.Width, repeat.Height, 0, measuredFps, "Static", null, false))
                            with { ActualFps = Math.Round(measuredFps, 1) };
                        await onFrame(repeat, diag, cancellationToken);
                    }
                    else if (!providerYieldedFrame && nowMs - providerStartMs >= firstFrameWatchdogMs)
                    {
                        // A provider can initialise successfully yet never raise a frame (WGC does this
                        // when no initial frame is generated). Rotate to the next provider instead of
                        // waiting forever with a black Controller.
                        onDiagnostics?.Invoke(new CaptureDiagnostics(
                            active.ProviderName,
                            options.MonitorIndex,
                            0,
                            0,
                            0,
                            0,
                            "Reinitializing",
                            $"{active.ProviderName} produced no frame within {firstFrameWatchdogMs} ms; trying the next capture provider.",
                            IsSessionUnavailable: false));
                        break;
                    }

                    var elapsed = sw.ElapsedMilliseconds - frameStartMs;
                    var remaining = (int)(minIntervalMs - elapsed);
                    if (remaining > 1)
                    {
                        await Task.Delay(remaining, cancellationToken);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (CaptureSessionUnavailableException ex)
            {
                onDiagnostics?.Invoke(new CaptureDiagnostics(
                    active?.ProviderName ?? "CaptureManager",
                    options.MonitorIndex,
                    0,
                    0,
                    0,
                    0,
                    "SessionUnavailable",
                    ex.Message,
                    IsSessionUnavailable: true));
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            catch (Exception ex)
            {
                onDiagnostics?.Invoke(new CaptureDiagnostics(
                    active?.ProviderName ?? "CaptureManager",
                    options.MonitorIndex,
                    0,
                    0,
                    0,
                    0,
                    "Reinitializing",
                    ex.Message,
                    IsSessionUnavailable: false));
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            finally
            {
                if (active is not null)
                {
                    try
                    {
                        // Dispose even when cancellation was requested: otherwise a provider
                        // (DXGI/WGC) can outlive the capture loop and keep desktop resources open.
                        await Task.Run(async () => await active.DisposeAsync())
                            .WaitAsync(TimeSpan.FromSeconds(2));
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // The outside loop exits on its cancellation check.
                    }
                    catch
                    {
                        // A wedged provider must not freeze the capture loop; rotate to the next one.
                    }

                    // Rotate away from a provider that never produced a single frame (the watchdog break
                    // above). Once every provider has been tried, clear the exclusions and retry after a
                    // short pause (display hot-plug, GPU reset, unlock, and so on).
                    if (!providerYieldedFrame && !cancellationToken.IsCancellationRequested)
                    {
                        excludedProviders.Add(active);
                        if (excludedProviders.Count >= _providers.Count)
                        {
                            excludedProviders.Clear();
                            try
                            {
                                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                            }
                            catch (OperationCanceledException)
                            {
                                // The outer loop exits on the cancellation check.
                            }
                        }
                    }
                }
            }
        }
    }
}

public interface IVideoEncoder : IDisposable
{
    string CodecName { get; }
    bool IsHardwareAccelerated { get; }
    bool IsAvailable();
    ReadOnlyMemory<byte> EncodeFrame(VideoFrame frame, int targetBitrateKbps);
}

public interface IInputInjector
{
    bool IsImplemented { get; }
    void InjectMouseMoveOrClick(int x, int y, DevicePermission grantedPermissions);
    void InjectKeyEvent(ushort virtualKeyCode, bool isKeyUp, DevicePermission grantedPermissions);
}

public sealed class UnimplementedInputInjector : IInputInjector
{
    public bool IsImplemented => false;

    public void InjectMouseMoveOrClick(int x, int y, DevicePermission grantedPermissions)
    {
        if (!InputValidator.IsMouseInputAllowed(grantedPermissions))
            throw new UnauthorizedAccessException("ControlMouse permission is not granted for this session.");

        throw new NotSupportedException("Win32 SendInput mouse injection is not yet implemented in this build.");
    }

    public void InjectKeyEvent(ushort virtualKeyCode, bool isKeyUp, DevicePermission grantedPermissions)
    {
        if (!InputValidator.IsKeyboardInputAllowed(grantedPermissions))
            throw new UnauthorizedAccessException("ControlKeyboard permission is not granted for this session.");

        throw new NotSupportedException("Win32 SendInput keyboard injection is not yet implemented in this build.");
    }
}

public static class InputValidator
{
    public static bool IsMouseInputAllowed(DevicePermission permissions) =>
        permissions.HasFlag(DevicePermission.ControlMouse);

    public static bool IsKeyboardInputAllowed(DevicePermission permissions) =>
        permissions.HasFlag(DevicePermission.ControlKeyboard);
}
