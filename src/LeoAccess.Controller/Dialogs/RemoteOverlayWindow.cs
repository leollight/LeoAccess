using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LeoAccess.Controller.Rendering;

namespace LeoAccess.Controller.Dialogs;

/// <summary>
/// Live detached viewing surface used for full-screen expansion and the always-visible
/// floating viewer when the main LEO ACCESS window is minimised. It shares the same
/// WriteableBitmap as the in-app renderer, so streaming never pauses.
/// </summary>
public sealed class RemoteOverlayWindow : Window
{
    private readonly RemoteVideoRenderer _renderer;
    private readonly Window _owner;
    private readonly Image _image;
    private readonly bool _fullScreen;
    private readonly Button _closeButton;

    public event Action<Point, Size>? PointerMoved;
    public event Action<Point, Size, MouseButton, bool>? MouseButtonChanged;
    public event Action<int>? WheelChanged;
    public event Action<Key, bool>? KeyChanged;

    public RemoteOverlayWindow(RemoteVideoRenderer renderer, Window owner, bool fullScreen)
    {
        _renderer = renderer;
        _owner = owner;
        _fullScreen = fullScreen;

        Title = fullScreen ? "LEO ACCESS — Remote Desktop" : "LEO ACCESS — Remote Viewer";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brushes.Black;
        ShowInTaskbar = !fullScreen;
        Topmost = !fullScreen;
        ResizeMode = fullScreen ? ResizeMode.NoResize : ResizeMode.CanResize;
        WindowStyle = fullScreen ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        if (fullScreen)
            WindowState = WindowState.Maximized;
        else
        {
            Width = 960;
            Height = 560;
            Left = Math.Max(0, SystemParameters.WorkArea.Right - Width - 24);
            Top = Math.Max(0, SystemParameters.WorkArea.Bottom - Height - 24);
        }

        _image = new Image
        {
            Stretch = Stretch.Uniform,
            Source = renderer.CurrentBitmap
        };
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.Linear);
        renderer.BitmapChanged += OnBitmapChanged;

        _closeButton = new Button
        {
            Content = fullScreen ? "Exit Full Screen" : "Return to LEO ACCESS",
            Padding = new Thickness(12, 5, 12, 5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12),
            Opacity = 0.9
        };
        _closeButton.Click += (_, _) => Close();

        var grid = new Grid();
        grid.Children.Add(_image);
        grid.Children.Add(_closeButton);
        Content = grid;

        _image.Focusable = true;
        _image.MouseMove += (_, e) =>
        {
            if (_closeButton.IsMouseOver) return;
            PointerMoved?.Invoke(e.GetPosition(_image), new Size(_image.ActualWidth, _image.ActualHeight));
        };
        _image.MouseDown += (_, e) =>
        {
            if (_closeButton.IsMouseOver) return;
            _image.Focus();
            MouseButtonChanged?.Invoke(e.GetPosition(_image), new Size(_image.ActualWidth, _image.ActualHeight), e.ChangedButton, true);
        };
        _image.MouseUp += (_, e) =>
        {
            if (_closeButton.IsMouseOver) return;
            MouseButtonChanged?.Invoke(e.GetPosition(_image), new Size(_image.ActualWidth, _image.ActualHeight), e.ChangedButton, false);
        };
        _image.MouseWheel += (_, e) =>
        {
            if (_closeButton.IsMouseOver) return;
            WheelChanged?.Invoke(e.Delta);
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && fullScreen)
            {
                Close();
                return;
            }
            KeyChanged?.Invoke(e.Key == Key.System ? e.SystemKey : e.Key, true);
        };
        PreviewKeyUp += (_, e) => KeyChanged?.Invoke(e.Key == Key.System ? e.SystemKey : e.Key, false);

        if (fullScreen)
        {
            KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                    Close();
            };
        }

        Closed += (_, _) =>
        {
            renderer.BitmapChanged -= OnBitmapChanged;
            if (!_fullScreen && _owner.WindowState == WindowState.Minimized)
            {
                _owner.WindowState = WindowState.Normal;
                _owner.Activate();
            }
        };
    }

    private void OnBitmapChanged(BitmapSource? bitmap)
    {
        if (Dispatcher.CheckAccess())
            _image.Source = bitmap;
        else
            Dispatcher.BeginInvoke(() => _image.Source = bitmap);
    }
}
