using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LeoAccess.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Stage12NotificationsAndPrimaryAdministrator : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "user_notifications",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    EventType = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: false),
                    Title = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Message = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    ActionKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    DedupeKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ReadAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_notifications", x => x.Id);
                    table.ForeignKey(
                        name: "FK_user_notifications_users_UserId",
                        column: x => x.UserId,
                        principalTable: "users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_user_notifications_UserId_CreatedAt",
                table: "user_notifications",
                columns: new[] { "UserId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_user_notifications_UserId_DedupeKey",
                table: "user_notifications",
                columns: new[] { "UserId", "DedupeKey" },
                unique: true);

            // The primary designation follows the explicitly provisioned account.
            migrationBuilder.Sql("""
                UPDATE users
                SET "Role" = 'Administrator'
                WHERE lower("Email") = lower('Leoaccess.online@gmail.com')
                  AND "IsDeleted" = false
                  AND "Role" <> 'Administrator';
                """);

            migrationBuilder.Sql("""
                UPDATE system_bootstrap sb
                SET "ClaimedByUserId" = u."Id",
                    "ClaimedByEmail" = u."Email"
                FROM users u
                WHERE sb."Key" = 'PRIMARY_ADMIN'
                  AND lower(u."Email") = lower('Leoaccess.online@gmail.com')
                  AND u."Role" = 'Administrator'
                  AND u."IsDeleted" = false;
                """);

            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'leoaccess_app') THEN
                        GRANT SELECT, INSERT, UPDATE, DELETE
                        ON TABLE user_notifications
                        TO leoaccess_app;
                    END IF;
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'leoaccess_app') THEN
                        REVOKE SELECT, INSERT, UPDATE, DELETE
                        ON TABLE user_notifications
                        FROM leoaccess_app;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropTable(
                name: "user_notifications");
        }
    }
}
