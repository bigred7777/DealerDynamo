using System;
using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 5 Task 2: <c>platform.Tenant.TrialEndsAt</c> (nullable datetime2(3), UTC), written only by
    /// <c>platform.usp_SetTenantStatus</c> (kept for Trial, cleared for every other status). Additive and roll-forward: existing rows stay
    /// null. No manifest change: platform.Tenant stays ReadOnly for dp_app and SELECT for dp_platform. Also creates the helper
    /// platform.usp_SetTenantTrialEndsAt (repeatable 114, no grants, not in security.ProcAccess), which usp_SetTenantStatus EXECs when
    /// it exists: usp_SetTenantStatus itself never names the column, because migration OperatorProcs EXECs it earlier in the chain
    /// (Sql/README.md, "Repeatables must tolerate older schemas", third option). Down drops the helper before the column.
    /// </summary>
    public partial class PlatformTenantTrialEndsAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "TrialEndsAt",
                schema: "platform",
                table: "Tenant",
                type: "datetime2(3)",
                nullable: true);

            foreach (var batch in SqlScripts.GetBatches("114_usp_set_tenant_trial_ends_at"))
                migrationBuilder.Sql(batch);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS platform.usp_SetTenantTrialEndsAt;");

            migrationBuilder.DropColumn(
                name: "TrialEndsAt",
                schema: "platform",
                table: "Tenant");
        }
    }
}
