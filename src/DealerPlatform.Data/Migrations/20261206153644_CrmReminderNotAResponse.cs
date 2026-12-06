using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 15 fix round 1: <c>crm.Message.CountsAsResponse</c> (bit, not null, default 1; I1: an appointment reminder is sent
    /// with 0 so it never records a lead's first response or cancels its SLA job) and the overlap index
    /// <c>crm.Appointment (TenantId, UserId, ScheduledStart)</c>. No grant change.
    /// </summary>
    public partial class CrmReminderNotAResponse : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "CountsAsResponse",
                schema: "crm",
                table: "Message",
                type: "bit",
                nullable: false,
                defaultValue: true);

            migrationBuilder.CreateIndex(
                name: "IX_Appointment_TenantId_UserId_ScheduledStart",
                schema: "crm",
                table: "Appointment",
                columns: new[] { "TenantId", "UserId", "ScheduledStart" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Appointment_TenantId_UserId_ScheduledStart",
                schema: "crm",
                table: "Appointment");

            migrationBuilder.DropColumn(
                name: "CountsAsResponse",
                schema: "crm",
                table: "Message");
        }
    }
}
