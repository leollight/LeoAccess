using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LeoAccess.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StageCHostInvitationRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "host_invitation_requests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    EnrolmentTokenId = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    IsRepeatInvitation = table.Column<bool>(type: "boolean", nullable: false),
                    RequestedDisplayName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    RequestedOperatingSystem = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    RequestedAppVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RequestedHardwareId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ProposedPublicKeyBase64 = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    ProposedKeyFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ProposedOwnerUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProposedOwnerEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ProposedPermissions = table.Column<int>(type: "integer", nullable: false),
                    ProposedUnattendedAccess = table.Column<bool>(type: "boolean", nullable: false),
                    ProposedEnrolmentMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ObservedPublicIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ReportedPrivateIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    LifecycleState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    OpenedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    InstallationStartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CancelledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReviewedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ReviewedByEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Notes = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_host_invitation_requests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_host_invitation_requests_devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_host_invitation_requests_enrolment_tokens_EnrolmentTokenId",
                        column: x => x.EnrolmentTokenId,
                        principalTable: "enrolment_tokens",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_host_invitation_requests_DeviceId_Status_CreatedAt",
                table: "host_invitation_requests",
                columns: new[] { "DeviceId", "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_host_invitation_requests_EnrolmentTokenId_CreatedAt",
                table: "host_invitation_requests",
                columns: new[] { "EnrolmentTokenId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_host_invitation_requests_ProposedKeyFingerprint",
                table: "host_invitation_requests",
                column: "ProposedKeyFingerprint");

            if (string.Equals(migrationBuilder.ActiveProvider, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.OrdinalIgnoreCase))
            {
                migrationBuilder.Sql("""
                    DO $$
                    BEGIN
                        IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'leoaccess_app') THEN
                            GRANT SELECT, INSERT, UPDATE, DELETE
                            ON TABLE host_invitation_requests
                            TO leoaccess_app;
                        END IF;
                    END $$;
                    """);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (string.Equals(migrationBuilder.ActiveProvider, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.OrdinalIgnoreCase))
            {
                migrationBuilder.Sql("""
                    DO $$
                    BEGIN
                        IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'leoaccess_app') THEN
                            REVOKE SELECT, INSERT, UPDATE, DELETE
                            ON TABLE host_invitation_requests
                            FROM leoaccess_app;
                        END IF;
                    END $$;
                    """);
            }

            migrationBuilder.DropTable(
                name: "host_invitation_requests");
        }
    }
}
