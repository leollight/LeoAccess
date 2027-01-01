using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Http;
using System.Windows.Data;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.SignalR.Client;
using LeoAccess.Contracts.Authentication;
using LeoAccess.Contracts.Common;
using LeoAccess.Contracts.Configuration;
using LeoAccess.Contracts.Credits;
using LeoAccess.Contracts.Devices;
using LeoAccess.Contracts.Diagnostics;
using LeoAccess.Contracts.EmailNotifications;
using LeoAccess.Contracts.Network;
using LeoAccess.Contracts.Notifications;
using LeoAccess.Contracts.Permissions;
using LeoAccess.Contracts.Sessions;
using LeoAccess.Controller.Services;
using LeoAccess.Media.WebRtc;
using LeoAccess.Security;

namespace LeoAccess.Controller.ViewModels;

public enum AdminNavSection
{
    Overview = 0,
    LeoAccess = 1,
    Devices = 2,
    Invitations = 3,
    Sessions = 4,
    Users = 5,
    Permissions = 6,
    Audit = 7,
    Settings = 8,
    Help = 9,
    Network = 10,
    Profile = 11,
    EmailNotifications = 12,
    EmailConfiguration = 13,
    Gallery = 14
}

public sealed record InvitationHostCycleViewItem(
    string HostName,
    string StartedDisplay,
    string ConsentDisplay,
    string EnrolledDisplay,
    string ApprovedDisplay,
    string LastActiveDisplay,
    string StatusText,
    InvitationLifecycleState State);

public sealed record InvitationViewItem(
    Guid Id,
    string MaskedPreview,
    string IssuedByEmail,
    string TargetDeviceName,
    string BundleSummary,
    DevicePermission GrantedPermissions,
    bool EnableUnattended,
    bool AutoApprove,
    DateTimeOffset ExpiresAt,
    string Status,
    bool CanRevoke,
    InvitationLifecycleState LifecycleState = InvitationLifecycleState.Created,
    string LifecycleStatusText = "Created (ready to send)",
    int DownloadCount = 0,
    string DownloadStatusText = "Not downloaded yet",
    string HostStatusText = "Waiting for Host",
    string ConnectionAvailabilityText = "Not connected",
    string IssuedByDisplayName = "Leo Access Support",
    string UsageLimitText = "Single-use (0/1)",
    string? DocumentFileName = null,
    bool HasDocument = false,
    Guid? EnrolledDeviceId = null,
    string? EnrolledDeviceName = null,
    DateTimeOffset? InstallationActivityAt = null,
    string LinkType = "Other",
    InvitationLinkKind LinkKind = InvitationLinkKind.Document,
    string? LinkName = null,
    DateTimeOffset CreatedAt = default,
    IReadOnlyList<InvitationHostCycleViewItem>? HostCycles = null,
    DateTimeOffset? EnrolledDeviceLastConnectedAt = null,
    string StatusTone = "Muted")
{
    public string DocumentNameDisplay =>
        HasDocument && !string.IsNullOrWhiteSpace(DocumentFileName)
            ? System.IO.Path.GetFileNameWithoutExtension(DocumentFileName)
            : "No document";

    public string LinkNameDisplay => !string.IsNullOrWhiteSpace(LinkName)
        ? LinkName
        : (!string.IsNullOrWhiteSpace(DocumentFileName)
            ? System.IO.Path.GetFileNameWithoutExtension(DocumentFileName)
            : (!string.IsNullOrWhiteSpace(TargetDeviceName) ? TargetDeviceName : MaskedPreview));

    public string ComputerDisplay => !string.IsNullOrWhiteSpace(EnrolledDeviceName)
        ? EnrolledDeviceName
        : (!string.IsNullOrWhiteSpace(TargetDeviceName) ? TargetDeviceName : "Unknown computer");

    /// <summary>
    /// Overview -> Connections uses only the approved compact status vocabulary.
    /// Detailed progress/errors remain in LifecycleStatusText and the tooltip.
    /// </summary>
    public string OverviewStatus
    {
        get
        {
            var meeting = LinkKind is not InvitationLinkKind.Document;
            if (!meeting)
            {
                return LifecycleState switch
                {
                    InvitationLifecycleState.InstallationFailed or InvitationLifecycleState.Failed
                        or InvitationLifecycleState.DownloadFailed => "Installation Failed",
                    InvitationLifecycleState.InstallationCompleted or InvitationLifecycleState.Consumed =>
                        "Installation Completed",
                    InvitationLifecycleState.Available or InvitationLifecycleState.Active => "Available",
                    _ => "Installation Started"
                };
            }

            return LifecycleState switch
            {
                InvitationLifecycleState.DownloadStarted or InvitationLifecycleState.DownloadingHostAgent =>
                    "Download Started",
                InvitationLifecycleState.DownloadPaused => "Download Paused",
                InvitationLifecycleState.DownloadFailed => "Download Failed",
                InvitationLifecycleState.DownloadCompleted => "Download Completed",
                InvitationLifecycleState.InstallationFailed or InvitationLifecycleState.Failed =>
                    "Installation Failed",
                InvitationLifecycleState.InstallationCompleted or InvitationLifecycleState.Consumed =>
                    "Installation Completed",
                InvitationLifecycleState.Available or InvitationLifecycleState.Active => "Available",
                _ => "Installation Started"
            };
        }
    }

    public string OverviewStatusTone => OverviewStatus switch
    {
        "Download Paused" => "Warning",
        "Download Completed" or "Installation Completed" or "Available" => "Success",
        "Download Failed" or "Installation Failed" => "Danger",
        _ => "Info"
    };

    public string ExpiryDisplay => string.Equals(Status, "Revoked", StringComparison.OrdinalIgnoreCase)
        ? "Revoked"
        : ExpiresAt <= DateTimeOffset.UtcNow
            ? "Expired"
            : DisplayTime.Format(ExpiresAt);

    public bool IsExpired => ExpiresAt <= DateTimeOffset.UtcNow;
    public bool HasResponded => InstallationActivityAt is not null;
    public bool HasEverConnected => EnrolledDeviceLastConnectedAt is not null
        || string.Equals(Status, "Connected", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Status, "Active", StringComparison.OrdinalIgnoreCase);
    public bool RequiresRevokeBeforeDelete => HasEverConnected
        || string.Equals(Status, "Installation Completed", StringComparison.OrdinalIgnoreCase);
    public bool CanConnect => (string.Equals(Status, "Connected", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Status, "Active", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Status, "Installation Completed", StringComparison.OrdinalIgnoreCase))
        && EnrolledDeviceId is not null;
    public bool CanDelete => string.Equals(Status, "Revoked", StringComparison.OrdinalIgnoreCase)
        || !RequiresRevokeBeforeDelete;
    public string LinkTypeDisplay => InvitationLinkKinds.DisplayName(LinkKind);

    public IReadOnlyList<InvitationHostCycleViewItem> HostCycleRows =>
        HostCycles ?? Array.Empty<InvitationHostCycleViewItem>();

    public string IssuedByEmailDisplay => AccountIdentity.DisplayEmail(IssuedByEmail);
}

public sealed record PermissionUserRow(
    Guid UserId,
    string Username,
    string Email,
    string PermissionSummary)
{
    public string UsernameDisplay => AccountIdentity.DisplayUsername(Username ?? Email);
    public string EmailDisplay => AccountIdentity.DisplayEmail(Email);
}

public sealed record PermissionHostRow(
    Guid DeviceId,
    string Computer,
    string Ip,
    string PermissionSummary,
    Guid? OwnerUserId);

public sealed record SessionViewItem(
    Guid Id,
    Guid HostDeviceId,
    string HostDeviceName,
    Guid ControllerUserId,
    string ControllerUserEmail,
    Guid ControllerDeviceId,
    string ControllerDeviceName,
    SessionState State,
    string MediaPathSummary,
    bool RequestUnattended,
    DevicePermission GrantedPermissions,
    string GrantedPermissionsSummary,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ConnectedAt,
    DateTimeOffset? EndedAt,
    string? EndReason,
    bool IsActive,
    bool RelayOnlyEnforced = false,
    string? HostPublicIp = null,
    string? HostPrivateIp = null,
    HostState HostState = HostState.Unknown)
{
    public string StateDisplay => State switch
    {
        SessionState.Connected => "CONNECTED",
        SessionState.RelayConnecting => "CONNECTING",
        SessionState.Authorised or SessionState.AuthorisationPending => "AUTHORISED",
        SessionState.Disconnected => "DISCONNECTED",
        SessionState.Completed => "COMPLETED",
        SessionState.Rejected => "REJECTED",
        SessionState.TimedOut => "TIMED OUT",
        SessionState.Cancelled => "CANCELLED",
        SessionState.Failed => "FAILED",
        SessionState.Revoked => "REVOKED",
        _ => "UNKNOWN"
    };

    public string HostIpDisplay => !string.IsNullOrWhiteSpace(HostPublicIp)
        ? HostPublicIp!
        : (!string.IsNullOrWhiteSpace(HostPrivateIp) ? HostPrivateIp! : "-");
    public string HostStateDisplay => HostState switch
    {
        HostState.InUse => "IN USE",
        HostState.Hibernating => "HIBERNATING",
        HostState.Idle => "IDLE",
        HostState.ScreenLocked => "SCREEN LOCKED",
        HostState.SwitchedOff => "SWITCHED OFF",
        HostState.Available => "AVAILABLE",
        _ => "UNKNOWN / UNAVAILABLE"
    };

    public SessionDto ToSessionDto() => new(
        Id,
        HostDeviceId,
        ControllerUserId,
        ControllerDeviceId,
        ControllerDeviceName,
        State,
        RelayOnlyEnforced: RelayOnlyEnforced,
        MediaPathSummary,
        RequestUnattended,
        CreatedAt,
        ConnectedAt,
        EndedAt,
        EndReason,
        GrantedPermissions,
        HostPublicIp: HostPublicIp,
        HostPrivateIp: HostPrivateIp,
        HostState: HostState);
}

public sealed record PermissionViewItem(
    Guid Id,
    Guid UserId,
    string UserEmail,
    Guid DeviceId,
    string DeviceName,
    DevicePermission Permissions,
    string PermissionSummary,
    bool AllowUnattendedAccess,
    DateTimeOffset GrantedAt);

public sealed record AuditTimelineEntry(
    DateTimeOffset OccurredAt,
    string Category,
    string EventType,
    string Actor,
    string Summary,
    Guid? TargetDeviceId,
    Guid? SessionId,
    string SourceKind);

public sealed class ControllerAdminViewModel : INotifyPropertyChanged
{
    public const string PermissionsExplanationText =
        "Screen Viewing (ViewScreen): Shows Host display video only (read-only). " +
        "Keyboard & Mouse Control (ControlMouse | ControlKeyboard): Allows sending remote input to an unlocked interactive desktop (immediately stoppable on both ends). " +
        "Camera & Audio (CameraAccess | AudioAccess): Live camera and Host microphone; both start and stop as one capability. " +
        "Keylog (KeylogAccess): Retrieves captured keystrokes with the focused window title. " +
        "Remote Unlock (RemoteUnlock): Seals the Windows password/PIN with DPAPI and injects it at the lock screen. " +
        "Application Launch (ApplicationLaunch): Runs applications in the Host session. " +
        "Wake-on-LAN (WakeOnLan): Sends magic packets to the Host NIC.";

    private readonly SessionClient _sessionClient;

    public SessionClient Client => _sessionClient;
    public event Action<string>? HostBecameAvailable;
    public event Action? DevicesRefreshed;
    public event Action<Guid>? DeviceDeleted;
    public event Action<Guid, string, string>? DeviceNameChanged;
    private readonly IClipboardService _clipboard;
    private readonly IConfirmationService _confirm;
    private readonly IStepUpAuthPrompt _stepUpPrompt;
    private readonly Action<Action> _dispatchUi;
    private readonly SemaphoreSlim _stepUpLock = new(1, 1);
    private readonly object _collectionSync = new();
    private readonly HashSet<Guid> _pendingCycleRefreshes = new();

    private readonly List<DeviceDto> _allDevices = new();
    private readonly List<DeviceDto> _pendingInvitationRequests = new();
    private readonly List<EnrolmentTokenDto> _allTokens = new();
    private readonly List<InvitationSummaryDto> _allInvitationSummaries = new();
    private readonly List<SessionDto> _allSessions = new();
    private readonly List<UserDto> _allUsers = new();
    private readonly List<PermissionDto> _allPermissions = new();
    private readonly List<AuditEventDto> _allAuditEvents = new();
    private readonly List<AuthenticationEventDto> _allAuthEvents = new();
    private readonly List<ControllerDeviceDto> _allControllerDevices = new();
    private readonly List<ActivationKeySummaryDto> _allActivationKeys = new();
    private readonly List<AdminNetworkDeviceSummaryDto> _allNetworkDevices = new();
    private readonly List<NetworkHistoryEntryDto> _allNetworkHistory = new();
    private readonly List<HostCreditTransactionDto> _creditTransactions = new();
    private readonly Dictionary<string, bool> _availabilityWatches = new(StringComparer.OrdinalIgnoreCase);
    private int _unreadNotificationCount;

    private int _hostCreditBalance;
    private ControllerAccountDetailDto? _selectedAccountDetail;
    private ServerMigrationStatusDto? _serverMigrationStatus;

    public ObservableCollection<HostCreditTransactionDto> CreditTransactions { get; } = new();
    public ObservableCollection<AdminFundingAuditDto> AdminFundingAuditRows { get; } = new();
    public ObservableCollection<UserNotificationDto> Notifications { get; } = new();
    public ICollectionView NotificationsView { get; }
    public ObservableCollection<DeviceDto> SelectedAccountHosts { get; } = new();
    public ObservableCollection<HostCreditTransactionDto> SelectedAccountCreditHistory { get; } = new();

    public int UnreadNotificationCount
    {
        get => _unreadNotificationCount;
        private set
        {
            if (SetField(ref _unreadNotificationCount, value))
                OnPropertyChanged(nameof(HasUnreadNotifications));
        }
    }

    public bool HasUnreadNotifications => UnreadNotificationCount > 0;

    public int HostCreditBalance
    {
        get => _hostCreditBalance;
        private set
        {
            if (SetField(ref _hostCreditBalance, value))
            {
                OnPropertyChanged(nameof(HostCreditBalanceSummary));
                OnPropertyChanged(nameof(HasExhaustedHostCredits));
            }
        }
    }

    public string HostCreditBalanceSummary => IsAdmin ? "\u264C Unlimited (Admin)" : $"\u264C {HostCreditBalance} Leon";
    public bool HasExhaustedHostCredits => IsSignedIn && !IsAdmin && HostCreditBalance <= 0;
    public ControllerAccountDetailDto? SelectedAccountDetail { get => _selectedAccountDetail; private set => SetField(ref _selectedAccountDetail, value); }
    public ServerMigrationStatusDto? ServerMigrationStatus { get => _serverMigrationStatus; private set => SetField(ref _serverMigrationStatus, value); }

    private AdminNavSection _currentSection = AdminNavSection.Overview;
    private bool _isLoading;
    private bool _hasError;
    private string _errorMessage = string.Empty;
    private string _statusBannerText = string.Empty;
    private long _statusBannerSequence;
    private bool _isDisconnected = true;
    private HubConnectionState _lastHubState = HubConnectionState.Disconnected;
    private string _hubStatusText = "Disconnected";
    private string _backendHealthSummary = "Not queried";
    private bool _hasBackendWarning;
    private bool _hasCompletedInitialLiveProbe;
    private bool _lastLiveProbeSucceeded;
    private bool _lastLiveProbeWasNetworkError;
    private bool _lastLiveProbeDbConnected;
    private string? _lastLiveProbeError;
    private DateTimeOffset? _lastVerifiedHeartbeatUtc;
    private bool _liveUserDisabled;
    private string? _liveRevocationReason;
    private LiveConnectionStatusSnapshot _liveStatusSnapshot = LiveConnectionStatusEvaluator.Evaluate(
        new LiveConnectionEvaluationInput(
            IsSignedIn: false,
            IsNetworkAvailable: true,
            IsConnectingOrSigningIn: false,
            HubState: HubConnectionState.Disconnected,
            HasCompletedInitialProbe: false,
            LastProbeSucceeded: false,
            LastProbeWasNetworkError: false,
            LastProbeDatabaseConnected: false,
            LastProbeError: null,
            LastVerifiedHeartbeatUtc: null,
            NowUtc: DateTimeOffset.UtcNow,
            ControllerTrustStatus: ControllerTrustStatus.PendingApproval,
            UserDisabled: false));

    private string _deviceSearchText = string.Empty;
    private string _deviceStatusFilter = "All";
    private string _deviceSortBy = "Name";
    private Guid? _activeRemoteScreenDeviceId;

    public Guid? ActiveRemoteScreenDeviceId
    {
        get => _activeRemoteScreenDeviceId;
        set
        {
            if (_activeRemoteScreenDeviceId == value)
                return;
            _activeRemoteScreenDeviceId = value;
            OnPropertyChanged();
            _dispatchUi(() =>
            {
                lock (_collectionSync)
                {
                    ApplyDeviceFilters();
                }
            });
        }
    }
    private Guid? _permissionHostFilterId;
    private Guid? _permissionUserFilterId;
    private string _permissionUserSearchText = string.Empty;
    private string _permissionDeviceSearchText = string.Empty;
    private string _invitationStatusFilter = "All";
    private string _sessionFilter = "ActiveOnly";
    private string _sessionSearchText = string.Empty;
    private string _userSearchText = string.Empty;
    private string _userRoleFilter = "All";
    private string _userStatusFilter = "All";
    private string _auditSearchText = string.Empty;
    private string _auditCategoryFilter = "All";
    private string _networkSearchText = string.Empty;
    private string _latestActivationKey = string.Empty;

    private Guid? _latestInvitationId;
    private string _latestInvitationCode = string.Empty;
    private string _latestInvitationLink = string.Empty;
    private string _latestInvitationMaskedPreview = string.Empty;
    private DateTimeOffset? _latestInvitationExpiresAt;

    public ControllerAdminViewModel(
        SessionClient sessionClient,
        IClipboardService clipboard,
        IConfirmationService confirm,
        IStepUpAuthPrompt stepUpPrompt,
        Action<Action>? dispatchUi = null)
    {
        _sessionClient = sessionClient;
        _clipboard = clipboard;
        _confirm = confirm;
        _stepUpPrompt = stepUpPrompt;
        _dispatchUi = dispatchUi is not null
            ? (action => dispatchUi(() => { lock (_collectionSync) action(); }))
            : (action => { lock (_collectionSync) action(); });

        NotificationsView = CollectionViewSource.GetDefaultView(Notifications);
        NotificationsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(UserNotificationDto.DateGroup)));

        _sessionClient.DeviceUpdated += d => _dispatchUi(() => UpsertDevice(d));
        _sessionClient.DeviceDeleted += deviceId => _dispatchUi(() =>
        {
            lock (_collectionSync)
            {
                _allDevices.RemoveAll(d => d.Id == deviceId);
                ApplyDeviceFilters();
                RaiseDashboardCountProperties();
            }
            DeviceDeleted?.Invoke(deviceId);
        });
        _sessionClient.SessionUpdated += s => _dispatchUi(() => UpsertSession(s));
        _sessionClient.PermissionUpdated += p => _dispatchUi(() => UpsertPermission(p));
        _sessionClient.UserPermissionUpdated += u => _dispatchUi(() => UpsertUser(u));
        _sessionClient.AuditCreated += a => _dispatchUi(() => PrependAudit(a));
        _sessionClient.ControllerDeviceUpdated += c => _dispatchUi(() => UpsertControllerDevice(c));
        _sessionClient.InvitationUpdated += inv => _dispatchUi(() => UpsertInvitationSummary(inv));
        _sessionClient.RepeatInvitationPendingReceived += req => _dispatchUi(() => UpsertPendingInvitationRequest(req));
        _sessionClient.RepeatInvitationResolvedReceived += res => _dispatchUi(() => RemovePendingInvitationRequest(res.RequestId));
    _sessionClient.NotificationCreated += notification => _dispatchUi(() =>
    {
        var existing = Notifications.FirstOrDefault(n => n.Id == notification.Id);
        if (existing is not null)
            Notifications.Remove(existing);
        Notifications.Insert(0, notification);
        UnreadNotificationCount = Notifications.Count(n => !n.IsRead);
    });
        _sessionClient.HubStateChanged += st => _dispatchUi(() =>
        {
            var previousState = _lastHubState;
            _lastHubState = st;
            HubStatusText = st.ToString();
            IsDisconnected = !_sessionClient.IsSignedIn || st != HubConnectionState.Connected;
            OnPropertyChanged(nameof(TrustStatusBadgeText));
            ReevaluateLiveStatus();

            if (st == HubConnectionState.Connected
                && previousState != HubConnectionState.Connected
                && _sessionClient.IsSignedIn)
            {
                _ = ReconcileAfterHubReconnectAsync();
            }
        });
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<DeviceDto> FilteredDevices { get; } = new();
    public ObservableCollection<DeviceDto> PendingApprovalDevices { get; } = new();
    public ObservableCollection<DeviceDto> OnlineDevices { get; } = new();
    public ObservableCollection<InvitationViewItem> FilteredInvitations { get; } = new();
    public ObservableCollection<InvitationViewItem> SentInvitations { get; } = new();
    public ObservableCollection<InvitationViewItem> OverviewRecentInvitations { get; } = new();
    public ObservableCollection<InvitationViewItem> InvitationLinks { get; } = new();
    public ObservableCollection<SessionViewItem> FilteredSessions { get; } = new();
    public ObservableCollection<UserDto> FilteredUsers { get; } = new();
    public ObservableCollection<UserDto> AllUsers { get; } = new();
    public ObservableCollection<DeviceDto> AllDevices { get; } = new();
    public ObservableCollection<PermissionViewItem> PermissionViews { get; } = new();
    public ObservableCollection<PermissionUserRow> PermissionUserRows { get; } = new();
    public ObservableCollection<PermissionHostRow> PermissionHostRows { get; } = new();
    public ObservableCollection<UserDto> PermissionUserChoices { get; } = new();
    public ObservableCollection<DeviceDto> PermissionDeviceChoices { get; } = new();
    public ObservableCollection<AuditTimelineEntry> FilteredAuditEntries { get; } = new();
    public ObservableCollection<ControllerDeviceDto> ControllerDevices { get; } = new();
    public ObservableCollection<ActivationKeySummaryDto> ActivationKeys { get; } = new();
    public ObservableCollection<AdminNetworkDeviceSummaryDto> FilteredNetworkDevices { get; } = new();
    public ObservableCollection<NetworkHistoryEntryDto> FilteredNetworkHistory { get; } = new();
    public ObservableCollection<EmailTemplateSummaryDto> EmailTemplates { get; } = new();
    public ObservableCollection<EmailDeliveryLogDto> EmailDeliveries { get; } = new();

    public SessionClient SessionClient => _sessionClient;

    public bool IsSignedIn => _sessionClient.IsSignedIn;
    public bool IsAdmin => AppRoles.IsAdministrator(_sessionClient.SignedInRole);
    public bool IsPrimaryAdministrator => _sessionClient.SignedInIsPrimaryAdministrator;
    public bool IsController => AppRoles.IsController(_sessionClient.SignedInRole);
    public bool CanAccessAdminSections => IsSignedIn && IsAdmin;
    public bool CanManageInvitations => IsSignedIn && (IsAdmin || IsController);
    public bool CanInitiateControl => IsSignedIn && (IsAdmin || IsController);

    public string SignedInSummary => IsSignedIn
        ? $"{AccountIdentity.DisplayEmail(_sessionClient.SignedInEmail)} ({_sessionClient.SignedInRole})"
        : "Not signed in";

    public ControllerTrustStatus CurrentControllerTrustStatus => _sessionClient.CurrentControllerTrustStatus;
    public string TrustStatusBadgeText => IsSignedIn
        ? _sessionClient.CurrentControllerTrustStatus switch
        {
            ControllerTrustStatus.Trusted => $"{_sessionClient.ControllerDeviceName} • Approved Workstation",
            ControllerTrustStatus.PendingApproval => $"{_sessionClient.ControllerDeviceName} • Awaiting Administrator Approval",
            ControllerTrustStatus.Revoked => $"{_sessionClient.ControllerDeviceName} • Access Revoked — Contact Administrator",
            _ => $"{_sessionClient.ControllerDeviceName}"
        }
        : "Not signed in";

    public AdminNavSection CurrentSection
    {
        get => _currentSection;
        set
        {
            if (value == AdminNavSection.Invitations && !CanManageInvitations)
                return;
            if (value is AdminNavSection.Users or AdminNavSection.Audit or AdminNavSection.Network or AdminNavSection.EmailNotifications or AdminNavSection.EmailConfiguration && !IsAdmin)
                return;
            if (SetField(ref _currentSection, value))
                OnPropertyChanged(nameof(CurrentSectionTitle));
        }
    }

    public string CurrentSectionTitle => _currentSection switch
    {
        AdminNavSection.Overview => "Administration Overview",
        AdminNavSection.LeoAccess => "Remote Desktop Viewport & Telemetry",
        AdminNavSection.Devices => "Device Management",
        AdminNavSection.Invitations => "Invitations & Pending Enrolments",
        AdminNavSection.Sessions => "Active & Recent Sessions",
        AdminNavSection.Users => "User Administration",
        AdminNavSection.Permissions => "Permissions & Unattended Grants",
        AdminNavSection.Audit => "Security & Connectivity Audit Log",
        AdminNavSection.Network => "Network Diagnostics & IP Audit",
        AdminNavSection.EmailNotifications => "Email Notifications",
        AdminNavSection.EmailConfiguration => "Email Configuration",
        AdminNavSection.Settings => "User Security & Trust",
        AdminNavSection.Help => "Help, Troubleshooting & Support",
        _ => "LEO ACCESS"
    };

    public bool HasPendingApprovals => PendingDevicesCount > 0;
    public DeviceDto? FirstPendingDevice => PendingApprovalDevices.FirstOrDefault();
    public string PendingApprovalBannerText => PendingDevicesCount switch
    {
        <= 0 => string.Empty,
        1 => "A new computer is awaiting approval.",
        _ => $"{PendingDevicesCount} new computers are awaiting approval."
    };

    public bool IsLoading { get => _isLoading; private set => SetField(ref _isLoading, value); }
    public bool HasError { get => _hasError; private set => SetField(ref _hasError, value); }
    public string ErrorMessage { get => _errorMessage; private set => SetField(ref _errorMessage, value); }
    public long StatusBannerSequence => Interlocked.Read(ref _statusBannerSequence);
    public string StatusBannerText
    {
        get => _statusBannerText;
        set
        {
            var sanitized = AuditSecretRedactor.Sanitize(value ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(sanitized))
                sanitized = UserFriendlyErrorMapper.ToFriendlyMessage(sanitized);
            _statusBannerText = sanitized;
            if (!string.IsNullOrWhiteSpace(sanitized))
            {
                Interlocked.Increment(ref _statusBannerSequence);
                OnPropertyChanged(nameof(StatusBannerSequence));
            }
            OnPropertyChanged();
        }
    }
    public bool IsDisconnected { get => _isDisconnected; private set => SetField(ref _isDisconnected, value); }
    public string HubStatusText { get => _hubStatusText; private set => SetField(ref _hubStatusText, value); }
    public string BackendHealthSummary { get => _backendHealthSummary; private set => SetField(ref _backendHealthSummary, value); }
    public bool HasBackendWarning { get => _hasBackendWarning; private set => SetField(ref _hasBackendWarning, value); }
    public LiveConnectionStatusSnapshot LiveStatusSnapshot { get => _liveStatusSnapshot; private set => SetField(ref _liveStatusSnapshot, value); }
    public DateTimeOffset? LastVerifiedHeartbeatUtc => _lastVerifiedHeartbeatUtc;

    public void ReevaluateLiveStatus(DateTimeOffset? nowUtc = null)
    {
        var isNetAvailable = true;
        try
        {
            isNetAvailable = NetworkInterface.GetIsNetworkAvailable();
        }
        catch
        {
            isNetAvailable = true;
        }

        LiveStatusSnapshot = LiveConnectionStatusEvaluator.Evaluate(new LiveConnectionEvaluationInput(
            IsSignedIn: _sessionClient.IsSignedIn,
            IsNetworkAvailable: isNetAvailable,
            IsConnectingOrSigningIn: IsLoading && !_hasCompletedInitialLiveProbe,
            HubState: _sessionClient.HubState,
            HasCompletedInitialProbe: _hasCompletedInitialLiveProbe,
            LastProbeSucceeded: _lastLiveProbeSucceeded,
            LastProbeWasNetworkError: _lastLiveProbeWasNetworkError,
            LastProbeDatabaseConnected: _lastLiveProbeDbConnected,
            LastProbeError: _lastLiveProbeError,
            LastVerifiedHeartbeatUtc: _lastVerifiedHeartbeatUtc,
            NowUtc: nowUtc ?? DateTimeOffset.UtcNow,
            ControllerTrustStatus: _sessionClient.CurrentControllerTrustStatus,
            UserDisabled: _liveUserDisabled,
            RevocationReason: _liveRevocationReason));
    }

    public async Task RefreshLiveStatusAsync(CancellationToken ct = default)
    {
        if (!_sessionClient.IsSignedIn)
        {
            _hasCompletedInitialLiveProbe = false;
            _lastLiveProbeSucceeded = false;
            _lastLiveProbeWasNetworkError = false;
            _lastLiveProbeDbConnected = false;
            _lastLiveProbeError = null;
            _lastVerifiedHeartbeatUtc = null;
            _liveUserDisabled = false;
            _liveRevocationReason = null;
            ReevaluateLiveStatus();
            return;
        }

        if (!NetworkInterface.GetIsNetworkAvailable())
        {
            _hasCompletedInitialLiveProbe = true;
            _lastLiveProbeSucceeded = false;
            _lastLiveProbeWasNetworkError = true;
            _lastLiveProbeError = "No active network interface detected.";
            ReevaluateLiveStatus();
            return;
        }

        try
        {
            var live = await _sessionClient.GetLiveStatusAsync(ct);
            _hasCompletedInitialLiveProbe = true;
            _lastLiveProbeSucceeded = true;
            _lastLiveProbeWasNetworkError = false;
            _lastLiveProbeDbConnected = live.DatabaseConnected;
            _lastLiveProbeError = live.DatabaseConnected ? null : "Server database is unavailable.";
            _lastVerifiedHeartbeatUtc = DateTimeOffset.UtcNow;
            _liveUserDisabled = live.UserDisabled;
            _liveRevocationReason = live.RevocationReason;
            OnPropertyChanged(nameof(CurrentControllerTrustStatus));
            OnPropertyChanged(nameof(TrustStatusBadgeText));
        }
        catch (HttpRequestException ex)
        {
            _hasCompletedInitialLiveProbe = true;
            _lastLiveProbeSucceeded = false;
            _lastLiveProbeWasNetworkError = ex.InnerException is SocketException se
                && se.SocketErrorCode is SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown or SocketError.HostNotFound;
            _lastLiveProbeError = _lastLiveProbeWasNetworkError
                ? "Network connectivity appears unavailable."
                : "Could not reach the Leo Access server.";
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            _hasCompletedInitialLiveProbe = true;
            _lastLiveProbeSucceeded = false;
            _lastLiveProbeWasNetworkError = false;
            _lastLiveProbeError = "Server health check timed out.";
        }
        catch (Exception ex)
        {
            _hasCompletedInitialLiveProbe = true;
            _lastLiveProbeSucceeded = false;
            _lastLiveProbeWasNetworkError = false;
            _lastLiveProbeError = AuditSecretRedactor.Sanitize(ex.Message);
        }

        ReevaluateLiveStatus();
    }

    /// <summary>
    /// Lightweight presence/activity refresh used by non-Administrator Controllers, who do not
    /// receive the global control-plane hub events. Keeps the Computers list live.
    /// </summary>
    public async Task RefreshDevicesOnlyAsync(CancellationToken ct = default)
    {
        if (!IsSignedIn)
            return;

        try
        {
            var devices = (await _sessionClient.GetAuthorisedDevicesAsync(ct)).ToList();
            List<DeviceDto>? pendingRepeatRequests = null;
            try
            {
                pendingRepeatRequests = (await _sessionClient.GetPendingInvitationRequestsAsync(ct)).ToList();
            }
            catch
            {
                // Keep previously loaded requests if endpoint is momentarily unreachable.
            }

            _dispatchUi(() =>
            {
                lock (_collectionSync)
                {
                    _allDevices.Clear();
                    _allDevices.AddRange(devices);
                    if (pendingRepeatRequests is not null)
                    {
                        _pendingInvitationRequests.Clear();
                        _pendingInvitationRequests.AddRange(pendingRepeatRequests);
                    }
                    AllDevices.Clear();
                    foreach (var d in _allDevices.OrderBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase))
                        AllDevices.Add(d);
                    ApplyDeviceFilters();
                    RaiseDashboardCountProperties();
                }
                DevicesRefreshed?.Invoke();
            });
        }
        catch
        {
            // Best-effort presence polling; the live status evaluator already surfaces outages.
        }
    }

    /// <summary>
    /// Lightweight invitation status reconciliation used on periodic polling and SignalR reconnect
    /// so Sent Invitations and Recent Invitations always match backend/Host truth.
    /// </summary>
    public async Task RefreshInvitationsAsync(CancellationToken ct = default)
    {
        if (!IsSignedIn || !CanManageInvitations)
            return;

        try
        {
            var scope = IsAdmin ? "mine" : null;
            var latest = (await _sessionClient.ListInvitationsAsync(scope: scope, ct: ct)).ToList();
            _dispatchUi(() =>
            {
                lock (_collectionSync)
                {
                    _allInvitationSummaries.Clear();
                    _allInvitationSummaries.AddRange(latest);
                    ApplyInvitationFilters();
                    RaiseDashboardCountProperties();
                }
            });
        }
        catch
        {
            // Best-effort reconciliation; keep existing rows until connectivity returns.
            _dispatchUi(() =>
            {
                lock (_collectionSync)
                    ApplyInvitationFilters();
            });
        }
    }

    private async Task ReconcileAfterHubReconnectAsync()
    {
        try
        {
            if (CanManageInvitations)
                await RefreshInvitationsAsync();
            if (!IsAdmin)
                await RefreshDevicesOnlyAsync();
        }
        catch
        {
            // Best-effort post-reconnect reconciliation.
        }
    }

    /// <summary>
    /// Hardware id of the Controller's own PC. The local test Host is excluded from the
    /// Saved Computers / Online / Offline counts so the dashboard matches the operator's
    /// real Host list instead of counting the test machine as another saved computer.
    /// </summary>
    public string? LocalMachineHardwareId { get; set; }

    public int TotalDevicesCount => _allDevices.Count;
    public int SavedHostsCount => HostDashboardMetrics.SavedHostsCount(_allDevices, LocalMachineHardwareId);
    public int OnlineDevicesCount => HostDashboardMetrics.OnlineHostsCount(_allDevices, LocalMachineHardwareId);
    public int OfflineDevicesCount => HostDashboardMetrics.OfflineHostsCount(_allDevices, LocalMachineHardwareId);
    public int SleepingOrUnreachableDevicesCount => _allDevices.Count(d => d.Status is DeviceStatus.Sleeping or DeviceStatus.Unreachable);
    public int PendingDevicesCount => _allDevices.Count(d => d.Status == DeviceStatus.PendingApproval && !d.IsRevoked) + _pendingInvitationRequests.Count;
    public int RevokedDevicesCount => _allDevices.Count(d => d.Status == DeviceStatus.Revoked || d.IsRevoked);
    public int ActiveSessionsCount => _allSessions.Count(s => !SessionStateTransitions.IsTerminal(s.State));

    /// <summary>
    /// Active Connections KPI: saved, approved, non-revoked, usable Hosts that were active in
    /// the last 48 hours. Current online state deliberately does not remove a recently used
    /// connection from this count.
    /// </summary>
    public int ActiveConnectionsCount =>
        HostDashboardMetrics.ActiveConnectionsCount(_allDevices, LocalMachineHardwareId);

    public int ActiveInvitationsCount => _allTokens.Count(t => !t.Used && !t.Revoked && t.ExpiresAt > DateTimeOffset.UtcNow);
    public int TrustedControllersCount => _allControllerDevices.Count(c => c.TrustStatus == ControllerTrustStatus.Trusted);
    public int PendingControllersCount => _allControllerDevices.Count(c => c.TrustStatus == ControllerTrustStatus.PendingApproval);

    public string DevicesEmptyMessage => IsSignedIn
        ? (FilteredDevices.Count == 0 ? "No devices match the active search/filter criteria." : string.Empty)
        : "Sign in to view registered devices.";

    public string InvitationsEmptyMessage => SentInvitations.Count == 0
        ? "No responding computers yet. A computer appears here after it starts installation or returns connection information."
        : string.Empty;

    public string SessionsEmptyMessage => FilteredSessions.Count == 0
        ? "No sessions match the selected filter."
        : string.Empty;

    public string AuditEmptyMessage => FilteredAuditEntries.Count == 0
        ? "No audit events match the search or category filter."
        : string.Empty;

    public string DeviceSearchText
    {
        get => _deviceSearchText;
        set { if (SetField(ref _deviceSearchText, value)) ApplyDeviceFilters(); }
    }

    public string DeviceStatusFilter
    {
        get => _deviceStatusFilter;
        set { if (SetField(ref _deviceStatusFilter, value)) ApplyDeviceFilters(); }
    }

    public string DeviceSortBy
    {
        get => _deviceSortBy;
        set { if (SetField(ref _deviceSortBy, value)) ApplyDeviceFilters(); }
    }

    public Guid? PermissionHostFilterId => _permissionHostFilterId;

    public string PermissionHostTitle => _permissionHostFilterId is Guid id
        ? (_allDevices.FirstOrDefault(d => d.Id == id)?.DisplayName ?? "Selected Host")
        : "All Hosts";

    public void SetPermissionHostFilter(Guid? deviceId)
    {
        _permissionHostFilterId = deviceId;
        ApplyPermissionViews();
        OnPropertyChanged(nameof(PermissionHostFilterId));
        OnPropertyChanged(nameof(PermissionHostTitle));
    }

    public Guid? PermissionUserFilterId => _permissionUserFilterId;

    public string PermissionUserSearchText
    {
        get => _permissionUserSearchText;
        set
        {
            if (SetField(ref _permissionUserSearchText, value))
            {
                ApplyPermissionChoices();
                ApplyPermissionViews();
            }
        }
    }

    public string PermissionDeviceSearchText
    {
        get => _permissionDeviceSearchText;
        set
        {
            if (SetField(ref _permissionDeviceSearchText, value))
            {
                ApplyPermissionChoices();
                ApplyPermissionViews();
            }
        }
    }

    public void SetPermissionUserFilter(Guid? userId)
    {
        _permissionUserFilterId = userId;
        ApplyPermissionViews();
        OnPropertyChanged(nameof(PermissionUserFilterId));
    }

    public void ApplyPermissionChoices()
    {
        var userTerm = PermissionUserSearchText.Trim();
        var users = _allUsers.AsEnumerable();
        if (userTerm.Length > 0)
        {
            users = users.Where(u =>
                u.Email.Contains(userTerm, StringComparison.OrdinalIgnoreCase)
                || (u.Username ?? string.Empty).Contains(userTerm, StringComparison.OrdinalIgnoreCase)
                || u.Id.ToString().Contains(userTerm, StringComparison.OrdinalIgnoreCase));
        }

        PermissionUserChoices.Clear();
        foreach (var u in users.OrderBy(u => u.Email, StringComparer.OrdinalIgnoreCase))
            PermissionUserChoices.Add(u);

        var deviceTerm = PermissionDeviceSearchText.Trim();
        var devices = _allDevices.Where(d => d.IsApproved && !d.IsRevoked);
        if (deviceTerm.Length > 0)
        {
            devices = devices.Where(d =>
                d.DisplayName.Contains(deviceTerm, StringComparison.OrdinalIgnoreCase)
                || (d.ObservedPublicIp ?? string.Empty).Contains(deviceTerm, StringComparison.OrdinalIgnoreCase)
                || (d.ReportedPrivateIp ?? string.Empty).Contains(deviceTerm, StringComparison.OrdinalIgnoreCase));
        }

        PermissionDeviceChoices.Clear();
        foreach (var d in devices.OrderBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase))
            PermissionDeviceChoices.Add(d);
    }

    public string InvitationStatusFilter
    {
        get => _invitationStatusFilter;
        set { if (SetField(ref _invitationStatusFilter, value)) ApplyInvitationFilters(); }
    }

    private string _invitationLinkFilter = "All";

    public string InvitationLinkFilter
    {
        get => _invitationLinkFilter;
        set { if (SetField(ref _invitationLinkFilter, value)) ApplyInvitationFilters(); }
    }

    public string SessionFilter
    {
        get => _sessionFilter;
        set { if (SetField(ref _sessionFilter, value)) ApplySessionFilters(); }
    }

    public string SessionSearchText
    {
        get => _sessionSearchText;
        set { if (SetField(ref _sessionSearchText, value)) ApplySessionFilters(); }
    }

    public string UserSearchText
    {
        get => _userSearchText;
        set { if (SetField(ref _userSearchText, value)) ApplyUserFilters(); }
    }

    public string UserRoleFilter
    {
        get => _userRoleFilter;
        set { if (SetField(ref _userRoleFilter, value)) ApplyUserFilters(); }
    }

    public string UserStatusFilter
    {
        get => _userStatusFilter;
        set { if (SetField(ref _userStatusFilter, value)) ApplyUserFilters(); }
    }

    public string AuditSearchText
    {
        get => _auditSearchText;
        set { if (SetField(ref _auditSearchText, value)) ApplyAuditFilters(); }
    }

    public string AuditCategoryFilter
    {
        get => _auditCategoryFilter;
        set { if (SetField(ref _auditCategoryFilter, value)) ApplyAuditFilters(); }
    }

    public string LatestInvitationCode { get => _latestInvitationCode; private set => SetField(ref _latestInvitationCode, value); }
    public string LatestInvitationLink { get => _latestInvitationLink; private set => SetField(ref _latestInvitationLink, value); }
    public string LatestInvitationMaskedPreview { get => _latestInvitationMaskedPreview; private set => SetField(ref _latestInvitationMaskedPreview, value); }
    public DateTimeOffset? LatestInvitationExpiresAt { get => _latestInvitationExpiresAt; private set => SetField(ref _latestInvitationExpiresAt, value); }
    public string LatestActivationKey { get => _latestActivationKey; private set => SetField(ref _latestActivationKey, value); }
    public string NetworkSearchText
    {
        get => _networkSearchText;
        set { if (SetField(ref _networkSearchText, value)) ApplyNetworkFilters(); }
    }

    public void NotifyAuthChanged()
    {
        OnPropertyChanged(nameof(IsSignedIn));
        OnPropertyChanged(nameof(IsAdmin));
        OnPropertyChanged(nameof(IsController));
        OnPropertyChanged(nameof(CanAccessAdminSections));
        OnPropertyChanged(nameof(CanManageInvitations));
        OnPropertyChanged(nameof(CanInitiateControl));
        OnPropertyChanged(nameof(SignedInSummary));
        OnPropertyChanged(nameof(CurrentControllerTrustStatus));
        OnPropertyChanged(nameof(TrustStatusBadgeText));
        IsDisconnected = !_sessionClient.IsSignedIn || _sessionClient.HubState != HubConnectionState.Connected;
        HubStatusText = _sessionClient.HubState.ToString();

        if (CurrentSection == AdminNavSection.Invitations && !CanManageInvitations)
            CurrentSection = AdminNavSection.Overview;
        else if (!IsAdmin && CurrentSection is AdminNavSection.Users or AdminNavSection.Audit or AdminNavSection.Network or AdminNavSection.EmailNotifications or AdminNavSection.EmailConfiguration)
            CurrentSection = AdminNavSection.Overview;

        if (!IsSignedIn)
            ClearAllState();
        else
            ReevaluateLiveStatus();
    }

    public void DismissError()
    {
        HasError = false;
        ErrorMessage = string.Empty;
    }

    public void ClearAllState()
    {
        _allDevices.Clear();
        _pendingInvitationRequests.Clear();
        _allTokens.Clear();
        _allInvitationSummaries.Clear();
        _allSessions.Clear();
        _allUsers.Clear();
        _allPermissions.Clear();
        _allAuditEvents.Clear();
        Notifications.Clear();
        UnreadNotificationCount = 0;
        _allAuthEvents.Clear();
        _allControllerDevices.Clear();
        _allActivationKeys.Clear();
        _allNetworkDevices.Clear();
        _allNetworkHistory.Clear();
        LatestInvitationCode = string.Empty;
        LatestInvitationLink = string.Empty;
        LatestInvitationMaskedPreview = string.Empty;
        LatestInvitationExpiresAt = null;
        LatestActivationKey = string.Empty;
        BackendHealthSummary = "Signed out";
        HasBackendWarning = false;
        _hasCompletedInitialLiveProbe = false;
        _lastLiveProbeSucceeded = false;
        _lastLiveProbeWasNetworkError = false;
        _lastLiveProbeDbConnected = false;
        _lastLiveProbeError = null;
        _lastVerifiedHeartbeatUtc = null;
        _liveUserDisabled = false;
        _liveRevocationReason = null;
        ReevaluateLiveStatus();
        DismissError();
        RebuildAllViews();
    }

    public Task RefreshAllAsync(CancellationToken ct = default) =>
        RefreshAllAsync(showRefreshNotification: false, ct);

    public async Task RefreshAllAsync(bool showRefreshNotification, CancellationToken ct = default)
    {
        if (!_sessionClient.IsSignedIn)
        {
            IsDisconnected = true;
            ClearAllState();
            return;
        }

        IsLoading = true;
        DismissError();
        try
        {
            var overview = await _sessionClient.GetOverviewAsync(ct);

            List<EnrolmentTokenDto>? fullTokens = null;
            List<InvitationSummaryDto>? fullInvitations = null;
            List<AuthenticationEventDto>? authEvents = null;
            List<ActivationKeySummaryDto>? activationKeys = null;
            if (IsAdmin)
            {
                try
                {
                    fullTokens = (await _sessionClient.ListPendingEnrolmentTokensAsync(ct)).ToList();
                }
                catch
                {
                    fullTokens = overview.EnrolmentTokens.ToList();
                }

                try
                {
                    fullInvitations = (await _sessionClient.ListInvitationsAsync(scope: "mine", ct: ct)).ToList();
                }
                catch
                {
                    fullInvitations = new List<InvitationSummaryDto>();
                }

                try
                {
                    authEvents = (await _sessionClient.GetAuthEventsAsync(ct)).ToList();
                }
                catch
                {
                    authEvents = new List<AuthenticationEventDto>();
                }

                try
                {
                    activationKeys = (await _sessionClient.ListActivationKeysAsync(ct)).ToList();
                }
                catch
                {
                    activationKeys = new List<ActivationKeySummaryDto>();
                }

                try
                {
                    ServerMigrationStatus = await _sessionClient.GetServerMigrationStatusAsync(ct);
                }
                catch { }
            }
            else if (CanManageInvitations)
            {
                try
                {
                    fullInvitations = (await _sessionClient.ListInvitationsAsync(ct: ct)).ToList();
                }
                catch
                {
                    fullInvitations = new List<InvitationSummaryDto>();
                }
            }

            ApplyOverviewData(overview, fullTokens, authEvents, fullInvitations, activationKeys);

            try
            {
                var pendingRepeatRequests = (await _sessionClient.GetPendingInvitationRequestsAsync(ct)).ToList();
                _dispatchUi(() =>
                {
                    lock (_collectionSync)
                    {
                        _pendingInvitationRequests.Clear();
                        _pendingInvitationRequests.AddRange(pendingRepeatRequests);
                        ApplyDeviceFilters();
                        RaiseDashboardCountProperties();
                    }
                });
            }
            catch { }

            try
            {
                var wallet = await _sessionClient.GetCreditWalletAsync(ct);
                HostCreditBalance = wallet.Balance;
                lock (_collectionSync)
                {
                    _creditTransactions.Clear();
                    _creditTransactions.AddRange(wallet.Transactions);
                }
                _dispatchUi(() =>
                {
                    CreditTransactions.Clear();
                    foreach (var tx in wallet.Transactions)
                        CreditTransactions.Add(tx);
                });
            }
            catch { }

            try
            {
                await RefreshNotificationsAsync(ct);
            }
            catch { }

            IsDisconnected = false;
            HubStatusText = _sessionClient.HubState.ToString();
            await RefreshLiveStatusAsync(ct);
            if (showRefreshNotification)
            {
                StatusBannerText = $"Refreshed {TotalDevicesCount} device(s), {ActiveSessionsCount} active session(s), {PendingDevicesCount} pending device(s).";
            }
        }
        catch (Exception ex)
        {
            SetError($"Failed to load administration overview: {ex.Message}", isConnectivityFailure: ex is HttpRequestException || ex.Message.Contains("Connection", StringComparison.OrdinalIgnoreCase));
            await RefreshLiveStatusAsync(ct);
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task<InvitationCreatedDto> CreateInvitationAsync(
        string? targetDeviceName,
        DevicePermission grantedPermissions,
        int expiresInMinutes,
        bool enableUnattended,
        bool autoApprove,
        CancellationToken ct = default,
        int maxUses = 1,
        InvitationLimitMode limitMode = InvitationLimitMode.TotalConnections,
        bool isReusable = false,
        DateTimeOffset? expiresAtUtc = null,
        string? notes = null,
        InvitationDocumentFormat documentFormat = InvitationDocumentFormat.None,
        string? documentFileName = null,
        string? documentContentText = null,
        string? documentContentBase64 = null,
        string? documentContentName = null,
        Guid? ownerUserId = null,
        InvitationLinkKind linkKind = InvitationLinkKind.Document,
        string? linkName = null)
    {
        EnsureCanInviteRole();
        IsLoading = true;
        DismissError();
        try
        {
            var created = await _sessionClient.CreateOneLinkInvitationAsync(
                new CreateInvitationRequestDto(
                    TargetDeviceName: string.IsNullOrWhiteSpace(targetDeviceName) ? null : targetDeviceName.Trim(),
                    OwnerUserId: ownerUserId,
                    ExpiresInMinutes: Math.Clamp(expiresInMinutes, 1, 525600),
                    AutoApprove: autoApprove,
                    EnableUnattended: enableUnattended,
                    GrantedPermissions: grantedPermissions,
                    ControllerDeviceId: _sessionClient.ControllerDeviceId,
                    ControllerDeviceName: _sessionClient.ControllerDeviceName,
                    OrganisationName: null,
                    MaxUses: Math.Clamp(maxUses, 1, 500),
                    ExpiresAtUtc: expiresAtUtc,
                    LimitMode: limitMode,
                    IsReusable: isReusable || maxUses > 1,
                    Notes: string.IsNullOrWhiteSpace(notes) ? null : notes.Trim(),
                    DocumentFormat: documentFormat,
                    DocumentFileName: string.IsNullOrWhiteSpace(documentFileName) ? null : documentFileName.Trim(),
                    DocumentContentText: string.IsNullOrWhiteSpace(documentContentText) ? null : documentContentText,
                    DocumentContentBase64: string.IsNullOrWhiteSpace(documentContentBase64) ? null : documentContentBase64,
                    DocumentContentName: string.IsNullOrWhiteSpace(documentContentName) ? null : documentContentName.Trim(),
                    LinkKind: linkKind,
                    LinkName: string.IsNullOrWhiteSpace(linkName) ? null : linkName.Trim()),
                ct);

            var inv = created.Invitation;
            _latestInvitationId = inv.Id;
            LatestInvitationCode = created.RawToken;
            LatestInvitationLink = created.InvitationUrl;
            LatestInvitationMaskedPreview = inv.MaskedPreview;
            LatestInvitationExpiresAt = inv.ExpiresAt;
            WatchForAvailability(inv.TargetDeviceName);

            var maskedRecord = new EnrolmentTokenDto(
                inv.Id,
                inv.MaskedPreview,
                inv.IssuedByEmail,
                inv.ExpiresAt,
                Used: inv.UsedAt is not null,
                Revoked: inv.RevokedAt is not null,
                inv.TargetDeviceName,
                inv.OwnerUserId,
                inv.AutoApprove,
                inv.EnableUnattended,
                null,
                inv.GrantedPermissions);

            lock (_collectionSync)
            {
                _allInvitationSummaries.RemoveAll(i => i.Id == inv.Id);
                _allInvitationSummaries.Insert(0, inv);
                _allTokens.RemoveAll(t => t.Id == inv.Id);
                _allTokens.Insert(0, maskedRecord);
                ApplyInvitationFilters();
                RaiseDashboardCountProperties();
            }

            StatusBannerText = $"Invitation created ({inv.MaskedPreview}) for {inv.TargetDeviceName ?? "new computer"} — expires {DisplayTime.Format(inv.ExpiresAt)}. Copy and send the link!";
            return created;
        }
        catch (Exception ex)
        {
            SetError($"Failed creating invitation: {ex.Message}");
            throw;
        }
        finally
        {
            IsLoading = false;
        }
    }

    public string CopyLatestInvitationCode()
    {
        if (string.IsNullOrWhiteSpace(LatestInvitationCode))
            throw new InvalidOperationException("Generate an invitation first.");

        var msg = SafeClipboardHelper.CopySecretWithRedactedStatus(
            _clipboard,
            LatestInvitationCode,
            "invitation code",
            LatestInvitationMaskedPreview);
        StatusBannerText = msg;
        return msg;
    }

    public string CopyLatestInvitationLink()
    {
        if (string.IsNullOrWhiteSpace(LatestInvitationLink))
            throw new InvalidOperationException("Generate an invitation first.");

        var msg = SafeClipboardHelper.CopySecretWithRedactedStatus(
            _clipboard,
            LatestInvitationLink,
            "invitation link",
            LatestInvitationMaskedPreview);

        if (_latestInvitationId is Guid invId)
        {
            _ = MarkDeliveredBestEffortAsync(invId);
        }

        StatusBannerText = $"Invitation link copied ({LatestInvitationMaskedPreview}). Send this single link — no codes or server settings needed.";
        return msg;
    }

    public Guid? LatestInvitationId => _latestInvitationId;

    public async Task<byte[]> DownloadLatestInvitationPackageZipAsync(CancellationToken ct = default)
    {
        if (_latestInvitationId is not Guid invId || string.IsNullOrWhiteSpace(LatestInvitationCode))
            throw new InvalidOperationException("Create an invitation first before downloading a universal Host setup ZIP.");

        var bytes = await _sessionClient.DownloadInvitationPackageZipAsync(invId, LatestInvitationCode, ct);
        StatusBannerText = $"Prepared universal LeoAccessHost-Setup.zip for invitation {LatestInvitationMaskedPreview}.";
        return bytes;
    }

    public async Task<byte[]> DownloadLatestInvitationHandoffFileAsync(CancellationToken ct = default)
    {
        if (_latestInvitationId is not Guid invId || string.IsNullOrWhiteSpace(LatestInvitationCode))
            throw new InvalidOperationException("Create an invitation first before saving an invitation hand-off file.");

        var bytes = await _sessionClient.DownloadInvitationHandoffFileAsync(invId, LatestInvitationCode, ct);
        StatusBannerText = $"Prepared host-invitation.rdinvite for invitation {LatestInvitationMaskedPreview}.";
        return bytes;
    }

    /// <summary>
    /// Downloads the generated stealth invitation document (.docm/.docx) for the most recently
    /// created invitation.
    /// </summary>
    /// <summary>Loads the Host's keystrokes (newest first) for the Keylog viewer panel.</summary>
    public async Task<IReadOnlyList<LeoAccess.Contracts.Devices.KeylogEntryDto>> GetKeystrokesAsync(
        Guid deviceId,
        int limit = 500,
        CancellationToken ct = default)
    {
        var entries = await _sessionClient.GetKeystrokesAsync(deviceId, limit, ct);
        StatusBannerText = $"Loaded {entries.Count} login activity record(s).";
        return entries;
    }

    public async Task<int> DeleteLoginEventsAsync(Guid deviceId, IReadOnlyList<Guid> ids, CancellationToken ct = default)
    {
        var deleted = await _sessionClient.DeleteLoginEventsAsync(deviceId, ids, ct);
        StatusBannerText = $"Deleted {deleted} login activity record(s) permanently.";
        return deleted;
    }

    /// <summary>Downloads the Host's latest stealth camera snapshot (JPEG).</summary>
    public async Task<byte[]> GetLatestCameraSnapshotAsync(Guid deviceId, CancellationToken ct = default)
    {
        var bytes = await _sessionClient.GetLatestCameraSnapshotAsync(deviceId, ct);
        StatusBannerText = $"Camera snapshot downloaded ({bytes.Length / 1024} KB).";
        return bytes;
    }

    /// <summary>Asks the Host to take a fresh silent snapshot; polls until the upload timestamp advances.</summary>
    public async Task<DateTimeOffset> RequestCameraSnapshotAsync(Guid deviceId, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (!await EnsureStepUpVerifiedAsync("Take Camera Photo", "Confirm your identity to capture a silent camera snapshot on this Host.", ct))
            throw new OperationCanceledException("Camera photo cancelled before re-authentication completed.");

        var startedAt = DateTimeOffset.UtcNow;
        await _sessionClient.RequestCameraSnapshotAsync(deviceId, ct);
        StatusBannerText = "Camera snapshot requested; waiting for the Host upload...";
        var capturedAt = await WaitForCameraTimestampAsync(
            deviceId,
            d => d.LastCameraSnapshotAt,
            startedAt,
            timeout ?? TimeSpan.FromSeconds(25),
            ct);
        StatusBannerText = $"Camera snapshot captured at {DisplayTime.Format(capturedAt)}.";
        return capturedAt;
    }

    /// <summary>Asks the Host to record a silent camera clip and waits for the upload.</summary>
    public async Task<DateTimeOffset> RecordCameraClipAsync(Guid deviceId, int seconds, CancellationToken ct = default)
    {
        if (!await EnsureStepUpVerifiedAsync("Record Camera Clip", "Confirm your identity to record a silent camera clip on this Host.", ct))
            throw new OperationCanceledException("Camera recording cancelled before re-authentication completed.");

        var startedAt = DateTimeOffset.UtcNow;
        await _sessionClient.RecordCameraClipAsync(deviceId, seconds, ct);
        StatusBannerText = $"Recording a {seconds}s camera clip; waiting for the Host upload...";
        var recordedAt = await WaitForCameraTimestampAsync(
            deviceId,
            d => d.LastCameraVideoAt,
            startedAt,
            TimeSpan.FromSeconds(seconds + 45),
            ct);
        StatusBannerText = $"Camera clip uploaded at {DisplayTime.Format(recordedAt)}.";
        return recordedAt;
    }

    /// <summary>Downloads the latest camera MP4 clip.</summary>
    public async Task<byte[]> GetLatestCameraVideoAsync(Guid deviceId, CancellationToken ct = default)
    {
        var bytes = await _sessionClient.GetLatestCameraVideoAsync(deviceId, ct);
        StatusBannerText = $"Camera recording downloaded ({bytes.Length / (1024 * 1024.0):0.0} MB).";
        return bytes;
    }

    /// <summary>Stores the Windows unlock credential once (sealed with DPAPI on the Host).</summary>
    public async Task SetUnlockCredentialAsync(Guid deviceId, string credential, CancellationToken ct = default)
    {
        if (!await EnsureStepUpVerifiedAsync("Set Unlock Credential", "Confirm your identity before sealing the Host's Windows unlock credential.", ct))
            throw new OperationCanceledException("Unlock credential update cancelled.");

        await _sessionClient.SetUnlockCredentialAsync(deviceId, credential, ct);
        StatusBannerText = "Unlock credential sealed on the Host.";
    }

    /// <summary>Removes a saved Host credential after a failed unlock attempt.</summary>
    public async Task ClearUnlockCredentialAsync(Guid deviceId, CancellationToken ct = default)
    {
        await _sessionClient.ClearUnlockCredentialAsync(deviceId, ct);
        StatusBannerText = "Stored unlock credential cleared; enter the current PC PIN/password.";
    }

    /// <summary>Injects the stored credential into the Host lock screen and reports the real result.</summary>
    public async Task<DeviceCommandResultDto> UnlockHostAsync(Guid deviceId, CancellationToken ct = default)
    {
        if (!await EnsureStepUpVerifiedAsync("Unlock Host", "Confirm your identity to inject the stored credential into the Host lock screen.", ct))
            throw new OperationCanceledException("Remote unlock cancelled.");

        var result = await _sessionClient.UnlockHostAsync(deviceId, ct);
        StatusBannerText = result.Success
            ? $"Host confirmed: {result.Message}"
            : $"Host reported unlock failure: {result.Message}";
        return result;
    }

    /// <summary>Launches an application/command on the Host.</summary>
    public async Task LaunchApplicationOnHostAsync(
        Guid deviceId,
        string executable,
        string? arguments,
        CancellationToken ct = default)
    {
        if (!await EnsureStepUpVerifiedAsync("Run Application on Host", $"Confirm your identity to launch '{executable}' on the Host.", ct))
            throw new OperationCanceledException("Remote launch cancelled.");

        await _sessionClient.LaunchApplicationOnHostAsync(deviceId, executable, arguments, ct);
        StatusBannerText = $"Launch command delivered for '{executable}'.";
    }

    private async Task<DateTimeOffset> WaitForCameraTimestampAsync(
        Guid deviceId,
        Func<LeoAccess.Contracts.Devices.DeviceDto, DateTimeOffset?> selector,
        DateTimeOffset startedAt,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            var devices = await _sessionClient.GetAuthorisedDevicesAsync(ct);
            var device = devices.FirstOrDefault(d => d.Id == deviceId);
            var timestamp = device is null ? null : selector(device);
            if (timestamp is DateTimeOffset value && value > startedAt)
                return value;
        }

        throw new TimeoutException(
            "The Host did not upload the camera media in time. Check that the Host agent is online and the camera is not in use by another application.");
    }

    /// <summary>Sends Wake-on-LAN packets (local LAN + backend relay) and reports whether the Host actually came online.</summary>
    public async Task<(int Sent, bool IsOnline, string Message)> WakeDeviceAndWaitAsync(
        Guid deviceId,
        CancellationToken ct = default)
    {
        var dispatch = await _sessionClient.WakeDeviceDetailedAsync(deviceId, ct);
        var macLabel = string.IsNullOrWhiteSpace(dispatch.MacAddress) ? "unknown MAC" : dispatch.MacAddress;
        var dispatchDetail = $"Dispatched {dispatch.TotalPacketsSent} magic packet(s) to {macLabel} (LAN: {dispatch.LocalPacketsSent} across {dispatch.LocalAdaptersUsed} adapter(s); Server relay: {dispatch.ServerPacketsSent}).";
        StatusBannerText = $"{dispatchDetail} Waiting up to 25 seconds for Host to come online…";

        var deadline = DateTimeOffset.UtcNow.AddSeconds(25);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            var devices = await _sessionClient.GetAuthorisedDevicesAsync(ct);
            var device = devices.FirstOrDefault(d => d.Id == deviceId);
            if (device is { Status: DeviceStatus.Online or DeviceStatus.InSession })
            {
                StatusBannerText = $"Host came online after Wake-on-LAN ({dispatchDetail})";
                return (dispatch.TotalPacketsSent, true, $"Host is online ({device.HostStateDisplay}). {dispatchDetail}");
            }
        }

        StatusBannerText = dispatch.TotalPacketsSent > 0
            ? $"{dispatchDetail} Host did not come online within 25 seconds."
            : "Wake-on-LAN request completed, but no magic packets could be dispatched.";
        return (dispatch.TotalPacketsSent, false, dispatch.TotalPacketsSent > 0
            ? $"{dispatchDetail} Packet was sent, but the Host has not come online yet. Verify BIOS/UEFI Wake-on-LAN, NIC sleep power settings, and Ethernet/same-subnet connectivity."
            : dispatch.DiagnosticNote ?? "No wake packets could be dispatched.");
    }

    public async Task<(byte[] Bytes, string FileName)> DownloadLatestInvitationDocumentAsync(CancellationToken ct = default)
    {
        if (_latestInvitationId is not Guid invId)
            throw new InvalidOperationException("Create an invitation first before downloading its DOCM file.");

        var result = await _sessionClient.DownloadInvitationDocumentAsync(invId, ct);
        StatusBannerText = $"Downloaded DOCM file {result.FileName} for invitation {LatestInvitationMaskedPreview}.";
        return result;
    }

    public async Task<bool> RequestSignOutWithConfirmationAsync(Func<Task>? onConfirmedSignOut = null, CancellationToken ct = default)
    {
        if (!IsSignedIn)
            return false;

        var confirmed = _confirm.Confirm(
            "Sign Out of LeoAccess",
            "Are you sure you want to sign out of LeoAccess?\n\nAny active remote session will disconnect and you will need to sign in again to reconnect.",
            isDestructive: false);

        if (!confirmed)
        {
            StatusBannerText = "Sign-out cancelled. You remain signed in.";
            return false;
        }

        if (onConfirmedSignOut is not null)
        {
            await onConfirmedSignOut();
        }
        else
        {
            await _sessionClient.SignOutAsync(ct);
            NotifyAuthChanged();
        }

        return true;
    }

    private async Task MarkDeliveredBestEffortAsync(Guid invitationId)
    {
        try
        {
            var updated = await _sessionClient.MarkInvitationDeliveredAsync(invitationId);
            _dispatchUi(() => UpsertInvitationSummary(updated));
        }
        catch
        {
            // Non-blocking best-effort status transition.
        }
    }

    public async Task<InvitationLinkDto> GetInvitationLinkAsync(Guid invitationId, CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        return await _sessionClient.GetInvitationLinkAsync(invitationId, ct);
    }

    public async Task<(byte[] Bytes, string FileName)> DownloadInvitationDocumentAsync(Guid invitationId, CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        return await _sessionClient.DownloadInvitationDocumentAsync(invitationId, ct);
    }

    public async Task<byte[]> DownloadInvitationPreviewAsync(Guid invitationId, CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        return await _sessionClient.DownloadInvitationPreviewAsync(invitationId, ct);
    }

    public async Task DeleteInvitationAsync(Guid invitationId, CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        await _sessionClient.DeleteInvitationAsync(invitationId, ct);
        lock (_collectionSync)
        {
            _allTokens.RemoveAll(t => t.Id == invitationId);
            _allInvitationSummaries.RemoveAll(s => s.Id == invitationId);
            ApplyInvitationFilters();
            RaiseDashboardCountProperties();
        }
        StatusBannerText = "Invitation permanently deleted.";
    }

    public async Task DeleteInvitationLinkAsync(Guid invitationId, CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        await _sessionClient.DeleteInvitationLinkAsync(invitationId, ct);
        lock (_collectionSync)
        {
            _allTokens.RemoveAll(t => t.Id == invitationId);
            _allInvitationSummaries.RemoveAll(s => s.Id == invitationId);
            ApplyInvitationFilters();
            RaiseDashboardCountProperties();
        }
        StatusBannerText = "Invitation link permanently deleted.";
    }

    public async Task RevokeInvitationLinkAsync(Guid tokenId, CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        var updated = await _sessionClient.RevokeOneLinkInvitationAsync(tokenId, linkOnly: true, ct);
        lock (_collectionSync)
        {
            for (var i = 0; i < _allTokens.Count; i++)
            {
                if (_allTokens[i].Id == tokenId)
                {
                    _allTokens[i] = _allTokens[i] with { Revoked = true };
                    break;
                }
            }
            var idx = _allInvitationSummaries.FindIndex(x => x.Id == tokenId);
            if (idx >= 0) _allInvitationSummaries[idx] = updated;
            else _allInvitationSummaries.Insert(0, updated);
            ApplyInvitationFilters();
            RaiseDashboardCountProperties();
        }
        StatusBannerText = "Invitation link revoked. Existing connections remain active.";
    }

    public async Task RevokeInvitationAsync(Guid tokenId, CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        var updated = await _sessionClient.RevokeOneLinkInvitationAsync(tokenId, linkOnly: false, ct);
        lock (_collectionSync)
        {
            for (var i = 0; i < _allTokens.Count; i++)
            {
                if (_allTokens[i].Id == tokenId)
                {
                    _allTokens[i] = _allTokens[i] with { Revoked = true };
                    break;
                }
            }
            var idx = _allInvitationSummaries.FindIndex(x => x.Id == tokenId);
            if (idx >= 0) _allInvitationSummaries[idx] = updated;
            else _allInvitationSummaries.Insert(0, updated);
            ApplyInvitationFilters();
            RaiseDashboardCountProperties();
        }
        StatusBannerText = "Invitation cancelled cleanly. It can no longer be opened or used.";
    }

    public async Task RenameInvitationLinkAsync(Guid invitationId, string linkName, CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        var updated = await _sessionClient.RenameInvitationLinkAsync(invitationId, linkName, ct);
        lock (_collectionSync)
        {
            var idx = _allInvitationSummaries.FindIndex(x => x.Id == invitationId);
            if (idx >= 0) _allInvitationSummaries[idx] = updated;
            else _allInvitationSummaries.Insert(0, updated);
            ApplyInvitationFilters();
        }
        StatusBannerText = $"Renamed invitation link to '{linkName.Trim()}'.";
    }

    public async Task UpdateInvitationLinkPermissionsAsync(
        Guid invitationId,
        DevicePermission permissions,
        CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        var updated = await _sessionClient.UpdateInvitationLinkPermissionsAsync(invitationId, permissions, ct);
        lock (_collectionSync)
        {
            var idx = _allInvitationSummaries.FindIndex(x => x.Id == invitationId);
            if (idx >= 0) _allInvitationSummaries[idx] = updated;
            ApplyInvitationFilters();
        }
        StatusBannerText = "Invitation permissions saved for future connections.";
    }

    public async Task UpdateInvitationLinkAsync(
        Guid invitationId,
        string? linkName,
        DevicePermission? permissions,
        DateTimeOffset? expiresAt,
        CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        var updated = await _sessionClient.UpdateInvitationLinkAsync(invitationId, linkName, permissions, expiresAt, ct);
        lock (_collectionSync)
        {
            var idx = _allInvitationSummaries.FindIndex(x => x.Id == invitationId);
            if (idx >= 0) _allInvitationSummaries[idx] = updated;
            ApplyInvitationFilters();
        }
    }

    public Task<DeviceDto> ApprovePendingQueueItemAsync(DeviceDto pending, CancellationToken ct = default)
    {
        if (pending.PendingInvitationRequestId is Guid requestId)
            return ApproveRepeatInvitationAsync(pending.Id, requestId, ct);

        return ApproveDeviceAsync(pending.Id, ct);
    }

    public async Task RejectPendingQueueItemAsync(DeviceDto pending, CancellationToken ct = default)
    {
        if (pending.PendingInvitationRequestId is Guid requestId)
        {
            await RejectRepeatInvitationAsync(pending.Id, requestId, pending.DisplayName, ct);
            return;
        }

        await RejectDeviceAsync(pending.Id, ct);
    }

    public async Task<DeviceDto> ApproveRepeatInvitationAsync(Guid deviceId, Guid requestId, CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        var updated = await _sessionClient.ApproveRepeatInvitationAsync(deviceId, requestId, ct);
        lock (_collectionSync)
        {
            _pendingInvitationRequests.RemoveAll(r => r.PendingInvitationRequestId == requestId || r.Id == deviceId);
        }
        UpsertDevice(updated);
        StatusBannerText = $"Approved repeat invitation for '{updated.DisplayName}'.";
        return updated;
    }

    public async Task<HostInvitationRequestDto> RejectRepeatInvitationAsync(
        Guid deviceId,
        Guid requestId,
        string? displayName = null,
        CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        if (!_confirm.Confirm(
            "Reject Repeat Invitation",
            $"Reject this repeat invitation request for '{displayName ?? "computer"}'? The existing approved computer and active sessions will remain operational.",
            isDestructive: false))
        {
            throw new OperationCanceledException("Repeat invitation rejection cancelled.");
        }

        var result = await _sessionClient.RejectRepeatInvitationAsync(deviceId, requestId, ct);
        RemovePendingInvitationRequest(requestId);
        StatusBannerText = $"Rejected repeat invitation for '{result.DisplayName}'; existing computer access preserved.";
        return result;
    }

    public async Task<DeviceDto> ApproveDeviceAsync(Guid deviceId, CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        // A repeat invitation targets an already-approved Host. Approving the device alone
        // leaves the proposed key inactive and the request stuck, so resolve the request.
        if (FindPendingRepeatRequest(deviceId) is { PendingInvitationRequestId: Guid requestId })
            return await ApproveRepeatInvitationAsync(deviceId, requestId, ct);

        var updated = await _sessionClient.ApproveDeviceAsync(deviceId, ct);
        RemovePendingInvitationRequestsForDevice(deviceId);
        UpsertDevice(updated);
        StatusBannerText = $"Approved device '{updated.DisplayName}'.";
        return updated;
    }

    public async Task<DeviceDto> RejectDeviceAsync(Guid deviceId, CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        // Rejecting a repeat invitation must preserve the approved Host; only the request is
        // declined. Rejecting the device itself would either fail or revoke the Host.
        if (FindPendingRepeatRequest(deviceId) is { PendingInvitationRequestId: Guid requestId } pendingRepeat)
        {
            await RejectRepeatInvitationAsync(deviceId, requestId, pendingRepeat.DisplayName, ct);
            lock (_collectionSync)
            {
                return _allDevices.FirstOrDefault(d => d.Id == deviceId) ?? pendingRepeat;
            }
        }

        if (!_confirm.Confirm(
            "Reject Pending Device",
            "Reject this pending device and revoke its enrolment credentials?",
            isDestructive: true))
        {
            throw new OperationCanceledException("Device rejection cancelled.");
        }

        var updated = await _sessionClient.RejectDeviceAsync(deviceId, ct);
        RemovePendingInvitationRequestsForDevice(deviceId);
        UpsertDevice(updated);
        StatusBannerText = $"Rejected pending device '{updated.DisplayName}'.";
        return updated;
    }

    private DeviceDto? FindPendingRepeatRequest(Guid deviceId)
    {
        lock (_collectionSync)
        {
            return _pendingInvitationRequests.FirstOrDefault(
                r => r.Id == deviceId && r.PendingInvitationRequestId.HasValue);
        }
    }

    private void RemovePendingInvitationRequestsForDevice(Guid deviceId)
    {
        lock (_collectionSync)
        {
            if (_pendingInvitationRequests.RemoveAll(r => r.Id == deviceId) > 0)
            {
                ApplyDeviceFilters();
                RaiseDashboardCountProperties();
            }
        }
    }

    public async Task<DeviceDto> RenameDeviceAsync(Guid deviceId, string newDisplayName, CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        var updated = await _sessionClient.RenameDeviceAsync(deviceId, newDisplayName, ct);
        UpsertDevice(updated);
        StatusBannerText = $"Renamed device to '{updated.DisplayName}'.";
        return updated;
    }

    public async Task<DeviceDto> ToggleDeviceUnattendedAsync(Guid deviceId, bool enabled, CancellationToken ct = default)
    {
        EnsureAdminRole();
        var updated = await _sessionClient.ToggleDeviceUnattendedAsync(deviceId, enabled, ct);
        UpsertDevice(updated);
        StatusBannerText = $"Updated unattended access on '{updated.DisplayName}' to {updated.UnattendedAccessEnabled}.";
        return updated;
    }

    public async Task<DeviceDto> DisconnectDeviceAsync(Guid deviceId, CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        if (!await EnsureStepUpVerifiedAsync(
                "Disconnect Host",
                "Confirm your identity to end this Host's active connection.",
                ct))
            throw new OperationCanceledException("Host disconnection cancelled.");
        var updated = await _sessionClient.DisconnectDeviceAsync(deviceId, ct);
        UpsertDevice(updated);
        StatusBannerText = $"Disconnected Host '{updated.DisplayName}'.";
        return updated;
    }

    public async Task DeleteDeviceAsync(Guid deviceId, CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        if (!await EnsureStepUpVerifiedAsync(
                "Delete Host",
                "Confirm your identity to permanently delete this Host and its associated records.",
                ct))
            throw new OperationCanceledException("Host deletion cancelled.");
        await _sessionClient.DeleteDeviceAsync(deviceId, ct);
        lock (_collectionSync)
        {
            _allDevices.RemoveAll(d => d.Id == deviceId);
            ApplyDeviceFilters();
            RaiseDashboardCountProperties();
        }
        DeviceDeleted?.Invoke(deviceId);
        StatusBannerText = "Host permanently deleted.";
    }

    public async Task<DeviceDto> RevokeDeviceAsync(
        Guid deviceId,
        bool confirm = true,
        CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        var target = _allDevices.FirstOrDefault(d => d.Id == deviceId);
        var label = target?.DisplayName ?? deviceId.ToString();

        if (confirm && !_confirm.Confirm(
            "Confirm Device Revocation",
            $"Revoke device '{label}'?\n\nThis preserves audit records, permanently revokes the device's keys, and immediately terminates all active sessions and media streams on it.",
            isDestructive: true))
        {
            throw new OperationCanceledException("Device revocation cancelled.");
        }

        if (IsAdmin)
            await EnsureStepUpVerifiedAsync("Revoke Device", $"Revoke device '{label}' and terminate active sessions.", ct);
        var updated = await _sessionClient.RevokeDeviceAsync(deviceId, ct);
        UpsertDevice(updated);
        await RefreshAllAsync(ct);
        StatusBannerText = $"Revoked device '{updated.DisplayName}' and terminated its active sessions.";
        return updated;
    }

    public async Task<UserDto> CreateUserAsync(string email, string displayName, string role, string password, CancellationToken ct = default)
    {
        EnsureAdminRole();
        var created = await _sessionClient.CreateUserAsync(new CreateUserRequestDto(email, displayName, role, password), ct);
        UpsertUser(created);
        StatusBannerText = $"Created {created.Role} account '{created.Email}'.";
        return created;
    }

    public async Task<UserDto> ChangeUserRoleAsync(Guid userId, string role, CancellationToken ct = default)
    {
        EnsureAdminRole();
        var updated = await _sessionClient.UpdateUserRoleAsync(userId, role, ct);
        UpsertUser(updated);
        StatusBannerText = $"Updated role for '{updated.Email}' to {updated.Role}.";
        return updated;
    }

    public async Task<DeleteUserAccountResponseDto> DeleteUserAsync(Guid userId, string? reason = null, CancellationToken ct = default)
    {
        EnsureAdminRole();
        var result = await _sessionClient.DeleteUserAccountAsync(userId, reason, ct);
        _dispatchUi(() =>
        {
            _allUsers.RemoveAll(u => u.Id == userId);
            var existing = FilteredUsers.FirstOrDefault(u => u.Id == userId);
            if (existing is not null)
                FilteredUsers.Remove(existing);
            var all = AllUsers.FirstOrDefault(u => u.Id == userId);
            if (all is not null)
                AllUsers.Remove(all);
            ApplyUserFilters();
            RaiseDashboardCountProperties();
        });
        StatusBannerText = $"Deleted User account {result.Email}.";
        return result;
    }

    public async Task<UserDto> SetUserDisabledAsync(Guid userId, bool isDisabled, CancellationToken ct = default)
    {
        EnsureAdminRole();
        var updated = await _sessionClient.UpdateUserStatusAsync(userId, isDisabled, ct);
        UpsertUser(updated);
        StatusBannerText = $"{(isDisabled ? "Disabled" : "Enabled")} account '{updated.Email}'.";
        return updated;
    }

    public async Task<UserDto> UnlockUserAsync(Guid userId, CancellationToken ct = default)
    {
        EnsureAdminRole();
        var updated = await _sessionClient.UnlockUserAsync(userId, ct);
        UpsertUser(updated);
        StatusBannerText = $"Unlocked account '{updated.Email}'.";
        return updated;
    }

    public async Task<UserDto> UpdateUserQuotaAsync(Guid userId, int maxHostQuota, CancellationToken ct = default)
    {
        EnsureAdminRole();
        if (!await EnsureStepUpVerifiedAsync("Update Host Quota", "Confirm your identity to change this User's Host quota.", ct))
            throw new OperationCanceledException("Quota update cancelled.");
        var updated = await _sessionClient.UpdateUserQuotaAsync(userId, Math.Clamp(maxHostQuota, 0, 1000), ct);
        UpsertUser(updated);
        StatusBannerText = $"Updated host quota for '{updated.Email}' to {updated.MaxHostQuota}.";
        return updated;
    }

    public async Task<DeviceDto> SuspendDeviceAsync(Guid deviceId, string? reason = null, CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        if (!await EnsureStepUpVerifiedAsync("Suspend Host", "Confirm your identity before suspending this Host.", ct))
            throw new OperationCanceledException("Suspend cancelled.");
        var updated = await _sessionClient.SuspendDeviceAsync(deviceId, reason, ct);
        UpsertDevice(updated);
        StatusBannerText = $"Suspended computer '{updated.DisplayName}'.";
        return updated;
    }

    public async Task<DeviceDto> UnsuspendDeviceAsync(Guid deviceId, CancellationToken ct = default)
    {
        EnsureCanInviteRole();
        var updated = await _sessionClient.UnsuspendDeviceAsync(deviceId, ct);
        UpsertDevice(updated);
        StatusBannerText = $"Restored suspended computer '{updated.DisplayName}'.";
        return updated;
    }

    public async Task<ActivationKeyCreatedDto> CreateActivationKeyAsync(
        string assignedRole,
        string? note,
        int expiresInHours,
        int maxUses,
        int? hostQuotaOverride,
        int initialHostCredits = 5,
        string? assignedEmail = null,
        CancellationToken ct = default)
    {
        EnsureAdminRole();
        IsLoading = true;
        DismissError();
        try
        {
            var created = await _sessionClient.CreateActivationKeyAsync(
                new CreateActivationKeyRequestDto(
                    TargetRole: assignedRole,
                    ExpiresInMinutes: Math.Clamp(expiresInHours, 1, 720) * 60,
                    MaxUses: Math.Clamp(maxUses, 1, 500),
                    MaxHostQuota: 0,
                    AssignedEmail: assignedEmail,
                    Note: string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
                    InitialHostCredits: Math.Clamp(initialHostCredits, 0, 100000)),
                ct);
            LatestActivationKey = created.RawActivationKey;
            lock (_collectionSync)
            {
                _allActivationKeys.RemoveAll(k => k.Id == created.Key.Id);
                _allActivationKeys.Insert(0, created.Key);
                ApplyActivationKeyViews();
            }
            StatusBannerText = $"Created User activation key ({created.Key.KeyPreview}) with {created.Key.InitialHostCredits} initial Leon.";
            return created;
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task<ControllerAccountDetailDto> LoadControllerAccountDetailsAsync(Guid userId, CancellationToken ct = default)
    {
        EnsureAdminRole();
        var detail = await _sessionClient.GetControllerAccountDetailsAsync(userId, ct);
        SelectedAccountDetail = detail;
        _dispatchUi(() =>
        {
            SelectedAccountHosts.Clear();
            foreach (var h in detail.Hosts) SelectedAccountHosts.Add(h);
            SelectedAccountCreditHistory.Clear();
            foreach (var tx in detail.CreditHistory) SelectedAccountCreditHistory.Add(tx);
        });
        return detail;
    }

    public async Task<HostCreditTransactionDto> ReverseFundingAsync(Guid transactionId, CancellationToken ct = default)
    {
        EnsureAdminRole();
        if (!IsPrimaryAdministrator)
            throw new UnauthorizedAccessException("Only the Primary Administrator can query a funding transaction.");

        var result = await _sessionClient.ReverseFundingAsync(transactionId, ct);
        StatusBannerText = $"Funding transaction reversed ({result.Delta} Leon); the original record is retained.";
        await LoadAdminFundingAuditAsync(ct);
        var wallet = await _sessionClient.GetCreditWalletAsync(ct);
        HostCreditBalance = wallet.Balance;
        _dispatchUi(() =>
        {
            CreditTransactions.Clear();
            foreach (var tx in wallet.Transactions) CreditTransactions.Add(tx);
        });
        return result;
    }

    public async Task LoadAdminFundingAuditAsync(CancellationToken ct = default)
    {
        if (!IsAdmin)
            return;
        var rows = await _sessionClient.GetAdminFundingAuditAsync(ct);
        // This production account exists only for the Brevo SMTP delivery test. It is
        // hidden from People & Accounts, so its funding rows must not appear under
        // "All Administrators' Funding Transactions" either.
        const string brevoTestAccountEmail = "deemfit2024+brevo@gmail.com";
        var visibleRows = rows
            .Where(row => !string.Equals(row.Email, brevoTestAccountEmail, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(row.ActorEmail, brevoTestAccountEmail, StringComparison.OrdinalIgnoreCase))
            .ToList();
        _dispatchUi(() =>
        {
            AdminFundingAuditRows.Clear();
            foreach (var row in visibleRows)
                AdminFundingAuditRows.Add(row);
        });
    }

    public async Task<IssueHostCreditsResponseDto> IssueHostCreditsAsync(Guid userId, int quantity, string reason, string? idempotencyKey = null, CancellationToken ct = default)
    {
        EnsureAdminRole();
        var result = await _sessionClient.IssueHostCreditsAsync(userId, quantity, reason, idempotencyKey, ct);
        await LoadControllerAccountDetailsAsync(userId, ct);
        await RefreshAllAsync(ct);
        StatusBannerText = $"Funded +{quantity} Leon (new balance: {result.NewBalance}, email notification sent: {result.EmailNotificationSent}).";
        return result;
    }

    public async Task<TestServerEndpointResultDto> TestServerEndpointAsync(string targetUrl, CancellationToken ct = default)
    {
        EnsureAdminRole();
        var result = await _sessionClient.TestServerEndpointAsync(targetUrl, ct);
        StatusBannerText = result.Message;
        return result;
    }

    public async Task<ServerMigrationStatusDto> StageServerMigrationAsync(string replacementUrl, string? reason, CancellationToken ct = default)
    {
        EnsureAdminRole();
        var status = await _sessionClient.StageServerMigrationAsync(replacementUrl, reason, ct);
        ServerMigrationStatus = status;
        StatusBannerText = $"Staged server migration to {status.ReplacementBackendBaseUrl} (v{status.ConfigVersion}). Current server remains active until committed.";
        return status;
    }

    public async Task<ServerMigrationStatusDto> CommitServerMigrationAsync(string? reason, CancellationToken ct = default)
    {
        EnsureAdminRole();
        var status = await _sessionClient.CommitServerMigrationAsync(reason, ct);
        ServerMigrationStatus = status;
        StatusBannerText = $"Activated signed server migration v{status.ConfigVersion} -> {status.CurrentBackendBaseUrl}.";
        return status;
    }

    public async Task<ServerMigrationStatusDto> RollbackServerMigrationAsync(string? reason, CancellationToken ct = default)
    {
        EnsureAdminRole();
        var status = await _sessionClient.RollbackServerMigrationAsync(reason, ct);
        ServerMigrationStatus = status;
        StatusBannerText = $"Rolled back server configuration to {status.CurrentBackendBaseUrl} (v{status.ConfigVersion}).";
        return status;
    }

    public async Task RevokeActivationKeyAsync(Guid keyId, CancellationToken ct = default)
    {
        EnsureAdminRole();
        if (!await EnsureStepUpVerifiedAsync("Revoke Activation Key", "Confirm your identity to revoke this User activation key.", ct))
            throw new OperationCanceledException("Activation key revocation cancelled.");
        var updated = await _sessionClient.RevokeActivationKeyAsync(keyId, ct);
        lock (_collectionSync)
        {
            var idx = _allActivationKeys.FindIndex(k => k.Id == updated.Id);
            if (idx >= 0) _allActivationKeys[idx] = updated;
            else _allActivationKeys.Insert(0, updated);
            ApplyActivationKeyViews();
        }
        StatusBannerText = $"Revoked activation key {updated.KeyPreview}.";
    }

    public async Task RefreshNetworkDiagnosticsAsync(CancellationToken ct = default)
    {
        EnsureAdminRole();
        IsLoading = true;
        DismissError();
        try
        {
            var devices = await _sessionClient.GetAdminNetworkDevicesAsync(null, ct);
            var history = await _sessionClient.GetAdminNetworkHistoryAsync(null, null, null, 250, ct);
            lock (_collectionSync)
            {
                _allNetworkDevices.Clear();
                _allNetworkDevices.AddRange(devices);
                _allNetworkHistory.Clear();
                _allNetworkHistory.AddRange(history);
                ApplyNetworkFilters();
            }
            StatusBannerText = $"Loaded {devices.Count} network device record(s) and {history.Count} IP observation(s).";
        }
        catch (Exception ex)
        {
            SetError($"Failed loading network diagnostics: {ex.Message}");
            throw;
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task<NetworkRetentionPurgeResultDto> PurgeNetworkHistoryAsync(int? retentionDays = null, CancellationToken ct = default)
    {
        EnsureAdminRole();
        var result = await _sessionClient.PurgeAdminNetworkHistoryAsync(retentionDays, ct);
        await RefreshNetworkDiagnosticsAsync(ct);
        StatusBannerText = $"Purged {result.PurgedRecords} expired IP observation(s) older than {DisplayTime.Format(result.CutoffUtc)}.";
        return result;
    }

    public async Task<PermissionDto> SavePermissionAsync(
        Guid userId,
        Guid deviceId,
        DevicePermission permissions,
        bool allowUnattended,
        CancellationToken ct = default)
    {
        EnsureAdminRole();
        permissions = DevicePermissionGroups.Normalize(permissions);
        var saved = await _sessionClient.UpsertPermissionAsync(new UpsertPermissionDto(userId, deviceId, permissions, allowUnattended), ct);
        UpsertPermission(saved);
        StatusBannerText = $"Updated permissions ({FormatPermissionsShort(saved.Permissions)}, Unattended={saved.AllowUnattendedAccess}).";
        return saved;
    }

    public async Task<SessionDto> TerminateSessionAsync(SessionViewItem sessionItem, string? reason = null, CancellationToken ct = default)
    {
        if (!_confirm.Confirm(
            "Confirm Session Termination",
            $"Terminate session {sessionItem.Id} on host '{sessionItem.HostDeviceName}'?",
            isDestructive: true))
        {
            throw new OperationCanceledException("Session termination cancelled.");
        }

        var updated = await _sessionClient.TerminateSessionAsync(sessionItem.Id, sessionItem.State, reason, ct);
        UpsertSession(updated);
        StatusBannerText = $"Session {updated.Id} transitioned to {updated.State}.";
        return updated;
    }

    public async Task<ControllerDeviceDto> ApproveControllerDeviceAsync(Guid controllerId, CancellationToken ct = default)
    {
        EnsureAdminRole();
        var updated = await _sessionClient.ApproveControllerDeviceAsync(controllerId, ct);
        UpsertControllerDevice(updated);
        OnPropertyChanged(nameof(CurrentControllerTrustStatus));
        OnPropertyChanged(nameof(TrustStatusBadgeText));
        StatusBannerText = $"Approved User workstation '{updated.DeviceName}'.";
        return updated;
    }

    public async Task<ControllerDeviceDto> RevokeControllerDeviceAsync(Guid controllerId, CancellationToken ct = default)
    {
        EnsureAdminRole();
        var target = _allControllerDevices.FirstOrDefault(c => c.Id == controllerId);
        var label = target?.DeviceName ?? controllerId.ToString();
        if (!_confirm.Confirm(
            "Revoke Trusted User Workstation",
            $"Revoke User workstation '{label}'?\n\nIts active sessions will terminate immediately and it will be blocked from initiating new sessions.",
            isDestructive: true))
        {
            throw new OperationCanceledException("User workstation revocation cancelled.");
        }

        await EnsureStepUpVerifiedAsync("Revoke User Workstation", $"Revoke User workstation '{label}'.", ct);
        var updated = await _sessionClient.RevokeControllerDeviceAsync(controllerId, ct);
        UpsertControllerDevice(updated);
        await RefreshAllAsync(ct);
        OnPropertyChanged(nameof(CurrentControllerTrustStatus));
        OnPropertyChanged(nameof(TrustStatusBadgeText));
        StatusBannerText = $"Revoked User workstation '{updated.DeviceName}'.";
        return updated;
    }

    public async Task RefreshAuditAsync(CancellationToken ct = default)
    {
        EnsureAdminRole();
        var audits = await _sessionClient.GetAuditEventsAsync(AuditSearchText, eventType: null, limit: 250, ct);
        var auths = await _sessionClient.GetAuthEventsAsync(ct);
        _dispatchUi(() =>
        {
            _allAuditEvents.Clear();
            _allAuditEvents.AddRange(audits);
            _allAuthEvents.Clear();
            _allAuthEvents.AddRange(auths);
            ApplyAuditFilters();
            StatusBannerText = $"Loaded {FilteredAuditEntries.Count} audit timeline entries.";
        });
    }

    public async Task RefreshNotificationsAsync(CancellationToken ct = default)
    {
        if (!_sessionClient.IsSignedIn)
            return;
        var list = await _sessionClient.GetNotificationsAsync(ct);
        _dispatchUi(() =>
        {
            Notifications.Clear();
            foreach (var notification in list.Notifications)
                Notifications.Add(notification);
            UnreadNotificationCount = list.UnreadCount;
        });
    }

    public async Task MarkNotificationReadAsync(Guid notificationId, CancellationToken ct = default)
    {
        var result = await _sessionClient.MarkNotificationReadAsync(notificationId, ct);
        _dispatchUi(() =>
        {
            var index = Notifications.ToList().FindIndex(n => n.Id == notificationId);
            if (index >= 0)
            {
                var current = Notifications[index];
                Notifications[index] = current with { ReadAt = DateTimeOffset.UtcNow };
            }
            UnreadNotificationCount = result.UnreadCount;
        });
    }

    public async Task MarkAllNotificationsReadAsync(CancellationToken ct = default)
    {
        var result = await _sessionClient.MarkAllNotificationsReadAsync(ct);
        _dispatchUi(() =>
        {
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < Notifications.Count; i++)
            {
                if (!Notifications[i].IsRead)
                    Notifications[i] = Notifications[i] with { ReadAt = now };
            }
            UnreadNotificationCount = result.UnreadCount;
        });
    }

    public async Task ClearReadNotificationsAsync(CancellationToken ct = default)
    {
        await _sessionClient.ClearReadNotificationsAsync(ct);
        _dispatchUi(() =>
        {
            for (var i = Notifications.Count - 1; i >= 0; i--)
            {
                if (Notifications[i].IsRead)
                    Notifications.RemoveAt(i);
            }
            UnreadNotificationCount = Notifications.Count(n => !n.IsRead);
        });
    }

    public async Task CreateSoftwareUpdateNotificationAsync(
        string version,
        string? releaseNotes = null,
        CancellationToken ct = default)
    {
        if (!_sessionClient.IsSignedIn)
            return;
        var dto = await _sessionClient.CreateSoftwareUpdateNotificationAsync(version, releaseNotes, ct);
        _dispatchUi(() =>
        {
            var existing = Notifications.FirstOrDefault(n => n.Id == dto.Id);
            if (existing is not null)
                Notifications.Remove(existing);
            Notifications.Insert(0, dto);
            UnreadNotificationCount = Notifications.Count(n => !n.IsRead);
        });
    }

    public async Task<bool> EnsureStepUpVerifiedAsync(string actionTitle, string actionDetail, CancellationToken ct = default)
    {
        if (!_sessionClient.IsSignedIn)
            return false;

        if (!await _sessionClient.IsStepUpRequiredAsync(ct))
            return true;

        if (_sessionClient.StepUpValidUntilUtc is DateTimeOffset until
            && until > DateTimeOffset.UtcNow
            && !string.IsNullOrWhiteSpace(_sessionClient.StepUpToken))
        {
            return true;
        }

        await _stepUpLock.WaitAsync(ct);
        try
        {
            if (_sessionClient.StepUpValidUntilUtc is DateTimeOffset recheckUntil
                && recheckUntil > DateTimeOffset.UtcNow
                && !string.IsNullOrWhiteSpace(_sessionClient.StepUpToken))
            {
                return true;
            }

            var prompt = await _stepUpPrompt.PromptAsync(
                actionTitle,
                actionDetail,
                _sessionClient.SignedInMfaEnabled);
            if (!prompt.Confirmed || string.IsNullOrWhiteSpace(prompt.Password))
                return false;

            var result = await _sessionClient.ReauthenticateStepUpAsync(
                prompt.Password,
                prompt.MfaCode,
                prompt.RecoveryCode,
                ct);
            if (result.Verified)
                return true;

            SetError("Re-authentication was not accepted. Please try again.");
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            SetError($"Re-authentication failed: {UserFriendlyErrorMapper.ToFriendlyMessage(ex)}");
            return false;
        }
        finally
        {
            _stepUpLock.Release();
        }
    }

    private void ApplyOverviewData(
        OverviewDto overview,
        List<EnrolmentTokenDto>? fullTokens,
        List<AuthenticationEventDto>? authEvents,
        List<InvitationSummaryDto>? fullInvitations = null,
        List<ActivationKeySummaryDto>? activationKeys = null)
    {
        lock (_collectionSync)
        {
            _allDevices.Clear();
            _allDevices.AddRange(overview.Devices);

            _allTokens.Clear();
            _allTokens.AddRange(fullTokens ?? overview.EnrolmentTokens);

            if (fullInvitations is not null)
            {
                _allInvitationSummaries.Clear();
                _allInvitationSummaries.AddRange(fullInvitations);
            }

            if (activationKeys is not null)
            {
                _allActivationKeys.Clear();
                _allActivationKeys.AddRange(activationKeys);
            }

            _allSessions.Clear();
            _allSessions.AddRange(overview.Sessions);

            _allUsers.Clear();
            _allUsers.AddRange(overview.Users);

            _allPermissions.Clear();
            _allPermissions.AddRange(overview.Permissions);

            _allAuditEvents.Clear();
            _allAuditEvents.AddRange(overview.AuditEvents);

            if (authEvents is not null)
            {
                _allAuthEvents.Clear();
                _allAuthEvents.AddRange(authEvents);
            }

            _allControllerDevices.Clear();
            if (overview.ControllerDevices is not null)
                _allControllerDevices.AddRange(overview.ControllerDevices);

            var val = overview.ConfigValidation;
            BackendHealthSummary = val.Valid
                ? "Service connected and ready"
                : IsAdmin
                    ? "Configuration requires administrator review (see Diagnostics)"
                    : "Service connected with limited transport availability";
            HasBackendWarning = val.Warnings.Count > 0 || val.Errors.Count > 0;

            RebuildAllViews();
        }
    }

    private void RebuildAllViews()
    {
        AllUsers.Clear();
        foreach (var u in _allUsers.OrderBy(u => u.Email, StringComparer.OrdinalIgnoreCase))
            AllUsers.Add(u);

        AllDevices.Clear();
        foreach (var d in _allDevices.OrderBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase))
            AllDevices.Add(d);

        ApplyDeviceFilters();
        ApplyInvitationFilters();
        ApplySessionFilters();
        ApplyUserFilters();
        ApplyPermissionChoices();
        ApplyPermissionViews();
        ApplyAuditFilters();
        ApplyControllerDeviceViews();
        ApplyActivationKeyViews();
        ApplyNetworkFilters();
        RaiseDashboardCountProperties();
        DevicesRefreshed?.Invoke();
    }

    private void UpsertPendingInvitationRequest(DeviceDto request)
    {
        lock (_collectionSync)
        {
            _pendingInvitationRequests.RemoveAll(r =>
                (request.PendingInvitationRequestId.HasValue && r.PendingInvitationRequestId == request.PendingInvitationRequestId)
                || r.Id == request.Id);
            _pendingInvitationRequests.Insert(0, request);
            ApplyDeviceFilters();
            RaiseDashboardCountProperties();
        }
    }

    private void RemovePendingInvitationRequest(Guid requestId)
    {
        lock (_collectionSync)
        {
            if (_pendingInvitationRequests.RemoveAll(r => r.PendingInvitationRequestId == requestId) > 0)
            {
                ApplyDeviceFilters();
                RaiseDashboardCountProperties();
            }
        }
    }

    private void UpsertDevice(DeviceDto device)
    {
        string? renamedFrom = null;
        string? renamedTo = null;
        var renamedDeviceId = Guid.Empty;
        lock (_collectionSync)
        {
            var idx = _allDevices.FindIndex(d => d.Id == device.Id);
            if (idx >= 0)
            {
                // SignalR DeviceUpdated carries the Host status but intentionally omits
                // recipient-specific effective permissions and network addresses. Preserve
                // those rich fields from the overview/list DTO instead of blanking the UI.
                var previous = _allDevices[idx];
                if (!string.Equals(previous.DisplayName, device.DisplayName, StringComparison.Ordinal))
                {
                    renamedFrom = previous.DisplayName;
                    renamedTo = device.DisplayName;
                    renamedDeviceId = device.Id;
                }
                device = device with
                {
                    EffectivePermissions = device.EffectivePermissions == DevicePermission.None
                        ? previous.EffectivePermissions
                        : device.EffectivePermissions,
                    ObservedPublicIp = string.IsNullOrWhiteSpace(device.ObservedPublicIp)
                        ? previous.ObservedPublicIp
                        : device.ObservedPublicIp,
                    ReportedPrivateIp = string.IsNullOrWhiteSpace(device.ReportedPrivateIp)
                        ? previous.ReportedPrivateIp
                        : device.ReportedPrivateIp
                };
                _allDevices[idx] = device;
            }
            else
            {
                _allDevices.Insert(0, device);
            }
            AllDevices.Clear();
            foreach (var d in _allDevices.OrderBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase))
                AllDevices.Add(d);
            ApplyDeviceFilters();
            ApplySessionFilters();
            ApplyPermissionChoices();
            ApplyPermissionViews();

            var invitationTouched = false;
            for (var i = 0; i < _allInvitationSummaries.Count; i++)
            {
                var summary = _allInvitationSummaries[i];
                if (summary.EnrolledDeviceId != device.Id)
                    continue;

                var updatedState = summary.LifecycleState;
                if (device.IsRevoked)
                {
                    updatedState = InvitationLifecycleState.Failed;
                }
                else if (device.IsApproved
                    && device.Status is DeviceStatus.Online or DeviceStatus.InSession
                    && summary.LifecycleState is InvitationLifecycleState.Approved
                        or InvitationLifecycleState.Consumed
                        or InvitationLifecycleState.InstallationStarted)
                {
                    updatedState = InvitationLifecycleState.Active;
                }

                _allInvitationSummaries[i] = summary with
                {
                    EnrolledDeviceStatus = device.Status,
                    EnrolledDeviceName = string.IsNullOrWhiteSpace(device.DisplayName) ? summary.EnrolledDeviceName : device.DisplayName,
                    LifecycleState = updatedState
                };
                invitationTouched = true;
            }
            if (invitationTouched)
                ApplyInvitationFilters();

            RaiseDashboardCountProperties();
        }
        if (renamedDeviceId != Guid.Empty && renamedTo is not null)
            DeviceNameChanged?.Invoke(renamedDeviceId, renamedFrom ?? string.Empty, renamedTo);
        DevicesRefreshed?.Invoke();
    }

    private void UpsertSession(SessionDto session)
    {
        lock (_collectionSync)
        {
            var idx = _allSessions.FindIndex(s => s.Id == session.Id);
            if (idx >= 0) _allSessions[idx] = session;
            else _allSessions.Insert(0, session);
            ApplySessionFilters();
            RaiseDashboardCountProperties();
        }
    }

    private void UpsertUser(UserDto user)
    {
        lock (_collectionSync)
        {
            var idx = _allUsers.FindIndex(u => u.Id == user.Id);
            if (idx >= 0) _allUsers[idx] = user;
            else _allUsers.Add(user);
            AllUsers.Clear();
            foreach (var u in _allUsers.OrderBy(u => u.Email, StringComparer.OrdinalIgnoreCase))
                AllUsers.Add(u);
            ApplyUserFilters();
            ApplyPermissionChoices();
            ApplyPermissionViews();
        }
    }

    private void UpsertPermission(PermissionDto perm)
    {
        lock (_collectionSync)
        {
            var idx = _allPermissions.FindIndex(p => p.Id == perm.Id || (p.UserId == perm.UserId && p.DeviceId == perm.DeviceId));
            if (idx >= 0) _allPermissions[idx] = perm;
            else _allPermissions.Insert(0, perm);
            ApplyPermissionViews();
        }
    }

    private void PrependAudit(AuditEventDto evt)
    {
        lock (_collectionSync)
        {
            _allAuditEvents.Insert(0, evt);
            ApplyAuditFilters();
        }
    }

    private void UpsertControllerDevice(ControllerDeviceDto ctrl)
    {
        lock (_collectionSync)
        {
            var idx = _allControllerDevices.FindIndex(c => c.Id == ctrl.Id);
            if (idx >= 0) _allControllerDevices[idx] = ctrl;
            else _allControllerDevices.Insert(0, ctrl);
            ApplyControllerDeviceViews();
            RaiseDashboardCountProperties();
        }
    }

    private void UpsertInvitationSummary(InvitationSummaryDto inv)
    {
        lock (_collectionSync)
        {
            var idx = _allInvitationSummaries.FindIndex(x => x.Id == inv.Id);
            if (idx >= 0)
            {
                // Live invitation notifications do not carry the per-host cycle list.
                // Keep the last full list instead of blanking the Connections panel.
                var previous = _allInvitationSummaries[idx];
                if ((inv.HostCycles is null || inv.HostCycles.Count == 0)
                    && previous.HostCycles is { Count: > 0 })
                {
                    inv = inv with { HostCycles = previous.HostCycles };
                }

                _allInvitationSummaries[idx] = inv;
            }
            else
            {
                _allInvitationSummaries.Insert(0, inv);
            }

            var tokIdx = _allTokens.FindIndex(t => t.Id == inv.Id);
            var tokenDto = new EnrolmentTokenDto(
                inv.Id,
                inv.MaskedPreview,
                inv.IssuedByEmail,
                inv.ExpiresAt,
                Used: inv.UsedAt is not null,
                Revoked: inv.RevokedAt is not null,
                inv.TargetDeviceName,
                inv.OwnerUserId,
                inv.AutoApprove,
                inv.EnableUnattended,
                inv.EnrolledDeviceId,
                inv.GrantedPermissions);
            if (tokIdx >= 0) _allTokens[tokIdx] = tokenDto;
            else _allTokens.Insert(0, tokenDto);

            ApplyInvitationFilters();
            RaiseDashboardCountProperties();
            if (inv.HostCycles is null || inv.HostCycles.Count == 0)
                QueueInvitationCycleRefresh(inv.Id);
        }
    }

    /// <summary>
    /// Live invitation events can omit the per-Host cycle list. Fetch the authoritative
    /// summary so a reused DOCM immediately shows the new Host from Installation Started.
    /// </summary>
    private void QueueInvitationCycleRefresh(Guid invitationId)
    {
        if (invitationId == Guid.Empty)
            return;

        lock (_pendingCycleRefreshes)
        {
            if (!_pendingCycleRefreshes.Add(invitationId))
                return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var scope = IsAdmin ? "mine" : null;
                var latest = await _sessionClient.ListInvitationsAsync(scope: scope).ConfigureAwait(false);
                var fresh = latest.FirstOrDefault(item => item.Id == invitationId);
                if (fresh is null)
                    return;

                _dispatchUi(() =>
                {
                    lock (_collectionSync)
                    {
                        var index = _allInvitationSummaries.FindIndex(item => item.Id == invitationId);
                        if (index >= 0)
                        {
                            _allInvitationSummaries[index] = fresh;
                            ApplyInvitationFilters();
                        }
                    }
                });
            }
            catch
            {
                // Best effort; the normal refresh/event path will retry.
            }
            finally
            {
                lock (_pendingCycleRefreshes)
                    _pendingCycleRefreshes.Remove(invitationId);
            }
        });
    }

    private bool IsVisibleHostForCaller(DeviceDto device) =>
        IsAdmin
        || _sessionClient.SignedInUserId is not Guid callerId
        || device.OwnerUserId == callerId
        || device.OwnerUserId is null;

    private void ApplyDeviceFilters()
    {
        IEnumerable<DeviceDto> query = _allDevices;

        // Regular accounts see their own Hosts (and legacy ownerless Hosts). Another user's
        // machine on the same PC must not appear in their dropdowns or Online Computers.
        if (!IsAdmin)
            query = query.Where(IsVisibleHostForCaller);

        // Deleted/revoked Hosts are retained for audit but disappear from the normal Computers list.
        if (!string.Equals(DeviceStatusFilter, "Revoked", StringComparison.OrdinalIgnoreCase))
            query = query.Where(d => !d.IsRevoked && d.Status != DeviceStatus.Revoked);

        if (!string.IsNullOrWhiteSpace(DeviceStatusFilter) && !string.Equals(DeviceStatusFilter, "All", StringComparison.OrdinalIgnoreCase))
        {
            var activeCutoff = DateTimeOffset.UtcNow.AddHours(-48);
            query = DeviceStatusFilter switch
            {
                "Online" => query.Where(d => d.IsCurrentlyOnline),
                "Offline" => query.Where(d => !d.IsRevoked && d.Status != DeviceStatus.Revoked && !d.IsCurrentlyOnline && d.Status != DeviceStatus.PendingApproval),
                "Active" => query.Where(d =>
                {
                    var permissions = d.EffectivePermissions == DevicePermission.None
                        ? d.ConsentedPermissions
                        : d.EffectivePermissions;
                    return permissions.HasFlag(DevicePermission.ViewScreen)
                        && (d.IsCurrentlyOnline
                            || (d.LastSeenAt ?? d.LastOnlineAt) is DateTimeOffset seen && seen >= activeCutoff);
                }),
                "Revoked" => query.Where(d => d.Status == DeviceStatus.Revoked || d.IsRevoked),
                _ => query
            };
        }

        if (!string.IsNullOrWhiteSpace(DeviceSearchText))
        {
            var term = DeviceSearchText.Trim();
            query = query.Where(d =>
                d.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || d.OperatingSystem.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (d.OwnerEmail?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || d.PublicKeyFingerprint.Contains(term, StringComparison.OrdinalIgnoreCase)
                || d.Id.ToString().Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        query = DeviceSortBy switch
        {
            "Status" => query.OrderBy(d => d.Status).ThenBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase),
            "LastSeen" => query.OrderByDescending(d => d.LastOnlineAt ?? DateTimeOffset.MinValue),
            "Registered" => query.OrderByDescending(d => d.RegisteredAt),
            _ => query.OrderBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase)
        };

        FilteredDevices.Clear();
        foreach (var d in query)
        {
            var isConnectedSession = _activeRemoteScreenDeviceId == d.Id && d.IsCurrentlyOnline;
            FilteredDevices.Add(d.IsConnectedOnRemoteScreen == isConnectedSession
                ? d
                : d with { IsConnectedOnRemoteScreen = isConnectedSession });
        }

        PendingApprovalDevices.Clear();
        var pendingItems = _allDevices
            .Where(d => d.Status == DeviceStatus.PendingApproval
                        && !d.IsRevoked
                        && IsVisibleHostForCaller(d))
            .Concat(_pendingInvitationRequests.Where(r => !r.IsRevoked))
            .OrderByDescending(d => d.RegisteredAt);
        foreach (var d in pendingItems)
            PendingApprovalDevices.Add(d);

        OnlineDevices.Clear();
        foreach (var d in _allDevices.Where(d =>
                     d.IsCurrentlyOnline
                     && d.IsApproved
                     && !d.IsRevoked
                     && IsVisibleHostForCaller(d)))
        {
            var isConnectedSession = _activeRemoteScreenDeviceId == d.Id;
            OnlineDevices.Add(d.IsConnectedOnRemoteScreen == isConnectedSession
                ? d
                : d with { IsConnectedOnRemoteScreen = isConnectedSession });
        }

        OnPropertyChanged(nameof(DevicesEmptyMessage));
        EvaluateAvailabilityWatches();
    }

    private void WatchForAvailability(string? targetDeviceName)
    {
        var key = string.IsNullOrWhiteSpace(targetDeviceName) ? "*" : targetDeviceName.Trim();
        lock (_collectionSync)
        {
            // An already-available host is not a new availability event. The watch re-arms when the
            // matching host goes offline and later returns.
            var alreadyOnline = _allDevices.Any(d => IsAvailabilityMatch(d, key) && IsDeviceOnline(d));
            _availabilityWatches[key] = alreadyOnline;
        }
    }

    private void EvaluateAvailabilityWatches()
    {
        if (_availabilityWatches.Count == 0)
            return;

        var notifications = new List<string>();
        lock (_collectionSync)
        {
            foreach (var key in _availabilityWatches.Keys.ToList())
            {
                var matches = _allDevices.Where(d => IsAvailabilityMatch(d, key)).ToList();
                if (matches.Count == 0)
                    continue;

                var online = matches.FirstOrDefault(IsDeviceOnline);
                if (!_availabilityWatches[key] && online is not null)
                {
                    _availabilityWatches[key] = true;
                    notifications.Add(online.DisplayName);
                }
                else if (_availabilityWatches[key] && !matches.Any(IsDeviceOnline))
                {
                    _availabilityWatches[key] = false;
                }
            }
        }

        foreach (var name in notifications)
            HostBecameAvailable?.Invoke(name);
    }

    private static bool IsAvailabilityMatch(DeviceDto device, string key) =>
        !device.IsRevoked && device.IsApproved &&
        (key == "*" || device.DisplayName.Contains(key, StringComparison.OrdinalIgnoreCase));

    private static bool IsDeviceOnline(DeviceDto device) =>
        device.Status is DeviceStatus.Online or DeviceStatus.InSession;

    private void ApplyInvitationFilters()
    {
        var summaryIds = _allInvitationSummaries.Select(s => s.Id).ToHashSet();
        var mapped = new List<InvitationViewItem>();
        mapped.AddRange(_allInvitationSummaries.Select(MapInvitationSummary));
        mapped.AddRange(_allTokens
            .Where(t => !summaryIds.Contains(t.Id))
            .Select(MapInvitationToken));

        // A rejected pending Host must disappear from the invitation queues entirely.
        // Keep the audit/lifecycle record on the server, but do not show it as pending,
        // active, or recently responded on the Controller.
        var visible = mapped.Where(i => !IsRejectedInvitation(i)).ToList();

        // Sent/Recent Invitations only include computers that have started installation or
        // returned enrolment/connection information. Merely-created links live in the Links table.
        var allInvitations = visible
            .OrderByDescending(i => i.CreatedAt == default ? i.ExpiresAt : i.CreatedAt)
            .ThenByDescending(i => i.Id)
            .ToList();
        var responded = allInvitations.Where(i => i.HasResponded).ToList();
        var connectionRows = responded.SelectMany(ExpandHostRows).ToList();

        // FilteredInvitations remains the complete administration view (used by lifecycle
        // diagnostics and compatibility); SentInvitations is the responded-only UI list.
        FilteredInvitations.Clear();
        foreach (var item in allInvitations)
            FilteredInvitations.Add(item);

        SentInvitations.Clear();
        foreach (var item in connectionRows)
            SentInvitations.Add(item);

        OverviewRecentInvitations.Clear();
        foreach (var item in connectionRows.Take(10))
            OverviewRecentInvitations.Add(item);

        var now = DateTimeOffset.UtcNow;
        var allLinks = visible
            .OrderByDescending(i => i.CreatedAt == default ? i.ExpiresAt : i.CreatedAt)
            .ThenByDescending(i => i.Id)
            .ToList();
        var links = InvitationLinkFilter switch
        {
            "Active" => allLinks.Where(i => i.ExpiresAt > now
                && !string.Equals(i.Status, "Revoked", StringComparison.OrdinalIgnoreCase)).ToList(),
            "Expired" => allLinks.Where(i => i.ExpiresAt <= now).ToList(),
            _ => allLinks
        };
        InvitationLinks.Clear();
        foreach (var item in links)
            InvitationLinks.Add(item);

        OnPropertyChanged(nameof(InvitationsEmptyMessage));
    }

    private static IEnumerable<InvitationViewItem> ExpandHostRows(InvitationViewItem invitation)
    {
        if (invitation.HostCycles is not { Count: > 0 })
        {
            yield return invitation;
            yield break;
        }

        foreach (var cycle in invitation.HostCycles)
        {
            var hostName = string.IsNullOrWhiteSpace(cycle.HostName)
                ? invitation.EnrolledDeviceName ?? invitation.TargetDeviceName
                : cycle.HostName;
            var status = string.IsNullOrWhiteSpace(cycle.StatusText)
                ? "Installation started"
                : cycle.StatusText;
            yield return invitation with
            {
                EnrolledDeviceName = hostName,
                Status = status,
                HostStatusText = status,
                InstallationActivityAt = invitation.InstallationActivityAt
            };
        }
    }

    private static bool IsRejectedInvitation(InvitationViewItem item) =>
        item.LifecycleState is InvitationLifecycleState.Failed
            or InvitationLifecycleState.InstallationFailed
            or InvitationLifecycleState.DownloadFailed
        && (item.LifecycleStatusText.Contains("reject", StringComparison.OrdinalIgnoreCase)
            || item.Status.Contains("reject", StringComparison.OrdinalIgnoreCase)
            || item.HostStatusText.Contains("reject", StringComparison.OrdinalIgnoreCase));

    internal static readonly TimeSpan InstallationProcessingIndicatorDelay = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan InstallationNoResponseThreshold = TimeSpan.FromMinutes(10);

    private InvitationViewItem MapInvitationSummary(InvitationSummaryDto summary) =>
        MapInvitationSummary(summary, DateTimeOffset.UtcNow);

    private static string FormatAge(TimeSpan age)
    {
        if (age < TimeSpan.Zero)
            age = TimeSpan.Zero;
        if (age.TotalSeconds < 60)
            return $"{Math.Max(0, (int)age.TotalSeconds)}s";
        if (age.TotalMinutes < 60)
            return $"{(int)age.TotalMinutes}m {(int)(age.TotalSeconds % 60):00}s";
        return $"{(int)age.TotalHours}h {(int)(age.TotalMinutes % 60):00}m";
    }

    internal static InvitationViewItem MapInvitationSummary(InvitationSummaryDto summary, DateTimeOffset now)
    {
        // LifecycleState remains legacy for old Clients; LifecycleStage carries the exact
        // granular stage without breaking their enum deserialization.
        summary = summary with { LifecycleState = summary.LifecycleStage ?? summary.LifecycleState };
        var isRevoked = summary.RevokedAt is not null
            || summary.LifecycleState == InvitationLifecycleState.Revoked
            || summary.EnrolledDeviceStatus == DeviceStatus.Revoked;
        var deviceActive = !isRevoked
            && summary.EnrolledDeviceStatus is DeviceStatus.Online or DeviceStatus.InSession;
        var hasConnected = !isRevoked
            && (deviceActive || summary.EnrolledDeviceLastConnectedAt is not null);
        var lastError = summary.LastLifecycleError?.Trim();
        var isProgressNote = !string.IsNullOrWhiteSpace(lastError)
            && lastError.StartsWith(InvitationLifecycleTransitions.ProgressReasonPrefix, StringComparison.OrdinalIgnoreCase);
        var isConnectionLostNote = !string.IsNullOrWhiteSpace(lastError)
            && lastError.StartsWith(InvitationLifecycleTransitions.ConnectionLostReasonPrefix, StringComparison.OrdinalIgnoreCase);
        var progressDetail = isProgressNote
            ? lastError![InvitationLifecycleTransitions.ProgressReasonPrefix.Length..].Trim()
            : null;
        var isUacOrExplicitCancel = summary.LifecycleState == InvitationLifecycleState.AwaitingHostConsent
            && summary.InstallationStartedAt is not null
            && !string.IsNullOrWhiteSpace(lastError)
            && !isProgressNote;
        var isFailedCancelled = summary.LifecycleState == InvitationLifecycleState.Failed
            && (string.IsNullOrWhiteSpace(lastError)
                || lastError.Contains("cancel", StringComparison.OrdinalIgnoreCase)
                || lastError.Contains("declin", StringComparison.OrdinalIgnoreCase)
                || lastError.Contains("rejected by", StringComparison.OrdinalIgnoreCase)
                || lastError.Contains("abandon", StringComparison.OrdinalIgnoreCase));

        var lastProgressAt = summary.LifecycleUpdatedAt ?? summary.InstallationStartedAt;
        var installStartedElapsed = summary.InstallationStartedAt is DateTimeOffset startedAt
            ? now - startedAt
            : TimeSpan.Zero;
        var sinceLastUpdate = lastProgressAt is DateTimeOffset updatedAt
            ? now - updatedAt
            : TimeSpan.Zero;

        string status;
        string lifecycleText;
        string hostStatusText;

        if (isRevoked)
        {
            status = "Revoked";
            lifecycleText = "Revoked";
            hostStatusText = "Revoked";
        }
        else if (summary.LifecycleState is InvitationLifecycleState.DownloadStarted
                 or InvitationLifecycleState.DownloadingHostAgent
                 or InvitationLifecycleState.DownloadCompleted
                 or InvitationLifecycleState.DownloadPaused
                 or InvitationLifecycleState.InstallationPaused
                 or InvitationLifecycleState.InstallationCompleted)
        {
            status = InvitationLifecycleTransitions.FormatFriendlyState(summary.LifecycleState);
            lifecycleText = string.IsNullOrWhiteSpace(progressDetail)
                ? status
                : $"{status} - {progressDetail}";
            hostStatusText = status;
        }
        else if (hasConnected)
        {
            status = "Connected";
            lifecycleText = "Connected";
            hostStatusText = "Connected";
        }
        else if (isUacOrExplicitCancel || isFailedCancelled
                 || (summary.LifecycleState == InvitationLifecycleState.Expired && summary.InstallationStartedAt is not null))
        {
            status = "Installation Cancelled";
            lifecycleText = !string.IsNullOrWhiteSpace(lastError) ? lastError! : "Installation cancelled";
            hostStatusText = "Cancelled";
        }
        else if (summary.LifecycleState == InvitationLifecycleState.Failed)
        {
            status = "Installation Failed";
            lifecycleText = !string.IsNullOrWhiteSpace(lastError) ? lastError! : "Installation failed";
            hostStatusText = "Failed";
        }
        else if (summary.LifecycleState == InvitationLifecycleState.Available)
        {
            status = "Available";
            lifecycleText = "Available";
            hostStatusText = summary.EnrolledDeviceStatus?.ToString() ?? "Available";
        }
        else if (summary.EnrolledDeviceId is not null
                 || summary.UsedAt is not null
                 || summary.LifecycleState is InvitationLifecycleState.Consumed
                     or InvitationLifecycleState.Approved
                     or InvitationLifecycleState.EnrolmentPending)
        {
            status = "Installation Completed";
            lifecycleText = InvitationLifecycleTransitions.FormatFriendlyState(summary.LifecycleState);
            hostStatusText = summary.EnrolledDeviceStatus?.ToString() ?? "Registered (connecting)";
        }
        else if (summary.LifecycleState == InvitationLifecycleState.InstallationStarted)
        {
            // Always keep the last concrete install stage visible, even after the
            // no-response threshold. Hiding it made a stalled install look like a
            // generic "no response" with no clue where it stopped.
            var progressWithAge = !string.IsNullOrWhiteSpace(progressDetail)
                ? $"{progressDetail} (last update {FormatAge(sinceLastUpdate)} ago)"
                : null;

            if (isConnectionLostNote || sinceLastUpdate >= InstallationNoResponseThreshold)
            {
                status = "Installation Started (No Response)";
                lifecycleText = isConnectionLostNote
                    ? lastError!
                    : progressWithAge ?? $"No installation update for {FormatAge(sinceLastUpdate)} — waiting for Host.";
                hostStatusText = "No response — waiting for Host";
            }
            else if (installStartedElapsed >= InstallationProcessingIndicatorDelay)
            {
                status = progressWithAge is not null
                    ? $"Installation Started — {progressDetail}"
                    : "Installation Started (Still Processing)";
                lifecycleText = progressWithAge ?? "Installation is still processing on the Host";
                hostStatusText = "Installing...";
            }
            else
            {
                status = "Installation Started";
                lifecycleText = progressWithAge
                    ?? InvitationLifecycleTransitions.FormatFriendlyState(summary.LifecycleState);
                hostStatusText = "Installing...";
            }
        }
        else if (summary.LifecycleState == InvitationLifecycleState.AwaitingHostConsent)
        {
            status = "Awaiting Consent";
            lifecycleText = InvitationLifecycleTransitions.FormatFriendlyState(summary.LifecycleState);
            hostStatusText = "Waiting for Host consent";
        }
        else if (summary.LifecycleState == InvitationLifecycleState.Expired)
        {
            status = "Expired";
            lifecycleText = "Expired";
            hostStatusText = "Expired";
        }
        else
        {
            status = InvitationLifecycleTransitions.FormatFriendlyState(summary.LifecycleState);
            lifecycleText = status;
            hostStatusText = summary.EnrolledDeviceStatus?.ToString() ?? "Waiting for Host";
        }

        DateTimeOffset? activity = summary.InstallationStartedAt
            ?? summary.ConsentPromptedAt
            ?? summary.UsedAt;
        if (activity is null && summary.LifecycleState is InvitationLifecycleState.EnrolmentPending
            or InvitationLifecycleState.Approved
            or InvitationLifecycleState.Active
            or InvitationLifecycleState.Consumed
            or InvitationLifecycleState.Failed)
            activity = summary.LifecycleUpdatedAt ?? summary.CreatedAt;

        var statusTone = ResolveInvitationStatusTone(summary.LifecycleState, status, isRevoked, deviceActive, hasConnected);

        return new InvitationViewItem(
            summary.Id,
            summary.MaskedPreview,
            summary.IssuedByEmail,
            string.IsNullOrWhiteSpace(summary.TargetDeviceName) ? "Unknown computer" : summary.TargetDeviceName!,
            FormatPermissionsShort(summary.GrantedPermissions),
            summary.GrantedPermissions,
            summary.EnableUnattended,
            summary.AutoApprove,
            summary.ExpiresAt,
            status,
            CanRevoke: !isRevoked,
            summary.LifecycleState,
            lifecycleText,
            summary.DownloadCount,
            summary.DownloadCount > 0 ? $"Downloaded ({summary.DownloadCount}x)" : "Not downloaded yet",
            hostStatusText,
            deviceActive ? "Online" : "Not connected",
            summary.IssuedByDisplayName ?? "Leo Access Support",
            summary.IsReusable ? $"Reusable ({summary.UsedCount} used)" : $"Single-use ({summary.UsedCount}/1)",
            summary.DocumentFileName,
            summary.HasDocument,
            summary.EnrolledDeviceId,
            summary.EnrolledDeviceName,
            activity,
            InvitationLinkKinds.DisplayName(summary.LinkKind),
            summary.LinkKind,
            summary.LinkName,
            summary.CreatedAt,
            summary.HostCycleRows.Select(cycle => new InvitationHostCycleViewItem(
                cycle.HostName,
                DisplayTime.Format(cycle.InstallationStartedAt),
                cycle.ConsentPromptedAt is DateTimeOffset consent ? DisplayTime.Format(consent) : "—",
                cycle.EnrolledAt is DateTimeOffset enrolled ? DisplayTime.Format(enrolled) : "—",
                cycle.ApprovedAt is DateTimeOffset approved ? DisplayTime.Format(approved) : "—",
                cycle.LastActiveAt is DateTimeOffset active ? DisplayTime.Format(active) : "—",
                cycle.StatusText,
                cycle.State)).ToList(),
            summary.EnrolledDeviceLastConnectedAt,
            statusTone);
    }

    private static string ResolveInvitationStatusTone(
        InvitationLifecycleState state,
        string status,
        bool isRevoked,
        bool deviceActive,
        bool hasConnected)
    {
        if (isRevoked || state is InvitationLifecycleState.Revoked or InvitationLifecycleState.Failed
            or InvitationLifecycleState.DownloadFailed or InvitationLifecycleState.InstallationFailed
            || status.Contains("fail", StringComparison.OrdinalIgnoreCase)
            || status.Contains("cancel", StringComparison.OrdinalIgnoreCase)
            || status.Contains("reject", StringComparison.OrdinalIgnoreCase))
            return "Danger";

        if (state == InvitationLifecycleState.Approved)
            return hasConnected ? "Success" : "Info";

        if (state is InvitationLifecycleState.DownloadPaused or InvitationLifecycleState.InstallationPaused
            or InvitationLifecycleState.EnrolmentPending or InvitationLifecycleState.AwaitingHostConsent)
            return "Warning";

        if (state is InvitationLifecycleState.DownloadStarted or InvitationLifecycleState.DownloadingHostAgent
            or InvitationLifecycleState.InstallationStarted)
            return "Info";

        if (state is InvitationLifecycleState.DownloadCompleted or InvitationLifecycleState.InstallationCompleted)
            return "Teal";

        if (hasConnected || deviceActive || state is InvitationLifecycleState.Active or InvitationLifecycleState.Available)
            return "Success";

        return "Muted";
    }

    private InvitationViewItem MapInvitationToken(EnrolmentTokenDto token)
    {
        var isRevoked = token.Revoked;
        var isUsed = token.Used;
        var isExpired = token.ExpiresAt <= DateTimeOffset.UtcNow;
        var status = isRevoked
            ? "Revoked"
            : isUsed
                ? "Installation Completed"
                : isExpired
                    ? "Installation Started"
                    : "Installation Started";
        return new InvitationViewItem(
            token.Id,
            AuditSecretRedactor.MaskTokenPreview(token.Token),
            token.IssuedByEmail,
            string.IsNullOrWhiteSpace(token.TargetDeviceName) ? "Unknown computer" : token.TargetDeviceName!,
            FormatPermissionsShort(token.GrantedPermissions),
            token.GrantedPermissions,
            token.EnableUnattended,
            token.AutoApprove,
            token.ExpiresAt,
            status,
            CanRevoke: !isRevoked,
            isRevoked ? InvitationLifecycleState.Revoked : isUsed ? InvitationLifecycleState.Consumed : InvitationLifecycleState.InstallationStarted,
            isRevoked ? "Revoked" : isUsed ? "Installation Completed" : "Installation Started",
            InstallationActivityAt: isUsed ? token.ExpiresAt : null,
            LinkType: InvitationLinkKinds.DisplayName(token.LinkKind),
            LinkKind: token.LinkKind,
            LinkName: token.LinkName,
            StatusTone: isRevoked ? "Danger" : isUsed ? "Teal" : isExpired ? "Warning" : "Info");
    }


    private void ApplySessionFilters()
    {
        var devicesById = _allDevices
            .GroupBy(d => d.Id)
            .ToDictionary(g => g.Key, g => g.First());
        var usersById = _allUsers
            .GroupBy(u => u.Id)
            .ToDictionary(g => g.Key, g => g.First().Email);

        IEnumerable<SessionViewItem> mapped = _allSessions.Select(s =>
        {
            devicesById.TryGetValue(s.HostDeviceId, out var host);
            var hostName = host?.DisplayName ?? s.HostDeviceId.ToString()[..8];
            var userEmail = usersById.TryGetValue(s.ControllerUserId, out var ue) ? ue : s.ControllerUserId.ToString()[..8];
            var isActive = !SessionStateTransitions.IsTerminal(s.State);
            var mediaSummary = string.IsNullOrWhiteSpace(s.SelectedCandidateType)
                ? (s.RelayOnlyEnforced ? "relay-only (negotiating/none)" : "adaptive (negotiating/none)")
                : $"{s.SelectedCandidateType} ({(s.RelayOnlyEnforced ? "RelayOnly" : "All")})";

            return new SessionViewItem(
                s.Id,
                s.HostDeviceId,
                hostName,
                s.ControllerUserId,
                userEmail,
                s.ControllerDeviceId,
                s.ControllerDeviceName,
                s.State,
                mediaSummary,
                s.RequestUnattended,
                s.GrantedPermissions,
                FormatPermissionsShort(s.GrantedPermissions),
                s.CreatedAt,
                s.ConnectedAt,
                s.EndedAt,
                s.EndReason,
                isActive,
                s.RelayOnlyEnforced,
                host?.ObservedPublicIp ?? s.HostPublicIp,
                host?.ReportedPrivateIp ?? s.HostPrivateIp,
                host?.HostState ?? s.HostState);
        });

        if (string.Equals(SessionFilter, "ActiveOnly", StringComparison.OrdinalIgnoreCase))
            mapped = mapped.Where(s => s.IsActive);

        if (!string.IsNullOrWhiteSpace(SessionSearchText))
        {
            var term = SessionSearchText.Trim();
            mapped = mapped.Where(s =>
                s.HostDeviceName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || s.ControllerUserEmail.Contains(term, StringComparison.OrdinalIgnoreCase)
                || s.ControllerDeviceName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || s.State.ToString().Contains(term, StringComparison.OrdinalIgnoreCase)
                || s.Id.ToString().Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        FilteredSessions.Clear();
        foreach (var s in mapped)
            FilteredSessions.Add(s);

        OnPropertyChanged(nameof(SessionsEmptyMessage));
    }

    private void ApplyUserFilters()
    {
        // This account was verified in production as the Brevo SMTP delivery-test User. It owns no
        // Hosts, permissions or invitations and is retained for its funding/auth audit records; it is
        // hidden from the ordinary People & Accounts listing rather than deleted.
        const string brevoTestAccountEmail = "deemfit2024+brevo@gmail.com";
        IEnumerable<UserDto> query = _allUsers
            .Where(u => !u.IsPrimaryAdministrator)
            .Where(u => !string.Equals(u.Email, brevoTestAccountEmail, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(UserRoleFilter) && !string.Equals(UserRoleFilter, "All", StringComparison.OrdinalIgnoreCase))
            query = query.Where(u => string.Equals(u.Role, UserRoleFilter, StringComparison.OrdinalIgnoreCase));

        if (string.Equals(UserStatusFilter, "Suspended", StringComparison.OrdinalIgnoreCase))
            query = query.Where(u => u.IsDisabled);
        else if (string.Equals(UserStatusFilter, "Active", StringComparison.OrdinalIgnoreCase))
            query = query.Where(u => !u.IsDisabled);

        if (!string.IsNullOrWhiteSpace(UserSearchText))
        {
            var term = UserSearchText.Trim();
            query = query.Where(u =>
                u.Email.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (u.Username ?? string.Empty).Contains(term, StringComparison.OrdinalIgnoreCase)
                || u.Id.ToString().Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        FilteredUsers.Clear();
        foreach (var u in query)
            FilteredUsers.Add(u);
    }

    private IEnumerable<DeviceDto> PermissionHostScope()
    {
        var callerId = _sessionClient.SignedInUserId;
        // Access Permissions -> Hosts is strictly account-owned. An Administrator sees only the
        // Hosts invited/registered through their own account; ordinary users see their own Hosts.
        return _allDevices.Where(d =>
            d.IsApproved && !d.IsRevoked &&
            (d.OwnerUserId == callerId || (IsAdmin && d.OwnerUserId is null)));
    }

    private void ApplyPermissionViews()
    {
        var usersById = _allUsers
            .GroupBy(u => u.Id)
            .ToDictionary(g => g.Key, g => g.First().Email);
        var devicesById = _allDevices
            .GroupBy(d => d.Id)
            .ToDictionary(g => g.Key, g => g.First().DisplayName);
        var visibleHosts = PermissionHostScope().ToList();
        var visibleHostIds = visibleHosts.Select(d => d.Id).ToHashSet();

        PermissionViews.Clear();
        foreach (var p in _allPermissions.Where(p =>
                     visibleHostIds.Contains(p.DeviceId)
                     && (_permissionHostFilterId is not Guid hostId || p.DeviceId == hostId)
                     && (_permissionUserFilterId is not Guid userId || p.UserId == userId)))
        {
            PermissionViews.Add(new PermissionViewItem(
                p.Id,
                p.UserId,
                usersById.TryGetValue(p.UserId, out var email) ? email : p.UserId.ToString(),
                p.DeviceId,
                devicesById.TryGetValue(p.DeviceId, out var devName) ? devName : p.DeviceId.ToString(),
                p.Permissions,
                FormatPermissionsShort(p.Permissions),
                p.AllowUnattendedAccess,
                p.GrantedAt));
        }

        var hostTerm = PermissionDeviceSearchText.Trim();
        var hostRows = visibleHosts.AsEnumerable();
        if (hostTerm.Length > 0)
        {
            hostRows = hostRows.Where(d =>
                d.DisplayName.Contains(hostTerm, StringComparison.OrdinalIgnoreCase)
                || (d.ObservedPublicIp ?? string.Empty).Contains(hostTerm, StringComparison.OrdinalIgnoreCase)
                || (d.ReportedPrivateIp ?? string.Empty).Contains(hostTerm, StringComparison.OrdinalIgnoreCase));
        }

        PermissionHostRows.Clear();
        foreach (var device in hostRows.OrderBy(d => d.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            var summary = FormatPermissionsShort(device.ConsentedPermissions);
            PermissionHostRows.Add(new PermissionHostRow(
                device.Id,
                device.DisplayName,
                string.IsNullOrWhiteSpace(device.ObservedPublicIp)
                    ? (string.IsNullOrWhiteSpace(device.ReportedPrivateIp) ? "-" : device.ReportedPrivateIp!)
                    : device.ObservedPublicIp!,
                summary,
                device.OwnerUserId));
        }

        var userTerm = PermissionUserSearchText.Trim();
        var userRows = _allUsers
            .Where(u => !u.IsDeleted && (u.ActivatedAt is not null || AppRoles.IsAdministrator(u.Role)))
            .AsEnumerable();
        if (userTerm.Length > 0)
        {
            userRows = userRows.Where(u =>
                (u.Username ?? string.Empty).Contains(userTerm, StringComparison.OrdinalIgnoreCase)
                || u.Email.Contains(userTerm, StringComparison.OrdinalIgnoreCase)
                || u.Id.ToString().Contains(userTerm, StringComparison.OrdinalIgnoreCase));
        }

        PermissionUserRows.Clear();
        foreach (var user in userRows.OrderBy(u => u.Username ?? u.Email, StringComparer.OrdinalIgnoreCase))
        {
            var global = UserPermissionPolicy.Effective(user.PermissionCeiling, user.PermissionSelection);
            PermissionUserRows.Add(new PermissionUserRow(
                user.Id,
                AccountIdentity.DisplayUsername(user.Username ?? user.Email),
                user.Email,
                FormatPermissionsShort(global)));
        }
    }

    private void ApplyAuditFilters()
    {
        var combined = new List<AuditTimelineEntry>(_allAuditEvents.Count + _allAuthEvents.Count);
        foreach (var e in _allAuditEvents)
        {
            combined.Add(new AuditTimelineEntry(
                e.OccurredAt,
                CategorizeAuditEvent(e.EventType),
                e.EventType,
                e.ActorEmail,
                AuditSecretRedactor.Sanitize(e.Summary),
                e.TargetDeviceId,
                e.SessionId,
                "Audit"));
        }

        foreach (var a in _allAuthEvents)
        {
            var summary = a.Succeeded
                ? $"{a.SubjectType} authentication succeeded from {a.RemoteIp}."
                : $"{a.SubjectType} authentication failed from {a.RemoteIp}: {AuditSecretRedactor.Sanitize(a.FailureReason)}";
            combined.Add(new AuditTimelineEntry(
                a.OccurredAt,
                "Auth & Security",
                a.Succeeded ? "AuthEventSuccess" : "AuthEventFailure",
                a.SubjectIdentifier,
                summary,
                null,
                null,
                "Auth"));
        }

        IEnumerable<AuditTimelineEntry> query = combined.OrderByDescending(x => x.OccurredAt);
        if (!string.IsNullOrWhiteSpace(AuditCategoryFilter) && !string.Equals(AuditCategoryFilter, "All", StringComparison.OrdinalIgnoreCase))
            query = query.Where(x => string.Equals(x.Category, AuditCategoryFilter, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(AuditSearchText))
        {
            var term = AuditSearchText.Trim();
            query = query.Where(x =>
                x.EventType.Contains(term, StringComparison.OrdinalIgnoreCase)
                || x.Actor.Contains(term, StringComparison.OrdinalIgnoreCase)
                || x.Summary.Contains(term, StringComparison.OrdinalIgnoreCase)
                || x.Category.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        FilteredAuditEntries.Clear();
        foreach (var item in query.Take(350))
            FilteredAuditEntries.Add(item);

        OnPropertyChanged(nameof(AuditEmptyMessage));
    }

    private void ApplyControllerDeviceViews()
    {
        ControllerDevices.Clear();
        foreach (var c in _allControllerDevices.OrderByDescending(x => x.RegisteredAt))
            ControllerDevices.Add(c);
    }

    private void ApplyActivationKeyViews()
    {
        ActivationKeys.Clear();
        foreach (var k in _allActivationKeys.OrderByDescending(x => x.CreatedAt))
            ActivationKeys.Add(k);
    }

    private void ApplyNetworkFilters()
    {
        IEnumerable<AdminNetworkDeviceSummaryDto> devicesQuery = _allNetworkDevices;
        IEnumerable<NetworkHistoryEntryDto> historyQuery = _allNetworkHistory;

        if (!string.IsNullOrWhiteSpace(NetworkSearchText))
        {
            var term = NetworkSearchText.Trim();
            devicesQuery = devicesQuery.Where(d =>
                d.DeviceName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || d.EntityKind.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (d.OwnerEmail?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || (d.Current.ObservedPublicIp?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || (d.Current.ReportedPrivateIp?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || (d.Current.TurnRelayAddress?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || (d.Current.IntermediaryProxyAddress?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || d.DeviceId.ToString().Contains(term, StringComparison.OrdinalIgnoreCase));

            historyQuery = historyQuery.Where(h =>
                h.DeviceName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || h.EntityKind.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (h.ObservedPublicIp?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || (h.ReportedPrivateIp?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || (h.TurnRelayAddress?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || (h.IntermediaryProxyAddress?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || h.DeviceId.ToString().Contains(term, StringComparison.OrdinalIgnoreCase)
                || (h.SessionId?.ToString().Contains(term, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        FilteredNetworkDevices.Clear();
        foreach (var d in devicesQuery)
            FilteredNetworkDevices.Add(d);

        FilteredNetworkHistory.Clear();
        foreach (var h in historyQuery.Take(250))
            FilteredNetworkHistory.Add(h);
    }

    private void RaiseDashboardCountProperties()
    {
        OnPropertyChanged(nameof(TotalDevicesCount));
        OnPropertyChanged(nameof(SavedHostsCount));
        OnPropertyChanged(nameof(OnlineDevicesCount));
        OnPropertyChanged(nameof(OfflineDevicesCount));
        OnPropertyChanged(nameof(PendingDevicesCount));
        OnPropertyChanged(nameof(RevokedDevicesCount));
        OnPropertyChanged(nameof(ActiveSessionsCount));
        OnPropertyChanged(nameof(ActiveConnectionsCount));
        OnPropertyChanged(nameof(ActiveInvitationsCount));
        OnPropertyChanged(nameof(TrustedControllersCount));
        OnPropertyChanged(nameof(PendingControllersCount));
        OnPropertyChanged(nameof(HasPendingApprovals));
        OnPropertyChanged(nameof(FirstPendingDevice));
        OnPropertyChanged(nameof(PendingApprovalBannerText));
    }

    public string BuildRedactedDiagnosticsReport(string appVersion)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== Leo Access — LeoAccess Diagnostics Report ===");
        sb.AppendLine($"Generated UTC        : {DisplayTime.Format(DateTimeOffset.UtcNow)}");
        sb.AppendLine($"Application Version  : {appVersion}");
        sb.AppendLine($"OS Version           : {Environment.OSVersion.VersionString} (Build {Environment.OSVersion.Version.Build})");
        sb.AppendLine($"Workstation Name     : {_sessionClient.ControllerDeviceName}");
        sb.AppendLine($"User Device ID : {_sessionClient.ControllerDeviceId}");
        sb.AppendLine($"Key Fingerprint      : {(string.IsNullOrWhiteSpace(_sessionClient.ControllerKeyFingerprint) ? "(uninitialized)" : _sessionClient.ControllerKeyFingerprint)}");
        sb.AppendLine($"Signed In            : {IsSignedIn}");
        sb.AppendLine($"Trust Status         : {(IsSignedIn ? CurrentControllerTrustStatus.ToString() : "SignedOut")}");
        sb.AppendLine($"Live Connection      : {HubStatusText}");
        sb.AppendLine($"Server Health        : {AuditSecretRedactor.Sanitize(BackendHealthSummary)}");
        sb.AppendLine($"Saved Computers      : {SavedHostsCount} total ({OnlineDevicesCount} online, {OfflineDevicesCount} offline, {PendingDevicesCount} awaiting approval)");
        sb.AppendLine($"Active Sessions      : {ActiveSessionsCount}");
        sb.AppendLine($"Media Capabilities   : {LeoAccess.Media.MediaPipelineCapabilities.Current.StatusNote}");
        if (!string.IsNullOrWhiteSpace(ErrorMessage))
        {
            sb.AppendLine($"Latest Notice        : {AuditSecretRedactor.Sanitize(ErrorMessage)}");
        }
        sb.AppendLine("Security Note        : Tokens, passwords, and private keys are automatically redacted from this report.");
        return AuditSecretRedactor.Sanitize(sb.ToString());
    }

    private void SetError(string message, bool isConnectivityFailure = false)
    {
        HasError = true;
        ErrorMessage = UserFriendlyErrorMapper.ToFriendlyMessage(message);
        if (isConnectivityFailure)
            IsDisconnected = true;
        StatusBannerText = ErrorMessage;
    }

    private void EnsureAdminRole()
    {
        if (!IsSignedIn || !IsAdmin)
            throw new UnauthorizedAccessException("Administrator role is required for this operation.");
    }

    private void EnsureCanInviteRole()
    {
        if (!CanManageInvitations)
            throw new UnauthorizedAccessException("Authorised User or Administrator role is required to create invitations.");
    }

    public static string FormatTransportCandidateSummary(ControllerMediaDiagnosticsSnapshot snapshot, bool includeRelayAddress)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (string.IsNullOrWhiteSpace(snapshot.SelectedLocalCandidateType))
            return "Negotiating";

        var isRelay = string.Equals(snapshot.SelectedLocalCandidateType, "relay", StringComparison.OrdinalIgnoreCase)
            || string.Equals(snapshot.SelectedRemoteCandidateType, "relay", StringComparison.OrdinalIgnoreCase);
        var modeLabel = isRelay ? "TURN Relay" : "Direct WebRTC";

        if (includeRelayAddress)
        {
            var relaySuffix = string.IsNullOrWhiteSpace(snapshot.SelectedRelayServerAddress)
                ? string.Empty
                : $" via {snapshot.SelectedRelayServerAddress}";
            return $"{modeLabel} [{snapshot.SelectedLocalCandidateType}->{snapshot.SelectedRemoteCandidateType ?? "?"} ({snapshot.SelectedTransportProtocol ?? "?"}){relaySuffix}]";
        }

        // Strict IP privacy for non-Admin Controllers: never display relay server addresses or peer IPs.
        var proto = string.IsNullOrWhiteSpace(snapshot.SelectedTransportProtocol)
            ? string.Empty
            : $" ({snapshot.SelectedTransportProtocol})";
        return $"{modeLabel}{proto}";
    }

    public static string CategorizeAuditEvent(string eventType)
    {
        if (eventType.Contains("Invitation", StringComparison.OrdinalIgnoreCase)
            || eventType.Contains("EnrolmentToken", StringComparison.OrdinalIgnoreCase)
            || eventType.Contains("EnrolmentPackage", StringComparison.OrdinalIgnoreCase)
            || eventType.Contains("ReEnrolmentToken", StringComparison.OrdinalIgnoreCase))
        {
            return "Invitations";
        }

        if (eventType.Contains("ControlSession", StringComparison.OrdinalIgnoreCase)
            || eventType.Contains("Input", StringComparison.OrdinalIgnoreCase)
            || eventType.Contains("LocalHostRevokedSession", StringComparison.OrdinalIgnoreCase))
        {
            return "Remote Control";
        }

        if (eventType.Contains("Auth", StringComparison.OrdinalIgnoreCase)
            || eventType.Contains("Mfa", StringComparison.OrdinalIgnoreCase)
            || eventType.Contains("Passcode", StringComparison.OrdinalIgnoreCase)
            || eventType.Contains("RefreshToken", StringComparison.OrdinalIgnoreCase)
            || eventType.Contains("Lockout", StringComparison.OrdinalIgnoreCase)
            || eventType.Contains("StepUpReauth", StringComparison.OrdinalIgnoreCase)
            || eventType.Contains("User", StringComparison.OrdinalIgnoreCase))
        {
            return "Auth & Security";
        }

        if (eventType.Contains("Permission", StringComparison.OrdinalIgnoreCase))
            return "Permissions";

        if (eventType.Contains("Device", StringComparison.OrdinalIgnoreCase)
            || eventType.Contains("Enrol", StringComparison.OrdinalIgnoreCase))
        {
            return "Devices & Enrolment";
        }

        if (eventType.Contains("Session", StringComparison.OrdinalIgnoreCase))
            return "Sessions";

        return "Security & Connectivity";
    }

    public static string FormatPermissionsShort(DevicePermission perms)
    {
        var level = ConnectionAccessPolicy.RequestedLevel(perms);
        return level == ConnectionAccessLevel.None
            ? "View Only"
            : ConnectionAccessPolicy.DisplayName(level);
    }

    public async Task<IReadOnlyList<EmailTemplateSummaryDto>> LoadEmailTemplatesAsync(CancellationToken ct = default)
    {
        EnsureAdminRole();
        var templates = await _sessionClient.GetEmailTemplatesAsync(ct);
        _dispatchUi(() =>
        {
            EmailTemplates.Clear();
            foreach (var template in templates)
                EmailTemplates.Add(template);
        });
        StatusBannerText = $"Loaded {templates.Count} email notification templates.";
        return templates;
    }

    public async Task<EmailTemplateDto> GetEmailTemplateAsync(string key, CancellationToken ct = default)
    {
        EnsureAdminRole();
        return await _sessionClient.GetEmailTemplateAsync(key, ct);
    }

    public async Task<EmailTemplateDto> SaveEmailTemplateAsync(
        string key,
        string subject,
        string htmlBody,
        bool isEnabled,
        string? designJson = null,
        CancellationToken ct = default)
    {
        EnsureAdminRole();
        var updated = await _sessionClient.UpdateEmailTemplateAsync(
            key,
            new UpdateEmailTemplateRequestDto(subject, htmlBody, isEnabled, designJson),
            ct);
        StatusBannerText = $"Saved email template '{updated.Key}'.";
        return updated;
    }

    public async Task<RenderedEmailPreviewDto> PreviewEmailTemplateAsync(
        string key,
        string? subject,
        string? htmlBody,
        CancellationToken ct = default)
    {
        EnsureAdminRole();
        return await _sessionClient.PreviewEmailTemplateAsync(
            key,
            new PreviewEmailTemplateRequestDto(subject, htmlBody),
            ct);
    }

    public async Task<SendTemplateTestEmailResponseDto> SendEmailTemplateTestAsync(
        string key,
        string recipientEmail,
        string? subject,
        string? htmlBody,
        CancellationToken ct = default)
    {
        EnsureAdminRole();
        var result = await _sessionClient.SendTemplateTestEmailAsync(
            key,
            new SendTemplateTestEmailRequestDto(recipientEmail, subject, htmlBody),
            ct);
        StatusBannerText = result.Accepted
            ? $"Test email for '{key}' accepted by the mail relay for {result.RecipientEmail}."
            : $"Test email for '{key}' failed: {result.ErrorMessage}";
        return result;
    }

    public async Task<EmailTemplateDto> RestoreDefaultEmailTemplateAsync(string key, CancellationToken ct = default)
    {
        EnsureAdminRole();
        var restored = await _sessionClient.RestoreDefaultEmailTemplateAsync(key, ct);
        StatusBannerText = $"Restored default wording for '{key}'.";
        return restored;
    }

    public async Task<EmailProviderSettingsDto> LoadEmailProviderSettingsAsync(CancellationToken ct = default)
    {
        EnsureAdminRole();
        return await _sessionClient.GetEmailProviderSettingsAsync(ct);
    }

    public async Task<EmailProviderSettingsDto> SaveEmailProviderSettingsAsync(
        UpdateEmailProviderSettingsRequestDto request,
        CancellationToken ct = default)
    {
        EnsureAdminRole();
        if (!await EnsureStepUpVerifiedAsync(
                "Save Email Configuration",
                "Confirm your identity to update the SMTP provider used for automated notifications.",
                ct))
        {
            throw new OperationCanceledException("Email configuration update cancelled.");
        }
        var settings = await _sessionClient.UpdateEmailProviderSettingsAsync(request, ct);
        StatusBannerText = "Email provider settings saved.";
        return settings;
    }

    public async Task<EmailProviderTestResultDto> TestEmailProviderAsync(string recipientEmail, CancellationToken ct = default)
    {
        EnsureAdminRole();
        return await _sessionClient.TestEmailProviderAsync(recipientEmail, ct);
    }

    public async Task<IReadOnlyList<EmailDeliveryLogDto>> LoadEmailDeliveriesAsync(
        string? templateKey = null,
        int take = 50,
        CancellationToken ct = default)
    {
        EnsureAdminRole();
        var logs = await _sessionClient.ListEmailDeliveriesAsync(templateKey, take, ct);
        _dispatchUi(() =>
        {
            EmailDeliveries.Clear();
            foreach (var log in logs)
                EmailDeliveries.Add(log);
        });
        return logs;
    }

    public async Task<TransferAdministratorResponseDto> TransferAdministratorAsync(
        Guid targetUserId,
        CancellationToken ct = default)
    {
        EnsureAdminRole();
        var target = _allUsers.FirstOrDefault(u => u.Id == targetUserId);
        if (!await EnsureStepUpVerifiedAsync(
                "Transfer Administrator Access",
                $"Promote the selected User to Administrator. Target: '{target?.Email ?? targetUserId.ToString()}'? Your own account will become a Controller and both accounts will be signed out.",
                ct))
        {
            throw new OperationCanceledException("Administrator transfer cancelled.");
        }

        var result = await _sessionClient.TransferAdministratorAsync(targetUserId, ct);
        StatusBannerText =
            $"Administrator access transferred to {result.PromotedUserEmail}.";
        return result;
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
