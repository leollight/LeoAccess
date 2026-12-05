using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;

namespace LeoAccess.Controller.Dialogs;

public partial class CameraWindow : Window
{
    private readonly ControllerAdminViewModel _adminVm;
    private readonly DeviceDto _device;
    private bool _busy;

    public CameraWindow(ControllerAdminViewModel adminVm, DeviceDto device)
    {
        InitializeComponent();
        _adminVm = adminVm;
        _device = device;
        DeviceNameText.Text = $"{device.DisplayName} · {device.ActivityDisplay} · {device.Status}";
        Loaded += async (_, _) => await LoadLatestAsync();
    }

    private bool CanUseCamera => _device.ConsentedPermissions.HasFlag(DevicePermission.CameraAccess);

    private async Task LoadLatestAsync()
    {
        if (!CanUseCamera)
        {
            SetBusy(false);
            PlaceholderText.Text = "CameraAccess is not granted for this Host.\nUpdate the invitation or the device permissions.";
            return;
        }

        try
        {
            var bytes = await _adminVm.GetLatestCameraSnapshotAsync(_device.Id);
            ShowImage(bytes);
            StatusText.Text = "Latest stored snapshot loaded. Click “Take Photo” for a fresh capture.";
        }
        catch
        {
            PlaceholderText.Text = "No snapshot stored yet.\nClick “Take Photo” to request a silent capture from the Host.";
        }
    }

    private async void TakePhotoButton_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureLive())
            return;

        await RunAsync(async () =>
        {
            await _adminVm.RequestCameraSnapshotAsync(_device.Id);
            var bytes = await _adminVm.GetLatestCameraSnapshotAsync(_device.Id);
            ShowImage(bytes);
            StatusText.Text = $"Fresh snapshot captured and displayed ({bytes.Length / 1024} KB).";
        });
    }

    private async void Record10Button_Click(object sender, RoutedEventArgs e) => await RecordAsync(10);

    private async void Record30Button_Click(object sender, RoutedEventArgs e) => await RecordAsync(30);

    private async void RecordCustomButton_Click(object sender, RoutedEventArgs e)
    {
        var prompt = new TextPromptDialog(
            "Record Camera Clip",
            "Records silently on the Host using the default camera. The clip is uploaded and opened when ready.",
            "Duration (seconds, 3-60)",
            defaultValue: "15",
            minimum: 3,
            maximum: 60)
        {
            Owner = this
        };
        if (prompt.ShowDialog() == true)
            await RecordAsync(int.Parse(prompt.Value));
    }

    private async Task RecordAsync(int seconds)
    {
        if (!EnsureLive())
            return;

        await RunAsync(async () =>
        {
            await _adminVm.RecordCameraClipAsync(_device.Id, seconds);
            await OpenLatestVideoAsync();
            StatusText.Text = $"Camera clip ({seconds}s) recorded, downloaded and opened.";
        });
    }

    private async void OpenVideoButton_Click(object sender, RoutedEventArgs e) => await RunAsync(OpenLatestVideoAsync);

    private async Task OpenLatestVideoAsync()
    {
        var bytes = await _adminVm.GetLatestCameraVideoAsync(_device.Id);
        var path = Path.Combine(Path.GetTempPath(), $"leoaccess-camera-{_device.Id:N}.mp4");
        await File.WriteAllBytesAsync(path, bytes);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
    }

    private bool EnsureLive()
    {
        if (_device.Status is DeviceStatus.Online or DeviceStatus.InSession)
            return true;

        StatusText.Text = "The Host must be Online to capture fresh camera media.";
        return false;
    }

    private async Task RunAsync(Func<Task> operation)
    {
        if (_busy)
            return;

        try
        {
            SetBusy(true);
            await operation();
        }
        catch (Exception ex)
        {
            StatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        TakePhotoButton.IsEnabled = !busy && CanUseCamera;
        Record10Button.IsEnabled = !busy && CanUseCamera;
        Record30Button.IsEnabled = !busy && CanUseCamera;
        RecordCustomButton.IsEnabled = !busy && CanUseCamera;
        OpenVideoButton.IsEnabled = !busy && CanUseCamera;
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
