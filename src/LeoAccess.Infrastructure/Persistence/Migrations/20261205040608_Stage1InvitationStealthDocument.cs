using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace LeoAccess.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Stage1InvitationStealthDocument : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "audit_events",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EventType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ActorUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    ActorEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    TargetDeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    Summary = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_audit_events", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "authentication_events",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SubjectType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    SubjectIdentifier = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Succeeded = table.Column<bool>(type: "boolean", nullable: false),
                    FailureReason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    RemoteIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_authentication_events", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "controller_activation_keys",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    KeyHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    KeyPreview = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    IssuedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    IssuedByEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    TargetRole = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "Controller"),
                    AssignedEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    MaxHostQuota = table.Column<int>(type: "integer", nullable: false),
                    InitialHostCredits = table.Column<int>(type: "integer", nullable: false, defaultValue: 10),
                    MaxUses = table.Column<int>(type: "integer", nullable: false),
                    UsedCount = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevokedByEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    LastUsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Note = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_controller_activation_keys", x => x.Id);
                    table.CheckConstraint("CK_controller_activation_keys_TargetRole_ControllerOnly", "\"TargetRole\" = 'Controller'");
                });

            migrationBuilder.CreateTable(
                name: "credit_redemption_codes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CodeHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CodePreview = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Credits = table.Column<int>(type: "integer", nullable: false),
                    IssuedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    IssuedByEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Note = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevokedByEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    RedeemedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RedeemedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    RedeemedByEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_credit_redemption_codes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "deployment_settings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Environment = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    BackendBaseUrl = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    TurnHost = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    TurnPort = table.Column<int>(type: "integer", nullable: false),
                    TurnTransport = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TurnRealm = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    RelayOnly = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    StunUrls = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    ReplacementBackendBaseUrl = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    PreviousBackendBaseUrl = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    MigrationStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "None"),
                    ConfigVersion = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                    MigrationStartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    MigrationCompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_deployment_settings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "devices",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    OperatingSystem = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AppVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    IsApproved = table.Column<bool>(type: "boolean", nullable: false),
                    IsRevoked = table.Column<bool>(type: "boolean", nullable: false),
                    UnattendedAccessEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    ConsentedPermissions = table.Column<int>(type: "integer", nullable: false, defaultValue: 15),
                    ConsentedUnattendedAccess = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    OwnerEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    MachineHardwareId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    EnrolmentMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    EnrolledViaTokenId = table.Column<Guid>(type: "uuid", nullable: true),
                    MonitorCount = table.Column<int>(type: "integer", nullable: false),
                    SupportsWindowsGraphicsCapture = table.Column<bool>(type: "boolean", nullable: false),
                    SupportsDxgiDuplication = table.Column<bool>(type: "boolean", nullable: false),
                    PreferredEncoder = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    SupportsHardwareEncoding = table.Column<bool>(type: "boolean", nullable: false),
                    SupportsAudioCapture = table.Column<bool>(type: "boolean", nullable: false),
                    RegisteredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastOnlineAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastConnectedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastDisconnectedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReconnectedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FailedAuthCount = table.Column<int>(type: "integer", nullable: false),
                    AuthLockoutEnd = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastObservedPublicIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    LastReportedPrivateIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    LastIntermediaryProxyIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    FirstObservedNetworkAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastObservedNetworkAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_devices", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "enrolment_packages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetDeviceName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    AutoApprove = table.Column<bool>(type: "boolean", nullable: false),
                    EnableUnattendedAccess = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_enrolment_packages", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "enrolment_tokens",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TokenPreview = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    IssuedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    IssuedByEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    IssuedByDisplayName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ControllerDeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                    ControllerDeviceName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    OrganisationName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ConfiguredBackendUrl = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    OwnerEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    TargetDeviceName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    TargetDeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                    PackageId = table.Column<Guid>(type: "uuid", nullable: true),
                    AutoApproveOnEnrol = table.Column<bool>(type: "boolean", nullable: false),
                    EnableUnattendedOnEnrol = table.Column<bool>(type: "boolean", nullable: false),
                    GrantedPermissions = table.Column<int>(type: "integer", nullable: false, defaultValue: 15),
                    LifecycleState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "Created"),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    DeliveredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    OpenedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DownloadedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    DownloadCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    ConsentPromptedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    InstallationStartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LifecycleUpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastLifecycleError = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    UsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UsedByDeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevokedByEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    HostProfileId = table.Column<Guid>(type: "uuid", nullable: true),
                    HostBuildId = table.Column<Guid>(type: "uuid", nullable: true),
                    HostProfileVersion = table.Column<int>(type: "integer", nullable: true),
                    HostProfileName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    BrandingSnapshotJson = table.Column<string>(type: "text", nullable: true),
                    MaxUses = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    UsedCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    LimitMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "TotalConnections"),
                    IsReusable = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    Notes = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    DocumentFormat = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "None"),
                    DocumentFileName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    DocumentContentText = table.Column<string>(type: "text", nullable: true),
                    DocumentContentBase64 = table.Column<string>(type: "text", nullable: true),
                    DocumentContentName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    DocumentBytes = table.Column<byte[]>(type: "bytea", nullable: true),
                    DocumentGeneratedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_enrolment_tokens", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "network_observations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EntityKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    DeviceName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: true),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ObservedPublicIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ReportedPrivateIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    TurnRelayAddress = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    IntermediaryProxyAddress = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ConnectionMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    FirstObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    IsCurrent = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_network_observations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "revoked_credentials",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CredentialJti = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                    UserId = table.Column<Guid>(type: "uuid", nullable: true),
                    Reason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_revoked_credentials", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "system_bootstrap",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ClaimedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClaimedByEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ClaimedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_system_bootstrap", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "users",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Username = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, defaultValue: ""),
                    DisplayName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    PasswordHash = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Role = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "Controller"),
                    MfaEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    EmailTwoFactorEnabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    IsDisabled = table.Column<bool>(type: "boolean", nullable: false),
                    EmailVerified = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    EmailVerifiedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SecurityStamp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, defaultValue: ""),
                    FailedLoginCount = table.Column<int>(type: "integer", nullable: false),
                    LockoutEnd = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    MaxHostQuota = table.Column<int>(type: "integer", nullable: false, defaultValue: 10),
                    HostCreditBalance = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    ActivatedViaKeyId = table.Column<Guid>(type: "uuid", nullable: true),
                    ActivatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_users", x => x.Id);
                    table.CheckConstraint("CK_users_Role_Valid", "\"Role\" IN ('Administrator', 'Controller')");
                });

            migrationBuilder.CreateTable(
                name: "device_challenges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    NonceHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_device_challenges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_device_challenges_devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "device_keys",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    PublicKeyBase64 = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    Fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_device_keys", x => x.Id);
                    table.ForeignKey(
                        name: "FK_device_keys_devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "controller_devices",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    DeviceName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    OperatingSystem = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AppVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PublicKeyFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TrustStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RegisteredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ApprovedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ApprovedByEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RevokedByEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    RevocationReason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    LastObservedPublicIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    LastReportedPrivateIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    LastIntermediaryProxyIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    FirstObservedNetworkAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastObservedNetworkAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_controller_devices", x => x.Id);
                    table.ForeignKey(
                        name: "FK_controller_devices_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "device_permissions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Permissions = table.Column<int>(type: "integer", nullable: false),
                    AllowUnattendedAccess = table.Column<bool>(type: "boolean", nullable: false),
                    GrantedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_device_permissions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_device_permissions_devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_device_permissions_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "email_two_factor_challenges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    CodeHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AttemptCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    MaxAttempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 5),
                    ResendCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    LastSentAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    InvalidatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RequestedFromIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_email_two_factor_challenges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_email_two_factor_challenges_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "email_verification_tokens",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    InvalidatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RequestedFromIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_email_verification_tokens", x => x.Id);
                    table.ForeignKey(
                        name: "FK_email_verification_tokens_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "host_credit_transactions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Delta = table.Column<int>(type: "integer", nullable: false),
                    BalanceAfter = table.Column<int>(type: "integer", nullable: false),
                    TransactionType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Reason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    ActorUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    ActorEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: true),
                    HostDeviceId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreditCodeId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_host_credit_transactions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_host_credit_transactions_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "host_identity_profiles",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    OwnerEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ProfileName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    IsArchived = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    BrandingJson = table.Column<string>(type: "text", nullable: false),
                    VersionHistoryJson = table.Column<string>(type: "text", nullable: true),
                    CustomIconFileName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    CustomIconSha256 = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    CustomIconStoragePath = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_host_identity_profiles", x => x.Id);
                    table.ForeignKey(
                        name: "FK_host_identity_profiles_users_OwnerUserId",
                        column: x => x.OwnerUserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "password_reset_tokens",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    InvalidatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    RequestedFromIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_password_reset_tokens", x => x.Id);
                    table.ForeignKey(
                        name: "FK_password_reset_tokens_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "refresh_tokens",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReplacedByTokenHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    CreatedByIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_refresh_tokens", x => x.Id);
                    table.ForeignKey(
                        name: "FK_refresh_tokens_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "sessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    HostDeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ControllerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    ControllerDeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ControllerDeviceName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RelayOnlyEnforced = table.Column<bool>(type: "boolean", nullable: false),
                    SelectedCandidateType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    SelectedRelayAddress = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    RequestUnattended = table.Column<bool>(type: "boolean", nullable: false),
                    HostPublicIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    HostPrivateIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ControllerPublicIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ControllerPrivateIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ConnectionMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConnectedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    EndedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    EndReason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sessions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_sessions_devices_HostDeviceId",
                        column: x => x.HostDeviceId,
                        principalTable: "devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_sessions_users_ControllerUserId",
                        column: x => x.ControllerUserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "user_mfa",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProtectedTotpSecret = table.Column<string>(type: "text", nullable: false),
                    IsVerified = table.Column<bool>(type: "boolean", nullable: false),
                    ConfiguredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_mfa", x => x.Id);
                    table.ForeignKey(
                        name: "FK_user_mfa_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_mfa_recovery_codes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    CodeHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_mfa_recovery_codes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_user_mfa_recovery_codes_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "host_profile_builds",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProfileId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProfileVersion = table.Column<int>(type: "integer", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "Pending"),
                    Mode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, defaultValue: "Unavailable"),
                    ExecutableFileName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    BrandingSnapshotJson = table.Column<string>(type: "text", nullable: false),
                    ArtifactFileName = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    ArtifactStoragePath = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    StagedPackageDirectory = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    ArtifactSizeBytes = table.Column<long>(type: "bigint", nullable: true),
                    ArtifactSha256 = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    CapabilitiesJson = table.Column<string>(type: "text", nullable: true),
                    BuildLog = table.Column<string>(type: "text", nullable: true),
                    ErrorMessage = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_host_profile_builds", x => x.Id);
                    table.ForeignKey(
                        name: "FK_host_profile_builds_host_identity_profiles_ProfileId",
                        column: x => x.ProfileId,
                        principalTable: "host_identity_profiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "session_events",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                    PreviousState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    NewState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ActorIdentity = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Note = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_session_events", x => x.Id);
                    table.ForeignKey(
                        name: "FK_session_events_sessions_SessionId",
                        column: x => x.SessionId,
                        principalTable: "sessions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_audit_events_OccurredAt",
                table: "audit_events",
                column: "OccurredAt");

            migrationBuilder.CreateIndex(
                name: "IX_authentication_events_OccurredAt",
                table: "authentication_events",
                column: "OccurredAt");

            migrationBuilder.CreateIndex(
                name: "IX_controller_activation_keys_ExpiresAt",
                table: "controller_activation_keys",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_controller_activation_keys_KeyHash",
                table: "controller_activation_keys",
                column: "KeyHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_controller_devices_TrustStatus",
                table: "controller_devices",
                column: "TrustStatus");

            migrationBuilder.CreateIndex(
                name: "IX_controller_devices_UserId",
                table: "controller_devices",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_credit_redemption_codes_CodeHash",
                table: "credit_redemption_codes",
                column: "CodeHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_credit_redemption_codes_ExpiresAt",
                table: "credit_redemption_codes",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_device_challenges_DeviceId_ExpiresAt",
                table: "device_challenges",
                columns: new[] { "DeviceId", "ExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_device_challenges_NonceHash",
                table: "device_challenges",
                column: "NonceHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_device_keys_DeviceId",
                table: "device_keys",
                column: "DeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_device_keys_Fingerprint",
                table: "device_keys",
                column: "Fingerprint",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_device_permissions_DeviceId",
                table: "device_permissions",
                column: "DeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_device_permissions_UserId_DeviceId",
                table: "device_permissions",
                columns: new[] { "UserId", "DeviceId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_devices_MachineHardwareId",
                table: "devices",
                column: "MachineHardwareId");

            migrationBuilder.CreateIndex(
                name: "IX_devices_OwnerUserId",
                table: "devices",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_email_two_factor_challenges_ExpiresAt",
                table: "email_two_factor_challenges",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_email_two_factor_challenges_UserId",
                table: "email_two_factor_challenges",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_email_verification_tokens_ExpiresAt",
                table: "email_verification_tokens",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_email_verification_tokens_TokenHash",
                table: "email_verification_tokens",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_email_verification_tokens_UserId",
                table: "email_verification_tokens",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_enrolment_packages_OwnerUserId",
                table: "enrolment_packages",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_enrolment_packages_TokenId",
                table: "enrolment_packages",
                column: "TokenId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_enrolment_tokens_HostBuildId",
                table: "enrolment_tokens",
                column: "HostBuildId");

            migrationBuilder.CreateIndex(
                name: "IX_enrolment_tokens_HostProfileId",
                table: "enrolment_tokens",
                column: "HostProfileId");

            migrationBuilder.CreateIndex(
                name: "IX_enrolment_tokens_LifecycleState",
                table: "enrolment_tokens",
                column: "LifecycleState");

            migrationBuilder.CreateIndex(
                name: "IX_enrolment_tokens_PackageId",
                table: "enrolment_tokens",
                column: "PackageId");

            migrationBuilder.CreateIndex(
                name: "IX_enrolment_tokens_TokenHash",
                table: "enrolment_tokens",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_host_credit_transactions_IdempotencyKey",
                table: "host_credit_transactions",
                column: "IdempotencyKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_host_credit_transactions_UserId_CreatedAt",
                table: "host_credit_transactions",
                columns: new[] { "UserId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_host_identity_profiles_OwnerUserId",
                table: "host_identity_profiles",
                column: "OwnerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_host_identity_profiles_OwnerUserId_IsArchived",
                table: "host_identity_profiles",
                columns: new[] { "OwnerUserId", "IsArchived" });

            migrationBuilder.CreateIndex(
                name: "IX_host_profile_builds_ProfileId",
                table: "host_profile_builds",
                column: "ProfileId");

            migrationBuilder.CreateIndex(
                name: "IX_host_profile_builds_ProfileId_CreatedAt",
                table: "host_profile_builds",
                columns: new[] { "ProfileId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_network_observations_EntityKind_DeviceId_IsCurrent",
                table: "network_observations",
                columns: new[] { "EntityKind", "DeviceId", "IsCurrent" });

            migrationBuilder.CreateIndex(
                name: "IX_network_observations_LastObservedAt",
                table: "network_observations",
                column: "LastObservedAt");

            migrationBuilder.CreateIndex(
                name: "IX_network_observations_SessionId",
                table: "network_observations",
                column: "SessionId");

            migrationBuilder.CreateIndex(
                name: "IX_password_reset_tokens_ExpiresAt",
                table: "password_reset_tokens",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_password_reset_tokens_TokenHash",
                table: "password_reset_tokens",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_password_reset_tokens_UserId",
                table: "password_reset_tokens",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_refresh_tokens_TokenHash",
                table: "refresh_tokens",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_refresh_tokens_UserId",
                table: "refresh_tokens",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_revoked_credentials_CredentialJti",
                table: "revoked_credentials",
                column: "CredentialJti",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_revoked_credentials_DeviceId",
                table: "revoked_credentials",
                column: "DeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_session_events_SessionId",
                table: "session_events",
                column: "SessionId");

            migrationBuilder.CreateIndex(
                name: "IX_sessions_ControllerUserId",
                table: "sessions",
                column: "ControllerUserId");

            migrationBuilder.CreateIndex(
                name: "IX_sessions_HostDeviceId",
                table: "sessions",
                column: "HostDeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_user_mfa_UserId",
                table: "user_mfa",
                column: "UserId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_user_mfa_recovery_codes_UserId_CodeHash",
                table: "user_mfa_recovery_codes",
                columns: new[] { "UserId", "CodeHash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_users_Email",
                table: "users",
                column: "Email",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_users_SingleAdministrator",
                table: "users",
                column: "Role",
                unique: true,
                filter: "\"Role\" = 'Administrator'");

            migrationBuilder.CreateIndex(
                name: "IX_users_Username",
                table: "users",
                column: "Username");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "audit_events");

            migrationBuilder.DropTable(
                name: "authentication_events");

            migrationBuilder.DropTable(
                name: "controller_activation_keys");

            migrationBuilder.DropTable(
                name: "controller_devices");

            migrationBuilder.DropTable(
                name: "credit_redemption_codes");

            migrationBuilder.DropTable(
                name: "deployment_settings");

            migrationBuilder.DropTable(
                name: "device_challenges");

            migrationBuilder.DropTable(
                name: "device_keys");

            migrationBuilder.DropTable(
                name: "device_permissions");

            migrationBuilder.DropTable(
                name: "email_two_factor_challenges");

            migrationBuilder.DropTable(
                name: "email_verification_tokens");

            migrationBuilder.DropTable(
                name: "enrolment_packages");

            migrationBuilder.DropTable(
                name: "enrolment_tokens");

            migrationBuilder.DropTable(
                name: "host_credit_transactions");

            migrationBuilder.DropTable(
                name: "host_profile_builds");

            migrationBuilder.DropTable(
                name: "network_observations");

            migrationBuilder.DropTable(
                name: "password_reset_tokens");

            migrationBuilder.DropTable(
                name: "refresh_tokens");

            migrationBuilder.DropTable(
                name: "revoked_credentials");

            migrationBuilder.DropTable(
                name: "session_events");

            migrationBuilder.DropTable(
                name: "system_bootstrap");

            migrationBuilder.DropTable(
                name: "user_mfa");

            migrationBuilder.DropTable(
                name: "user_mfa_recovery_codes");

            migrationBuilder.DropTable(
                name: "host_identity_profiles");

            migrationBuilder.DropTable(
                name: "sessions");

            migrationBuilder.DropTable(
                name: "devices");

            migrationBuilder.DropTable(
                name: "users");
        }
    }
}
