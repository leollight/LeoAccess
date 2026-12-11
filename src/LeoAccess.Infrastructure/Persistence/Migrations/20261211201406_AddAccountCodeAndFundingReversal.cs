using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LeoAccess.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAccountCodeAndFundingReversal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_users_Balance_NonNegative",
                table: "users");

            migrationBuilder.AddColumn<string>(
                name: "AccountCode",
                table: "users",
                type: "character varying(7)",
                maxLength: 7,
                nullable: true);

            // Backfill every existing account with a deterministic, collision-checked seven-character
            // code before enforcing the format and uniqueness constraints.
            migrationBuilder.Sql(
                """
                DO $$
                DECLARE
                    account_row RECORD;
                    candidate text;
                    attempt integer;
                BEGIN
                    FOR account_row IN
                        SELECT "Id" FROM "users"
                        WHERE "AccountCode" IS NULL OR "AccountCode" = ''
                    LOOP
                        attempt := 0;
                        LOOP
                            candidate := upper(substr(md5(account_row."Id"::text || attempt::text), 1, 7));
                            EXIT WHEN NOT EXISTS (
                                SELECT 1 FROM "users" WHERE "AccountCode" = candidate
                            );
                            attempt := attempt + 1;
                        END LOOP;
                        UPDATE "users"
                        SET "AccountCode" = candidate
                        WHERE "Id" = account_row."Id";
                    END LOOP;
                END $$;
                """);

            migrationBuilder.AlterColumn<string>(
                name: "AccountCode",
                table: "users",
                type: "character varying(7)",
                maxLength: 7,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(7)",
                oldMaxLength: 7,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_users_AccountCode",
                table: "users",
                column: "AccountCode",
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_users_AccountCode_Format",
                table: "users",
                sql: "\"AccountCode\" ~ '^[A-Z0-9]{7}$'");

            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION leoaccess_prevent_account_code_change()
                RETURNS trigger AS $$
                BEGIN
                    IF NEW."AccountCode" IS DISTINCT FROM OLD."AccountCode" THEN
                        RAISE EXCEPTION 'AccountCode is permanent and cannot be changed';
                    END IF;
                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;

                DROP TRIGGER IF EXISTS trg_users_account_code_immutable ON "users";
                CREATE TRIGGER trg_users_account_code_immutable
                BEFORE UPDATE OF "AccountCode" ON "users"
                FOR EACH ROW EXECUTE FUNCTION leoaccess_prevent_account_code_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP TRIGGER IF EXISTS trg_users_account_code_immutable ON "users";
                DROP FUNCTION IF EXISTS leoaccess_prevent_account_code_change();
                """);

            migrationBuilder.DropIndex(
                name: "IX_users_AccountCode",
                table: "users");

            migrationBuilder.DropCheckConstraint(
                name: "CK_users_AccountCode_Format",
                table: "users");

            migrationBuilder.DropColumn(
                name: "AccountCode",
                table: "users");

            migrationBuilder.AddCheckConstraint(
                name: "CK_users_Balance_NonNegative",
                table: "users",
                sql: "\"HostCreditBalance\" >= 0");
        }
    }
}
