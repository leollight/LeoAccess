using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Controller.Rendering;
using LeoAccess.Controller.Services;
using LeoAccess.Media;
using LeoAccess.Media.Input;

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
    private readonly Button _inputButton;
    private readonly Button _modeButton;
    private readonly Button _disconnectButton;
    private readonly Border _activePanel;
    private readonly TextBlock _activeModeText;
    private readonly TextBlock _pauseText;
    private readonly Border _pausePanel;
    private readonly Border _hostActivityBadge;

    private readonly Path _hostCursor;
    private readonly TranslateTransform _hostCursorTransform;
    private readonly Path _controllerCursor;
    private readonly TranslateTransform _controllerCursorTransform;

    private HostCursorPositionDto? _lastHostCursor;
    private int _videoWidth = 1920;
    private int _videoHeight = 1080;
    private bool _inputActive;
    private bool _inputPaused;
    private string _pauseReason = string.Empty;
    private ControlMode _controlMode = ControlMode.Shared;
    private bool _privacyActive;

    public event Action<Point, Size>? PointerMoved;
    public event Action<Point, Size, MouseButton, bool>? MouseButtonChanged;
    public event Action<int>? WheelChanged;
    public event Action<Key, bool>? KeyChanged;
    public event Action? ToggleInputRequested;
    public event Action? ToggleModeRequested;
    public event Action? DisconnectRequested;
    public event Action? InputPauseRequested;

    public bool InputActive => _inputActive;

    public void SetInputState(bool available, bool active)
    {
        _inputActive = active;
        _inputButton.IsEnabled = available;
        _inputButton.Content = active ? "Stop Input" : "Start Input";
        _modeButton.IsEnabled = available;
        _activePanel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        _disconnectButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (!active)
            HideControllerCursor();
        UpdateActivePanelText();
    }

    public void SetInputPaused(bool paused, string reason)
    {
        _inputPaused = paused;
        _pauseReason = reason ?? string.Empty;
        _inputButton.ToolTip = paused
            ? $"Input paused — {_pauseReason}. Click Start Input to resume."
            : "Activate or release remote input.";
        UpdateActivePanelText();
    }

    public void SetControlMode(ControlMode mode, bool privacyActive)
    {
        _controlMode = mode;
        _privacyActive = privacyActive;
        _modeButton.Content = mode == ControlMode.Exclusive ? "Exclusive" : "Shared";
        UpdateActivePanelText();
    }

    public void SetHostActivity(bool active)
    {
        _hostActivityBadge.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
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

    private void UpdateControllerCursor(Point position)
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
        UpdateControllerCursor(position, mapped.IsInsideVideoArea);
    }

    private void UpdateControllerCursor(Point position, bool inside)
    {
        var show = _inputActive && inside;
        _controllerCursor.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _image.Cursor = show ? Cursors.None : Cursors.Arrow;
        if (!show)
            return;

        _controllerCursorTransform.X = position.X - 1;
        _controllerCursorTransform.Y = position.Y - 1;
    }

    private void HideControllerCursor()
    {
        _controllerCursor.Visibility = Visibility.Collapsed;
        _image.Cursor = Cursors.Arrow;
    }

    private void UpdateActivePanelText()
    {
        if (_activeModeText is null)
            return;

        var mode = _controlMode == ControlMode.Exclusive ? "EXCLUSIVE CONTROL" : "SHARED CONTROL";
        var privacy = _privacyActive ? " · PRIVACY" : string.Empty;
        _activeModeText.Text = $"INPUT ACTIVE · {mode}{privacy}";
        _pauseText.Text = _inputPaused ? $"Paused: {_pauseReason}" : string.Empty;
        _pausePanel.Visibility = _inputPaused && !_inputActive ? Visibility.Visible : Visibility.Collapsed;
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
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
        renderer.BitmapChanged += OnBitmapChanged;

        _hostCursorTransform = new TranslateTransform();
        _hostCursor = CreateCursorPath(Color.FromRgb(0xFF, 0x2D, 0x2D), Colors.White, _hostCursorTransform);

        _controllerCursorTransform = new TranslateTransform();
        _controllerCursor = CreateCursorPath(Colors.White, Color.FromRgb(0x0B, 0x1B, 0x33), _controllerCursorTransform);

        var cursorCanvas = new Canvas { IsHitTestVisible = false };
        cursorCanvas.Children.Add(_hostCursor);
        cursorCanvas.Children.Add(_controllerCursor);

        _closeButton = new Button
        {
            Content = fullScreen ? "Exit Full Screen" : "Close Viewer",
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

        _modeButton = new Button
        {
            Content = "Shared",
            Padding = new Thickness(10, 5, 10, 5),
            Opacity = 0.9,
            Margin = new Thickness(0, 0, 8, 0),
            IsEnabled = false
        };
        _modeButton.Click += (_, _) => ToggleModeRequested?.Invoke();

        _disconnectButton = new Button
        {
            Content = "Disconnect",
            Padding = new Thickness(12, 5, 12, 5),
            Opacity = 0.95,
            Margin = new Thickness(0, 0, 8, 0),
            Visibility = Visibility.Collapsed,
            Background = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)),
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold
        };
        _disconnectButton.Click += (_, _) => DisconnectRequested?.Invoke();

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12)
        };
        actions.Children.Add(_modeButton);
        actions.Children.Add(_inputButton);
        actions.Children.Add(_disconnectButton);
        actions.Children.Add(_closeButton);

        _activeModeText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0xFE, 0xF2, 0xF2)),
            FontWeight = FontWeights.SemiBold,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        var stopButton = new Button
        {
            Content = "STOP INPUT",
            Padding = new Thickness(9, 3, 9, 3),
            Background = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)),
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(10, 0, 0, 0)
        };
        stopButton.Click += (_, _) => ToggleInputRequested?.Invoke();

        var activeRow = new StackPanel { Orientation = Orientation.Horizontal };
        activeRow.Children.Add(_activeModeText);
        activeRow.Children.Add(stopButton);
        _activePanel = new Border
        {
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12),
            Padding = new Thickness(9, 5, 9, 5),
            Background = new SolidColorBrush(Color.FromArgb(0xEE, 0x7F, 0x1D, 0x1D)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = activeRow
        };

        _pauseText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0xFE, 0xF2, 0xF2)),
            FontSize = 11,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 4, 0, 0)
        };

        var pausePanel = new Border
        {
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(12),
            Padding = new Thickness(9, 4, 9, 4),
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x4A, 0x35, 0x0B)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = _pauseText
        };
        _pausePanel = pausePanel;

        _hostActivityBadge = new Border
        {
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
            Padding = new Thickness(9, 4, 9, 4),
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x0B, 0x1B, 0x33)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x2D, 0x2D)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            IsHitTestVisible = false
        };
        var activityRow = new StackPanel { Orientation = Orientation.Horizontal };
        activityRow.Children.Add(new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x2D, 0x2D)),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        activityRow.Children.Add(new TextBlock
        {
            Text = "Host is using the computer",
            Foreground = new SolidColorBrush(Color.FromRgb(0xFE, 0xE2, 0xE2)),
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        _hostActivityBadge.Child = activityRow;

        var grid = new Grid();
        grid.Children.Add(_image);
        grid.Children.Add(cursorCanvas);
        grid.Children.Add(actions);
        grid.Children.Add(_activePanel);
        grid.Children.Add(pausePanel);
        grid.Children.Add(_hostActivityBadge);
        Content = grid;

        _image.SizeChanged += (_, _) => UpdateHostCursorPosition();

        _image.Focusable = true;
        _image.MouseMove += (_, e) =>
        {
            if (_closeButton.IsMouseOver || _inputButton.IsMouseOver || _modeButton.IsMouseOver || _disconnectButton.IsMouseOver)
                return;
            var position = e.GetPosition(_image);
            UpdateControllerCursor(position);
            PointerMoved?.Invoke(position, new Size(_image.ActualWidth, _image.ActualHeight));
        };
        _image.MouseDown += (_, e) =>
        {
            if (_closeButton.IsMouseOver || _inputButton.IsMouseOver || _modeButton.IsMouseOver || _disconnectButton.IsMouseOver)
                return;
            _image.Focus();
            MouseButtonChanged?.Invoke(e.GetPosition(_image), new Size(_image.ActualWidth, _image.ActualHeight), e.ChangedButton, true);
        };
        _image.MouseUp += (_, e) =>
        {
            if (_closeButton.IsMouseOver || _inputButton.IsMouseOver || _modeButton.IsMouseOver || _disconnectButton.IsMouseOver)
                return;
            MouseButtonChanged?.Invoke(e.GetPosition(_image), new Size(_image.ActualWidth, _image.ActualHeight), e.ChangedButton, false);
        };
        _image.MouseWheel += (_, e) =>
        {
            if (_closeButton.IsMouseOver || _inputButton.IsMouseOver || _modeButton.IsMouseOver || _disconnectButton.IsMouseOver)
                return;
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
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized && _inputActive)
                InputPauseRequested?.Invoke();
        };
        Deactivated += (_, _) =>
        {
            if (_inputActive && IsVisible)
                InputPauseRequested?.Invoke();
        };
        MouseLeave += (_, _) =>
        {
            if (_inputActive)
                InputPauseRequested?.Invoke();
        };

        Closed += (_, _) =>
        {
            renderer.BitmapChanged -= OnBitmapChanged;
            HideControllerCursor();
            InputPauseRequested?.Invoke();
        };

        CaptureExclusion.Exclude(this);
    }

    private static Path CreateCursorPath(Color fill, Color stroke, TranslateTransform transform) =>
        new()
        {
            Visibility = Visibility.Collapsed,
            Fill = new SolidColorBrush(fill),
            Stroke = new SolidColorBrush(stroke),
            StrokeThickness = 1.5,
            Width = 18,
            Height = 24,
            Stretch = Stretch.Fill,
            Data = Geometry.Parse("M 1,1 L 1,21 L 6,16 L 10,24 L 14,22 L 10,14 L 17,14 Z"),
            IsHitTestVisible = false,
            RenderTransform = transform
        };

    private void OnBitmapChanged(BitmapSource? bitmap)
    {
        if (Dispatcher.CheckAccess())
            _image.Source = bitmap;
        else
            Dispatcher.BeginInvoke(() => _image.Source = bitmap);
    }
}
