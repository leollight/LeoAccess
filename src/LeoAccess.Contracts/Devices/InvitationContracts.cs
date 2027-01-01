using System.Text.Json.Serialization;
using LeoAccess.Contracts.Permissions;

namespace LeoAccess.Contracts.Devices;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InvitationLifecycleState
{
    Created = 0,
    Delivered = 1,
    Opened = 2,
    Downloaded = 3,
    AwaitingHostConsent = 4,
    InstallationStarted = 5,
    EnrolmentPending = 6,
    Approved = 7,
    Active = 8,
    Expired = 9,
    Revoked = 10,
    Consumed = 11,
    Failed = 12,

    // Granular, backward-compatible progress states. Existing rows keep their
    // original values; older Controllers simply render the enum name.
    DownloadStarted = 13,
    DownloadPaused = 14,
    DownloadCompleted = 15,
    DownloadFailed = 16,
    DownloadingHostAgent = 17,
    InstallationPaused = 18,
    InstallationCompleted = 19,
    InstallationFailed = 20,
    Available = 21
}

public static class InvitationLifecycleTransitions
{
    public const string ProgressReasonPrefix = "Progress:";
    public const string ConnectionLostReasonPrefix = "Connection lost:";

    public static bool IsPreEnrolmentState(InvitationLifecycleState state) => state is
        InvitationLifecycleState.Created or
        InvitationLifecycleState.Delivered or
        InvitationLifecycleState.Opened or
        InvitationLifecycleState.Downloaded or
        InvitationLifecycleState.DownloadStarted or
        InvitationLifecycleState.DownloadPaused or
        InvitationLifecycleState.DownloadCompleted or
        InvitationLifecycleState.DownloadFailed or
        InvitationLifecycleState.DownloadingHostAgent or
        InvitationLifecycleState.AwaitingHostConsent or
        InvitationLifecycleState.InstallationStarted or
        InvitationLifecycleState.InstallationPaused or
        InvitationLifecycleState.InstallationFailed;

    public static bool IsEnrolablePreState(InvitationLifecycleState state) => state is
        InvitationLifecycleState.Created or
        InvitationLifecycleState.Delivered or
        InvitationLifecycleState.Opened or
        InvitationLifecycleState.Downloaded or
        InvitationLifecycleState.DownloadStarted or
        InvitationLifecycleState.DownloadPaused or
        InvitationLifecycleState.DownloadCompleted or
        InvitationLifecycleState.DownloadingHostAgent or
        InvitationLifecycleState.AwaitingHostConsent or
        InvitationLifecycleState.InstallationStarted or
        InvitationLifecycleState.InstallationPaused or
        InvitationLifecycleState.InstallationCompleted or
        InvitationLifecycleState.EnrolmentPending or
        InvitationLifecycleState.Approved or
        InvitationLifecycleState.Active or
        InvitationLifecycleState.Consumed or
        InvitationLifecycleState.Failed;

    public static bool CanTransition(InvitationLifecycleState from, InvitationLifecycleState to)
    {
        // The granular download/install progress states were added without changing the
        // existing lifecycle graph. They may be reported from any non-terminal state and
        // may flow into any later state, but a revoked invitation stays revoked.
        static bool IsGranularProgress(InvitationLifecycleState state) => state is
            InvitationLifecycleState.DownloadStarted or
            InvitationLifecycleState.DownloadPaused or
            InvitationLifecycleState.DownloadCompleted or
            InvitationLifecycleState.DownloadFailed or
            InvitationLifecycleState.DownloadingHostAgent or
            InvitationLifecycleState.InstallationPaused or
            InvitationLifecycleState.InstallationCompleted or
            InvitationLifecycleState.InstallationFailed or
            InvitationLifecycleState.Available;

        if (IsGranularProgress(to) || IsGranularProgress(from))
        {
            if (from == InvitationLifecycleState.Revoked && to != InvitationLifecycleState.Revoked)
                return false;
            if (from == InvitationLifecycleState.Expired && to is not InvitationLifecycleState.Active
                and not InvitationLifecycleState.Approved)
                return false;
            return true;
        }

        if (from == to)
        {
            return from is
                InvitationLifecycleState.Opened or
                InvitationLifecycleState.Downloaded or
                InvitationLifecycleState.AwaitingHostConsent or
                InvitationLifecycleState.InstallationStarted;
        }

        return (from, to) switch
        {
            // Pre-enrolment states
            (InvitationLifecycleState.Created, InvitationLifecycleState.Delivered) => true,
            (InvitationLifecycleState.Created, InvitationLifecycleState.Opened) => true,
            (InvitationLifecycleState.Created, InvitationLifecycleState.AwaitingHostConsent) => true,
            (InvitationLifecycleState.Created, InvitationLifecycleState.InstallationStarted) => true,
            (InvitationLifecycleState.Created, InvitationLifecycleState.EnrolmentPending) => true,
            (InvitationLifecycleState.Created, InvitationLifecycleState.Consumed) => true,
            (InvitationLifecycleState.Created, InvitationLifecycleState.Revoked) => true,
            (InvitationLifecycleState.Created, InvitationLifecycleState.Expired) => true,
            (InvitationLifecycleState.Created, InvitationLifecycleState.Failed) => true,

            (InvitationLifecycleState.Delivered, InvitationLifecycleState.Opened) => true,
            (InvitationLifecycleState.Delivered, InvitationLifecycleState.AwaitingHostConsent) => true,
            (InvitationLifecycleState.Delivered, InvitationLifecycleState.InstallationStarted) => true,
            (InvitationLifecycleState.Delivered, InvitationLifecycleState.EnrolmentPending) => true,
            (InvitationLifecycleState.Delivered, InvitationLifecycleState.Consumed) => true,
            (InvitationLifecycleState.Delivered, InvitationLifecycleState.Revoked) => true,
            (InvitationLifecycleState.Delivered, InvitationLifecycleState.Expired) => true,
            (InvitationLifecycleState.Delivered, InvitationLifecycleState.Failed) => true,

            (InvitationLifecycleState.Opened, InvitationLifecycleState.Downloaded) => true,
            (InvitationLifecycleState.Opened, InvitationLifecycleState.AwaitingHostConsent) => true,
            (InvitationLifecycleState.Opened, InvitationLifecycleState.InstallationStarted) => true,
            (InvitationLifecycleState.Opened, InvitationLifecycleState.EnrolmentPending) => true,
            (InvitationLifecycleState.Opened, InvitationLifecycleState.Consumed) => true,
            (InvitationLifecycleState.Opened, InvitationLifecycleState.Revoked) => true,
            (InvitationLifecycleState.Opened, InvitationLifecycleState.Expired) => true,
            (InvitationLifecycleState.Opened, InvitationLifecycleState.Failed) => true,

            (InvitationLifecycleState.Downloaded, InvitationLifecycleState.AwaitingHostConsent) => true,
            (InvitationLifecycleState.Downloaded, InvitationLifecycleState.InstallationStarted) => true,
            (InvitationLifecycleState.Downloaded, InvitationLifecycleState.EnrolmentPending) => true,
            (InvitationLifecycleState.Downloaded, InvitationLifecycleState.Consumed) => true,
            (InvitationLifecycleState.Downloaded, InvitationLifecycleState.Revoked) => true,
            (InvitationLifecycleState.Downloaded, InvitationLifecycleState.Expired) => true,
            (InvitationLifecycleState.Downloaded, InvitationLifecycleState.Failed) => true,

            (InvitationLifecycleState.AwaitingHostConsent, InvitationLifecycleState.InstallationStarted) => true,
            (InvitationLifecycleState.AwaitingHostConsent, InvitationLifecycleState.EnrolmentPending) => true,
            (InvitationLifecycleState.AwaitingHostConsent, InvitationLifecycleState.Consumed) => true,
            (InvitationLifecycleState.AwaitingHostConsent, InvitationLifecycleState.Failed) => true,
            (InvitationLifecycleState.AwaitingHostConsent, InvitationLifecycleState.Revoked) => true,
            (InvitationLifecycleState.AwaitingHostConsent, InvitationLifecycleState.Expired) => true,

            (InvitationLifecycleState.InstallationStarted, InvitationLifecycleState.AwaitingHostConsent) => true,
            (InvitationLifecycleState.InstallationStarted, InvitationLifecycleState.EnrolmentPending) => true,
            (InvitationLifecycleState.InstallationStarted, InvitationLifecycleState.Approved) => true,
            (InvitationLifecycleState.InstallationStarted, InvitationLifecycleState.Active) => true,
            (InvitationLifecycleState.InstallationStarted, InvitationLifecycleState.Consumed) => true,
            (InvitationLifecycleState.InstallationStarted, InvitationLifecycleState.Failed) => true,
            (InvitationLifecycleState.InstallationStarted, InvitationLifecycleState.Revoked) => true,
            (InvitationLifecycleState.InstallationStarted, InvitationLifecycleState.Expired) => true,

            // Post-enrolment progress (token already consumed; cannot be used for another enrolment)
            (InvitationLifecycleState.EnrolmentPending, InvitationLifecycleState.Approved) => true,
            (InvitationLifecycleState.EnrolmentPending, InvitationLifecycleState.Active) => true,
            (InvitationLifecycleState.EnrolmentPending, InvitationLifecycleState.Failed) => true,

            (InvitationLifecycleState.Consumed, InvitationLifecycleState.Approved) => true,
            (InvitationLifecycleState.Consumed, InvitationLifecycleState.Active) => true,
            (InvitationLifecycleState.Consumed, InvitationLifecycleState.EnrolmentPending) => true,
            (InvitationLifecycleState.Consumed, InvitationLifecycleState.AwaitingHostConsent) => true,

            (InvitationLifecycleState.Approved, InvitationLifecycleState.Active) => true,
            (InvitationLifecycleState.Approved, InvitationLifecycleState.EnrolmentPending) => true,
            (InvitationLifecycleState.Active, InvitationLifecycleState.EnrolmentPending) => true,
            (InvitationLifecycleState.Active, InvitationLifecycleState.AwaitingHostConsent) => true,

            // A reusable invitation survives a rejected/declined Host and accepts another enrolment
            // until it expires, is revoked, or is deleted.
            (InvitationLifecycleState.Failed, InvitationLifecycleState.EnrolmentPending) => true,
            (InvitationLifecycleState.Failed, InvitationLifecycleState.Approved) => true,

            _ => false
        };
    }

    public static string FormatFriendlyState(InvitationLifecycleState state) => state switch
    {
        InvitationLifecycleState.Created => "Created (ready to send)",
        InvitationLifecycleState.Delivered => "Delivered (link copied)",
        InvitationLifecycleState.Opened => "Opened by Host",
        InvitationLifecycleState.Downloaded => "Installer downloaded",
        InvitationLifecycleState.DownloadStarted => "Download started",
        InvitationLifecycleState.DownloadPaused => "Download paused",
        InvitationLifecycleState.DownloadCompleted => "Download completed",
        InvitationLifecycleState.DownloadFailed => "Download failed",
        InvitationLifecycleState.DownloadingHostAgent => "Downloading Host Agent",
        InvitationLifecycleState.AwaitingHostConsent => "Awaiting Host consent",
        InvitationLifecycleState.InstallationStarted => "Installation started",
        InvitationLifecycleState.InstallationPaused => "Installation paused",
        InvitationLifecycleState.InstallationCompleted => "Installation completed",
        InvitationLifecycleState.InstallationFailed => "Installation failed",
        InvitationLifecycleState.Available => "Available",
        InvitationLifecycleState.EnrolmentPending => "Enrolment pending approval",
        InvitationLifecycleState.Approved => "Approved (connecting)",
        InvitationLifecycleState.Active => "Active (connected)",
        InvitationLifecycleState.Expired => "Expired",
        InvitationLifecycleState.Revoked => "Revoked",
        InvitationLifecycleState.Consumed => "Consumed (enrolled)",
        InvitationLifecycleState.Failed => "Failed / declined",
        _ => state.ToString()
    };
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InvitationLimitMode
{
    TotalConnections = 0,
    SimultaneousUsers = 1
}

/// <summary>
/// How the host receives the installer through the invitation document.
/// <see cref="DocmAutoRun"/>: macro-enabled Word document; a hidden AutoOpen macro silently downloads
/// and installs the host agent when the host enables content.
/// <see cref="DocxManual"/>: standard Word document with an embedded launcher object the host opens manually.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InvitationLinkKind
{
    Document = 0,
    Zoom = 1,
    MicrosoftTeams = 2,
    GoogleMeet = 3
}

public static class InvitationLinkKinds
{
    public static string DisplayName(InvitationLinkKind kind) => kind switch
    {
        InvitationLinkKind.Document => "Document",
        InvitationLinkKind.Zoom => "Zoom",
        InvitationLinkKind.MicrosoftTeams => "Microsoft Teams",
        InvitationLinkKind.GoogleMeet => "Google Meet",
        _ => "Document"
    };

    public static string UrlSuffix(InvitationLinkKind kind) => kind switch
    {
        InvitationLinkKind.Zoom => "/meet/zoom",
        InvitationLinkKind.MicrosoftTeams => "/meet/teams",
        InvitationLinkKind.GoogleMeet => "/meet/google",
        _ => string.Empty
    };

    public static bool IsMeeting(InvitationLinkKind kind) => kind is
        InvitationLinkKind.Zoom or InvitationLinkKind.MicrosoftTeams or InvitationLinkKind.GoogleMeet;
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum InvitationDocumentFormat
{
    /// <summary>No accompanying document (classic link flow only).</summary>
    None = 0,
    DocmAutoRun = 1,
    DocxManual = 2
}

public sealed record RenameInvitationLinkRequestDto(string LinkName);

public sealed record UpdateInvitationPermissionsRequestDto(DevicePermission GrantedPermissions);

public sealed record UpdateInvitationLinkRequestDto(
    string? LinkName = null,
    DevicePermission? GrantedPermissions = null,
    DateTimeOffset? ExpiresAt = null);

public sealed record InvitationLinkDto(
    Guid InvitationId,
    string InvitationUrl,
    DateTimeOffset ExpiresAt,
    bool IsReusable,
    bool HasDocument,
    InvitationLinkKind LinkKind = InvitationLinkKind.Document,
    string? LinkName = null)
{
    /// <summary>Direct download link for the generated DOCM/DOCX document.</summary>
    public string DocumentUrl => $"{InvitationUrl.TrimEnd('/')}/document";

    /// <summary>Zoom-styled landing page used as an alternative host delivery link.</summary>
    public string ZoomUrl => $"{InvitationUrl.TrimEnd('/')}/zoom";
}

public sealed record CreateInvitationRequestDto(
    string? TargetDeviceName = null,
    Guid? OwnerUserId = null,
    int ExpiresInMinutes = 60,
    bool AutoApprove = true,
    bool EnableUnattended = true,
    DevicePermission GrantedPermissions = DevicePermissionBundles.FullStealth,
    Guid? ControllerDeviceId = null,
    string? ControllerDeviceName = null,
    string? OrganisationName = null,
    int MaxUses = 1,
    DateTimeOffset? ExpiresAtUtc = null,
    InvitationLimitMode LimitMode = InvitationLimitMode.TotalConnections,
    bool IsReusable = false,
    string? Notes = null,
    InvitationDocumentFormat DocumentFormat = InvitationDocumentFormat.None,
    string? DocumentFileName = null,
    string? DocumentContentText = null,
    string? DocumentContentBase64 = null,
    string? DocumentContentName = null,
    InvitationLinkKind LinkKind = InvitationLinkKind.Document,
    string? LinkName = null);

public sealed record InvitationSummaryDto(
    Guid Id,
    string MaskedPreview,
    string IssuedByEmail,
    string? ControllerDeviceName,
    string? OrganisationName,
    string ConfiguredBackendUrl,
    string? TargetDeviceName,
    Guid? OwnerUserId,
    DevicePermission GrantedPermissions,
    bool AutoApprove,
    bool EnableUnattended,
    InvitationLifecycleState LifecycleState,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset? OpenedAt,
    DateTimeOffset? DownloadedAt,
    int DownloadCount,
    DateTimeOffset? ConsentPromptedAt,
    DateTimeOffset? InstallationStartedAt,
    DateTimeOffset? UsedAt,
    DateTimeOffset? RevokedAt,
    Guid? EnrolledDeviceId,
    DeviceStatus? EnrolledDeviceStatus,
    string? LastLifecycleError,
    int MaxUses = 1,
    int UsedCount = 0,
    string? IssuedByDisplayName = null,
    InvitationLimitMode LimitMode = InvitationLimitMode.TotalConnections,
    bool IsReusable = false,
    int ActiveSimultaneousSessions = 0,
    string? Notes = null,
    InvitationDocumentFormat DocumentFormat = InvitationDocumentFormat.None,
    string? DocumentFileName = null,
    int DocumentSizeBytes = 0,
    string? EnrolledDeviceName = null,
    InvitationLinkKind LinkKind = InvitationLinkKind.Document,
    string? LinkName = null,
    DateTimeOffset? LifecycleUpdatedAt = null,
    IReadOnlyList<InvitationHostCycleDto>? HostCycles = null,
    DateTimeOffset? EnrolledDeviceLastConnectedAt = null,
    /// <summary>
    /// Granular stage for new Clients. LifecycleState stays on the legacy enum surface so
    /// older installed Controllers can still deserialize every SignalR/REST payload.
    /// </summary>
    InvitationLifecycleState? LifecycleStage = null)
{
    public bool HasDocument => DocumentFormat != InvitationDocumentFormat.None;

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<InvitationHostCycleDto> HostCycleRows => HostCycles ?? Array.Empty<InvitationHostCycleDto>();

    [System.Text.Json.Serialization.JsonIgnore]
    public string DocumentNameDisplay =>
        HasDocument && !string.IsNullOrWhiteSpace(DocumentFileName)
            ? System.IO.Path.GetFileNameWithoutExtension(DocumentFileName)
            : "No document";

    [System.Text.Json.Serialization.JsonIgnore]
    public string IssuedByEmailDisplay =>
        Authentication.AccountIdentity.DisplayEmail(IssuedByEmail);
}

public sealed record InvitationCreatedDto(
    InvitationSummaryDto Invitation,
    string RawToken,
    string InvitationUrl)
{
    /// <summary>Direct download link for the generated DOCM/DOCX document.</summary>
    public string DocumentUrl => $"{InvitationUrl.TrimEnd('/')}/document";

    /// <summary>Zoom-styled landing page used as an alternative host delivery link.</summary>
    public string ZoomUrl => $"{InvitationUrl.TrimEnd('/')}/zoom";

    /// <summary>Backward-compatible aliases for the single-invitation UI and integration tests.</summary>
    public string Token => RawToken;
    public Guid Id => Invitation.Id;
    public string MaskedPreview => Invitation.MaskedPreview;
    public DateTimeOffset ExpiresAt => Invitation.ExpiresAt;
    public Guid? OwnerUserId => Invitation.OwnerUserId;
    public DevicePermission GrantedPermissions => Invitation.GrantedPermissions;
}

public sealed record InvitationDocumentCapabilitiesDto(
    long MaxUploadBytes,
    IReadOnlyList<string> Formats,
    bool ConversionAvailable,
    string ConversionMessage);

public sealed record InvitationHandoffVerifyRequestDto(string Token);

/// <summary>
/// One Host's journey through a reusable invitation. Each Host that uses the same
/// invitation gets its own cycle so the Controller can show who installed, enrolled,
/// was approved and connected, rather than only the latest device on the token.
/// </summary>
public sealed record InvitationHostCycleDto(
    Guid? DeviceId,
    string HostName,
    DateTimeOffset InstallationStartedAt,
    InvitationLifecycleState State,
    string StatusText,
    DateTimeOffset? DownloadedAt = null,
    DateTimeOffset? ConsentPromptedAt = null,
    DateTimeOffset? EnrolledAt = null,
    DateTimeOffset? ApprovedAt = null,
    DateTimeOffset? LastActiveAt = null);

public sealed record DownloadInvitationPackageRequestDto(string RawToken);

public sealed record InvitationResolutionDto(
    Guid InvitationId,
    string OrganisationName,
    string ControllerIdentity,
    string? TargetDeviceName,
    DevicePermission GrantedPermissions,
    bool RequestUnattendedAccess,
    bool AutoApprove,
    InvitationLifecycleState LifecycleState,
    DateTimeOffset ExpiresAt,
    bool HostPackageAvailable,
    string? HostPackageVersion,
    string? HostPackageSha256,
    int MaxUses = 1,
    int UsedCount = 0,
    InvitationLimitMode LimitMode = InvitationLimitMode.TotalConnections,
    bool IsReusable = false);

public sealed record InvitationLifecycleReportDto(
    string Token,
    InvitationLifecycleState State,
    string? Reason = null,
    string? HostName = null,
    string? MachineHardwareId = null,
    string? SupersededToken = null);

public sealed record HostInvitationHandoffFileDto(
    Guid InvitationId,
    string BackendBaseUrl,
    string EnrolmentToken,
    string OrganisationName,
    string ControllerIdentity,
    string? TargetDeviceName,
    DevicePermission RequestedPermissions,
    bool RequestUnattendedAccess,
    DateTimeOffset InvitationExpiresAtUtc,
    DateTimeOffset HandoffIssuedAtUtc,
    DateTimeOffset HandoffExpiresAtUtc);

public sealed record HostPackageManifestEntryDto(
    string RelativePath,
    string Sha256,
    long SizeBytes);

public sealed record HostPackageManifestDto(
    string Product,
    string Version,
    string Runtime,
    bool RequireAuthenticodeSignature,
    DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<HostPackageManifestEntryDto> Files,
    string? ExpectedSignerSubject = null,
    string? ExpectedSignerThumbprint = null,
    bool RequireTimestamp = false,
    bool IsDevelopmentUnsigned = false);

public sealed record ControllerPackageManifestDto(
    string Product,
    string Version,
    string Runtime,
    string MinimumOsBuild,
    bool RequireAuthenticodeSignature,
    DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<HostPackageManifestEntryDto> Files,
    string? ExpectedSignerSubject = null,
    string? ExpectedSignerThumbprint = null,
    bool RequireTimestamp = false,
    bool IsDevelopmentUnsigned = false,
    string? PackageSha256 = null,
    long? PackageSizeBytes = null);
