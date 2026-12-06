using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// A message the relay gave up on (Attempts reached MaxAttempts) is stamped PoisonedAt, which takes it out of the undispatched
    /// filtered index (it used to stay in it forever, growing the index the relay scans every poll). dp_relay gets a column grant
    /// on PoisonedAt beside DispatchedAt and Attempts (RelayColumnGrants): still no UPDATE on payload, route or tenant.
    /// </summary>
    public partial class OutboxPoison : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Outbox_Undispatched",
                schema: "platform",
                table: "OutboxMessage");

            migrationBuilder.AddColumn<DateTime>(
                name: "PoisonedAt",
                schema: "platform",
                table: "OutboxMessage",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Outbox_Undispatched",
                schema: "platform",
                table: "OutboxMessage",
                column: "OccurredAt",
                filter: "[DispatchedAt] IS NULL AND [PoisonedAt] IS NULL");

            migrationBuilder.Sql("GRANT UPDATE ON OBJECT::platform.OutboxMessage (PoisonedAt) TO dp_relay;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("REVOKE UPDATE ON OBJECT::platform.OutboxMessage (PoisonedAt) FROM dp_relay;");

            migrationBuilder.DropIndex(
                name: "IX_Outbox_Undispatched",
                schema: "platform",
                table: "OutboxMessage");

            migrationBuilder.DropColumn(
                name: "PoisonedAt",
                schema: "platform",
                table: "OutboxMessage");

            migrationBuilder.CreateIndex(
                name: "IX_Outbox_Undispatched",
                schema: "platform",
                table: "OutboxMessage",
                column: "OccurredAt",
                filter: "[DispatchedAt] IS NULL");
        }
    }
}
