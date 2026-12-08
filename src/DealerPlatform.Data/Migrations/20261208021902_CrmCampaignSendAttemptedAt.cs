using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 4 Task 14 fix round 1: <c>crm.CampaignSend.AttemptedAt</c> (nullable datetime2(3); the campaign job's clock when it wrote the row) and
    /// the filtered index <c>IX_CampaignSend_Pacing</c> (TenantId, Channel, AttemptedAt) INCLUDE (CampaignId), so the per-brand-unit SMS pacing
    /// count of the last 60 s is an index range seek. Existing rows stay null (not counted). No manifest change: the table grant covers the column.
    /// </summary>
    public partial class CrmCampaignSendAttemptedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AttemptedAt",
                schema: "crm",
                table: "CampaignSend",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_CampaignSend_Pacing",
                schema: "crm",
                table: "CampaignSend",
                columns: new[] { "TenantId", "Channel", "AttemptedAt" },
                filter: "[AttemptedAt] IS NOT NULL AND [IsDeleted] = 0")
                .Annotation("SqlServer:Include", new[] { "CampaignId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CampaignSend_Pacing",
                schema: "crm",
                table: "CampaignSend");

            migrationBuilder.DropColumn(
                name: "AttemptedAt",
                schema: "crm",
                table: "CampaignSend");
        }
    }
}
