using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// The operator console's procedures (Task 14): platform.usp_CreateTenant, usp_SetTenantStatus and usp_SetFeatureFlag, with
    /// their EXECUTE grants to dp_platform (in the repeatable scripts, like the routing procedures). Nothing goes into
    /// security.ProcAccess: these are not app procedures, so dp_app never gets them. No model change.
    /// usp_CreateTenant calls identity.usp_CreateInvite, which the Accounts migration creates later in a fresh build (deferred name
    /// resolution); the migrator re-applies every repeatable at HEAD once both chains have run.
    /// </summary>
    public partial class OperatorProcs : Migration
    {
        private static readonly string[] Scripts = ["110_usp_create_tenant", "111_usp_set_tenant_status", "112_usp_set_feature_flag"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var script in Scripts)
                foreach (var batch in SqlScripts.GetBatches(script))
                    migrationBuilder.Sql(batch);
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS platform.usp_SetFeatureFlag;");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS platform.usp_SetTenantStatus;");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS platform.usp_CreateTenant;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
