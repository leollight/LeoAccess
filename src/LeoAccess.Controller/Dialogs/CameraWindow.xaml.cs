using System.IO;
using LeoAccess.Controller;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;
using System.Windows.Threading;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;
using LeoAccess.Media;
using LeoAccess.Media.WebRtc;
using LeoAccess.Media.Windows;

namespace LeoAccess.Controller.Dialogs;

public partial class CameraWindow : Window
{
    private bool _cameraAudioMuted;
    private bool _remoteMicEnabled;
    private bool _floatingPreview = true;
    private bool _isFullScreenMaximized;
    private Rect _floatingRestoreBounds = new(0, 0, 440, 330);
    private Window? _mainWindow;
    private readonly Action<Rect>? _persistFloatingBounds;
    private readonly DispatcherTimer _floatingBoundsSaveTimer;
    private bool _hasFloatingRestoreBounds;

    public bool IsFloatingPreview => _floatingPreview;
    public bool IsFullScreenMaximized => _isFullScreenMaximized;

    private void CameraWindow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 1
            || _isFullScreenMaximized
            || e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        // Keep the 6px WindowChrome resize border and every toolbar control interactive.
        var point = e.GetPosition(this);
        if (point.X < 6 || point.Y < 6
            || point.X > ActualWidth - 6 || point.Y > ActualHeight - 6)
        {
            return;
        }

        if (FindVisualParent<ButtonBase>(source) is not null
            || FindVisualParent<TextBoxBase>(source) is not null
            || FindVisualParent<ComboBox>(source) is not null
            || FindVisualParent<Slider>(source) is not null
            || FindVisualParent<Thumb>(source) is not null
            || FindVisualParent<ScrollBar>(source) is not null
            || FindVisualParent<CheckBox>(source) is not null)
        {
            return;
        }

        try
        {
            DragMove();
            ScheduleFloatingBoundsSave();
            e.Handled = true;
        }
        catch (InvalidOperationException)
        {
            // A mouse-up or state transition can end the drag before DragMove starts.
        }
    }

    private static T? FindVisualParent<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
                return match;
            current = current is Visual or Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    /// <summary>Minimises the camera into its live floating window without ending the peer.</summary>
    public void MinimizeToFloating()
    {
        if (_isClosing)
            return;
        if (!_floatingPreview)
            EnterFloatingPreview();
    }

    private readonly ControllerAdminViewModel _adminVm;
    private readonly SessionClient _sessionClient;
    private readonly DeviceDto _device;
    private readonly bool _playLiveAudio;
    private readonly LocalGalleryService _gallery;
    private readonly DispatcherTimer _liveTimer;
    private readonly DispatcherTimer _activityTimer;
    private readonly DispatcherTimer _recordTimer;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly TaskCompletionSource _closeCleanupTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _connectCts;
    private WebRtcControllerMediaSession? _livePeer;
    private RecordingAudioPlaybackSink? _audioSink;
    private long _liveFrameCount;
    private long _lastLiveUiFrameTicks;
    private readonly SemaphoreSlim _recordEncodeGate = new(1, 1);
    private DateTime? _cameraFirstFrameAt;
    private bool _usingLiveTrack;
    private bool _isClosing;
    private bool _closeCleanupStarted;
    private bool _closeApproved;
    private string? _hostTerminalError;
    private byte[]? _lastJpeg;
    private WriteableBitmap? _liveBitmap;
    private bool _polling;
    private bool _videoMode;
    private bool _recording;
    private bool _finalizingRecording;
    private DateTimeOffset _statusHoldUntil;
    private DateTimeOffset _recordStartedAt;
    private DateTimeOffset _lastRecordedFrameAt;
    private DateTime _lastLiveStatusAt = DateTime.MinValue;
    private LocalVideoRecorder? _recorder;

    public Task CloseCleanupTask => _closeCleanupTcs.Task;

    public event Action<DeviceDto>? GalleryRequested;

    public CameraWindow(
        ControllerAdminViewModel adminVm,
        DeviceDto device,
        bool enableLiveAudio = true,
        LocalGalleryService? gallery = null,
        Rect? savedFloatingBounds = null,
        Action<Rect>? persistFloatingBounds = null)
    {
        InitializeComponent();
        _persistFloatingBounds = persistFloatingBounds;
        if (savedFloatingBounds is Rect saved)
        {
            _floatingRestoreBounds = NormalizeFloatingBounds(saved);
            _hasFloatingRestoreBounds = true;
        }
        _floatingBoundsSaveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(400)
        };
        _floatingBoundsSaveTimer.Tick += (_, _) =>
        {
            _floatingBoundsSaveTimer.Stop();
            PersistFloatingBounds();
        };
        LocationChanged += (_, _) => ScheduleFloatingBoundsSave();
        SizeChanged += (_, _) => ScheduleFloatingBoundsSave();
        Closed += (_, _) =>
        {
            _floatingBoundsSaveTimer.Stop();
            PersistFloatingBounds();
        };
        CaptureExclusion.Exclude(this);
        StateChanged += CameraWindow_StateChanged;
        KeyDown += CameraWindow_KeyDown;
        EnterFloatingPreview(activateWindow: false);
        _adminVm = adminVm;
        _sessionClient = adminVm.Client;
        _device = device;
        _playLiveAudio = enableLiveAudio;
        SpeakerButton.IsEnabled = CanUseCameraAudio;
        MicrophoneButton.IsEnabled = CanUseCameraAudio;
        UpdateAudioVisual(_sessionClient.RemoteAudioEnabled);
        SetMicrophoneVisual(_sessionClient.RemoteMicrophoneEnabled);
        if (gallery is null)
        {
            _gallery = new LocalGalleryService(
                _sessionClient.SignedInAccountId,
                string.Equals(_sessionClient.SignedInRole, AppRoles.Administrator, StringComparison.OrdinalIgnoreCase),
                new LocalFileProtection());
        }
        else
        {
            _gallery = gallery;
        }
        DeviceNameText.Text = device.DisplayName;
        _liveTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _liveTimer.Tick += async (_, _) => await PollLiveFrameAsync();
        _activityTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _activityTimer.Tick += (_, _) => UpdateActivityIndicators();
        _recordTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _recordTimer.Tick += (_, _) =>
        {
            if (_recording)
                TimerText.Text = (DateTimeOffset.Now - _recordStartedAt).ToString(@"hh\:mm\:ss");
        };
        _sessionClient.CameraAnswerReceived += OnCameraAnswerReceived;
        _sessionClient.CameraIceCandidateReceived += OnCameraIceCandidateReceived;
        _sessionClient.CameraStatusReceived += OnCameraStatusReceived;
        _sessionClient.CameraRevoked += OnCameraRevoked;
        _sessionClient.RemoteMicrophoneStateChanged += OnRemoteMicrophoneStateChanged;
        _sessionClient.RemoteAudioStateChanged += OnRemoteAudioStateChanged;
        Loaded += async (_, _) =>
        {
            SetMode(photo: true);
            _activityTimer.Start();
            await ReconnectCameraAsync();
        };
        Closing += async (_, e) =>
        {
            if (_closeApproved)
                return;

            // Keep the window and its controls alive until the recording/audio
            // teardown finishes. WPF otherwise destroys the visual tree while the
            // async handler is still mutating it.
            e.Cancel = true;
            if (_closeCleanupStarted)
                return;
            _closeCleanupStarted = true;

            _isClosing = true;
            try { _connectCts?.Cancel(); } catch { }
            _liveTimer.Stop();
            _activityTimer.Stop();
            _recordTimer.Stop();
            _sessionClient.CameraAnswerReceived -= OnCameraAnswerReceived;
            _sessionClient.CameraIceCandidateReceived -= OnCameraIceCandidateReceived;
            _sessionClient.CameraStatusReceived -= OnCameraStatusReceived;
            _sessionClient.CameraRevoked -= OnCameraRevoked;
            _sessionClient.RemoteMicrophoneStateChanged -= OnRemoteMicrophoneStateChanged;
            _sessionClient.RemoteAudioStateChanged -= OnRemoteAudioStateChanged;
            try
            {
                await _lifecycleLock.WaitAsync();
                try
                {
                    // Finalise any active recording while the audio sink still owns the WAV file,
                    // then await Host camera teardown before signaling cleanup completion.
                    await StopRecordingIfNeededAsync();
                    await StopLiveCameraTrackLockedAsync();
                }
                finally
                {
                    _lifecycleLock.Release();
                }
            }
            finally
            {
                _connectCts?.Dispose();
                _connectCts = null;
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    _closeApproved = true;
                    try
                    {
                        Close();
                    }
                    finally
                    {
                        _closeCleanupTcs.TrySetResult();
                    }
                }));
            }
        };
    }

    private void SyncGalleryAccount()
    {
        _gallery.SetAccount(
            _sessionClient.SignedInAccountId,
            string.Equals(_sessionClient.SignedInRole, AppRoles.Administrator, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The saved per-Host grant is the authority for camera/audio. The active session's
    /// permissions can be lowered by the caller's Leon balance tier (Full Access ->
    /// Standard Control), which used to show a false "camera disabled by administrator" error
    /// even though the Host grant still allowed the camera.
    /// </summary>
    private DevicePermission SavedMediaPermissions
    {
        get
        {
            var signedInUserId = _sessionClient.SignedInUserId;
            var grant = signedInUserId is Guid userId && userId != Guid.Empty
                ? _adminVm.PermissionViews.FirstOrDefault(p =>
                    p.DeviceId == _device.Id && p.UserId == userId)
                : null;
            if (grant is not null)
                return DevicePermissionGroups.Normalize(grant.Permissions);
            if (_device.EffectivePermissions != DevicePermission.None)
                return DevicePermissionGroups.Normalize(_device.EffectivePermissions);
            return DevicePermissionGroups.Normalize(_device.ConsentedPermissions);
        }
    }

    private bool CanUseCamera =>
        SavedMediaPermissions.HasFlag(DevicePermission.CameraAccess);

    private bool CanUseCameraAudio =>
        _playLiveAudio && DevicePermissionGroups.AllowsCameraAudio(SavedMediaPermissions);

    public async Task ReconnectCameraAsync()
    {
        if (_isClosing)
            return;

        _hostTerminalError = null;
        _usingLiveTrack = false;
        _liveTimer.Stop();

        var live = await TryStartLiveCameraTrackAsync();
        if (!live && !_usingLiveTrack && !_isClosing)
        {
            if (string.Equals(_hostTerminalError, "Camera permission is not enabled for this Host session.", StringComparison.OrdinalIgnoreCase)
                || !CanUseCamera)
            {
                PlaceholderText.Text = "Camera access is disabled for this account by the administrator.\nContact admin to be granted Camera permission.";
                PlaceholderText.Visibility = Visibility.Visible;
                return;
            }

            if (_hostTerminalError is { Length: > 0 } err)
                PlaceholderText.Text = $"{err}\nChecking fallback camera snapshot…";

            _liveTimer.Start();
            await PollLiveFrameAsync();
        }
    }

    private async Task<bool> TryStartLiveCameraTrackAsync()
    {
        if (!CanUseCamera)
        {
            StatusText.Text = "Camera access is disabled for this session.";
            PlaceholderText.Text = "Camera access is disabled for this account by the administrator.\nContact admin to be granted Camera permission.";
            PlaceholderText.Visibility = Visibility.Visible;
            CameraActivityDot.Fill = UiBrushes.FromRgb(0xDC, 0x26, 0x26);
            CameraActivityText.Text = "Camera: permission denied";
            return false;
        }

        if (_sessionClient.ActiveSessionId is not Guid sessionId)
        {
            StatusText.Text = "Connect to the Host session before opening live camera.";
            return false;
        }

        WebRtcControllerMediaSession? livePeer = null;
        var lockHeld = false;
        await _lifecycleLock.WaitAsync();
        lockHeld = true;
        try
        {
            if (_isClosing)
                return false;

            await StopLiveCameraTrackLockedAsync();

            try { _connectCts?.Cancel(); } catch { }
            _connectCts?.Dispose();
            _connectCts = new CancellationTokenSource();
            var ct = _connectCts.Token;

            _hostTerminalError = null;
            _cameraFirstFrameAt = null;
            StatusText.Text = "Starting live camera track…";
            PlaceholderText.Text = "Connecting to the Host camera…";
            PlaceholderText.Visibility = SnapshotImage.Source is null ? Visibility.Visible : Visibility.Collapsed;

            var ice = await _sessionClient.GetSessionIceConfigAsync(sessionId, ct);
            var policy = string.Equals(ice.IceTransportPolicy, "relay", StringComparison.OrdinalIgnoreCase)
                ? IceTransportPolicy.RelayOnly
                : IceTransportPolicy.All;
            // Audio is owned by the main session so it keeps working with the camera closed.
            _audioSink = _sessionClient.ActiveRecordingAudioSink;
            livePeer = new WebRtcControllerMediaSession(
                sessionId,
                ice,
                policy,
                sendOfferAsync: _sessionClient.SendCameraOfferAsync,
                sendIceCandidateAsync: _sessionClient.SendCameraIceCandidateAsync,
                reportControllerAckAsync: (_, _) => Task.CompletedTask,
                reportStateAsync: (_, _) => Task.CompletedTask,
                onDecodedFrame: HandleLiveCameraFrame,
                audioPlaybackSink: null,
                enableAudioReceive: false);
            _livePeer = livePeer;

            await _sessionClient.StartCameraStreamAsync(sessionId, ct);
            await livePeer.StartAndSendOfferAsync(ct);

            var framesBefore = Volatile.Read(ref _liveFrameCount);

            // The answer and trickled ICE arrive on the UI dispatcher and need this
            // lock. Do not hold it across the connection wait, otherwise the answer
            // cannot be applied until the 30-second timeout expires.
            _lifecycleLock.Release();
            lockHeld = false;

            // TURN relay ICE regularly needs 15-20 seconds on mobile/CGNAT networks. The old
            // 10-second budget aborted the camera peer just before it connected and fell back
            // to snapshots.
            for (var i = 0; i < 120; i++)
            {
                if (ct.IsCancellationRequested
                    || _isClosing
                    || !ReferenceEquals(_livePeer, livePeer)
                    || Volatile.Read(ref _liveFrameCount) > framesBefore
                    || _hostTerminalError is not null)
                {
                    break;
                }

                var state = livePeer.GetDiagnosticsSnapshot().ConnectionState;
                if (state.Equals("Failed", StringComparison.OrdinalIgnoreCase)
                    || state.Equals("Closed", StringComparison.OrdinalIgnoreCase))
                {
                    _hostTerminalError ??= "Camera is unavailable.";
                    break;
                }

                StatusText.Text = i < 20
                    ? "Connecting camera (ICE/TURN)…"
                    : i < 70
                        ? "Camera connected; waiting for video…"
                        : "Waiting for the Host camera to start…";
                try
                {
                    await Task.Delay(250, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            await _lifecycleLock.WaitAsync();
            lockHeld = true;

            if (_isClosing || !ReferenceEquals(_livePeer, livePeer))
                return false;

            if (Volatile.Read(ref _liveFrameCount) > framesBefore)
            {
                _usingLiveTrack = true;
                _liveTimer.Stop();
                StatusText.Text = "Live camera connected.";
                return true;
            }

            var reason = _hostTerminalError ?? "Live camera connection timed out (30 s).";
            StatusText.Text = $"{reason} Trying snapshot fallback…";
            CameraActivityDot.Fill = UiBrushes.FromRgb(0xDC, 0x26, 0x26);
            CameraActivityText.Text = _hostTerminalError is not null ? "Camera: unavailable" : "Camera: timed out";
            await StopLiveCameraTrackLockedAsync();
            return false;
        }
        catch (OperationCanceledException)
        {
            if (!lockHeld)
            {
                await _lifecycleLock.WaitAsync();
                lockHeld = true;
            }

            if (!_isClosing && _hostTerminalError is not null)
            {
                StatusText.Text = _hostTerminalError;
                CameraActivityDot.Fill = UiBrushes.FromRgb(0xDC, 0x26, 0x26);
                CameraActivityText.Text = "Camera: unavailable";
            }
            if (livePeer is null || ReferenceEquals(_livePeer, livePeer))
                await StopLiveCameraTrackLockedAsync();
            return false;
        }
        catch (Exception ex)
        {
            if (!lockHeld)
            {
                await _lifecycleLock.WaitAsync();
                lockHeld = true;
            }

            var friendly = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            StatusText.Text = $"Live camera unavailable: {friendly}";
            CameraActivityDot.Fill = UiBrushes.FromRgb(0xDC, 0x26, 0x26);
            CameraActivityText.Text = "Camera: error";
            if (livePeer is null || ReferenceEquals(_livePeer, livePeer))
                await StopLiveCameraTrackLockedAsync();
            return false;
        }
        finally
        {
            if (lockHeld)
                _lifecycleLock.Release();
        }
    }

    private void HandleLiveCameraFrame(DecodedBgr24Frame frame)
    {
        Interlocked.Increment(ref _liveFrameCount);

        // Video arrives at 25-30 fps. Coalesce UI updates to roughly 30 Hz instead
        // of queueing one dispatcher operation per frame.
        var nowTicks = Environment.TickCount64;
        var lastTicks = Interlocked.Read(ref _lastLiveUiFrameTicks);
        if (lastTicks != 0 && nowTicks - lastTicks < 33)
            return;
        Interlocked.Exchange(ref _lastLiveUiFrameTicks, nowTicks);

        Dispatcher.BeginInvoke(() =>
        {
            if (_livePeer is null || frame.SessionId != _livePeer.SessionId)
                return;
            if (frame.Width <= 0 || frame.Height <= 0 || frame.Bgr24Pixels.Length < frame.Stride * frame.Height)
                return;

            var bitmap = _liveBitmap;
            if (bitmap is null || bitmap.PixelWidth != frame.Width || bitmap.PixelHeight != frame.Height)
            {
                bitmap = new WriteableBitmap(
                    frame.Width,
                    frame.Height,
                    96,
                    96,
                    PixelFormats.Bgr24,
                    null);
                _liveBitmap = bitmap;
            }

            bitmap.WritePixels(
                new Int32Rect(0, 0, frame.Width, frame.Height),
                frame.Bgr24Pixels,
                frame.Stride,
                0);
            SnapshotImage.Source = bitmap;
            SnapshotImage.Visibility = Visibility.Visible;
            PlaceholderText.Visibility = Visibility.Collapsed;
            _cameraFirstFrameAt ??= DateTime.UtcNow;
            _usingLiveTrack = true;
            _liveTimer.Stop();
            if (_recording
                && DateTimeOffset.Now - _lastRecordedFrameAt >= TimeSpan.FromMilliseconds(200)
                && _recordEncodeGate.Wait(0))
            {
                var width = frame.Width;
                var height = frame.Height;
                var stride = frame.Stride;
                var pixels = frame.Bgr24Pixels;
                _ = Task.Run(() =>
                {
                    byte[]? jpeg = null;
                    try
                    {
                        jpeg = EncodeJpegFromBgr24(width, height, stride, pixels);
                    }
                    catch
                    {
                        // Keep the live preview running if one recording frame fails.
                    }

                    try
                    {
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            try
                            {
                                if (jpeg is { Length: > 0 } && _recording)
                                {
                                    _lastJpeg = jpeg;
                                    AppendRecordingFrame(jpeg);
                                }
                            }
                            finally
                            {
                                _recordEncodeGate.Release();
                            }
                        });
                    }
                    catch
                    {
                        _recordEncodeGate.Release();
                    }
                });            }
            if (!_recording && !_finalizingRecording
                && DateTimeOffset.UtcNow > _statusHoldUntil
                && (_lastLiveStatusAt == DateTime.MinValue || DateTime.UtcNow - _lastLiveStatusAt > TimeSpan.FromMilliseconds(600)))
            {
                _lastLiveStatusAt = DateTime.UtcNow;
                StatusText.Text = "Live camera connected.";
            }
        });
    }

    private void UpdateActivityIndicators()
    {
        if (_recording)
        {
            CameraActivityDot.Fill = UiBrushes.FromRgb(0xDC, 0x26, 0x26);
            CameraActivityText.Text = "Camera: recording";
            return;
        }

        var peer = _livePeer;
        if (peer is null || peer.IsDisposed)
        {
            if (!CanUseCamera)
            {
                CameraActivityDot.Fill = UiBrushes.FromRgb(0xDC, 0x26, 0x26);
                CameraActivityText.Text = "Camera: permission denied";
                return;
            }

            if (!string.IsNullOrWhiteSpace(_hostTerminalError) && _lastJpeg is null)
            {
                CameraActivityDot.Fill = UiBrushes.FromRgb(0xDC, 0x26, 0x26);
                CameraActivityText.Text = "Camera: unavailable";
                return;
            }

            CameraActivityDot.Fill = UiBrushes.FromRgb(0x64, 0x74, 0x8B);
            CameraActivityText.Text = _usingLiveTrack ? "Camera: closing" : "Camera: snapshot mode";
            return;
        }

        var diagnostics = peer.GetDiagnosticsSnapshot();
        var cameraLive = Interlocked.Read(ref _liveFrameCount) > 0;
        CameraActivityDot.Fill = new SolidColorBrush(cameraLive
            ? Color.FromRgb(0x0E, 0x9F, 0x76)
            : Color.FromRgb(0xF5, 0x9E, 0x0B));
        CameraActivityText.Text = cameraLive ? "Camera: live" : "Camera: connecting";

    }


    private void OnCameraStatusReceived(CameraStreamStatusDto status)
    {
        if (_isClosing || _sessionClient.ActiveSessionId is not Guid activeId || status.SessionId != activeId)
            return;

        _ = Dispatcher.BeginInvoke(() =>
        {
            if (_isClosing)
                return;

            if (status.State is "Unavailable" or "Failed" or "PermissionDenied")
            {
                _hostTerminalError = string.IsNullOrWhiteSpace(status.Message)
                    ? "Camera is unavailable."
                    : UserFriendlyErrorMapper.ToFriendlyMessage(status.Message);
                try { _connectCts?.Cancel(); } catch { }
                StatusText.Text = _hostTerminalError;
                CameraActivityDot.Fill = UiBrushes.FromRgb(0xDC, 0x26, 0x26);
                CameraActivityText.Text = status.State == "PermissionDenied"
                    ? "Camera: permission denied"
                    : "Camera: unavailable";
                return;
            }

            if (status.State is "Initializing" or "Capturing" or "Busy" && !string.IsNullOrWhiteSpace(status.Message))
            {
                if (Interlocked.Read(ref _liveFrameCount) == 0)
                    StatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(status.Message);
            }
        });
    }

    private void OnCameraRevoked(Guid sessionId, string reason)
    {
        _ = Dispatcher.BeginInvoke(async () =>
        {
            if (_livePeer is null || _livePeer.SessionId != sessionId)
                return;
            _hostTerminalError = $"Camera & Audio stopped: {UserFriendlyErrorMapper.ToFriendlyMessage(reason)}";
            StatusText.Text = _hostTerminalError;
            await StopLiveCameraTrackAsync();
            CameraActivityDot.Fill = UiBrushes.FromRgb(0xDC, 0x26, 0x26);
            CameraActivityText.Text = "Camera: revoked";
        });
    }

    private void OnCameraAnswerReceived(AnswerDto answer)
    {
        _ = Dispatcher.BeginInvoke(async () =>
        {
            await _lifecycleLock.WaitAsync();
            try
            {
                if (_livePeer is not null && _livePeer.SessionId == answer.SessionId)
                    await _livePeer.ApplyRemoteAnswerAsync(answer.Sdp);
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Camera answer failed: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}";
            }
            finally
            {
                _lifecycleLock.Release();
            }
        });
    }

    private void OnCameraIceCandidateReceived(IceCandidateDto candidate)
    {
        _ = Dispatcher.BeginInvoke(async () =>
        {
            await _lifecycleLock.WaitAsync();
            try
            {
                if (_livePeer is not null && _livePeer.SessionId == candidate.SessionId)
                    await _livePeer.AddRemoteIceCandidateAsync(candidate);
            }
            catch
            {
                // ICE best-effort.
            }
            finally
            {
                _lifecycleLock.Release();
            }
        });
    }

    private async Task StopLiveCameraTrackAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopLiveCameraTrackLockedAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopLiveCameraTrackLockedAsync()
    {
        try { _connectCts?.Cancel(); } catch { }

        if (_recording)
            await StopRecordingIfNeededAsync();

        var peer = _livePeer;
        _livePeer = null;
        _liveBitmap = null;
        if (peer is not null)
        {
            try { await peer.DisposeAsync(); } catch { }
        }
        _audioSink = null;
        if (_sessionClient.ActiveSessionId is Guid sessionId)
        {
            try { await _sessionClient.StopCameraStreamAsync(sessionId); } catch { }
        }
    }

    private static byte[] EncodeJpeg(BitmapSource bitmap)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = 82 };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static byte[] EncodeJpegFromBgr24(int width, int height, int stride, byte[] pixels)
    {
        var bitmap = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Bgr24,
            null,
            pixels,
            stride);
        return EncodeJpeg(bitmap);
    }

    private async Task PollLiveFrameAsync()
    {
        if (_polling || !CanUseCamera)
        {
            if (!CanUseCamera)
            {
                PlaceholderText.Text = "Camera access is disabled for this account by the administrator.\nContact admin to be granted Camera permission.";
                PlaceholderText.Visibility = Visibility.Visible;
            }
            return;
        }

        if (_device.Status is not (DeviceStatus.Online or DeviceStatus.InSession))
        {
            StatusText.Text = "Host is offline; the live camera is paused.";
            return;
        }

        _polling = true;
        try
        {
            await _adminVm.RequestCameraSnapshotAsync(_device.Id);
            var bytes = await _adminVm.GetLatestCameraSnapshotAsync(_device.Id);
            if (bytes.Length == 0)
                return;
            _lastJpeg = bytes;
            ShowImage(bytes);
            if (_recording)
                AppendRecordingFrame(bytes);
            if (_recording)
                StatusText.Text = "Recording live camera to local storage…";
            else if (!_finalizingRecording && DateTimeOffset.UtcNow > _statusHoldUntil)
                StatusText.Text = "Live camera connected.";
        }
        catch (Exception ex)
        {
            StatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
        }
        finally
        {
            _polling = false;
        }
    }

    private void SetMode(bool photo)
    {
        _videoMode = !photo;
        PhotoModeButton.Style = (Style)FindResource(photo ? "PrimaryButtonStyle" : "SecondaryButtonStyle");
        VideoModeButton.Style = (Style)FindResource(photo ? "SecondaryButtonStyle" : "PrimaryButtonStyle");
        GalleryModeButton.Style = (Style)FindResource("SecondaryButtonStyle");
        FloatingPhotoButton.Style = (Style)FindResource(photo ? "PrimaryButtonStyle" : "SecondaryButtonStyle");
        FloatingVideoButton.Style = (Style)FindResource(photo ? "SecondaryButtonStyle" : "PrimaryButtonStyle");
        CaptureButton.Visibility = Visibility.Visible;
        UpdateCaptureButtonVisual();
        TimerText.Visibility = _recording ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateCaptureButtonVisual()
    {
        CaptureButton.Style = (Style)FindResource("SecondaryButtonStyle");
        CaptureButton.Width = 24;
        CaptureButton.Height = 24;
        CaptureButton.ToolTip = _videoMode
            ? (_recording ? "Stop and save the recording" : "Start recording")
            : "Capture a photo";

        if (_videoMode && _recording)
        {
            CaptureButton.Content = new Viewbox
            {
                Width = 12,
                Height = 12,
                Child = new Rectangle
                {
                    Width = 22,
                    Height = 22,
                    RadiusX = 3,
                    RadiusY = 3,
                    Fill = UiBrushes.FromRgb(0xFF, 0x3B, 0x30)
                }
            };
            return;
        }

        var path = new System.Windows.Shapes.Path
        {
            Stretch = Stretch.Uniform,
            Fill = new SolidColorBrush(_videoMode
                ? Color.FromRgb(0xFF, 0x3B, 0x30)
                : Colors.White)
        };

        if (_videoMode)
        {
            path.Data = Geometry.Parse("M 2,6 H 16 V 20 H 2 Z M 17,10 L 23,6 V 20 L 17,16 Z");
        }
        else
        {
            var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
            group.Children.Add(Geometry.Parse("M 2,7 H 7 L 9,4 H 15 L 17,7 H 22 V 21 H 2 Z"));
            group.Children.Add(Geometry.Parse("M 12,9 A 4,4 0 1 0 12,17 A 4,4 0 1 0 12,9 Z"));
            path.Data = group;
        }

        CaptureButton.Content = new Viewbox { Width = 13, Height = 13, Child = path };
    }

    private async void PhotoModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recording)
            await StopRecordingIfNeededAsync();
        SetMode(photo: true);
        StatusText.Text = "PHOTO mode. The white shutter captures one image.";
    }

    private void VideoModeButton_Click(object sender, RoutedEventArgs e)
    {
        SetMode(photo: false);
        StatusText.Text = "VIDEO mode. Press the red button to start recording; press again to stop and save.";
    }

    private void GalleryModeButton_Click(object sender, RoutedEventArgs e)
    {
        SyncGalleryAccount();
        if (GalleryRequested is not null)
        {
            GalleryRequested.Invoke(_device);
            StatusText.Text = $"Opened the LEO ACCESS Gallery for {_device.DisplayName}.";
            return;
        }

        var folder = _gallery.OpenFolder(_device.DisplayName, _device.Id);
        Directory.CreateDirectory(folder);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
        StatusText.Text = $"Opened the local gallery folder for {_device.DisplayName}.";
    }

    private async void CaptureButton_Click(object sender, RoutedEventArgs e)
    {
        if (_videoMode)
        {
            if (_recording)
                await StopRecordingIfNeededAsync();
            else
                StartRecording(_lastJpeg);
            return;
        }

        await CapturePhotoAsync();
    }

    private async Task CapturePhotoAsync()
    {
        if (CaptureButton.IsEnabled)
            CaptureButton.IsEnabled = false;

        try
        {
            // Reuse the current live frame. The old implementation always asked the Host for a
            // fresh still and waited 250 ms, which made a shutter press feel disconnected.
            var jpeg = _lastJpeg;
            if ((jpeg is null || jpeg.Length == 0) && _liveBitmap is not null)
            {
                jpeg = EncodeJpeg(_liveBitmap);
                _lastJpeg = jpeg;
            }
            if (jpeg is null || jpeg.Length == 0)
            {
                try
                {
                    var fresh = await _adminVm.GetLatestCameraSnapshotAsync(_device.Id);
                    if (fresh.Length > 0)
                        jpeg = fresh;
                }
                catch
                {
                    // Report the useful error below.
                }
            }

            if (jpeg is null || jpeg.Length == 0)
            {
                StatusText.Text = "No camera frame is available yet.";
                return;
            }

            StartPhotoFlash();
            SyncGalleryAccount();
            var saved = await Task.Run(() => _gallery.SavePhoto(_device.Id, _device.DisplayName, jpeg));
            ControllerSounds.Play(ControllerSound.PhotoShutter);
            _statusHoldUntil = DateTimeOffset.UtcNow.AddSeconds(6);
            StatusText.Text = saved.IsProtected
                ? $"Photo saved to protected storage ({saved.FileName})."
                : $"Photo saved locally to {saved.FileName}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not save the photo: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}";
        }
        finally
        {
            CaptureButton.IsEnabled = true;
        }
    }

    private void StartPhotoFlash()
    {
        var flash = new System.Windows.Media.Animation.DoubleAnimation
        {
            From = 0.72,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(130),
            EasingFunction = new System.Windows.Media.Animation.QuadraticEase
            {
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
            }
        };
        PhotoFlashOverlay.BeginAnimation(UIElement.OpacityProperty, flash);
    }

    private void StartRecording(byte[]? firstJpeg)
    {
        if ((firstJpeg is null || firstJpeg.Length == 0) && _liveBitmap is not null)
            firstJpeg = EncodeJpeg(_liveBitmap);

        if (firstJpeg is null || firstJpeg.Length == 0)
        {
            StatusText.Text = "No camera frame is available yet.";
            return;
        }

        try
        {
            _recorder = new LocalVideoRecorder(_device.DisplayName, _device.Id);
            _recorder.AddFrame(firstJpeg, DateTimeOffset.Now);
            _audioSink?.StartRecording();
            _recording = true;
            _finalizingRecording = false;
            _statusHoldUntil = default;
            _recordStartedAt = DateTimeOffset.Now;
            _lastRecordedFrameAt = _recordStartedAt;
            RecordingBadge.Visibility = Visibility.Visible;
            TimerText.Visibility = Visibility.Visible;
            TimerText.Text = "00:00:00";
            _recordTimer.Start();
            UpdateCaptureButtonVisual();
            StatusText.Text = "Recording continuously. Press the red button again to stop and render an MP4.";
            ControllerSounds.Play(ControllerSound.RecordingStart);
        }
        catch (Exception ex)
        {
            _recorder = null;
            _recording = false;
            RecordingBadge.Visibility = Visibility.Collapsed;
            TimerText.Visibility = Visibility.Collapsed;
            _recordTimer.Stop();
            UpdateCaptureButtonVisual();
            StatusText.Text = $"Could not start local recording: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}";
        }
    }

    private void AppendRecordingFrame(byte[] jpeg)
    {
        if (!_recording)
            return;

        // 5 fps is enough for a smooth camera clip and avoids writing hundreds of JPEGs while the
        // live WebRTC stream is also decoding. The recorder uses real timestamps, so the duration
        // remains exactly the wall-clock recording time regardless of frame count.
        var now = DateTimeOffset.Now;
        if (now - _lastRecordedFrameAt < TimeSpan.FromMilliseconds(200))
            return;
        _lastRecordedFrameAt = now;

        try
        {
            _recorder?.AddFrame(jpeg, now);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Recording error: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}";
        }
    }

    private async Task StopRecordingIfNeededAsync()
    {
        if (!_recording)
            return;

        _recording = false;
        _finalizingRecording = true;
        _recordTimer.Stop();
        RecordingBadge.Visibility = Visibility.Collapsed;
        TimerText.Visibility = Visibility.Collapsed;
        UpdateCaptureButtonVisual();

        var recorder = _recorder;
        _recorder = null;
        if (recorder is null)
        {
            _finalizingRecording = false;
            return;
        }

        string? audioPath = null;
        try
        {
            if (_audioSink is not null)
                audioPath = await _audioSink.StopRecordingAsync();
        }
        catch
        {
            audioPath = null;
        }

        try
        {
            StatusText.Text = "Finalising the recording to MP4…";
            SyncGalleryAccount();
            var item = await recorder.StopAndRenderAsync(_gallery, audioPath);
            if (item is null)
            {
                StatusText.Text = "No camera frames were captured.";
                return;
            }

            ControllerSounds.Play(ControllerSound.RecordingStop);
            var audioSuffix = item.HasAudio ? " (with audio)" : string.Empty;
            StatusText.Text = item.IsProtected
                ? $"Video saved to protected storage ({item.FileName}){audioSuffix}."
                : $"Video saved locally to {item.FileName}{audioSuffix}.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not render the MP4: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}";
        }
        finally
        {
            _finalizingRecording = false;
            _statusHoldUntil = DateTimeOffset.UtcNow.AddSeconds(6);
        }
    }

    private async void SpeakerButton_Click(object sender, RoutedEventArgs e)
    {
        SpeakerButton.IsEnabled = false;
        FloatingSpeakerButton.IsEnabled = false;
        try
        {
            var next = !_sessionClient.RemoteAudioEnabled;
            await _sessionClient.SetRemoteAudioPlaybackAsync(next);
            UpdateAudioVisual(_sessionClient.RemoteAudioEnabled);
            StatusText.Text = next ? "Host environment audio is live." : "Host audio muted.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Audio unavailable: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}";
        }
        finally
        {
            SpeakerButton.IsEnabled = CanUseCameraAudio;
            FloatingSpeakerButton.IsEnabled = CanUseCameraAudio;
        }
    }

    private void OnRemoteAudioStateChanged(bool enabled)
    {
        if (_isClosing)
            return;
        Dispatcher.BeginInvoke(() => UpdateAudioVisual(enabled));
    }

    private void UpdateAudioVisual(bool enabled)
    {
        _cameraAudioMuted = !enabled;
        CameraSpeakerIcon.IsOn = enabled;
        FloatingSpeakerIcon.IsOn = enabled;
        SpeakerButton.ToolTip = enabled ? "Audio (on)" : "Audio (off)";
        FloatingSpeakerButton.ToolTip = SpeakerButton.ToolTip;
        var style = enabled ? "PrimaryButtonStyle" : "SecondaryButtonStyle";
        SpeakerButton.Style = (Style)FindResource(style);
        FloatingSpeakerButton.Style = (Style)FindResource(style);
    }

    private async void MicrophoneButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CanUseCameraAudio)
        {
            StatusText.Text = "Camera & Audio permission is required for the remote microphone.";
            return;
        }

        MicrophoneButton.IsEnabled = false;
        FloatingMicrophoneButton.IsEnabled = false;
        try
        {
            var next = !_sessionClient.RemoteMicrophoneEnabled;
            await _sessionClient.SetRemoteMicrophoneEnabledAsync(next);
            _remoteMicEnabled = _sessionClient.RemoteMicrophoneEnabled;
            SetMicrophoneVisual(_remoteMicEnabled);
            StatusText.Text = _remoteMicEnabled
                ? "Your microphone is live on the Host."
                : "Your microphone is muted.";
        }
        catch (Exception ex)
        {
            _remoteMicEnabled = false;
            SetMicrophoneVisual(false);
            StatusText.Text = $"Microphone unavailable: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}";
        }
        finally
        {
            MicrophoneButton.IsEnabled = CanUseCameraAudio;
            FloatingMicrophoneButton.IsEnabled = CanUseCameraAudio;
        }
    }

    private void OnRemoteMicrophoneStateChanged(bool enabled)
    {
        if (_isClosing)
            return;
        Dispatcher.BeginInvoke(() => SetMicrophoneVisual(enabled));
    }

    private void SetMicrophoneVisual(bool enabled)
    {
        _remoteMicEnabled = enabled;
        CameraMicrophoneIcon.IsOn = enabled;
        FloatingMicrophoneIcon.IsOn = enabled;
        MicrophoneButton.ToolTip = enabled ? "Mic (ON - sending to Host)" : "Mic (OFF - muted)";
        FloatingMicrophoneButton.ToolTip = MicrophoneButton.ToolTip;
        var style = enabled ? "DangerButtonStyle" : "SecondaryButtonStyle";
        MicrophoneButton.Style = (Style)FindResource(style);
        FloatingMicrophoneButton.Style = (Style)FindResource(style);
    }

    public void SetMainWindow(Window? mainWindow)
    {
        _mainWindow = mainWindow;
        PositionFloatingOverMainWindow();
    }

    public void SetFloating(bool floating)
    {
        if (_isClosing)
            return;
        // Keep the camera floating above the remote screen at all times unless explicitly restored to non-floating mode.
        Topmost = floating || _floatingPreview || _isFullScreenMaximized;
        ShowInTaskbar = true;
        if ((floating || _floatingPreview) && Owner is not null)
            Owner = null;
    }

    private void CameraWindow_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape && _isFullScreenMaximized)
        {
            ExitFullScreenToFloating();
            e.Handled = true;
        }
    }

    private void CameraWindow_StateChanged(object? sender, EventArgs e)
    {
        if (_isClosing)
            return;

        if (WindowState == WindowState.Maximized)
        {
            _isFullScreenMaximized = true;
            UpdateMaximizeButtonsVisual();
            return;
        }

        if (WindowState == WindowState.Normal && _isFullScreenMaximized)
        {
            _isFullScreenMaximized = false;
            UpdateMaximizeButtonsVisual();
            return;
        }

        if (WindowState != WindowState.Minimized)
            return;

        if (!_floatingPreview)
            EnterFloatingPreview();
    }

    private static Rect NormalizeFloatingBounds(Rect bounds)
    {
        var screen = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            Math.Max(300, SystemParameters.VirtualScreenWidth),
            Math.Max(220, SystemParameters.VirtualScreenHeight));
        var width = Math.Clamp(bounds.Width, 300, Math.Max(300, screen.Width));
        var height = Math.Clamp(bounds.Height, 220, Math.Max(220, screen.Height));
        var left = Math.Clamp(bounds.Left, screen.Left - width + 120, Math.Max(screen.Left - width + 120, screen.Right - 120));
        var top = Math.Clamp(bounds.Top, screen.Top, Math.Max(screen.Top, screen.Bottom - 80));
        return new Rect(left, top, width, height);
    }

    private void ScheduleFloatingBoundsSave()
    {
        if (!_floatingPreview
            || _isFullScreenMaximized
            || WindowState != WindowState.Normal
            || !IsVisible
            || ActualWidth < 300
            || ActualHeight < 220)
        {
            return;
        }

        _floatingRestoreBounds = new Rect(Left, Top, ActualWidth, ActualHeight);
        _hasFloatingRestoreBounds = true;
        _floatingBoundsSaveTimer.Stop();
        _floatingBoundsSaveTimer.Start();
    }

    private void PersistFloatingBounds()
    {
        if (_persistFloatingBounds is null
            || !_hasFloatingRestoreBounds
            || _floatingRestoreBounds.Width < 300
            || _floatingRestoreBounds.Height < 220)
        {
            return;
        }

        _persistFloatingBounds(_floatingRestoreBounds);
    }

    private void PositionFloatingOverMainWindow()
    {
        if (_hasFloatingRestoreBounds)
        {
            var saved = NormalizeFloatingBounds(_floatingRestoreBounds);
            _floatingRestoreBounds = saved;
            Left = saved.Left;
            Top = saved.Top;
            Width = saved.Width;
            Height = saved.Height;
            return;
        }

        var area = SystemParameters.WorkArea;
        var targetWidth = Width > 0 && !double.IsNaN(Width) ? Width : 440;
        var targetHeight = Height > 0 && !double.IsNaN(Height) ? Height : 330;

        if (_mainWindow is { IsVisible: true, WindowState: not WindowState.Minimized } hostWin
            && !double.IsNaN(hostWin.Left) && !double.IsNaN(hostWin.Top)
            && hostWin.ActualWidth > 200 && hostWin.ActualHeight > 200)
        {
            var rightEdge = hostWin.WindowState == WindowState.Maximized ? area.Right : hostWin.Left + hostWin.ActualWidth;
            var bottomEdge = hostWin.WindowState == WindowState.Maximized ? area.Bottom : hostWin.Top + hostWin.ActualHeight;
            Left = Math.Clamp(rightEdge - targetWidth - 24, area.Left + 12, Math.Max(area.Left + 12, area.Right - targetWidth - 12));
            Top = Math.Clamp(bottomEdge - targetHeight - 28, area.Top + 12, Math.Max(area.Top + 12, area.Bottom - targetHeight - 12));
        }
        else
        {
            Left = Math.Max(area.Left + 16, area.Right - targetWidth - 24);
            Top = Math.Max(area.Top + 16, area.Bottom - targetHeight - 24);
        }

        _floatingRestoreBounds = new Rect(Left, Top, targetWidth, targetHeight);
    }

    private void EnterFloatingPreview() => EnterFloatingPreview(activateWindow: true);

    private void EnterFloatingPreview(bool activateWindow)
    {
        _floatingPreview = true;
        _isFullScreenMaximized = false;
        Topmost = true;
        ShowInTaskbar = true;
        Owner = null;
        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        RootCameraGrid.Margin = new Thickness(6);
        HeaderPanel.Visibility = Visibility.Collapsed;
        CameraToolbarPanel.Visibility = Visibility.Visible;
        StatusText.Visibility = Visibility.Collapsed;
        FloatingToolbarPanel.Visibility = Visibility.Collapsed;
        MinWidth = 300;
        MinHeight = 220;
        Width = _hasFloatingRestoreBounds ? _floatingRestoreBounds.Width : 440;
        Height = _hasFloatingRestoreBounds ? _floatingRestoreBounds.Height : 330;
        PositionFloatingOverMainWindow();
        _hasFloatingRestoreBounds = true;
        UpdateMaximizeButtonsVisual();
        if (activateWindow && IsVisible)
            Activate();
    }

    public void ToggleFullScreenMaximize()
    {
        if (_isClosing)
            return;

        if (_isFullScreenMaximized || WindowState == WindowState.Maximized)
        {
            ExitFullScreenToFloating();
        }
        else
        {
            EnterFullScreenMaximize();
        }
    }

    public void EnterFullScreenMaximize()
    {
        if (_isClosing)
            return;

        if (WindowState == WindowState.Normal && Width > 0 && Height > 0)
        {
            _floatingRestoreBounds = new Rect(Left, Top, Width, Height);
            _hasFloatingRestoreBounds = true;
        }

        _isFullScreenMaximized = true;
        _floatingPreview = false;
        Topmost = true;
        Owner = null;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        RootCameraGrid.Margin = new Thickness(14);
        HeaderPanel.Visibility = Visibility.Collapsed;
        CameraToolbarPanel.Visibility = Visibility.Visible;
        StatusText.Visibility = Visibility.Visible;
        FloatingToolbarPanel.Visibility = Visibility.Collapsed;
        WindowState = WindowState.Maximized;
        UpdateMaximizeButtonsVisual();
        if (IsVisible)
            Activate();
    }

    public void ExitFullScreenToFloating()
    {
        if (_isClosing)
            return;

        _isFullScreenMaximized = false;
        _floatingPreview = true;
        Topmost = true;
        Owner = null;
        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        RootCameraGrid.Margin = new Thickness(6);
        HeaderPanel.Visibility = Visibility.Collapsed;
        CameraToolbarPanel.Visibility = Visibility.Visible;
        StatusText.Visibility = Visibility.Collapsed;
        FloatingToolbarPanel.Visibility = Visibility.Collapsed;
        MinWidth = 300;
        MinHeight = 220;
        var bounds = _hasFloatingRestoreBounds
            ? NormalizeFloatingBounds(_floatingRestoreBounds)
            : new Rect(Left, Top, 440, 330);
        _floatingRestoreBounds = bounds;
        _hasFloatingRestoreBounds = true;
        Width = bounds.Width;
        Height = bounds.Height;
        Left = bounds.Left;
        Top = bounds.Top;
        UpdateMaximizeButtonsVisual();
        if (IsVisible)
            Activate();
    }

    private void UpdateMaximizeButtonsVisual()
    {
        var icon = _isFullScreenMaximized ? "❐" : "⛶";
        var tip = _isFullScreenMaximized ? "Restore floating camera window" : "Maximise camera to full screen";
        if (FloatingMaximizeButton is not null)
        {
            FloatingMaximizeButton.Content = icon;
            FloatingMaximizeButton.ToolTip = tip;
        }
        if (CameraMaximizeButton is not null)
        {
            CameraMaximizeButton.Content = icon;
            CameraMaximizeButton.ToolTip = tip;
            CameraMaximizeButton.Visibility = _isFullScreenMaximized ? Visibility.Collapsed : Visibility.Visible;
        }
        if (CameraMinimizeButton is not null)
            CameraMinimizeButton.Visibility = _isFullScreenMaximized ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CameraMinimizeButton_Click(object sender, RoutedEventArgs e) => EnterFloatingPreview();

    private void CameraCloseButton_Click(object sender, RoutedEventArgs e) => Close();

    public void RestoreToMainWindow()
    {
        if (_isClosing)
            return;

        _floatingPreview = false;
        _isFullScreenMaximized = false;
        Topmost = false;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        RootCameraGrid.Margin = new Thickness(18);
        MinWidth = 720;
        MinHeight = 520;
        Width = 1080;
        Height = 760;
        WindowState = WindowState.Normal;
        HeaderPanel.Visibility = Visibility.Collapsed;
        CameraToolbarPanel.Visibility = Visibility.Visible;
        StatusText.Visibility = Visibility.Visible;
        FloatingToolbarPanel.Visibility = Visibility.Collapsed;
        UpdateMaximizeButtonsVisual();
        if (_mainWindow is not null)
        {
            Owner = _mainWindow;
            _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Activate();
        }
        if (IsVisible)
            Activate();
    }

    private void MaximizeToggleButton_Click(object sender, RoutedEventArgs e) => ToggleFullScreenMaximize();

    private void ShowImage(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        SnapshotImage.Source = image;
        SnapshotImage.Visibility = Visibility.Visible;
        PlaceholderText.Visibility = Visibility.Collapsed;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}


