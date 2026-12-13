using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using LeoAccess.Contracts.Authentication;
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
    private readonly bool _playLiveAudio;
    private readonly LocalGalleryService _gallery;
    private readonly DispatcherTimer _liveTimer;
    private readonly DispatcherTimer _activityTimer;
    private readonly DispatcherTimer _recordTimer;
    private WebRtcControllerMediaSession? _livePeer;
    private RecordingAudioPlaybackSink? _audioSink;
    private long _liveFrameCount;
    private DateTime? _cameraFirstFrameAt;
    private bool _usingLiveTrack;
    private byte[]? _lastJpeg;
    private bool _polling;
    private bool _videoMode;
    private bool _recording;
    private bool _finalizingRecording;
    private DateTimeOffset _statusHoldUntil;
    private DateTimeOffset _recordStartedAt;
    private DateTimeOffset _lastRecordedFrameAt;
    private DateTime _lastLiveStatusAt = DateTime.MinValue;
    private LocalVideoRecorder? _recorder;

    public CameraWindow(ControllerAdminViewModel adminVm, DeviceDto device, bool enableLiveAudio = true)
    {
        InitializeComponent();
        CaptureExclusion.Exclude(this);
        _adminVm = adminVm;
        _sessionClient = adminVm.Client;
        _device = device;
        _playLiveAudio = enableLiveAudio;
        _gallery = new LocalGalleryService(
            _sessionClient.SignedInAccountId,
            string.Equals(_sessionClient.SignedInRole, AppRoles.Administrator, StringComparison.OrdinalIgnoreCase));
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
            _recordTimer.Stop();
            _sessionClient.CameraAnswerReceived -= OnCameraAnswerReceived;
            _sessionClient.CameraIceCandidateReceived -= OnCameraIceCandidateReceived;
            _sessionClient.CameraRevoked -= OnCameraRevoked;
            // Finalise any active recording while the audio sink still owns the WAV file.
            await StopRecordingIfNeededAsync();
            await StopLiveCameraTrackAsync();
        };
    }

    private void SyncGalleryAccount()
    {
        _gallery.SetAccount(
            _sessionClient.SignedInAccountId,
            string.Equals(_sessionClient.SignedInRole, AppRoles.Administrator, StringComparison.OrdinalIgnoreCase));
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
            _audioSink = new RecordingAudioPlaybackSink(_playLiveAudio ? new WasapiAudioPlaybackSink() : null);
            _livePeer = new WebRtcControllerMediaSession(
                sessionId,
                ice,
                policy,
                sendOfferAsync: _sessionClient.SendCameraOfferAsync,
                sendIceCandidateAsync: _sessionClient.SendCameraIceCandidateAsync,
                reportControllerAckAsync: (_, _) => Task.CompletedTask,
                reportStateAsync: (_, _) => Task.CompletedTask,
                onDecodedFrame: HandleLiveCameraFrame,
                audioPlaybackSink: _audioSink,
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
            if (!_recording && !_finalizingRecording
                && DateTimeOffset.UtcNow > _statusHoldUntil
                && (_lastLiveStatusAt == DateTime.MinValue || DateTime.UtcNow - _lastLiveStatusAt > TimeSpan.FromMilliseconds(600)))
            {
                _lastLiveStatusAt = DateTime.UtcNow;
                StatusText.Text = $"Live camera (WebRTC) · frame {Volatile.Read(ref _liveFrameCount)}";
            }
        });
    }

    private void UpdateActivityIndicators()
    {
        if (_recording)
        {
            CameraActivityDot.Fill = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
            CameraActivityText.Text = "Camera: recording";
            MicrophoneActivityDot.Fill = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
            MicrophoneActivityText.Text = _audioSink is not null ? "Microphone: recording" : "Microphone: no live audio";
            return;
        }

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
        if (_recording)
            await StopRecordingIfNeededAsync();

        var peer = _livePeer;
        _livePeer = null;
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
                StatusText.Text = $"Live camera · {DateTimeOffset.Now:HH:mm:ss}";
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
        UpdateCaptureButtonVisual();
        TimerText.Visibility = _recording ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateCaptureButtonVisual()
    {
        CaptureButton.Style = (Style)FindResource("SecondaryButtonStyle");
        CaptureButton.Width = 78;
        CaptureButton.Height = 78;
        CaptureButton.ToolTip = _videoMode
            ? (_recording ? "Stop and save the recording" : "Start recording")
            : "Capture a photo";

        if (_videoMode && _recording)
        {
            CaptureButton.Content = new Viewbox
            {
                Width = 34,
                Height = 34,
                Child = new Rectangle
                {
                    Width = 22,
                    Height = 22,
                    RadiusX = 3,
                    RadiusY = 3,
                    Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30))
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

        CaptureButton.Content = new Viewbox { Width = 40, Height = 40, Child = path };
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
        var folder = _gallery.OpenFolder(_device.DisplayName);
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
            StatusText.Text = "Capturing photograph…";
            var jpeg = _lastJpeg;

            // Ask the Host camera for a fresh full-resolution still. Fall back to the newest live
            // frame only if the snapshot request cannot be completed.
            try
            {
                await _adminVm.RequestCameraSnapshotAsync(_device.Id);
                await Task.Delay(250);
                var fresh = await _adminVm.GetLatestCameraSnapshotAsync(_device.Id);
                if (fresh.Length > 0)
                    jpeg = fresh;
            }
            catch
            {
                // Live frame fallback below.
            }

            if (jpeg is null || jpeg.Length == 0)
            {
                StatusText.Text = "No camera frame is available yet.";
                return;
            }

            SyncGalleryAccount();
            var item = _gallery.SavePhoto(_device.DisplayName, jpeg);
            ControllerSounds.Play(ControllerSound.PhotoShutter);
            _statusHoldUntil = DateTimeOffset.UtcNow.AddSeconds(6);
            StatusText.Text = $"Photo saved locally to {item.FilePath}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not save the photo: {ex.Message}";
        }
        finally
        {
            CaptureButton.IsEnabled = true;
        }
    }

    private void StartRecording(byte[]? firstJpeg)
    {
        if (firstJpeg is null || firstJpeg.Length == 0)
        {
            StatusText.Text = "No camera frame is available yet.";
            return;
        }

        try
        {
            _recorder = new LocalVideoRecorder(_device.DisplayName);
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
            StatusText.Text = $"Could not start local recording: {ex.Message}";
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
            StatusText.Text = $"Recording error: {ex.Message}";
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
            StatusText.Text = item.HasAudio
                ? $"Video saved locally to {item.FilePath} (with audio)."
                : $"Video saved locally to {item.FilePath}.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not render the MP4: {ex.Message}";
        }
        finally
        {
            _finalizingRecording = false;
            _statusHoldUntil = DateTimeOffset.UtcNow.AddSeconds(6);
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


