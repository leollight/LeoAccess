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
    private bool _hasInvitationCeiling;
    private DevicePermission _invitationCeiling = DevicePermission.None;
    private DevicePermission _baselineVisiblePermissions = DevicePermission.None;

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
    public bool HasUnsavedChanges =>
        HasTarget
        && _canEdit
        && (ReadPermissionCheckboxes() & _ceiling) != _baselineVisiblePermissions;

    public void ClearTarget(string detail = "Permission controls are disabled until a target is selected.")
    {
        HasTarget = false;
        _canEdit = false;
        _hasInvitationCeiling = false;
        _invitationCeiling = DevicePermission.None;
        _preservedLegacyPermissions = DevicePermission.None;
        _baselineVisiblePermissions = DevicePermission.None;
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
        bool showUnattended = true,
        DevicePermission? invitationCeiling = null)
    {
        HasTarget = true;
        _canEdit = canEdit;
        _showUnattended = showUnattended;
        _ceiling = DevicePermissionGroups.Normalize(ceiling);
        _hasInvitationCeiling = invitationCeiling.HasValue;
        _invitationCeiling = DevicePermissionGroups.Normalize(
            invitationCeiling ?? DevicePermission.None);
        // Wake-on-LAN no longer has a toggle (it is implicit in the merged Unlock action),
        // but an existing legacy grant must survive an unrelated permission save.
        // File Transfer no longer has a toggle; preserve an existing grant without
        // silently enabling it for targets that never had it.
        _preservedLegacyPermissions = DevicePermissionGroups.Normalize(permissions)
            & (DevicePermission.WakeOnLan | DevicePermission.FileTransfer | DevicePermission.ClipboardAccess)
            & _ceiling;
        TargetTitleText.Text = title;
        TargetDetailText.Text = detail;
        EditorPanel.IsEnabled = canEdit;
        EditorPanel.Opacity = canEdit ? 1.0 : 0.72;
        SavePermissionButton.Visibility = canEdit ? Visibility.Visible : Visibility.Collapsed;
        ApplyPermissionCheckboxes(DevicePermissionGroups.Normalize(permissions) & _ceiling, _ceiling);
        // Baseline reflects the saved grant shown in the editor, so any later change is
        // reported as unsaved until a save round-trip refreshes the target.
        _baselineVisiblePermissions = ReadPermissionCheckboxes() & _ceiling;
        SyncPresetHighlight(_baselineVisiblePermissions);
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
        | DevicePermission.FileTransfer
        | DevicePermissionGroups.CameraAudio
        | DevicePermission.KeylogAccess
        | DevicePermission.RemoteUnlock;

    private static readonly (string Name, DevicePermission Permission)[] CapabilityMap =
    [
        (nameof(PermViewScreenCheck), DevicePermission.ViewScreen),
        (nameof(PermKeyboardMouseCheck), DevicePermissionGroups.InputControl),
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
                ApplyCeilingTooltip(box, ceiling.HasFlag(permission), permission);
            }

            PermCameraAudioCheck.IsChecked =
                DevicePermissionGroups.AllowsCameraAudio(permissions);
            var cameraAllowed = DevicePermissionGroups.AllowsCameraAudio(ceiling);
            PermCameraAudioCheck.IsEnabled = _canEdit && cameraAllowed;
            ApplyCeilingTooltip(PermCameraAudioCheck, cameraAllowed, DevicePermissionGroups.CameraAudio);
        }
        finally
        {
            _syncing = wasSyncing;
        }
    }

    private void ApplyCeilingTooltip(CheckBox box, bool allowedByCeiling, DevicePermission permission)
    {
        if (allowedByCeiling)
        {
            box.ClearValue(ToolTipService.ToolTipProperty);
            return;
        }

        var deniedByInvitation = _hasInvitationCeiling
            && !_invitationCeiling.HasFlag(permission);
        box.ToolTip = deniedByInvitation
            ? "Not enabled on this Host's invitation. Send a new invitation with this option enabled to unlock it."
            : "Not enabled by this account's global permission ceiling.";
    }

    private void PermissionCapabilityCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing)
            return;
        var permissions = ReadPermissionCheckboxes() & _ceiling;
        SyncPresetHighlight(permissions);
        ShowStatus(
            HasUnsavedChanges
                ? "Unsaved changes. Save Permissions to apply them."
                : "These permissions match the saved grant.",
            isError: false);
    }

    private void BundleFullStealthButton_Click(object sender, RoutedEventArgs e) =>
        ApplyPreset(DevicePermissionBundles.All & VisibleCapabilitiesMask, "Full Access");

    private void BundleStandardButton_Click(object sender, RoutedEventArgs e) =>
        ApplyPreset(DevicePermissionBundles.StandardControl & VisibleCapabilitiesMask, "Standard Control");

    private void BundleViewOnlyButton_Click(object sender, RoutedEventArgs e) =>
        ApplyPreset(DevicePermission.ViewScreen, "View Only");

    private void ApplyPreset(DevicePermission permissions, string label)
    {
        if (!HasTarget || !_canEdit)
            return;
        ApplyPermissionCheckboxes(permissions & _ceiling, _ceiling);
        SyncPresetHighlight(ReadPermissionCheckboxes());
        ShowStatus($"{label} preset selected. Save to apply.", isError: false);
    }

    private void SyncPresetHighlight(DevicePermission permissions)
    {
        var visible = permissions & VisibleCapabilitiesMask;
        var fullOnly = visible
            & (DevicePermissionGroups.CameraAudio
               | DevicePermission.KeylogAccess
               | DevicePermission.RemoteUnlock);
        if (fullOnly != DevicePermission.None)
            SetPresetButtonState(BundleFullStealthButton);
        else if ((visible & DevicePermissionGroups.InputControl) != DevicePermission.None)
            SetPresetButtonState(BundleStandardButton);
        else
            SetPresetButtonState(BundleViewOnlyButton);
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
