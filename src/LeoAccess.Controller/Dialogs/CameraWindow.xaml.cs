using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;

namespace LeoAccess.Controller.Dialogs;

public partial class CameraWindow : Window
{
    private readonly ControllerAdminViewModel _adminVm;
    private readonly DeviceDto _device;
    private readonly LocalGalleryService _gallery = new();
    private readonly DispatcherTimer _liveTimer;
    private byte[]? _lastJpeg;
    private bool _polling;
    private bool _videoMode;
    private bool _recording;
    private DateTimeOffset _recordStartedAt;
    private MjpegAviWriter? _writer;
    private string? _recordingPath;

    public CameraWindow(ControllerAdminViewModel adminVm, DeviceDto device)
    {
        InitializeComponent();
        _adminVm = adminVm;
        _device = device;
        DeviceNameText.Text = $"{device.DisplayName} · {device.ActivityDisplay} · {device.Status}";
        _liveTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _liveTimer.Tick += async (_, _) => await PollLiveFrameAsync();
        Loaded += async (_, _) =>
        {
            SetMode(photo: true);
            _liveTimer.Start();
            await PollLiveFrameAsync();
        };
        Closing += (_, _) =>
        {
            _liveTimer.Stop();
            StopRecordingIfNeeded();
        };
    }

    private bool CanUseCamera =>
        (_device.EffectivePermissions == DevicePermission.None ? _device.ConsentedPermissions : _device.EffectivePermissions)
        .HasFlag(DevicePermission.CameraAccess);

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

    private void PhotoModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recording)
            StopRecordingIfNeeded();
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

    private void CaptureButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastJpeg is null)
        {
            StatusText.Text = "No camera frame is available yet.";
            return;
        }

        if (_videoMode)
        {
            if (_recording)
                StopRecordingIfNeeded();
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
            _recordingPath = _gallery.CreateVideoPath(_device.DisplayName);
            _writer = new MjpegAviWriter(_recordingPath, firstJpeg, fps: 2);
            _recording = true;
            _recordStartedAt = DateTimeOffset.Now;
            RecordingBadge.Visibility = Visibility.Visible;
            TimerText.Visibility = Visibility.Visible;
            CaptureButton.Content = "■";
            CaptureButton.FontSize = 28;
            StatusText.Text = "Recording continuously. Press the red button again to stop and save.";
        }
        catch (Exception ex)
        {
            _writer?.Dispose();
            _writer = null;
            _recording = false;
            StatusText.Text = $"Could not start local recording: {ex.Message}";
        }
    }

    private void AppendRecordingFrame(byte[] jpeg)
    {
        try
        {
            _writer?.AddFrame(jpeg);
            var elapsed = DateTimeOffset.Now - _recordStartedAt;
            TimerText.Text = elapsed.ToString(@"hh\:mm\:ss");
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Recording error: {ex.Message}";
        }
    }

    private void StopRecordingIfNeeded()
    {
        if (!_recording)
            return;
        _recording = false;
        RecordingBadge.Visibility = Visibility.Collapsed;
        TimerText.Visibility = Visibility.Collapsed;
        CaptureButton.Content = "●";
        CaptureButton.FontSize = 34;
        var duration = (DateTimeOffset.Now - _recordStartedAt).TotalSeconds;
        try
        {
            _writer?.Dispose();
            _writer = null;
            if (!string.IsNullOrWhiteSpace(_recordingPath) && File.Exists(_recordingPath))
            {
                _gallery.AddVideo(_device.DisplayName, _recordingPath, _recordStartedAt, duration);
                StatusText.Text = $"Video saved locally to {_recordingPath}";
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not finalise the recording: {ex.Message}";
        }
        finally
        {
            _recordingPath = null;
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
