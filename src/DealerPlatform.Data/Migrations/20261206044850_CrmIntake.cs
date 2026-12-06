using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 3 Task 7 (lead intake). <c>crm.LeadRawPayload</c> gains <c>DedupeKey</c> (unique per tenant, soft-deleted rows included),
    /// <c>ProcessingStatus</c> (Received/Processed/Rejected), <c>RejectReason</c> and <c>Source</c>; <c>crm.Opportunity</c> gains
    /// <c>ClosedAt</c>; <c>crm.LeadSource</c> gets one live source per (tenant, name) so lead processing's get-or-create cannot race
    /// into two. No manifest change: the tables keep their grants (column additions need none).
    /// </summary>
    public partial class CrmIntake : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ClosedAt",
                schema: "crm",
                table: "Opportunity",
                type: "datetime2(3)",
                nullable: true);

            // NOT NULL columns without a lasting default: the model has none, and every writer (LeadIntake) sets them. Rows that
            // already exist get a backfill from a temporary named default, dropped at once: DDL fills them whatever RLS would hide
            // from an UPDATE, and NEWID() is evaluated per row, so old rows get distinct dedupe keys (36 characters, never a 64-char
            // hex SHA-256) and the unique index below can be built. They count as Received: nothing has processed them.
            migrationBuilder.Sql("""
                ALTER TABLE crm.LeadRawPayload ADD
                    DedupeKey nvarchar(64) NOT NULL CONSTRAINT DF_LeadRawPayload_DedupeKey_Backfill DEFAULT (CONVERT(nvarchar(64), NEWID())),
                    ProcessingStatus nvarchar(32) NOT NULL CONSTRAINT DF_LeadRawPayload_ProcessingStatus_Backfill DEFAULT (N'Received'),
                    RejectReason nvarchar(200) NULL,
                    Source nvarchar(40) NOT NULL CONSTRAINT DF_LeadRawPayload_Source_Backfill DEFAULT (N'');
                """);
            migrationBuilder.Sql("""
                ALTER TABLE crm.LeadRawPayload DROP CONSTRAINT DF_LeadRawPayload_DedupeKey_Backfill, DF_LeadRawPayload_ProcessingStatus_Backfill,
                    DF_LeadRawPayload_Source_Backfill;
                """);

            migrationBuilder.CreateIndex(
                name: "UX_LeadSource_Tenant_Name",
                schema: "crm",
                table: "LeadSource",
                columns: new[] { "TenantId", "Name" },
                unique: true,
                filter: "[IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "UX_LeadRawPayload_Tenant_DedupeKey",
                schema: "crm",
                table: "LeadRawPayload",
                columns: new[] { "TenantId", "DedupeKey" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_LeadSource_Tenant_Name",
                schema: "crm",
                table: "LeadSource");

            migrationBuilder.DropIndex(
                name: "UX_LeadRawPayload_Tenant_DedupeKey",
                schema: "crm",
                table: "LeadRawPayload");

            migrationBuilder.DropColumn(
                name: "ClosedAt",
                schema: "crm",
                table: "Opportunity");

            migrationBuilder.DropColumn(
                name: "DedupeKey",
                schema: "crm",
                table: "LeadRawPayload");

            migrationBuilder.DropColumn(
                name: "ProcessingStatus",
                schema: "crm",
                table: "LeadRawPayload");

            migrationBuilder.DropColumn(
                name: "RejectReason",
                schema: "crm",
                table: "LeadRawPayload");

            migrationBuilder.DropColumn(
                name: "Source",
                schema: "crm",
                table: "LeadRawPayload");
        }
    }
}
