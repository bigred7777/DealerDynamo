using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 5 Task 2: <c>platform.Tenant.TrialEndsAt</c> (nullable datetime2(3), UTC), written only by
    /// <c>platform.usp_SetTenantStatus</c> (kept for Trial, cleared for every other status). Additive and roll-forward: existing rows stay
    /// null. No manifest change: platform.Tenant stays ReadOnly for dp_app and SELECT for dp_platform. The procedure is not EXEC'd here:
    /// its HEAD text writes the column through dynamic SQL guarded by COL_LENGTH (it also runs earlier in the chain, from migration
    /// OperatorProcs), and the migrator re-applies every repeatable after the migrations.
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
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TrialEndsAt",
                schema: "platform",
                table: "Tenant");
        }
    }
}
