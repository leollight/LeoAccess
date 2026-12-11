using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Controller.Rendering;
using LeoAccess.Controller.Services;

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
    public event Action? ToggleInputRequested;

    private readonly Button _inputButton;
    private readonly Path _hostCursor;
    private readonly TranslateTransform _hostCursorTransform;
    private HostCursorPositionDto? _lastHostCursor;
    private int _videoWidth = 1920;
    private int _videoHeight = 1080;

    public void SetInputState(bool available, bool active)
    {
        _inputButton.IsEnabled = available;
        _inputButton.Content = active ? "Stop Input" : "Start Input";
    }

    public void FocusContent() => _image.Focus();

    public void ApplyHostCursor(HostCursorPositionDto cursor, int videoWidth, int videoHeight)
    {
        _lastHostCursor = cursor;
        _videoWidth = Math.Max(1, videoWidth);
        _videoHeight = Math.Max(1, videoHeight);
        UpdateHostCursorPosition();
    }

    public void HideHostCursor()
    {
        _lastHostCursor = null;
        _hostCursor.Visibility = Visibility.Collapsed;
    }

    private void UpdateHostCursorPosition()
    {
        var cursor = _lastHostCursor;
        if (cursor is null || !cursor.Visible)
        {
            _hostCursor.Visibility = Visibility.Collapsed;
            return;
        }

        if (!RemoteCursorMapper.TryMap(
                cursor.NormalizedX,
                cursor.NormalizedY,
                _videoWidth,
                _videoHeight,
                _image.ActualWidth,
                _image.ActualHeight,
                out var x,
                out var y))
        {
            _hostCursor.Visibility = Visibility.Collapsed;
            return;
        }

        _hostCursorTransform.X = x - 1;
        _hostCursorTransform.Y = y - 1;
        _hostCursor.Visibility = Visibility.Visible;
    }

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

        _hostCursorTransform = new TranslateTransform();
        _hostCursor = new Path
        {
            Visibility = Visibility.Collapsed,
            Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x2D, 0x2D)),
            Stroke = Brushes.White,
            StrokeThickness = 1.4,
            Width = 18,
            Height = 24,
            Stretch = Stretch.Fill,
            Data = Geometry.Parse("M 1,1 L 1,21 L 6,16 L 10,24 L 14,22 L 10,14 L 17,14 Z"),
            IsHitTestVisible = false,
            RenderTransform = _hostCursorTransform
        };

        var cursorCanvas = new Canvas { IsHitTestVisible = false };
        cursorCanvas.Children.Add(_hostCursor);

        _closeButton = new Button
        {
            Content = fullScreen ? "Exit Full Screen" : "Return to LEO ACCESS",
            Padding = new Thickness(12, 5, 12, 5),
            Opacity = 0.9
        };
        _closeButton.Click += (_, _) => Close();

        _inputButton = new Button
        {
            Content = "Start Input",
            Padding = new Thickness(12, 5, 12, 5),
            Opacity = 0.9,
            Margin = new Thickness(0, 0, 8, 0)
        };
        _inputButton.Click += (_, _) => ToggleInputRequested?.Invoke();

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12)
        };
        actions.Children.Add(_inputButton);
        actions.Children.Add(_closeButton);

        var grid = new Grid();
        grid.Children.Add(_image);
        grid.Children.Add(cursorCanvas);
        grid.Children.Add(actions);
        Content = grid;

        _image.SizeChanged += (_, _) => UpdateHostCursorPosition();

        _image.Focusable = true;
        _image.MouseMove += (_, e) =>
        {
            if (_closeButton.IsMouseOver || _inputButton.IsMouseOver) return;
            PointerMoved?.Invoke(e.GetPosition(_image), new Size(_image.ActualWidth, _image.ActualHeight));
        };
        _image.MouseDown += (_, e) =>
        {
            if (_closeButton.IsMouseOver || _inputButton.IsMouseOver) return;
            _image.Focus();
            MouseButtonChanged?.Invoke(e.GetPosition(_image), new Size(_image.ActualWidth, _image.ActualHeight), e.ChangedButton, true);
        };
        _image.MouseUp += (_, e) =>
        {
            if (_closeButton.IsMouseOver || _inputButton.IsMouseOver) return;
            MouseButtonChanged?.Invoke(e.GetPosition(_image), new Size(_image.ActualWidth, _image.ActualHeight), e.ChangedButton, false);
        };
        _image.MouseWheel += (_, e) =>
        {
            if (_closeButton.IsMouseOver || _inputButton.IsMouseOver) return;
            WheelChanged?.Invoke(e.Delta);
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && fullScreen)
            {
                Close();
                return;
            }

            if (e.Key == Key.Pause
                && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
                && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
            {
                e.Handled = true;
                ToggleInputRequested?.Invoke();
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

        CaptureExclusion.Exclude(this);
    }

    private void OnBitmapChanged(BitmapSource? bitmap)
    {
        if (Dispatcher.CheckAccess())
            _image.Source = bitmap;
        else
            Dispatcher.BeginInvoke(() => _image.Source = bitmap);
    }
}
