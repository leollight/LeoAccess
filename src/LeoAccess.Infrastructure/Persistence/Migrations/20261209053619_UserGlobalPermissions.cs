using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LeoAccess.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class UserGlobalPermissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PermissionCeiling",
                table: "users",
                type: "integer",
                nullable: false,
                defaultValue: 7999);

            migrationBuilder.AddColumn<int>(
                name: "PermissionSelection",
                table: "users",
                type: "integer",
                nullable: false,
                defaultValue: 7999);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PermissionCeiling",
                table: "users");

            migrationBuilder.DropColumn(
                name: "PermissionSelection",
                table: "users");
        }
    }
}
