using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 16: <c>crm.Campaign.RooftopId</c> (NOT NULL, composite tenant FK to <c>platform.Rooftop</c>; the sender, footer address
    /// and quiet-hours zone; no campaign rows existed before this task, which shipped the first campaign endpoint),
    /// <c>crm.CampaignAudience.NotBefore</c> (nullable datetime2(3): a recipient deferred by quiet hours), <c>crm.CampaignSend.MessageId</c>
    /// (nullable, composite tenant FK to <c>crm.Message</c>) with the filtered unique index <c>UX_CampaignSend_Campaign_Customer</c>
    /// (TenantId, CampaignId, CustomerId) so a recipient is sent to at most once (the audience already had its unique index), and
    /// <c>crm.Message.ListUnsubscribeUrl</c> (nvarchar(500), the RFC 8058 header of a marketing email). No grant change: the crm campaign
    /// tables are already ReadWriteDelete and <c>crm.Message</c> ReadWrite for dp_app.
    /// </summary>
    public partial class CrmCampaigns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ListUnsubscribeUrl",
                schema: "crm",
                table: "Message",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "MessageId",
                schema: "crm",
                table: "CampaignSend",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "NotBefore",
                schema: "crm",
                table: "CampaignAudience",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RooftopId",
                schema: "crm",
                table: "Campaign",
                type: "uniqueidentifier",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.CreateIndex(
                name: "IX_CampaignSend_TenantId_MessageId",
                schema: "crm",
                table: "CampaignSend",
                columns: new[] { "TenantId", "MessageId" });

            migrationBuilder.CreateIndex(
                name: "UX_CampaignSend_Campaign_Customer",
                schema: "crm",
                table: "CampaignSend",
                columns: new[] { "TenantId", "CampaignId", "CustomerId" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_Campaign_TenantId_RooftopId",
                schema: "crm",
                table: "Campaign",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.AddForeignKey(
                name: "FK_Campaign_Rooftop_TenantId_RooftopId",
                schema: "crm",
                table: "Campaign",
                columns: new[] { "TenantId", "RooftopId" },
                principalSchema: "platform",
                principalTable: "Rooftop",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_CampaignSend_Message_TenantId_MessageId",
                schema: "crm",
                table: "CampaignSend",
                columns: new[] { "TenantId", "MessageId" },
                principalSchema: "crm",
                principalTable: "Message",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Campaign_Rooftop_TenantId_RooftopId",
                schema: "crm",
                table: "Campaign");

            migrationBuilder.DropForeignKey(
                name: "FK_CampaignSend_Message_TenantId_MessageId",
                schema: "crm",
                table: "CampaignSend");

            migrationBuilder.DropIndex(
                name: "IX_CampaignSend_TenantId_MessageId",
                schema: "crm",
                table: "CampaignSend");

            migrationBuilder.DropIndex(
                name: "UX_CampaignSend_Campaign_Customer",
                schema: "crm",
                table: "CampaignSend");

            migrationBuilder.DropIndex(
                name: "IX_Campaign_TenantId_RooftopId",
                schema: "crm",
                table: "Campaign");

            migrationBuilder.DropColumn(
                name: "ListUnsubscribeUrl",
                schema: "crm",
                table: "Message");

            migrationBuilder.DropColumn(
                name: "MessageId",
                schema: "crm",
                table: "CampaignSend");

            migrationBuilder.DropColumn(
                name: "NotBefore",
                schema: "crm",
                table: "CampaignAudience");

            migrationBuilder.DropColumn(
                name: "RooftopId",
                schema: "crm",
                table: "Campaign");
        }
    }
}
