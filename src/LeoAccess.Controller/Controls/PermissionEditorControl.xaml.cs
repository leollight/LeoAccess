using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using LeoAccess.Contracts.Permissions;

namespace LeoAccess.Controller.Controls;

public sealed class PermissionSaveRequestedEventArgs : EventArgs
{
    public PermissionSaveRequestedEventArgs(DevicePermission permissions, bool allowUnattended)
    {
        Permissions = permissions;
        AllowUnattended = allowUnattended;
    }

    public DevicePermission Permissions { get; }
    public bool AllowUnattended { get; }
}

/// <summary>
/// Shared permission editor used by People &amp; Accounts (global ceiling) and Host Devices
/// (per-Host grant). Controls stay disabled until a real target is supplied by the page.
/// </summary>
public partial class PermissionEditorControl : UserControl
{
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private DevicePermission _ceiling = DevicePermission.None;
    private DevicePermission _preservedLegacyPermissions = DevicePermission.None;
    private bool _canEdit;
    private bool _showUnattended;
    private bool _syncing;

    public PermissionEditorControl()
    {
        InitializeComponent();
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer.Stop();
            StatusText.Visibility = Visibility.Collapsed;
        };
    }

    public event EventHandler<PermissionSaveRequestedEventArgs>? SaveRequested;

    public bool HasTarget { get; private set; }
    public DevicePermission CurrentPermissions => ReadPermissionCheckboxes();
    public bool CurrentUnattended => _showUnattended;

    public void ClearTarget(string detail = "Permission controls are disabled until a target is selected.")
    {
        HasTarget = false;
        _canEdit = false;
        _preservedLegacyPermissions = DevicePermission.None;
        TargetTitleText.Text = "Select a target";
        TargetDetailText.Text = detail;
        EditorPanel.IsEnabled = false;
        EditorPanel.Opacity = 0.55;
        SavePermissionButton.Visibility = Visibility.Collapsed;
        ApplyPermissionCheckboxes(DevicePermission.None, DevicePermission.None);
        ClearStatus();
    }

    public void ShowTarget(
        string title,
        string detail,
        DevicePermission permissions,
        DevicePermission ceiling,
        bool allowUnattended,
        bool canEdit,
        bool showUnattended = true)
    {
        HasTarget = true;
        _canEdit = canEdit;
        _showUnattended = showUnattended;
        _ceiling = DevicePermissionGroups.Normalize(ceiling);
        // Wake-on-LAN no longer has a toggle (it is implicit in the merged Unlock action),
        // but an existing legacy grant must survive an unrelated permission save.
        // File Transfer no longer has a toggle; preserve an existing grant without
        // silently enabling it for targets that never had it.
        _preservedLegacyPermissions = DevicePermissionGroups.Normalize(permissions)
            & (DevicePermission.WakeOnLan | DevicePermission.FileTransfer);
        TargetTitleText.Text = title;
        TargetDetailText.Text = detail;
        EditorPanel.IsEnabled = canEdit;
        EditorPanel.Opacity = canEdit ? 1.0 : 0.72;
        SavePermissionButton.Visibility = canEdit ? Visibility.Visible : Visibility.Collapsed;
        ApplyPermissionCheckboxes(DevicePermissionGroups.Normalize(permissions) & _ceiling, _ceiling);
        SyncPresetHighlight(ReadPermissionCheckboxes());
        ClearStatus();
    }

    public void SetSaving(bool saving)
    {
        SavePermissionButton.IsEnabled = !saving;
        SavePermissionButton.Content = saving ? "Saving..." : "Save Permissions";
    }

    public void ShowStatus(string message, bool isError)
    {
        StatusText.Text = message;
        StatusText.Foreground = (Brush)FindResource(isError ? "DangerBrush" : "SuccessBrush");
        StatusText.Visibility = Visibility.Visible;
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    private void ClearStatus()
    {
        _statusTimer.Stop();
        StatusText.Text = string.Empty;
        StatusText.Visibility = Visibility.Collapsed;
    }

    private const DevicePermission VisibleCapabilitiesMask =
        DevicePermission.ViewScreen
        | DevicePermission.ControlMouse
        | DevicePermission.ControlKeyboard
        | DevicePermission.ClipboardAccess
        | DevicePermission.FileTransfer
        | DevicePermissionGroups.CameraAudio
        | DevicePermission.KeylogAccess
        | DevicePermission.RemoteUnlock;

    private static readonly (string Name, DevicePermission Permission)[] CapabilityMap =
    [
        (nameof(PermViewScreenCheck), DevicePermission.ViewScreen),
        (nameof(PermControlMouseCheck), DevicePermission.ControlMouse),
        (nameof(PermControlKeyboardCheck), DevicePermission.ControlKeyboard),
        (nameof(PermClipboardAccessCheck), DevicePermission.ClipboardAccess),
        (nameof(PermKeylogAccessCheck), DevicePermission.KeylogAccess),
        (nameof(PermRemoteUnlockCheck), DevicePermission.RemoteUnlock)
    ];

    private CheckBox Box(string name) => (CheckBox)FindName(name);

    private DevicePermission ReadPermissionCheckboxes()
    {
        var perms = DevicePermission.None;
        foreach (var (name, permission) in CapabilityMap)
        {
            if (Box(name).IsChecked == true)
                perms |= permission;
        }
        if (PermCameraAudioCheck.IsChecked == true)
            perms |= DevicePermissionGroups.CameraAudio;
        return DevicePermissionGroups.Normalize(perms);
    }

    private void ApplyPermissionCheckboxes(DevicePermission permissions, DevicePermission ceiling)
    {
        var wasSyncing = _syncing;
        _syncing = true;
        try
        {
            permissions = DevicePermissionGroups.Normalize(permissions);
            foreach (var (name, permission) in CapabilityMap)
            {
                var box = Box(name);
                box.IsChecked = permissions.HasFlag(permission);
                box.IsEnabled = _canEdit && ceiling.HasFlag(permission);
            }

            PermCameraAudioCheck.IsChecked =
                DevicePermissionGroups.AllowsCameraAudio(permissions);
            PermCameraAudioCheck.IsEnabled =
                _canEdit && DevicePermissionGroups.AllowsCameraAudio(ceiling);
        }
        finally
        {
            _syncing = wasSyncing;
        }
    }

    private void PermissionCapabilityCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing)
            return;
        SyncPresetHighlight(ReadPermissionCheckboxes());
    }

    private void BundleFullStealthButton_Click(object sender, RoutedEventArgs e) =>
        ApplyPreset(BundleFullStealthButton, DevicePermissionBundles.All & VisibleCapabilitiesMask, "Full Access");

    private void BundleStandardButton_Click(object sender, RoutedEventArgs e) =>
        ApplyPreset(BundleStandardButton, DevicePermissionBundles.StandardControl & VisibleCapabilitiesMask, "Standard Control");

    private void BundleViewOnlyButton_Click(object sender, RoutedEventArgs e) =>
        ApplyPreset(BundleViewOnlyButton, DevicePermission.ViewScreen, "View Only");

    private void ApplyPreset(Button source, DevicePermission permissions, string label)
    {
        if (!HasTarget || !_canEdit)
            return;
        ApplyPermissionCheckboxes(permissions & _ceiling, _ceiling);
        SyncPresetHighlight(ReadPermissionCheckboxes());
        SetPresetButtonState(source);
        ShowStatus($"{label} preset selected. Save to apply.", isError: false);
    }

    private void SyncPresetHighlight(DevicePermission permissions)
    {
        var visible = permissions & VisibleCapabilitiesMask;
        if (visible == (DevicePermissionBundles.All & VisibleCapabilitiesMask)
            || visible == (DevicePermissionBundles.FullStealth & VisibleCapabilitiesMask))
            SetPresetButtonState(BundleFullStealthButton);
        else if (visible == (DevicePermissionBundles.StandardControl & VisibleCapabilitiesMask))
            SetPresetButtonState(BundleStandardButton);
        else if (visible == DevicePermission.ViewScreen)
            SetPresetButtonState(BundleViewOnlyButton);
        else
            SetPresetButtonState(null);
    }

    private void SetPresetButtonState(Button? selected)
    {
        foreach (var button in new[] { BundleFullStealthButton, BundleStandardButton, BundleViewOnlyButton })
            button.Style = (Style)FindResource(ReferenceEquals(button, selected) ? "PrimaryButtonStyle" : "SecondaryButtonStyle");
    }

    private void SavePermissionButton_Click(object sender, RoutedEventArgs e)
    {
        if (!HasTarget || !_canEdit)
            return;
        var permissions = (ReadPermissionCheckboxes() & _ceiling) | _preservedLegacyPermissions;
        var unattended = _showUnattended;
        SaveRequested?.Invoke(this, new PermissionSaveRequestedEventArgs(permissions, unattended));
    }
}
