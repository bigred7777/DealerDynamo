using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// User decision Q1: <c>crm.Campaign.GateBlockedSince</c> (nullable datetime2(3)), when the sending gate first stopped the campaign's send
    /// job, so a blocked campaign pauses instead of skipping its audience and falls back to skipping only after <c>Crm:Campaigns:GateMaxWait</c>.
    /// Additive: existing rows stay null (not blocked). No manifest change: the table grant covers the column.
    /// </summary>
    public partial class CrmCampaignGateBlockedSince : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "GateBlockedSince",
                schema: "crm",
                table: "Campaign",
                type: "datetime2(3)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "GateBlockedSince",
                schema: "crm",
                table: "Campaign");
        }
    }
}
