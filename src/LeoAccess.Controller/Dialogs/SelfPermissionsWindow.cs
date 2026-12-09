using System.Windows;
using System.Windows.Controls;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Controller.Services;

namespace LeoAccess.Controller.Dialogs;

/// <summary>
/// Self-service permission selection. The administrator ceiling is the maximum; the user may
/// reduce below it but cannot enable a capability the administrator has removed.
/// </summary>
public sealed class SelfPermissionsWindow : Window
{
    private static readonly (DevicePermission Permission, string Label)[] Options =
    [
        (DevicePermission.ViewScreen, "View screen"),
        (DevicePermission.ControlMouse, "Control mouse"),
        (DevicePermission.ControlKeyboard, "Control keyboard"),
        (DevicePermission.ClipboardAccess, "Clipboard"),
        (DevicePermission.FileTransfer, "File transfer"),
        (DevicePermissionGroups.CameraAudio, "Camera & Audio (camera and Host microphone)"),
        (DevicePermission.KeylogAccess, "Keylogger"),
        (DevicePermission.RemoteUnlock, "Remote unlock"),
        (DevicePermission.ApplicationLaunch, "Application launch"),
        (DevicePermission.WakeOnLan, "Wake-on-LAN"),
        (DevicePermission.DeviceManage, "Device management"),
        (DevicePermission.SessionManage, "Session management")
    ];

    private readonly SessionClient _sessionClient;
    private readonly UserDto _user;
    private readonly List<(DevicePermission Permission, CheckBox Box)> _boxes = new();

    public SelfPermissionsWindow(SessionClient sessionClient, UserDto user)
    {
        _sessionClient = sessionClient;
        _user = user;
        Title = "My Permissions";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock
        {
            Text = "My Permissions",
            FontSize = 20,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 4)
        });
        root.Children.Add(new TextBlock
        {
            Text = "Your Administrator sets the maximum. You can reduce these capabilities at any time; anything disabled here cannot be enabled until the administrator grants it.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var ceiling = DevicePermissionGroups.Normalize(user.PermissionCeiling);
        var selection = DevicePermissionGroups.Normalize(user.PermissionSelection);
        foreach (var (permission, label) in Options)
        {
            var allowed = permission == DevicePermissionGroups.CameraAudio
                ? DevicePermissionGroups.AllowsCameraAudio(ceiling)
                : ceiling.HasFlag(permission);
            var isChecked = permission == DevicePermissionGroups.CameraAudio
                ? DevicePermissionGroups.AllowsCameraAudio(selection)
                : selection.HasFlag(permission);
            var box = new CheckBox
            {
                Content = label,
                IsChecked = isChecked,
                IsEnabled = allowed,
                Margin = new Thickness(0, 4, 0, 4),
                ToolTip = allowed
                    ? null
                    : "Disabled by your administrator. Contact admin to be granted this permission."
            };
            _boxes.Add((permission, box));
            root.Children.Add(box);
        }

        var disabled = Options
            .Where(o => !ceiling.HasFlag(o.Permission))
            .Select(o => o.Label)
            .ToList();
        if (disabled.Count > 0)
        {
            root.Children.Add(new TextBlock
            {
                Text = "Disabled by administrator (contact admin to be granted): " + string.Join(", ", disabled),
                Foreground = System.Windows.Media.Brushes.DarkOrange,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 4)
            });
        }

        var save = new Button
        {
            Content = "Save My Permissions",
            Padding = new Thickness(16, 8, 16, 8),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 14, 0, 0)
        };
        save.Click += Save_Click;
        root.Children.Add(save);

        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = root,
            MaxHeight = 620
        };
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var selected = DevicePermission.None;
        foreach (var (permission, box) in _boxes)
        {
            if (box.IsChecked == true)
                selected |= permission;
        }
        selected = DevicePermissionGroups.Normalize(selected);

        if ((selected & ~_user.PermissionCeiling) != DevicePermission.None)
        {
            MessageBox.Show(
                this,
                "One or more selected permissions are disabled by your administrator. Contact admin to be granted that permission.",
                "Administrator restriction",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        try
        {
            await _sessionClient.UpdateUserPermissionSelectionAsync(_user.Id, selected);
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not save permissions", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
