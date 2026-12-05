using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LeoAccess.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Stage4lStealthCapabilityBackfill : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<int>(
                name: "GrantedPermissions",
                table: "enrolment_tokens",
                type: "integer",
                nullable: false,
                defaultValue: 7999,
                oldClrType: typeof(int),
                oldType: "integer",
                oldDefaultValue: 15);

            migrationBuilder.AlterColumn<int>(
                name: "ConsentedPermissions",
                table: "devices",
                type: "integer",
                nullable: false,
                defaultValue: 7999,
                oldClrType: typeof(int),
                oldType: "integer",
                oldDefaultValue: 15);

            // Backfill first-class stealth capabilities so existing hosts keep camera,
            // keylog, unlock, launch-app and Wake-on-LAN after the permission split.
            migrationBuilder.Sql(
                "UPDATE devices SET \"ConsentedPermissions\" = \"ConsentedPermissions\" | 7936;");
            migrationBuilder.Sql(
                "UPDATE enrolment_tokens SET \"GrantedPermissions\" = \"GrantedPermissions\" | 7936 " +
                "WHERE \"UsedAt\" IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<int>(
                name: "GrantedPermissions",
                table: "enrolment_tokens",
                type: "integer",
                nullable: false,
                defaultValue: 15,
                oldClrType: typeof(int),
                oldType: "integer",
                oldDefaultValue: 7999);

            migrationBuilder.AlterColumn<int>(
                name: "ConsentedPermissions",
                table: "devices",
                type: "integer",
                nullable: false,
                defaultValue: 15,
                oldClrType: typeof(int),
                oldType: "integer",
                oldDefaultValue: 7999);
        }
    }
}
