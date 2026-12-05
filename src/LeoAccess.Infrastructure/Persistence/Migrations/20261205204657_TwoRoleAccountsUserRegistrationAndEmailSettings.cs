using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace LeoAccess.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TwoRoleAccountsUserRegistrationAndEmailSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_users_SingleAdministrator",
                table: "users");

            migrationBuilder.DropIndex(
                name: "IX_users_Username",
                table: "users");

            migrationBuilder.DropCheckConstraint(
                name: "CK_users_Role_Valid",
                table: "users");

            migrationBuilder.DropCheckConstraint(
                name: "CK_controller_activation_keys_TargetRole_ControllerOnly",
                table: "controller_activation_keys");

            // Preserve all existing users and activation keys while migrating the legacy
            // Controller role name to the two-role User model.
            migrationBuilder.Sql("""
                UPDATE users SET "Role" = 'User' WHERE "Role" = 'Controller';
                UPDATE controller_activation_keys SET "TargetRole" = 'User' WHERE "TargetRole" = 'Controller';
                UPDATE users SET "Username" = LOWER("Username") WHERE "Username" <> LOWER("Username");
                UPDATE users SET "EmailTwoFactorEnabled" = FALSE, "MfaEnabled" = FALSE;
                WITH ranked AS (
                    SELECT "Id", ROW_NUMBER() OVER (PARTITION BY LOWER("Username") ORDER BY "CreatedAt", "Id") AS rn
                    FROM users
                )
                UPDATE users u
                SET "Username" = LEFT(u."Username", 48) || '_' || RIGHT(u."Id"::text, 8)
                FROM ranked r
                WHERE u."Id" = r."Id" AND r.rn > 1;
                """);

            migrationBuilder.AlterColumn<string>(
                name: "Role",
                table: "users",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "User",
                oldClrType: typeof(string),
                oldType: "character varying(32)",
                oldMaxLength: 32,
                oldDefaultValue: "Controller");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DeletedAt",
                table: "users",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsDeleted",
                table: "users",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AlterColumn<string>(
                name: "TargetRole",
                table: "controller_activation_keys",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "User",
                oldClrType: typeof(string),
                oldType: "character varying(32)",
                oldMaxLength: 32,
                oldDefaultValue: "Controller");

            migrationBuilder.CreateTable(
                name: "email_provider_settings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    UseDatabaseSettings = table.Column<bool>(type: "boolean", nullable: false),
                    Host = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Port = table.Column<int>(type: "integer", nullable: false),
                    Username = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    EncryptedPassword = table.Column<string>(type: "text", nullable: false),
                    SecurityMode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    FromAddress = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    FromName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TimeoutSeconds = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedByEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_email_provider_settings", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_users_Role",
                table: "users",
                column: "Role");

            migrationBuilder.CreateIndex(
                name: "IX_users_Username",
                table: "users",
                column: "Username",
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_users_Role_Valid",
                table: "users",
                sql: "\"Role\" IN ('Administrator', 'User')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_controller_activation_keys_TargetRole_UserOnly",
                table: "controller_activation_keys",
                sql: "\"TargetRole\" = 'User'");

            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'leoaccess_app') THEN
                        GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE email_provider_settings TO leoaccess_app;
                        GRANT USAGE, SELECT ON SEQUENCE "email_provider_settings_Id_seq" TO leoaccess_app;
                    END IF;
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "email_provider_settings");

            migrationBuilder.DropIndex(
                name: "IX_users_Role",
                table: "users");

            migrationBuilder.DropIndex(
                name: "IX_users_Username",
                table: "users");

            migrationBuilder.DropCheckConstraint(
                name: "CK_users_Role_Valid",
                table: "users");

            migrationBuilder.DropCheckConstraint(
                name: "CK_controller_activation_keys_TargetRole_UserOnly",
                table: "controller_activation_keys");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "users");

            migrationBuilder.DropColumn(
                name: "IsDeleted",
                table: "users");

            migrationBuilder.AlterColumn<string>(
                name: "Role",
                table: "users",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "Controller",
                oldClrType: typeof(string),
                oldType: "character varying(32)",
                oldMaxLength: 32,
                oldDefaultValue: "User");

            migrationBuilder.AlterColumn<string>(
                name: "TargetRole",
                table: "controller_activation_keys",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "Controller",
                oldClrType: typeof(string),
                oldType: "character varying(32)",
                oldMaxLength: 32,
                oldDefaultValue: "User");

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

            migrationBuilder.AddCheckConstraint(
                name: "CK_users_Role_Valid",
                table: "users",
                sql: "\"Role\" IN ('Administrator', 'Controller')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_controller_activation_keys_TargetRole_ControllerOnly",
                table: "controller_activation_keys",
                sql: "\"TargetRole\" = 'Controller'");
        }
    }
}
