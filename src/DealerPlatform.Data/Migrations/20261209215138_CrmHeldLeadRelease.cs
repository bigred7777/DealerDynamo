using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Final review C2 (ruling R13) and C8. <c>crm.LeadRawPayload.ReleasedAt</c> and <c>crm.Lead.ReleasedAt</c> (nullable datetime2(3), UTC): when
    /// the release job let a held lead go; lead processing starts the lead's first-response clock there. Index <c>IX_LeadRawPayload_Held</c>
    /// on (TenantId, ReceivedAt, Id) filtered to <c>ProcessingStatus = N'Held'</c> (the column stores the enum name), for the release job's
    /// read. Additive and roll-forward: existing rows stay null. No manifest change: the table grants cover the columns. Down drops the index
    /// before the columns.
    /// </summary>
    public partial class CrmHeldLeadRelease : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ReleasedAt",
                schema: "crm",
                table: "LeadRawPayload",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReleasedAt",
                schema: "crm",
                table: "Lead",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_LeadRawPayload_Held",
                schema: "crm",
                table: "LeadRawPayload",
                columns: new[] { "TenantId", "ReceivedAt", "Id" },
                filter: "[ProcessingStatus] = N'Held'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_LeadRawPayload_Held",
                schema: "crm",
                table: "LeadRawPayload");

            migrationBuilder.DropColumn(
                name: "ReleasedAt",
                schema: "crm",
                table: "LeadRawPayload");

            migrationBuilder.DropColumn(
                name: "ReleasedAt",
                schema: "crm",
                table: "Lead");
        }
    }
}
