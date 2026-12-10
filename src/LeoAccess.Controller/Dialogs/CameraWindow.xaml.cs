using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;
using LeoAccess.Media;
using LeoAccess.Media.WebRtc;
using LeoAccess.Media.Windows;

namespace LeoAccess.Controller.Dialogs;

public partial class CameraWindow : Window
{
    private readonly ControllerAdminViewModel _adminVm;
    private readonly SessionClient _sessionClient;
    private readonly DeviceDto _device;
    private readonly LocalGalleryService _gallery = new();
    private readonly DispatcherTimer _liveTimer;
    private readonly DispatcherTimer _activityTimer;
    private WebRtcControllerMediaSession? _livePeer;
    private long _liveFrameCount;
    private DateTime? _cameraFirstFrameAt;
    private bool _usingLiveTrack;
    private byte[]? _lastJpeg;
    private bool _polling;
    private bool _videoMode;
    private bool _recording;
    private DateTimeOffset _recordStartedAt;
    private LocalVideoRecorder? _recorder;
    

    public CameraWindow(ControllerAdminViewModel adminVm, DeviceDto device)
    {
        InitializeComponent();
        _adminVm = adminVm;
        _sessionClient = adminVm.Client;
        _device = device;
        DeviceNameText.Text = $"{device.DisplayName} · {device.ActivityDisplay} · {device.Status}";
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
        _sessionClient.CameraAnswerReceived += OnCameraAnswerReceived;
        _sessionClient.CameraIceCandidateReceived += OnCameraIceCandidateReceived;
        _sessionClient.CameraRevoked += OnCameraRevoked;
        Loaded += async (_, _) =>
        {
            SetMode(photo: true);
            _activityTimer.Start();
            var live = await TryStartLiveCameraTrackAsync();
            if (!live && !_usingLiveTrack)
            {
                _liveTimer.Start();
                await PollLiveFrameAsync();
            }
        };
        Closing += async (_, _) =>
        {
            _liveTimer.Stop();
            _activityTimer.Stop();
            _sessionClient.CameraAnswerReceived -= OnCameraAnswerReceived;
            _sessionClient.CameraIceCandidateReceived -= OnCameraIceCandidateReceived;
            _sessionClient.CameraRevoked -= OnCameraRevoked;
            await StopLiveCameraTrackAsync();
            await StopRecordingIfNeededAsync();
        };
    }

    private bool CanUseCamera =>
        DevicePermissionGroups.AllowsCameraAudio(
            _device.EffectivePermissions == DevicePermission.None ? _device.ConsentedPermissions : _device.EffectivePermissions);

    private async Task<bool> TryStartLiveCameraTrackAsync()
    {
        if (!CanUseCamera || _sessionClient.ActiveSessionId is not Guid sessionId)
            return false;

        try
        {
            StatusText.Text = "Starting live camera track…";
            var ice = await _sessionClient.GetSessionIceConfigAsync(sessionId);
            var policy = string.Equals(ice.IceTransportPolicy, "relay", StringComparison.OrdinalIgnoreCase)
                ? IceTransportPolicy.RelayOnly
                : IceTransportPolicy.All;
            _livePeer = new WebRtcControllerMediaSession(
                sessionId,
                ice,
                policy,
                sendOfferAsync: _sessionClient.SendCameraOfferAsync,
                sendIceCandidateAsync: _sessionClient.SendCameraIceCandidateAsync,
                reportControllerAckAsync: (_, _) => Task.CompletedTask,
                reportStateAsync: (_, _) => Task.CompletedTask,
                onDecodedFrame: HandleLiveCameraFrame,
                audioPlaybackSink: new WasapiAudioPlaybackSink(),
                enableAudioReceive: true);

            await _sessionClient.StartCameraStreamAsync(sessionId);
            await Task.Delay(200);
            await _livePeer.StartAndSendOfferAsync();

            // Give the camera peer enough time to allocate TURN, complete ICE/DTLS and deliver the
            // first frame; show progressive status instead of an indefinite "Connecting".
            var framesBefore = Volatile.Read(ref _liveFrameCount);
            for (var i = 0; i < 32 && Volatile.Read(ref _liveFrameCount) == framesBefore; i++)
            {
                StatusText.Text = i < 8
                    ? "Connecting camera (ICE/TURN)…"
                    : i < 20
                        ? "Camera connected; waiting for video…"
                        : "Waiting for the Host camera to start…";
                await Task.Delay(250);
            }

            if (Volatile.Read(ref _liveFrameCount) > framesBefore)
            {
                _usingLiveTrack = true;
                _liveTimer.Stop();
                StatusText.Text = "Live camera track connected.";
                return true;
            }

            StatusText.Text = "Live camera track timed out; using Host camera snapshots.";
            await StopLiveCameraTrackAsync();
            return false;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Live camera track unavailable; using snapshot fallback ({ex.Message}).";
            await StopLiveCameraTrackAsync();
            return false;
        }
    }

    private void HandleLiveCameraFrame(DecodedBgr24Frame frame)
    {
        Interlocked.Increment(ref _liveFrameCount);
        Dispatcher.BeginInvoke(() =>
        {
            if (_livePeer is null || frame.SessionId != _livePeer.SessionId)
                return;
            if (frame.Width <= 0 || frame.Height <= 0 || frame.Bgr24Pixels.Length < frame.Stride * frame.Height)
                return;

            var bitmap = BitmapSource.Create(
                frame.Width,
                frame.Height,
                96,
                96,
                PixelFormats.Bgr24,
                null,
                frame.Bgr24Pixels,
                frame.Stride);
            bitmap.Freeze();
            SnapshotImage.Source = bitmap;
            SnapshotImage.Visibility = Visibility.Visible;
            PlaceholderText.Visibility = Visibility.Collapsed;
            _cameraFirstFrameAt ??= DateTime.UtcNow;
            _usingLiveTrack = true;
            _liveTimer.Stop();
            _lastJpeg = EncodeJpeg(bitmap);
            if (_recording && _lastJpeg is not null)
                AppendRecordingFrame(_lastJpeg);
            StatusText.Text = $"Live camera (WebRTC) · frame {Volatile.Read(ref _liveFrameCount)}";
        });
    }

    private void UpdateActivityIndicators()
    {
        var peer = _livePeer;
        if (peer is null || peer.IsDisposed)
        {
            CameraActivityDot.Fill = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
            CameraActivityText.Text = _usingLiveTrack ? "Camera: closing" : "Camera: snapshot mode";
            MicrophoneActivityDot.Fill = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
            MicrophoneActivityText.Text = "Microphone: snapshot mode";
            return;
        }

        var diagnostics = peer.GetDiagnosticsSnapshot();
        var cameraLive = Interlocked.Read(ref _liveFrameCount) > 0;
        CameraActivityDot.Fill = new SolidColorBrush(cameraLive
            ? Color.FromRgb(0x0E, 0x9F, 0x76)
            : Color.FromRgb(0xF5, 0x9E, 0x0B));
        CameraActivityText.Text = cameraLive ? "Camera: live" : "Camera: connecting";

        var audioLive = diagnostics.AudioFramesPlayed > 0;
        var audioUnavailable = !audioLive
            && cameraLive
            && _cameraFirstFrameAt is DateTime first
            && DateTime.UtcNow - first > TimeSpan.FromSeconds(5);
        MicrophoneActivityDot.Fill = new SolidColorBrush(audioLive
            ? Color.FromRgb(0x0E, 0x9F, 0x76)
            : audioUnavailable
                ? Color.FromRgb(0xDC, 0x26, 0x26)
                : Color.FromRgb(0x64, 0x74, 0x8B));
        MicrophoneActivityText.Text = audioLive
            ? "Microphone: live"
            : audioUnavailable
                ? "Microphone: unavailable (camera is live)"
                : diagnostics.AudioStatus.Contains("Unavailable", StringComparison.OrdinalIgnoreCase)
                    ? "Microphone: unavailable (camera is live)"
                    : "Microphone: connecting";
    }

    private void OnCameraRevoked(Guid sessionId, string reason)
    {
        _ = Dispatcher.BeginInvoke(async () =>
        {
            if (_livePeer is null || _livePeer.SessionId != sessionId)
                return;
            StatusText.Text = $"Camera & Audio stopped: {reason}";
            await StopLiveCameraTrackAsync();
            CameraActivityDot.Fill = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
            CameraActivityText.Text = "Camera: revoked";
            MicrophoneActivityDot.Fill = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
            MicrophoneActivityText.Text = "Microphone: revoked";
        });
    }

    private void OnCameraAnswerReceived(AnswerDto answer)
    {
        _ = Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                if (_livePeer is not null && _livePeer.SessionId == answer.SessionId)
                    await _livePeer.ApplyRemoteAnswerAsync(answer.Sdp);
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Camera answer failed: {ex.Message}";
            }
        });
    }

    private void OnCameraIceCandidateReceived(IceCandidateDto candidate)
    {
        _ = Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                if (_livePeer is not null && _livePeer.SessionId == candidate.SessionId)
                    await _livePeer.AddRemoteIceCandidateAsync(candidate);
            }
            catch
            {
                // ICE best-effort.
            }
        });
    }

    private async Task StopLiveCameraTrackAsync()
    {
        var peer = _livePeer;
        _livePeer = null;
        if (peer is not null)
        {
            try { await peer.DisposeAsync(); } catch { }
        }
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
            StatusText.Text = _recording
                ? "Recording live camera to local storage…"
                : $"Live camera · {DateTimeOffset.Now:HH:mm:ss}";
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
        CaptureButton.Visibility = Visibility.Visible;
        if (!_recording)
        {
            CaptureButton.Content = "●";
            CaptureButton.Width = 78;
            CaptureButton.Height = 78;
            CaptureButton.FontSize = 34;
        }
        TimerText.Visibility = _recording ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void PhotoModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recording)
            await StopRecordingIfNeededAsync();
        SetMode(photo: true);
        StatusText.Text = "PHOTO mode. The red button captures one image.";
    }

    private void VideoModeButton_Click(object sender, RoutedEventArgs e)
    {
        SetMode(photo: false);
        StatusText.Text = "VIDEO mode. Press the red button to start recording; press again to stop and save.";
    }

    private void GalleryModeButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = _gallery.OpenFolder(_device.DisplayName);
        Directory.CreateDirectory(folder);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
        StatusText.Text = $"Opened the local gallery folder for {_device.DisplayName}.";
    }

    private async void CaptureButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastJpeg is null)
        {
            StatusText.Text = "No camera frame is available yet.";
            return;
        }

        if (_videoMode)
        {
            if (_recording)
                await StopRecordingIfNeededAsync();
            else
                StartRecording(_lastJpeg);
            return;
        }

        var item = _gallery.SavePhoto(_device.DisplayName, _lastJpeg);
        StatusText.Text = $"Photo saved locally to {item.FilePath}";
    }

    private void StartRecording(byte[] firstJpeg)
    {
        try
        {
            _recorder = new LocalVideoRecorder(
                _device.DisplayName,
                _usingLiveTrack ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(1));
            _recorder.AddFrame(firstJpeg);
            _recording = true;
            _recordStartedAt = DateTimeOffset.Now;
            RecordingBadge.Visibility = Visibility.Visible;
            TimerText.Visibility = Visibility.Visible;
            CaptureButton.Content = "■";
            CaptureButton.FontSize = 28;
            StatusText.Text = "Recording continuously. Press the red button again to stop and render an MP4.";
        }
        catch (Exception ex)
        {
            _recorder = null;
            _recording = false;
            StatusText.Text = $"Could not start local recording: {ex.Message}";
        }
    }

    private void AppendRecordingFrame(byte[] jpeg)
    {
        try
        {
            _recorder?.AddFrame(jpeg);
            var elapsed = DateTimeOffset.Now - _recordStartedAt;
            TimerText.Text = elapsed.ToString(@"hh\:mm\:ss");
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Recording error: {ex.Message}";
        }
    }

    private async Task StopRecordingIfNeededAsync()
    {
        if (!_recording)
            return;
        _recording = false;
        RecordingBadge.Visibility = Visibility.Collapsed;
        TimerText.Visibility = Visibility.Collapsed;
        CaptureButton.Content = "●";
        CaptureButton.FontSize = 34;
        var recorder = _recorder;
        _recorder = null;
        if (recorder is null)
            return;
        try
        {
            StatusText.Text = "Rendering the recording to MP4…";
            var item = await recorder.StopAndRenderAsync(_gallery);
            StatusText.Text = item is null
                ? "No camera frames were captured."
                : $"Video saved locally to {item.FilePath}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not render the MP4: {ex.Message}";
        }
    }

    private void ExpandButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Maximized;
        WindowStyle = WindowStyle.None;
    }

    private void ReduceButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.SingleBorderWindow;
        Width = 1080;
        Height = 760;
    }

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


