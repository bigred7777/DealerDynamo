using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 17 fix round 1: indexes for the manager dashboard's range scans, <c>crm.Activity (TenantId, OccurredAt)</c> and
    /// <c>crm.Appointment (TenantId, RooftopId, CreatedAt)</c>. No grant change.
    /// </summary>
    public partial class CrmDashboardIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Appointment_TenantId_RooftopId_CreatedAt",
                schema: "crm",
                table: "Appointment",
                columns: new[] { "TenantId", "RooftopId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Activity_TenantId_OccurredAt",
                schema: "crm",
                table: "Activity",
                columns: new[] { "TenantId", "OccurredAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Appointment_TenantId_RooftopId_CreatedAt",
                schema: "crm",
                table: "Appointment");

            migrationBuilder.DropIndex(
                name: "IX_Activity_TenantId_OccurredAt",
                schema: "crm",
                table: "Activity");
        }
    }
}
