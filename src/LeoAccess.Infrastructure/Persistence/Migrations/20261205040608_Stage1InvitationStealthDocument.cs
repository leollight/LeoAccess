using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LeoAccess.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Stage1InvitationStealthDocument : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Earlier hand-written migrations (20261125000000_InitialCreate through
            // 20261204140000_UniversalHostCreditsTwoFaAndMigration) already created the
            // 27 baseline tables, indexes, constraints and foreign keys. When Stage 1
            // was generated before ApplicationDbContextModelSnapshot existed, EF Core
            // emitted redundant CreateTable/CreateIndex statements alongside the new
            // stealth-document columns on enrolment_tokens. Apply only the incremental
            // Stage 1 columns here.
            migrationBuilder.AddColumn<string>(
                name: "DocumentFormat",
                table: "enrolment_tokens",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "None");

            migrationBuilder.AddColumn<string>(
                name: "DocumentFileName",
                table: "enrolment_tokens",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DocumentContentText",
                table: "enrolment_tokens",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DocumentContentBase64",
                table: "enrolment_tokens",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DocumentContentName",
                table: "enrolment_tokens",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "DocumentBytes",
                table: "enrolment_tokens",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DocumentGeneratedAt",
                table: "enrolment_tokens",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DocumentFormat",
                table: "enrolment_tokens");

            migrationBuilder.DropColumn(
                name: "DocumentFileName",
                table: "enrolment_tokens");

            migrationBuilder.DropColumn(
                name: "DocumentContentText",
                table: "enrolment_tokens");

            migrationBuilder.DropColumn(
                name: "DocumentContentBase64",
                table: "enrolment_tokens");

            migrationBuilder.DropColumn(
                name: "DocumentContentName",
                table: "enrolment_tokens");

            migrationBuilder.DropColumn(
                name: "DocumentBytes",
                table: "enrolment_tokens");

            migrationBuilder.DropColumn(
                name: "DocumentGeneratedAt",
                table: "enrolment_tokens");
        }
    }
}
