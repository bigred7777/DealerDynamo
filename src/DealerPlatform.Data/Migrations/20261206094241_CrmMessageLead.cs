using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 11, fix round 1 (I3). <c>crm.Message.LeadId</c> (nullable, composite tenant FK to crm.Lead): the lead an outbound
    /// message answers, so first response is attributed to that lead only. No grant change (dp_app is ReadWriteDelete on the table).
    /// </summary>
    public partial class CrmMessageLead : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "LeadId",
                schema: "crm",
                table: "Message",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Message_TenantId_LeadId",
                schema: "crm",
                table: "Message",
                columns: new[] { "TenantId", "LeadId" });

            migrationBuilder.AddForeignKey(
                name: "FK_Message_Lead_TenantId_LeadId",
                schema: "crm",
                table: "Message",
                columns: new[] { "TenantId", "LeadId" },
                principalSchema: "crm",
                principalTable: "Lead",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Message_Lead_TenantId_LeadId",
                schema: "crm",
                table: "Message");

            migrationBuilder.DropIndex(
                name: "IX_Message_TenantId_LeadId",
                schema: "crm",
                table: "Message");

            migrationBuilder.DropColumn(
                name: "LeadId",
                schema: "crm",
                table: "Message");
        }
    }
}
