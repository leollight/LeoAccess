using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LeoAccess.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Stage10AccountIdentityLeonAndEmailDesigner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DisplayName",
                table: "users");

            // Retire per-user Host quotas and workstation approval gates without losing records.
            migrationBuilder.Sql("UPDATE users SET \"MaxHostQuota\" = 0;");
            migrationBuilder.Sql("UPDATE controller_devices SET \"TrustStatus\" = 'Trusted', \"RevokedAt\" = NULL, \"RevokedByEmail\" = NULL, \"RevocationReason\" = NULL, \"ApprovedAt\" = COALESCE(\"ApprovedAt\", \"RegisteredAt\"), \"ApprovedByEmail\" = COALESCE(\"ApprovedByEmail\", \"UserEmail\");");

            migrationBuilder.AlterColumn<int>(
                name: "MaxHostQuota",
                table: "users",
                type: "integer",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "integer",
                oldDefaultValue: 10);

            migrationBuilder.AddColumn<string>(
                name: "DesignJson",
                table: "email_templates",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "email_template_assets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TemplateKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FileName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    ContentType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Content = table.Column<byte[]>(type: "bytea", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CreatedByEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_email_template_assets", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "registration_sessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    TokenHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    RequestId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastPolledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_registration_sessions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_registration_sessions_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_users_Balance_NonNegative",
                table: "users",
                sql: "\"HostCreditBalance\" >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_email_template_assets_CreatedByEmail",
                table: "email_template_assets",
                column: "CreatedByEmail");

            migrationBuilder.CreateIndex(
                name: "IX_email_template_assets_TemplateKey",
                table: "email_template_assets",
                column: "TemplateKey");

            migrationBuilder.CreateIndex(
                name: "IX_registration_sessions_ExpiresAt",
                table: "registration_sessions",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_registration_sessions_RequestId",
                table: "registration_sessions",
                column: "RequestId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_registration_sessions_TokenHash",
                table: "registration_sessions",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_registration_sessions_UserId",
                table: "registration_sessions",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "email_template_assets");

            migrationBuilder.DropTable(
                name: "registration_sessions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_users_Balance_NonNegative",
                table: "users");

            migrationBuilder.DropColumn(
                name: "DesignJson",
                table: "email_templates");

            migrationBuilder.AlterColumn<int>(
                name: "MaxHostQuota",
                table: "users",
                type: "integer",
                nullable: false,
                defaultValue: 10,
                oldClrType: typeof(int),
                oldType: "integer",
                oldDefaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "DisplayName",
                table: "users",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                defaultValue: "");
        }
    }
}
