using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// CRM showroom Task 2 (ruling Q1 of 24 Dec 2026): <c>crm.ShowroomVisit (TenantId, RooftopId, ArrivedAt)</c> filtered to open visits that are
    /// not deleted, so "in the showroom now" (<c>ShowroomService.OpenVisitsAsync</c>) does not read every visit the store ever logged. Additive
    /// only: no data changes, and Down drops the index; the answer is the same without it. Like <c>ConversationRooftopIndex</c>, its id sorts
    /// after <c>PeoplePlaintextRemoved</c>, so a migrator run that holds rollout step (d) back holds this index back too.
    /// </summary>
    public partial class ShowroomOpenVisitIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_ShowroomVisit_Open",
                schema: "crm",
                table: "ShowroomVisit",
                columns: new[] { "TenantId", "RooftopId", "ArrivedAt" },
                filter: "[DepartedAt] IS NULL AND [IsDeleted] = 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ShowroomVisit_Open",
                schema: "crm",
                table: "ShowroomVisit");
        }
    }
}
