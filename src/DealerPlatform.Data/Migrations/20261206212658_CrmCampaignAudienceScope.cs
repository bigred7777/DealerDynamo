using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Final review, user decision U8 and M8: <c>crm.Campaign.AudienceAllRooftops</c> (bit, default 0), <c>AudienceRooftopIdsJson</c>
    /// (nvarchar(max), ISJSON) and <c>AudienceScopedBy</c> (the scheduling user) hold the audience scope set at schedule time;
    /// <c>crm.CampaignSend.ContactHash</c> (varchar(64), a SHA-256 hex keyed by the campaign, never the point) with the filtered unique
    /// index <c>UX_CampaignSend_Campaign_Contact</c> so a campaign sends once per address or number. No grant change: the crm campaign
    /// tables are already ReadWriteDelete for dp_app. Roll-forward only.
    /// </summary>
    public partial class CrmCampaignAudienceScope : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ContactHash",
                schema: "crm",
                table: "CampaignSend",
                type: "varchar(64)",
                unicode: false,
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "AudienceAllRooftops",
                schema: "crm",
                table: "Campaign",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "AudienceRooftopIdsJson",
                schema: "crm",
                table: "Campaign",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AudienceScopedBy",
                schema: "crm",
                table: "Campaign",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "UX_CampaignSend_Campaign_Contact",
                schema: "crm",
                table: "CampaignSend",
                columns: new[] { "TenantId", "CampaignId", "ContactHash" },
                unique: true,
                filter: "[ContactHash] IS NOT NULL AND [IsDeleted] = 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Campaign_AudienceRooftopIdsJson",
                schema: "crm",
                table: "Campaign",
                sql: "ISJSON([AudienceRooftopIdsJson]) = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_CampaignSend_Campaign_Contact",
                schema: "crm",
                table: "CampaignSend");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Campaign_AudienceRooftopIdsJson",
                schema: "crm",
                table: "Campaign");

            migrationBuilder.DropColumn(
                name: "ContactHash",
                schema: "crm",
                table: "CampaignSend");

            migrationBuilder.DropColumn(
                name: "AudienceAllRooftops",
                schema: "crm",
                table: "Campaign");

            migrationBuilder.DropColumn(
                name: "AudienceRooftopIdsJson",
                schema: "crm",
                table: "Campaign");

            migrationBuilder.DropColumn(
                name: "AudienceScopedBy",
                schema: "crm",
                table: "Campaign");
        }
    }
}
