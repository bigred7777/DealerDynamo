using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 13 (sales processes). <c>crm.SalesProcessStep.AutoSend</c> (bit NOT NULL DEFAULT 0: existing steps stay manual) and the
    /// filtered unique index <c>UX_ProcessEnrollment_Lead_Active</c>: at most one <c>Active</c> enrollment per lead. No grant change (the
    /// tables are already in the manifest).
    /// </summary>
    public partial class CrmProcesses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AutoSend",
                schema: "crm",
                table: "SalesProcessStep",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "UX_ProcessEnrollment_Lead_Active",
                schema: "crm",
                table: "ProcessEnrollment",
                columns: new[] { "TenantId", "LeadId" },
                unique: true,
                filter: "[Status] = N'Active' AND [LeadId] IS NOT NULL AND [IsDeleted] = 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_ProcessEnrollment_Lead_Active",
                schema: "crm",
                table: "ProcessEnrollment");

            migrationBuilder.DropColumn(
                name: "AutoSend",
                schema: "crm",
                table: "SalesProcessStep");
        }
    }
}
