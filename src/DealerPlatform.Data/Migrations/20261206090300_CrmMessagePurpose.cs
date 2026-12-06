using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 11 (R32). <c>crm.Message.Purpose</c> (nullable string enum: Transactional, Conversational, Automated, Marketing): the
    /// purpose an outbound message was queued with, so the send-time consent re-check and a deferred <c>crm.message.send</c> job apply
    /// the same rules as the queue-time check. Null for inbound messages. No grant change (dp_app is ReadWriteDelete on the table).
    /// </summary>
    public partial class CrmMessagePurpose : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Purpose",
                schema: "crm",
                table: "Message",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Purpose",
                schema: "crm",
                table: "Message");
        }
    }
}
