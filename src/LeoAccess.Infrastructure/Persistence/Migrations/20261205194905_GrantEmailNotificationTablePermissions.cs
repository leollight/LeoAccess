using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LeoAccess.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GrantEmailNotificationTablePermissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'leoaccess_app') THEN
                        GRANT SELECT, INSERT, UPDATE, DELETE
                        ON TABLE email_templates, email_delivery_logs
                        TO leoaccess_app;
                    END IF;
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'leoaccess_app') THEN
                        REVOKE SELECT, INSERT, UPDATE, DELETE
                        ON TABLE email_templates, email_delivery_logs
                        FROM leoaccess_app;
                    END IF;
                END $$;
                """);
        }
    }
}
