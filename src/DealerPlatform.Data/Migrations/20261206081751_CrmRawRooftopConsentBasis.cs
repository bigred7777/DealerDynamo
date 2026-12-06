using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 9, fix round 1 (R31). <c>crm.LeadRawPayload.RooftopId</c> (nullable, composite tenant FK to Rooftop): the rooftop intake
    /// routed the payload to, so reprocessing never trusts a caller's choice. <c>crm.ContactConsent.ConsentBasis</c> (Written, Verbal,
    /// InboundInitiated): how the consent was obtained. No grant change (dp_app stays SELECT/INSERT on the consent table).
    /// </summary>
    public partial class CrmRawRooftopConsentBasis : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "RooftopId",
                schema: "crm",
                table: "LeadRawPayload",
                type: "uniqueidentifier",
                nullable: true);

            // Existing consent rows (test data only) become Verbal, the conservative basis, from a temporary named default dropped at
            // once: the model has no default, every writer sets the basis (R31).
            migrationBuilder.Sql("ALTER TABLE crm.ContactConsent ADD ConsentBasis nvarchar(32) NOT NULL CONSTRAINT DF_ContactConsent_ConsentBasis_Backfill DEFAULT (N'Verbal');");
            migrationBuilder.Sql("ALTER TABLE crm.ContactConsent DROP CONSTRAINT DF_ContactConsent_ConsentBasis_Backfill;");

            migrationBuilder.CreateIndex(
                name: "IX_LeadRawPayload_TenantId_RooftopId",
                schema: "crm",
                table: "LeadRawPayload",
                columns: new[] { "TenantId", "RooftopId" });

            migrationBuilder.AddForeignKey(
                name: "FK_LeadRawPayload_Rooftop_TenantId_RooftopId",
                schema: "crm",
                table: "LeadRawPayload",
                columns: new[] { "TenantId", "RooftopId" },
                principalSchema: "platform",
                principalTable: "Rooftop",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_LeadRawPayload_Rooftop_TenantId_RooftopId",
                schema: "crm",
                table: "LeadRawPayload");

            migrationBuilder.DropIndex(
                name: "IX_LeadRawPayload_TenantId_RooftopId",
                schema: "crm",
                table: "LeadRawPayload");

            migrationBuilder.DropColumn(
                name: "RooftopId",
                schema: "crm",
                table: "LeadRawPayload");

            migrationBuilder.DropColumn(
                name: "ConsentBasis",
                schema: "crm",
                table: "ContactConsent");
        }
    }
}
