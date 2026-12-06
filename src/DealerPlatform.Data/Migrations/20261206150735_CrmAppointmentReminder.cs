using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 15: <c>crm.Appointment.ReminderDueAt</c> (when the reminder job is due; the job compares against it and reschedules
    /// itself when it runs early) and <c>ReminderSentAt</c> (set in the same transaction as the queued reminder, so a rerun skips it),
    /// both nullable datetime2(3). No grant change (crm.Appointment is already ReadWriteDelete for dp_app).
    /// </summary>
    public partial class CrmAppointmentReminder : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ReminderDueAt",
                schema: "crm",
                table: "Appointment",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReminderSentAt",
                schema: "crm",
                table: "Appointment",
                type: "datetime2(3)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ReminderDueAt",
                schema: "crm",
                table: "Appointment");

            migrationBuilder.DropColumn(
                name: "ReminderSentAt",
                schema: "crm",
                table: "Appointment");
        }
    }
}
