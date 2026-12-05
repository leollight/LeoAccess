using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LeoAccess.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Stage4fDeviceCameraMediaAndKeystrokeFk : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "device_camera_media",
                columns: table => new
                {
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Snapshot = table.Column<byte[]>(type: "bytea", nullable: true),
                    Video = table.Column<byte[]>(type: "bytea", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_device_camera_media", x => x.DeviceId);
                    table.ForeignKey(
                        name: "FK_device_camera_media_devices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "devices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Preserve any camera payloads captured before the split.
            migrationBuilder.Sql(
                "INSERT INTO device_camera_media (\"DeviceId\", \"Snapshot\", \"Video\") " +
                "SELECT \"Id\", \"LastCameraSnapshot\", \"LastCameraVideo\" FROM devices " +
                "WHERE \"LastCameraSnapshot\" IS NOT NULL OR \"LastCameraVideo\" IS NOT NULL " +
                "ON CONFLICT (\"DeviceId\") DO NOTHING;");

            migrationBuilder.DropColumn(
                name: "LastCameraSnapshot",
                table: "devices");

            migrationBuilder.DropColumn(
                name: "LastCameraVideo",
                table: "devices");

            // Remove orphaned keystrokes before enforcing the new foreign key.
            migrationBuilder.Sql(
                "DELETE FROM keystrokes WHERE \"DeviceId\" NOT IN (SELECT \"Id\" FROM devices);");

            migrationBuilder.AddForeignKey(
                name: "FK_keystrokes_devices_DeviceId",
                table: "keystrokes",
                column: "DeviceId",
                principalTable: "devices",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_keystrokes_devices_DeviceId",
                table: "keystrokes");

            migrationBuilder.AddColumn<byte[]>(
                name: "LastCameraSnapshot",
                table: "devices",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "LastCameraVideo",
                table: "devices",
                type: "bytea",
                nullable: true);

            migrationBuilder.Sql(
                "UPDATE devices d SET \"LastCameraSnapshot\" = m.\"Snapshot\", \"LastCameraVideo\" = m.\"Video\" " +
                "FROM device_camera_media m WHERE m.\"DeviceId\" = d.\"Id\";");

            migrationBuilder.DropTable(
                name: "device_camera_media");
        }
    }
}
