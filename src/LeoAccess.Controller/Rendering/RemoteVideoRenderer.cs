using System.Buffers;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LeoAccess.Media.Diagnostics;
using LeoAccess.Media.WebRtc;

namespace LeoAccess.Controller.Rendering;

/// <summary>
/// Thread-safe, bounded WPF renderer that marshals latest decoded BGR24 WebRTC frames onto the UI Dispatcher
/// while reusing a single <see cref="WriteableBitmap"/> across same-resolution frames and isolating sessions.
/// </summary>
public sealed class RemoteVideoRenderer : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Action<BitmapSource?> _applyImageSource;
    private readonly Action<Guid, long, int, int> _onFrameRendered;
    private readonly Action<Guid>? _onFrameDropped;
    private readonly object _sessionSync = new();

    private sealed record PendingFrame(
        DecodedBgr24Frame Frame,
        byte[]? Bgra32Pixels,
        int Bgra32Stride);

    private Guid _activeSessionId;
    private WriteableBitmap? _bitmap;
    private PendingFrame? _pendingFrame;
    private int _renderScheduled;
    private int _disposed;
    private long _renderedFrames;
    private long _droppedPendingFrames;

    public RemoteVideoRenderer(
        Image targetImage,
        Action<Guid, long, int, int> onFrameRendered,
        Action<Guid>? onFrameDropped = null)
        : this(
            targetImage?.Dispatcher ?? throw new ArgumentNullException(nameof(targetImage)),
            source => targetImage.Source = source,
            onFrameRendered,
            onFrameDropped)
    {
    }

    public RemoteVideoRenderer(
        Dispatcher dispatcher,
        Action<BitmapSource?> applyImageSource,
        Action<Guid, long, int, int> onFrameRendered,
        Action<Guid>? onFrameDropped = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _applyImageSource = applyImageSource ?? throw new ArgumentNullException(nameof(applyImageSource));
        _onFrameRendered = onFrameRendered ?? throw new ArgumentNullException(nameof(onFrameRendered));
        _onFrameDropped = onFrameDropped;
    }

    public long RenderedFrames => Interlocked.Read(ref _renderedFrames);
    public long DroppedPendingFrames => Interlocked.Read(ref _droppedPendingFrames);
    public WriteableBitmap? CurrentBitmap => Volatile.Read(ref _bitmap);

    /// <summary>Raised on the UI thread whenever the surface changes (new size/session).</summary>
    public event Action<BitmapSource?>? BitmapChanged;

    /// <summary>
    /// Shows an externally decoded still (the JPEG preview fallback) without disturbing the video
    /// pipeline's session state. The renderer drops its WriteableBitmap reference so the next decoded
    /// WebRTC frame creates and re-binds a fresh one; otherwise video frames would keep being written
    /// to a bitmap that is no longer attached to the Image (a frozen picture after preview fallback).
    /// </summary>
    public void SubmitPreview(BitmapSource bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (_dispatcher.CheckAccess())
        {
            ApplyPreview(bitmap);
            return;
        }

        try
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() => ApplyPreview(bitmap)));
        }
        catch
        {
            // Ignore shutdown races when the window is closing.
        }
    }

    private void ApplyPreview(BitmapSource bitmap)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_sessionSync)
        {
            if (_activeSessionId == Guid.Empty)
                return;
        }

        _bitmap = null;
        _applyImageSource(bitmap);
        BitmapChanged?.Invoke(bitmap);
    }

    public void BeginSession(Guid sessionId)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_sessionSync)
        {
            _activeSessionId = sessionId;
            ReturnFrameBuffer(Interlocked.Exchange(ref _pendingFrame, null));
        }

        ScheduleClearBitmapOnDispatcher();
    }

    public void ClearSession()
    {
        lock (_sessionSync)
        {
            _activeSessionId = Guid.Empty;
            ReturnFrameBuffer(Interlocked.Exchange(ref _pendingFrame, null));
        }

        ScheduleClearBitmapOnDispatcher();
    }

    /// <summary>
    /// Blanks the visible surface but keeps the active session id, so the next decoded frame
    /// after a Host wake/recovery re-appears without starting a new session.
    /// </summary>
    public void ClearSurface()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_sessionSync)
        {
            ReturnFrameBuffer(Interlocked.Exchange(ref _pendingFrame, null));
        }

        if (_dispatcher.CheckAccess())
        {
            ApplyClearSurface();
            return;
        }

        try
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(ApplyClearSurface));
        }
        catch
        {
            // Ignore shutdown races when the window is closing.
        }
    }

    private void ApplyClearSurface()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _bitmap = null;
        _applyImageSource(null);
        BitmapChanged?.Invoke(null);
    }

    public void SubmitFrame(DecodedBgr24Frame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_sessionSync)
        {
            if (_activeSessionId == Guid.Empty || frame.SessionId != _activeSessionId)
                return;
        }

        var pending = CreatePendingFrame(frame);
        var overwritten = Interlocked.Exchange(ref _pendingFrame, pending);
        if (overwritten is not null)
        {
            ReturnFrameBuffer(overwritten);
            Interlocked.Increment(ref _droppedPendingFrames);
            _onFrameDropped?.Invoke(overwritten.Frame.SessionId);
        }

        ScheduleRender();
    }

    private static PendingFrame CreatePendingFrame(DecodedBgr24Frame frame)
    {
        if (!MediaFeatureFlags.RenderBgra32
            || frame.Width <= 0
            || frame.Height <= 0
            || frame.Stride < frame.Width * 3
            || frame.Bgr24Pixels.Length < frame.Stride * frame.Height)
        {
            return new PendingFrame(frame, null, 0);
        }

        var stride = frame.Width * 4;
        var length = stride * frame.Height;
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        ConvertBgr24ToBgra32(frame.Bgr24Pixels, frame.Stride, buffer, stride, frame.Width, frame.Height);
        return new PendingFrame(frame, buffer, stride);
    }

    private static void ConvertBgr24ToBgra32(
        byte[] source,
        int sourceStride,
        byte[] destination,
        int destinationStride,
        int width,
        int height)
    {
        for (var y = 0; y < height; y++)
        {
            var sourceRow = y * sourceStride;
            var destinationRow = y * destinationStride;
            for (var x = 0; x < width; x++)
            {
                var s = sourceRow + (x * 3);
                var d = destinationRow + (x * 4);
                destination[d] = source[s];
                destination[d + 1] = source[s + 1];
                destination[d + 2] = source[s + 2];
                destination[d + 3] = 255;
            }
        }
    }

    private static void ReturnFrameBuffer(PendingFrame? frame)
    {
        if (frame?.Bgra32Pixels is { } buffer)
            ArrayPool<byte>.Shared.Return(buffer);
    }

    private void ScheduleRender()
    {
        if (Volatile.Read(ref _disposed) != 0 || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        if (Interlocked.CompareExchange(ref _renderScheduled, 1, 0) != 0)
            return;

        try
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(RenderLatestPendingFrame));
        }
        catch
        {
            Interlocked.Exchange(ref _renderScheduled, 0);
        }
    }

    private void RenderLatestPendingFrame()
    {
        PendingFrame? pending = null;
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            pending = Interlocked.Exchange(ref _pendingFrame, null);
            if (pending is null)
                return;

            var frame = pending.Frame;
            lock (_sessionSync)
            {
                if (_activeSessionId == Guid.Empty || frame.SessionId != _activeSessionId)
                    return;
            }

            var use32Bit = pending.Bgra32Pixels is not null;
            var pixels = use32Bit ? pending.Bgra32Pixels! : frame.Bgr24Pixels;
            var stride = use32Bit ? pending.Bgra32Stride : frame.Stride;
            // Bgr32 keeps the 32-bit upload fast path while ignoring cursor alpha
            // written by DrawIconEx (Bgra32 would make legacy cursors transparent).
            var format = use32Bit ? PixelFormats.Bgr32 : PixelFormats.Bgr24;
            if (frame.Width <= 0 || frame.Height <= 0 || stride < frame.Width * (use32Bit ? 4 : 3) ||
                pixels.Length < stride * frame.Height)
            {
                return;
            }

            if (_bitmap is null
                || _bitmap.PixelWidth != frame.Width
                || _bitmap.PixelHeight != frame.Height
                || _bitmap.Format != format)
            {
                _bitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, format, null);
                _applyImageSource(_bitmap);
                BitmapChanged?.Invoke(_bitmap);
            }

            var renderStarted = Stopwatch.GetTimestamp();
            _bitmap.WritePixels(
                new Int32Rect(0, 0, frame.Width, frame.Height),
                pixels,
                stride,
                0);

            if (MediaMetrics.RenderMilliseconds.Enabled)
            {
                MediaMetrics.RenderMilliseconds.Record(
                    Stopwatch.GetElapsedTime(renderStarted).TotalMilliseconds);
            }
            MediaMetrics.RenderBytes.Add(stride * frame.Height);

            Interlocked.Increment(ref _renderedFrames);
            _onFrameRendered(frame.SessionId, frame.FrameSequence, frame.Width, frame.Height);
        }
        finally
        {
            ReturnFrameBuffer(pending);
            Interlocked.Exchange(ref _renderScheduled, 0);
            if (Volatile.Read(ref _pendingFrame) is not null && Volatile.Read(ref _disposed) == 0)
                ScheduleRender();
        }
    }

    private void ScheduleClearBitmapOnDispatcher()
    {
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        if (_dispatcher.CheckAccess())
        {
            _bitmap = null;
            _applyImageSource(null);
            BitmapChanged?.Invoke(null);
            return;
        }

        try
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
            {
                if (Volatile.Read(ref _pendingFrame) is not null && _activeSessionId != Guid.Empty)
                    return;

                _bitmap = null;
                _applyImageSource(null);
                BitmapChanged?.Invoke(null);
            }));
        }
        catch
        {
            // Ignore shutdown races when window is closing.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        ClearSession();
    }
}
