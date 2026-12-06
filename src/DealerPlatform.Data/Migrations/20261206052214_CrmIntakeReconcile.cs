using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 7, fix round 1 (R24). <c>crm.LeadRawPayload</c> gains <c>ParsedJson</c> (the <c>LeadReceived</c> intake enqueued,
    /// ISJSON-checked, null when rejected) and <c>ReconcileAttempts</c>, for the <c>crm.lead.reconcile</c> job that re-enqueues a lead
    /// still <c>Received</c> 15 minutes after intake (at most 3 times). No grant change.
    /// </summary>
    public partial class CrmIntakeReconcile : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ParsedJson",
                schema: "crm",
                table: "LeadRawPayload",
                type: "nvarchar(max)",
                nullable: true);

            // Existing rows start at 0 from a temporary named default, dropped at once: the model has no default (every writer sets it).
            migrationBuilder.Sql("ALTER TABLE crm.LeadRawPayload ADD ReconcileAttempts int NOT NULL CONSTRAINT DF_LeadRawPayload_ReconcileAttempts_Backfill DEFAULT (0);");
            migrationBuilder.Sql("ALTER TABLE crm.LeadRawPayload DROP CONSTRAINT DF_LeadRawPayload_ReconcileAttempts_Backfill;");

            migrationBuilder.AddCheckConstraint(
                name: "CK_LeadRawPayload_ParsedJson",
                schema: "crm",
                table: "LeadRawPayload",
                sql: "[ParsedJson] IS NULL OR ISJSON([ParsedJson]) = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_LeadRawPayload_ParsedJson",
                schema: "crm",
                table: "LeadRawPayload");

            migrationBuilder.DropColumn(
                name: "ParsedJson",
                schema: "crm",
                table: "LeadRawPayload");

            migrationBuilder.DropColumn(
                name: "ReconcileAttempts",
                schema: "crm",
                table: "LeadRawPayload");
        }
    }
}
