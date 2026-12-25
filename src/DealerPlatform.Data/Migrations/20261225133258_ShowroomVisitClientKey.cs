using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// CRM return visits Task 1: <c>crm.ShowroomVisit.ClientKey</c>, the key a client sends again when it retries a walk-in, unique in a
    /// dealership when given. Additive only: a nullable column (existing visits have no key) and its filtered index; Down drops both.
    /// <para>
    /// <b>This build needs it.</b> Its id sorts after <c>PeoplePlaintextRemoved</c>, so a migrator run that holds rollout step (d) back holds this
    /// migration back too and still succeeds. This is a mapped column: without it every read or write of a whole visit (the board, the open
    /// visits, walk-ins, ending a visit) fails with "Invalid column name 'ClientKey'". The index of <c>ShowroomOpenVisitIndex</c>, held back
    /// in the same way, is needed too: the reads of the open visits name it. Apply step (d) before this build starts.
    /// </para>
    /// </summary>
    public partial class ShowroomVisitClientKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ClientKey",
                schema: "crm",
                table: "ShowroomVisit",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShowroomVisit_ClientKey",
                schema: "crm",
                table: "ShowroomVisit",
                columns: new[] { "TenantId", "ClientKey" },
                unique: true,
                filter: "[ClientKey] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ShowroomVisit_ClientKey",
                schema: "crm",
                table: "ShowroomVisit");

            migrationBuilder.DropColumn(
                name: "ClientKey",
                schema: "crm",
                table: "ShowroomVisit");
        }
    }
}
