using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// CRM daily work Task 5 (ruling Q2 of 19 Dec 2026): <c>crm.Conversation (TenantId, RooftopId, LastMessageAt) INCLUDE (CustomerId, Channel)</c>,
    /// so "waiting for a reply" reads a store's conversations of the last 90 days (<c>ReplyWaiting.Window</c>) without scanning every
    /// conversation of the dealership. Additive only: no data changes, and Down drops the index. The rule is correct without it: its id sorts
    /// after <c>PeoplePlaintextRemoved</c>, so a migrator run that holds rollout step (d) back on a database with people holds this index back too
    /// until the operator passes <c>--remove-plain-people</c>; a fresh database applies it in the same run as everything else.
    /// </summary>
    public partial class ConversationRooftopIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Conversation_TenantId_RooftopId_LastMessageAt",
                schema: "crm",
                table: "Conversation",
                columns: new[] { "TenantId", "RooftopId", "LastMessageAt" })
                .Annotation("SqlServer:Include", new[] { "CustomerId", "Channel" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Conversation_TenantId_RooftopId_LastMessageAt",
                schema: "crm",
                table: "Conversation");
        }
    }
}
