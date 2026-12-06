using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LeoAccess.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Stage11AccountSecurityHostStateAndExactlyOneLeon : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LastKnownIp",
                table: "users",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "InitialHostCredits",
                table: "controller_activation_keys",
                type: "integer",
                nullable: false,
                defaultValue: 1,
                oldClrType: typeof(int),
                oldType: "integer",
                oldDefaultValue: 10);

            // Backfill the last observed account IP from refresh-token history where available.
            migrationBuilder.Sql("""
                UPDATE users u
                SET "LastKnownIp" = latest."CreatedByIp"
                FROM (
                    SELECT DISTINCT ON ("UserId") "UserId", "CreatedByIp"
                    FROM refresh_tokens
                    WHERE "CreatedByIp" IS NOT NULL AND "CreatedByIp" <> ''
                    ORDER BY "UserId", "CreatedAt" DESC
                ) latest
                WHERE u."Id" = latest."UserId";
                """);

            // Every activation key now grants exactly one Leon; activation also enforces this.
            migrationBuilder.Sql("""
                UPDATE controller_activation_keys
                SET "InitialHostCredits" = 1
                WHERE "InitialHostCredits" <> 1;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastKnownIp",
                table: "users");

            migrationBuilder.AlterColumn<int>(
                name: "InitialHostCredits",
                table: "controller_activation_keys",
                type: "integer",
                nullable: false,
                defaultValue: 10,
                oldClrType: typeof(int),
                oldType: "integer",
                oldDefaultValue: 1);
        }
    }
}
