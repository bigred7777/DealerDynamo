using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <inheritdoc />
    public partial class RelayColumnGrants : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The relay marks outbox messages dispatched and counts attempts; it never edits a payload, route or tenant.
            migrationBuilder.Sql("REVOKE UPDATE ON OBJECT::platform.OutboxMessage FROM dp_relay;");
            migrationBuilder.Sql("GRANT UPDATE ON OBJECT::platform.OutboxMessage (DispatchedAt, Attempts) TO dp_relay;");
            // Consumers write the inbox as dp_app; the relay has no business there.
            migrationBuilder.Sql("REVOKE SELECT, UPDATE ON OBJECT::platform.InboxMessage FROM dp_relay;");
            migrationBuilder.Sql("REVOKE UPDATE ON OBJECT::platform.InboxMessage (TenantId) FROM dp_relay;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("REVOKE UPDATE ON OBJECT::platform.OutboxMessage (DispatchedAt, Attempts) FROM dp_relay;");
            migrationBuilder.Sql("GRANT UPDATE ON OBJECT::platform.OutboxMessage TO dp_relay;");
            migrationBuilder.Sql("GRANT SELECT, UPDATE ON OBJECT::platform.InboxMessage TO dp_relay;");
            migrationBuilder.Sql("DENY UPDATE ON OBJECT::platform.InboxMessage (TenantId) TO dp_relay;");
        }
    }
}
