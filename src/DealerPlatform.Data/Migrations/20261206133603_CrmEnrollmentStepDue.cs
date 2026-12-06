using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 13 fix round 1 (I1/I4): <c>crm.ProcessEnrollment.CurrentStepDueAt</c> (nullable datetime2(3)), when the current
    /// automated step is due. A hold (quiet hours, possible revocation) moves it, and later steps keep their spacing from it. The step job
    /// reschedules itself to it when it runs early. No grant change.
    /// </summary>
    public partial class CrmEnrollmentStepDue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CurrentStepDueAt",
                schema: "crm",
                table: "ProcessEnrollment",
                type: "datetime2(3)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CurrentStepDueAt",
                schema: "crm",
                table: "ProcessEnrollment");
        }
    }
}
