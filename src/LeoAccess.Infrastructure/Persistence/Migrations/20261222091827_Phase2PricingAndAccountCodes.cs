using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LeoAccess.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Phase2PricingAndAccountCodes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_users_AccountCode_Format",
                table: "users");

            // Existing 7-character identifiers are converted while the column is still wide.
            // The primary administrator keeps the reserved 001AB identifier; every other
            // account receives a deterministic, unique five-character code.
            migrationBuilder.Sql("""DROP TRIGGER IF EXISTS trg_users_account_code_immutable ON users;""");
            migrationBuilder.Sql("""
                UPDATE users
                SET "AccountCode" = '001AB'
                WHERE "Id" = COALESCE(
                    (SELECT b."ClaimedByUserId" FROM system_bootstrap b WHERE b."Key" = 'PRIMARY_ADMIN'),
                    (SELECT u2."Id" FROM users u2 WHERE u2."Role" = 'Administrator' ORDER BY u2."CreatedAt" LIMIT 1));

                WITH ranked AS (
                    SELECT "Id",
                           row_number() OVER (ORDER BY "CreatedAt", "Id") AS rn
                    FROM users
                    WHERE "AccountCode" <> '001AB'
                )
                UPDATE users u
                SET "AccountCode" = lpad((100 + (r.rn % 900))::text, 3, '0')
                    || chr(65 + ((r.rn / 900) % 26)::int)
                    || chr(65 + (((r.rn / 23400) % 26))::int)
                FROM ranked r
                WHERE u."Id" = r."Id";
                """);

            migrationBuilder.AlterColumn<string>(
                name: "AccountCode",
                table: "users",
                type: "character varying(5)",
                maxLength: 5,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(7)",
                oldMaxLength: 7);

            migrationBuilder.AddColumn<string>(
                name: "AccessLevel",
                table: "sessions",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "ViewOnly");

            migrationBuilder.AddColumn<bool>(
                name: "IsLocalTest",
                table: "sessions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "LeonCharged",
                table: "sessions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "LeonReference",
                table: "sessions",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Reference",
                table: "host_credit_transactions",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "AdministratorContactEmail",
                table: "deployment_settings",
                type: "character varying(254)",
                maxLength: 254,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "AdministratorContactWhatsApp",
                table: "deployment_settings",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddCheckConstraint(
                name: "CK_users_AccountCode_Format",
                table: "users",
                sql: "\"AccountCode\" ~ '^[0-9]{3}[A-Z]{2}$'");

            migrationBuilder.CreateIndex(
                name: "IX_host_credit_transactions_Reference",
                table: "host_credit_transactions",
                column: "Reference");

            migrationBuilder.Sql("""
                CREATE TRIGGER trg_users_account_code_immutable
                BEFORE UPDATE OF "AccountCode" ON users
                FOR EACH ROW EXECUTE FUNCTION leoaccess_prevent_account_code_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_users_AccountCode_Format",
                table: "users");

            migrationBuilder.Sql("""DROP TRIGGER IF EXISTS trg_users_account_code_immutable ON users;""");

            migrationBuilder.DropIndex(
                name: "IX_host_credit_transactions_Reference",
                table: "host_credit_transactions");

            migrationBuilder.DropColumn(
                name: "AccessLevel",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "IsLocalTest",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "LeonCharged",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "LeonReference",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "Reference",
                table: "host_credit_transactions");

            migrationBuilder.DropColumn(
                name: "AdministratorContactEmail",
                table: "deployment_settings");

            migrationBuilder.DropColumn(
                name: "AdministratorContactWhatsApp",
                table: "deployment_settings");

            migrationBuilder.AlterColumn<string>(
                name: "AccountCode",
                table: "users",
                type: "character varying(7)",
                maxLength: 7,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(5)",
                oldMaxLength: 5);

            migrationBuilder.Sql("""UPDATE users SET "AccountCode" = rpad("AccountCode", 7, 'X');""");

            migrationBuilder.AddCheckConstraint(
                name: "CK_users_AccountCode_Format",
                table: "users",
                sql: "\"AccountCode\" ~ '^[A-Z0-9]{7}$'");

            migrationBuilder.Sql("""
                CREATE TRIGGER trg_users_account_code_immutable
                BEFORE UPDATE OF "AccountCode" ON users
                FOR EACH ROW EXECUTE FUNCTION leoaccess_prevent_account_code_change();
                """);
        }
    }
}
