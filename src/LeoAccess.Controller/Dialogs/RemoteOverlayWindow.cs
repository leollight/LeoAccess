using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Controller.Rendering;
using LeoAccess.Controller.Services;
using LeoAccess.Media;
using LeoAccess.Media.Input;
using LeoAccess.Windows;

namespace LeoAccess.Controller.Dialogs;

/// <summary>
/// Live detached viewing surface used for full-screen expansion and the always-visible
/// floating viewer when the main LEO ACCESS window is minimised. It shares the same
/// WriteableBitmap as the in-app renderer, so streaming never pauses. Remote input starts
/// automatically as soon as the pointer enters the rendered video and releases on leave.
/// </summary>
public sealed class RemoteOverlayWindow : Window
{
    private readonly RemoteVideoRenderer _renderer;
    private readonly Window _owner;
    private readonly Image _image;
    private readonly Canvas _hostCursorCanvas;
    private readonly System.Windows.Shapes.Path _hostPointer;
    private readonly bool _fullScreen;
    private readonly Button _closeButton;
    private readonly Button _modeButton;
    private readonly Button _privacyButton;

    private int _videoWidth = 1920;
    private int _videoHeight = 1080;
    private bool _sessionAvailable;
    private bool _canControl;
    private bool _pointerInsideVideo;
    private bool _allowHideLocalCursor;
    private bool _hostCursorVisible;
    private double _hostCursorX = 0.5;
    private double _hostCursorY = 0.5;
    private bool _releasingCapture;
    private ControlMode _controlMode = ControlMode.Shared;
    private bool _privacyActive;
    private string _exitFullScreenShortcut = "Esc";
    private string _privacyModeShortcut = "Alt+P";
    private string _audioToggleShortcut = "Alt+A";
    private string _microphoneToggleShortcut = "Alt+V";
    private string _cameraToggleShortcut = "Alt+C";

    public event Action<Point, Size>? PointerMoved;
    public event Action<bool>? PointerInsideVideoChanged;
    public event Action<Point, Size, MouseButton, bool>? MouseButtonChanged;
    public event Action<int>? WheelChanged;
    public event Action<Key, bool>? KeyChanged;
    public event Action? ToggleModeRequested;
    public event Action? PrivacyToggleRequested;
    public event Action? AudioToggleRequested;
    public event Action? MicrophoneToggleRequested;
    public event Action? CameraToggleRequested;
    public event Action? InputReleaseRequested;
    public event Action<Point>? ToolbarOffsetChanged;

    public void SetSessionState(bool canControl, bool sessionActive, bool allowHideLocalCursor = false)
    {
        _canControl = canControl;
        _sessionAvailable = sessionActive;
        _allowHideLocalCursor = allowHideLocalCursor;
        _modeButton.IsEnabled = canControl;
        if (!sessionActive)
            SetPointerInsideVideo(false);
        UpdateControllerCursor();
        PositionHostCursor();
    }

    public void SetAllowHideLocalCursor(bool allowHideLocalCursor)
    {
        if (_allowHideLocalCursor == allowHideLocalCursor)
            return;

        _allowHideLocalCursor = allowHideLocalCursor;
        UpdateControllerCursor();
    }

    public void SetControlMode(ControlMode mode, bool privacyActive)
    {
        _controlMode = mode;
        _privacyActive = privacyActive;
        _modeButton.Content = mode == ControlMode.Exclusive ? "Exclusive" : "Shared";
        _modeButton.ToolTip = privacyActive && mode == ControlMode.Exclusive
            ? "Exclusive Control with Host Privacy Mode"
            : "Switch between Shared and Exclusive Control";
        _privacyButton.Content = privacyActive ? "Privacy Mode: On" : "Privacy Mode";
        _privacyButton.ToolTip = privacyActive
            ? "Disable Host Privacy Mode"
            : "Freeze the Host display and switch to Exclusive Control";
        _privacyButton.Background = new SolidColorBrush(privacyActive
            ? Color.FromArgb(0xFF, 0x0E, 0x9F, 0x76)
            : Color.FromArgb(0xCC, 0x0F, 0x17, 0x2A));
    }

    public void FocusContent() => _image.Focus();

    public void SetShortcuts(
        string exitFullScreenShortcut,
        string privacyModeShortcut,
        string audioToggleShortcut = "Alt+A",
        string microphoneToggleShortcut = "Alt+V",
        string cameraToggleShortcut = "Alt+C")
    {
        _exitFullScreenShortcut = string.IsNullOrWhiteSpace(exitFullScreenShortcut)
            ? "Esc"
            : exitFullScreenShortcut.Trim();
        _privacyModeShortcut = string.IsNullOrWhiteSpace(privacyModeShortcut)
            ? "Alt+P"
            : privacyModeShortcut.Trim();
        _audioToggleShortcut = string.IsNullOrWhiteSpace(audioToggleShortcut)
            ? "Alt+A"
            : audioToggleShortcut.Trim();
        _microphoneToggleShortcut = string.IsNullOrWhiteSpace(microphoneToggleShortcut)
            ? "Alt+V"
            : microphoneToggleShortcut.Trim();
        _cameraToggleShortcut = string.IsNullOrWhiteSpace(cameraToggleShortcut)
            ? "Alt+C"
            : cameraToggleShortcut.Trim();
    }

    private void UpdateControllerCursor()
    {
        if (_image is null)
            return;

        _image.Cursor = _sessionAvailable && _canControl && _pointerInsideVideo && _allowHideLocalCursor
            ? Cursors.None
            : Cursors.Arrow;
    }

    /// <summary>
    /// Draws the Host pointer in red at its normalised position. The detached viewer shows the
    /// same pointer as the in-app surface, including while Privacy Mode blanks the captured one.
    /// </summary>
    public void SetHostCursor(double normalizedX, double normalizedY, bool visible)
    {
        _hostCursorX = Math.Clamp(normalizedX, 0, 1);
        _hostCursorY = Math.Clamp(normalizedY, 0, 1);
        _hostCursorVisible = visible && _sessionAvailable;
        PositionHostCursor();
    }

    private void PositionHostCursor()
    {
        if (_hostPointer is null || _hostCursorCanvas is null)
            return;
        if (!_hostCursorVisible || !_sessionAvailable)
        {
            _hostPointer.Visibility = Visibility.Collapsed;
            return;
        }

        var areaWidth = _image.ActualWidth;
        var areaHeight = _image.ActualHeight;
        if (areaWidth <= 0 || areaHeight <= 0)
        {
            _hostPointer.Visibility = Visibility.Collapsed;
            return;
        }

        var videoAspect = Math.Max(1, _videoWidth) / (double)Math.Max(1, _videoHeight);
        double renderedWidth;
        double renderedHeight;
        if (areaWidth / areaHeight > videoAspect)
        {
            renderedHeight = areaHeight;
            renderedWidth = renderedHeight * videoAspect;
        }
        else
        {
            renderedWidth = areaWidth;
            renderedHeight = renderedWidth / videoAspect;
        }

        var offsetX = (areaWidth - renderedWidth) / 2;
        var offsetY = (areaHeight - renderedHeight) / 2;
        var size = Math.Clamp(Math.Min(renderedWidth, renderedHeight) * 0.030, 14, 52);
        _hostPointer.Width = size;
        _hostPointer.Height = size * 1.35;
        Canvas.SetLeft(_hostPointer, offsetX + _hostCursorX * renderedWidth - size * 0.06);
        Canvas.SetTop(_hostPointer, offsetY + _hostCursorY * renderedHeight - size * 0.06);
        _hostPointer.Visibility = Visibility.Visible;
    }

    private void SetPointerInsideVideo(bool inside)
    {
        if (_pointerInsideVideo == inside)
            return;

        _pointerInsideVideo = inside;
        UpdateControllerCursor();
        PointerInsideVideoChanged?.Invoke(inside);
    }

    public RemoteOverlayWindow(RemoteVideoRenderer renderer, Window owner, bool fullScreen, Point toolbarOffset = default)
    {
        _renderer = renderer;
        _owner = owner;
        _fullScreen = fullScreen;

        Title = fullScreen ? "LEO ACCESS – Remote Desktop" : "LEO ACCESS – Remote Viewer";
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
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
            Source = renderer.CurrentBitmap
        };
        if (renderer.CurrentBitmap is { PixelWidth: > 0, PixelHeight: > 0 } current)
        {
            _videoWidth = current.PixelWidth;
            _videoHeight = current.PixelHeight;
        }
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
        renderer.BitmapChanged += OnBitmapChanged;

        _closeButton = new Button
        {
            Content = fullScreen ? "Close Full Screen" : "Close Viewer",
            Padding = new Thickness(12, 5, 12, 5),
            Opacity = 0.9
        };
        _closeButton.Click += (_, _) => Close();

        _modeButton = new Button
        {
            Content = "Shared",
            Padding = new Thickness(10, 5, 10, 5),
            Opacity = 0.9,
            Margin = new Thickness(0, 0, 8, 0),
            IsEnabled = false
        };
        _modeButton.Click += (_, _) => ToggleModeRequested?.Invoke();

        _privacyButton = new Button
        {
            Content = "Privacy Mode",
            Padding = new Thickness(10, 5, 10, 5),
            Opacity = 0.94,
            Margin = new Thickness(8, 0, 0, 0),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0xA9, 0xB8, 0xCC)),
            BorderThickness = new Thickness(1)
        };
        _privacyButton.Click += (_, _) => PrivacyToggleRequested?.Invoke();

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 14, 0, 0),
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x0B, 0x12, 0x20)),
            RenderTransform = new TranslateTransform(toolbarOffset.X, toolbarOffset.Y)
        };
        var dragHandle = new Thumb
        {
            Width = 22,
            Height = 30,
            Background = new SolidColorBrush(Color.FromRgb(0x42, 0x60, 0x80)),
            ToolTip = "Drag controls"
        };
        dragHandle.DragDelta += (_, e) =>
        {
            if (controls.RenderTransform is not TranslateTransform t)
                return;

            t.X += e.HorizontalChange;
            t.Y += e.VerticalChange;
            var maxX = Math.Max(0, _image.ActualWidth - controls.ActualWidth - 8);
            var maxY = Math.Max(0, _image.ActualHeight - controls.ActualHeight - 8);
            t.X = Math.Clamp(t.X, -maxX, maxX);
            t.Y = Math.Clamp(t.Y, 0, maxY);
            ToolbarOffsetChanged?.Invoke(new Point(t.X, t.Y));
        };
        controls.Children.Add(dragHandle);
        controls.Children.Add(_modeButton);
        controls.Children.Add(_privacyButton);

        var closePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12)
        };
        _closeButton.Visibility = fullScreen ? Visibility.Visible : Visibility.Collapsed;
        closePanel.Children.Add(_closeButton);

        _hostPointer = new System.Windows.Shapes.Path
        {
            Fill = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)),
            Stroke = Brushes.White,
            StrokeThickness = 1.2,
            StrokeLineJoin = PenLineJoin.Round,
            Stretch = Stretch.Uniform,
            Data = Geometry.Parse("M 2,2 L 2,24 L 8,18 L 12,27 L 16,25 L 12,16 L 21,16 Z"),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        _hostCursorCanvas = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
        _hostCursorCanvas.Children.Add(_hostPointer);

        var grid = new Grid();
        grid.Children.Add(_image);
        grid.Children.Add(_hostCursorCanvas);
        grid.Children.Add(controls);
        grid.Children.Add(closePanel);
        Content = grid;

        _image.SizeChanged += (_, _) =>
        {
            UpdateControllerCursor();
            PositionHostCursor();
            PointerMoved?.Invoke(Mouse.GetPosition(_image), new Size(_image.ActualWidth, _image.ActualHeight));
        };

        _image.Focusable = true;
        KeyboardNavigation.SetTabNavigation(grid, KeyboardNavigationMode.None);
        KeyboardNavigation.SetDirectionalNavigation(grid, KeyboardNavigationMode.None);
        grid.MouseMove += (_, e) =>
        {
            if (_closeButton.IsMouseOver || _modeButton.IsMouseOver)
            {
                if (!_image.IsMouseCaptured)
                {
                    SetPointerInsideVideo(false);
                    _image.Cursor = Cursors.Arrow;
                }
                return;
            }

            var position = e.GetPosition(_image);
            var inside = IsInsideVideo(position);
            var dragging = _image.IsMouseCaptured;
            SetPointerInsideVideo(inside || dragging);
            UpdateControllerCursor();
            if (inside || dragging)
                PointerMoved?.Invoke(position, new Size(_image.ActualWidth, _image.ActualHeight));
        };
        grid.MouseLeave += (_, _) =>
        {
            if (_image.IsMouseCaptured)
                return;

            SetPointerInsideVideo(false);
            UpdateControllerCursor();
        };
        _image.MouseDown += (_, e) =>
        {
            if (_closeButton.IsMouseOver || _modeButton.IsMouseOver)
                return;
            var position = e.GetPosition(_image);
            if (!IsInsideVideo(position))
                return;
            e.Handled = true;
            _image.Focus();
            if (e.ButtonState == MouseButtonState.Pressed)
                _image.CaptureMouse();
            MouseButtonChanged?.Invoke(position, new Size(_image.ActualWidth, _image.ActualHeight), e.ChangedButton, true);
        };
        _image.MouseUp += (_, e) =>
        {
            if (_image.IsMouseCaptured)
            {
                _releasingCapture = true;
                try
                {
                    _image.ReleaseMouseCapture();
                }
                finally
                {
                    _releasingCapture = false;
                }
            }

            e.Handled = true;
            MouseButtonChanged?.Invoke(e.GetPosition(_image), new Size(_image.ActualWidth, _image.ActualHeight), e.ChangedButton, false);
        };
        _image.LostMouseCapture += (_, _) =>
        {
            if (_releasingCapture)
                return;

            InputReleaseRequested?.Invoke();
        };
        _image.MouseWheel += (_, e) =>
        {
            if (_closeButton.IsMouseOver || _modeButton.IsMouseOver)
                return;
            if (!IsInsideVideo(e.GetPosition(_image)))
                return;
            e.Handled = true;
            WheelChanged?.Invoke(e.Delta);
        };
        PreviewKeyDown += (_, e) =>
        {
            if (fullScreen && MatchesShortcut(e, _exitFullScreenShortcut))
            {
                e.Handled = true;
                Close();
                return;
            }

            if (MatchesShortcut(e, _privacyModeShortcut))
            {
                e.Handled = true;
                PrivacyToggleRequested?.Invoke();
                return;
            }

            if (MatchesShortcut(e, _audioToggleShortcut))
            {
                e.Handled = true;
                AudioToggleRequested?.Invoke();
                return;
            }

            if (MatchesShortcut(e, _microphoneToggleShortcut))
            {
                e.Handled = true;
                MicrophoneToggleRequested?.Invoke();
                return;
            }

            if (MatchesShortcut(e, _cameraToggleShortcut))
            {
                e.Handled = true;
                CameraToggleRequested?.Invoke();
                return;
            }

            var key = ResolveActualKey(e);
            if (_sessionAvailable && _canControl)
                e.Handled = true;
            KeyChanged?.Invoke(key, true);
        };
        PreviewKeyUp += (_, e) =>
        {
            var key = ResolveActualKey(e);
            if (_sessionAvailable && _canControl)
                e.Handled = true;
            KeyChanged?.Invoke(key, false);
        };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
                InputReleaseRequested?.Invoke();
        };
        Deactivated += (_, _) =>
        {
            if (IsVisible)
                InputReleaseRequested?.Invoke();
        };
        Closed += (_, _) =>
        {
            renderer.BitmapChanged -= OnBitmapChanged;
            SetPointerInsideVideo(false);
            InputReleaseRequested?.Invoke();
        };

        CaptureExclusion.Exclude(this);
    }

    private static bool MatchesShortcut(KeyEventArgs e, string shortcut)
    {
        var actualKey = ResolveActualKey(e);
        var virtualKey = KeyInterop.VirtualKeyFromKey(actualKey);
        var modifiers = Keyboard.Modifiers;
        return ControlShortcutParser.Matches(
            shortcut,
            virtualKey,
            modifiers.HasFlag(ModifierKeys.Alt),
            modifiers.HasFlag(ModifierKeys.Control),
            modifiers.HasFlag(ModifierKeys.Shift));
    }

    private static Key ResolveActualKey(KeyEventArgs e) =>
        e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            Key.DeadCharProcessed => e.DeadCharProcessedKey,
            _ => e.Key
        };

    private bool IsInsideVideo(Point position)
    {
        var map = new MonitorInfo(0, "REMOTE", 0, 0, Math.Max(1, _videoWidth), Math.Max(1, _videoHeight), true, 0);
        var mapped = DesktopCoordinateMapper.MapViewportPoint(
            position.X,
            position.Y,
            Math.Max(1, _image.ActualWidth),
            Math.Max(1, _image.ActualHeight),
            _videoWidth,
            _videoHeight,
            map);
        return mapped.IsInsideVideoArea;
    }

    private void OnBitmapChanged(BitmapSource? bitmap)
    {
        if (Dispatcher.CheckAccess())
            ApplyBitmap(bitmap);
        else
            Dispatcher.BeginInvoke(() => ApplyBitmap(bitmap));
    }

    private void ApplyBitmap(BitmapSource? bitmap)
    {
        _image.Source = bitmap;
        if (bitmap is not null && bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0)
        {
            _videoWidth = bitmap.PixelWidth;
            _videoHeight = bitmap.PixelHeight;
        }
        UpdateControllerCursor();
        PositionHostCursor();
    }
}
