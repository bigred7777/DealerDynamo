using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 5 Task 3 fix round 1: <c>crm.Campaign.GateBlockedReason</c> (nullable nvarchar(64)), the gate reason of the latest blocked run while
    /// <c>GateBlockedSince</c> is set, so a campaign coming out of an unlimited <c>tenant-inactive</c> pause (Suspended dealer) starts a fresh
    /// <c>Crm:Campaigns:GateMaxWait</c> clock for any other block. Additive: existing rows stay null. No manifest change: the table grant covers
    /// the column.
    /// </summary>
    public partial class CrmCampaignGateBlockedReason : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "GateBlockedReason",
                schema: "crm",
                table: "Campaign",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "GateBlockedReason",
                schema: "crm",
                table: "Campaign");
        }
    }
}
