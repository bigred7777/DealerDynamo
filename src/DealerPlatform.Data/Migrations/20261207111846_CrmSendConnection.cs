using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 4 Task 6 fix round 1 (I2): <c>ConnectionId</c> (uniqueidentifier, null) on <c>crm.Message</c> and <c>crm.SystemSmsRequest</c>, the
    /// provider connection a claim sent on, so the send reaper looks it up on the same connection. Purely additive (rolling-deploy safe); null
    /// means the Logging provider. No FK, no index, no grant change (both tables are already ReadWrite for dp_app).
    /// </summary>
    public partial class CrmSendConnection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ConnectionId",
                schema: "crm",
                table: "SystemSmsRequest",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ConnectionId",
                schema: "crm",
                table: "Message",
                type: "uniqueidentifier",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ConnectionId",
                schema: "crm",
                table: "SystemSmsRequest");

            migrationBuilder.DropColumn(
                name: "ConnectionId",
                schema: "crm",
                table: "Message");
        }
    }
}
