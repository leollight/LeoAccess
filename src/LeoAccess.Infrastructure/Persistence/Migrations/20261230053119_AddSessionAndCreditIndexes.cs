using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LeoAccess.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSessionAndCreditIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_sessions_ControllerUserId_State",
                table: "sessions",
                columns: new[] { "ControllerUserId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_sessions_State",
                table: "sessions",
                column: "State");

            migrationBuilder.CreateIndex(
                name: "IX_host_credit_transactions_SessionId",
                table: "host_credit_transactions",
                column: "SessionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_sessions_ControllerUserId_State",
                table: "sessions");

            migrationBuilder.DropIndex(
                name: "IX_sessions_State",
                table: "sessions");

            migrationBuilder.DropIndex(
                name: "IX_host_credit_transactions_SessionId",
                table: "host_credit_transactions");
        }
    }
}
