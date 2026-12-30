using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LeoAccess.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SplitEnrolmentDocuments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "enrolment_documents",
                columns: table => new
                {
                    TokenId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentContentBase64 = table.Column<string>(type: "text", nullable: true),
                    DocumentContentName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    DocumentBytes = table.Column<byte[]>(type: "bytea", nullable: true),
                    DocumentGeneratedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_enrolment_documents", x => x.TokenId);
                    table.ForeignKey(
                        name: "FK_enrolment_documents_enrolment_tokens_TokenId",
                        column: x => x.TokenId,
                        principalTable: "enrolment_tokens",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.Sql("""
                INSERT INTO enrolment_documents
                    ("TokenId", "DocumentContentBase64", "DocumentContentName", "DocumentBytes", "DocumentGeneratedAt")
                SELECT "Id", "DocumentContentBase64", "DocumentContentName", "DocumentBytes", "DocumentGeneratedAt"
                FROM enrolment_tokens
                WHERE "DocumentBytes" IS NOT NULL
                   OR "DocumentContentBase64" IS NOT NULL
                   OR "DocumentContentName" IS NOT NULL
                   OR "DocumentGeneratedAt" IS NOT NULL;
                """);

            migrationBuilder.DropColumn(name: "DocumentBytes", table: "enrolment_tokens");
            migrationBuilder.DropColumn(name: "DocumentContentBase64", table: "enrolment_tokens");
            migrationBuilder.DropColumn(name: "DocumentContentName", table: "enrolment_tokens");
            migrationBuilder.DropColumn(name: "DocumentGeneratedAt", table: "enrolment_tokens");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte[]>(
                name: "DocumentBytes",
                table: "enrolment_tokens",
                type: "bytea",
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

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DocumentGeneratedAt",
                table: "enrolment_tokens",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE enrolment_tokens AS t
                SET "DocumentBytes" = d."DocumentBytes",
                    "DocumentContentBase64" = d."DocumentContentBase64",
                    "DocumentContentName" = d."DocumentContentName",
                    "DocumentGeneratedAt" = d."DocumentGeneratedAt"
                FROM enrolment_documents AS d
                WHERE d."TokenId" = t."Id";
                """);

            migrationBuilder.DropTable(name: "enrolment_documents");
        }
    }
}
