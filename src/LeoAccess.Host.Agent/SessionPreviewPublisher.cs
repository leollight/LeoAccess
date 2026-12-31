using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Media;
using LeoAccess.Media.Windows;

namespace LeoAccess.Host.Agent;

/// <summary>
/// Low-rate JPEG preview publisher (the proven LeoConnect delivery path). It runs alongside the WebRTC
/// video session and pushes bounded preview frames over the signalling hub, so the Controller always has
/// a live picture even when the realtime video pipeline stalls or the capture provider never raises frames.
/// </summary>
internal sealed class SessionPreviewPublisher : IAsyncDisposable
{
    public const int MaxPreviewJpegBytes = 340_000;

    private readonly AgentLogger _log;
    private readonly Func<CaptureFramePreviewDto, Task> _sendAsync;
    private readonly object _sync = new();

    private Channel<CaptureFramePreviewDto>? _outbound;
    private CancellationTokenSource? _cts;
    private Task? _captureTask;
    private Task? _forwardTask;
    private long _frameNumber;
    private Guid _sessionId;
    private volatile bool _paused;

    public Guid SessionId
    {
        get
        {
            lock (_sync)
                return _sessionId;
        }
    }

    /// <summary>
    /// Pauses capture/forwarding while healthy WebRTC video is flowing. The publisher stays
    /// alive and resumes instantly if WebRTC stalls, so the fallback path remains available.
    /// </summary>
    public void SetPaused(bool paused) => _paused = paused;

    internal bool IsPaused => _paused;

    public SessionPreviewPublisher(AgentLogger log, Func<CaptureFramePreviewDto, Task> sendAsync)
    {
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _sendAsync = sendAsync ?? throw new ArgumentNullException(nameof(sendAsync));
    }

    public void Start(Guid sessionId)
    {
        if (sessionId == Guid.Empty)
            return;

        lock (_sync)
        {
            StopLocked();

            _sessionId = sessionId;
            _frameNumber = 0;
            var cts = new CancellationTokenSource();
            _cts = cts;
            var channel = Channel.CreateBounded<CaptureFramePreviewDto>(new BoundedChannelOptions(1)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.DropOldest
            });
            _outbound = channel;
            var ct = cts.Token;

            _forwardTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (var dto in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                    {
                        try
                        {
                            await _sendAsync(dto).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            _log.Warn($"Preview frame forward failed: {ex.Message}");
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Normal stop.
                }
            }, CancellationToken.None);

            _captureTask = Task.Run(() => RunCaptureAsync(sessionId, channel.Writer, ct), CancellationToken.None);
            _log.Info($"Preview publisher started for session {sessionId}.");
        }
    }

    private async Task RunCaptureAsync(Guid sessionId, ChannelWriter<CaptureFramePreviewDto> writer, CancellationToken ct)
    {
        // DXGI Desktop Duplication allows one active duplication owner per output, so the
        // realtime WebRTC pipeline must own it. The low-rate preview deliberately uses GDI
        // (and the lock-screen providers while locked) to avoid starving the video track,
        // which previously fell back to WGC and produced a black/no-frame stream.
        var captureManager = new CaptureManager(new IScreenCapture[]
        {
            new WinlogonFrameFileCaptureProvider(),
            new LockScreenPrintCaptureProvider(),
            new GdiScreenCaptureProvider()
        });

        var desktopName = Win32MonitorEnumerator.GetInputDesktopName() ?? "unknown";
        _log.Info($"Preview capture starting for session {sessionId} (desktop={desktopName}, monitor=0, fps=2).");
        var lastDiagnosticStatus = string.Empty;

        try
        {
            await captureManager.RunCaptureLoopAsync(
                new CaptureOptions(MonitorIndex: 0, TargetFps: 2, IncludeCursor: true),
                (frame, diag, token) =>
                {
                    if (token.IsCancellationRequested || _paused)
                        return Task.CompletedTask;

                    var jpeg = EncodeBoundedPreviewJpeg(frame, MaxPreviewJpegBytes);
                    if (jpeg.Length == 0)
                        return Task.CompletedTask;

                    var frameNumber = Interlocked.Increment(ref _frameNumber);
                    if (frameNumber == 1)
                        _log.Info($"Preview first frame for session {sessionId}: {frame.Width}x{frame.Height} via {diag.ProviderName}.");
                    writer.TryWrite(new CaptureFramePreviewDto(
                        sessionId,
                        frame.MonitorIndex,
                        frame.Width,
                        frame.Height,
                        diag.ProviderName,
                        frameNumber,
                        Convert.ToBase64String(jpeg),
                        DateTimeOffset.UtcNow));
                    return Task.CompletedTask;
                },
                onDiagnostics: diag =>
                {
                    var status = $"{diag.ProviderName}:{diag.Status}";
                    if (string.Equals(status, lastDiagnosticStatus, StringComparison.Ordinal))
                        return;
                    lastDiagnosticStatus = status;
                    _log.Info($"Preview capture status for session {sessionId}: {diag.ProviderName} {diag.Status} {diag.LastError}");
                },
                ct,
                () => _paused).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal stop.
        }
        catch (Exception ex)
        {
            _log.Warn($"Preview capture loop stopped: {ex.Message}");
        }
    }

    internal static byte[] EncodeBoundedPreviewJpeg(VideoFrame frame, int maxBytes)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.BgraData.IsEmpty)
            return Array.Empty<byte>();

        var rawBytes = MemoryMarshal.TryGetArray(frame.BgraData, out var segment) && segment.Array is not null && segment.Offset == 0
            ? segment.Array
            : frame.BgraData.ToArray();
        var baseBitmap = BitmapSource.Create(
            frame.Width,
            frame.Height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            rawBytes,
            frame.EffectiveStride);
        baseBitmap.Freeze();

        ReadOnlySpan<(int MaxWidth, int Quality)> profiles =
        [
            (1920, 84),
            (1600, 78),
            (1280, 72),
            (960, 62)
        ];

        foreach (var (maxWidth, quality) in profiles)
        {
            BitmapSource scaled = baseBitmap;
            if (frame.Width > maxWidth)
            {
                var scale = (double)maxWidth / frame.Width;
                scaled = new TransformedBitmap(baseBitmap, new ScaleTransform(scale, scale));
                scaled.Freeze();
            }

            var encoder = new JpegBitmapEncoder { QualityLevel = quality };
            encoder.Frames.Add(BitmapFrame.Create(scaled));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            if (ms.Length <= maxBytes)
                return ms.ToArray();
        }

        return Array.Empty<byte>();
    }

    public Task StopAsync()
    {
        Task? captureTask;
        Task? forwardTask;
        CancellationTokenSource? cts;
        lock (_sync)
        {
            cts = _cts;
            captureTask = _captureTask;
            forwardTask = _forwardTask;
            _cts = null;
            _captureTask = null;
            _forwardTask = null;
            _outbound?.Writer.TryComplete();
            _outbound = null;
        }

        try
        {
            cts?.Cancel();
        }
        catch
        {
            // Ignore cancellation races.
        }

        return FinishAsync(cts, captureTask, forwardTask);
    }

    private async Task FinishAsync(CancellationTokenSource? cts, Task? captureTask, Task? forwardTask)
    {
        var pending = new[] { captureTask, forwardTask }.Where(t => t is not null).Cast<Task>().ToArray();
        if (pending.Length > 0)
        {
            // Never block the caller (Hub handler) on a stalled capture/dispose.
            await Task.WhenAny(Task.WhenAll(pending), Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        }
        cts?.Dispose();
        if (_sessionId != Guid.Empty)
            _log.Info($"Preview publisher stopped for session {_sessionId}.");
        _sessionId = Guid.Empty;
    }

    private void StopLocked()
    {
        try { _cts?.Cancel(); } catch { }
        _outbound?.Writer.TryComplete();
        _outbound = null;
        _cts = null;
        _captureTask = null;
        _forwardTask = null;
        _sessionId = Guid.Empty;
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
