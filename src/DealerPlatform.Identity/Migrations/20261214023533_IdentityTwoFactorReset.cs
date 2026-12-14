using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Identity.Migrations
{
    /// <summary>
    /// Account recovery Task 1 (spec R6): repeatable <c>116_usp_reset_two_factor</c> creates <c>identity.usp_ResetTwoFactor</c> (the tenant
    /// from SESSION_CONTEXT, the route checked back to exactly that person, operator accounts refused, an outcome code only; ownership chaining,
    /// no EXECUTE AS), and this migration lists it in <c>security.ProcAccess</c> so <c>usp_ApplyGrants</c> grants dp_app EXECUTE (dp_platform
    /// reaches it as a member of dp_app). An Accounts migration because the procedure lives in schema identity, which the Accounts chain creates
    /// after the platform chain. No model change. Down removes the manifest row, then the procedure, and re-applies grants.
    /// </summary>
    public partial class IdentityTwoFactorReset : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // usp_ApplyGrants rejects a ProcAccess row for a procedure that does not exist: create it first.
            foreach (var batch in SqlScripts.GetBatches("116_usp_reset_two_factor"))
                migrationBuilder.Sql(batch);
            migrationBuilder.Sql("INSERT security.ProcAccess (SchemaName, ProcName) VALUES (N'identity', N'usp_ResetTwoFactor');");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE security.ProcAccess WHERE SchemaName = N'identity' AND ProcName = N'usp_ResetTwoFactor';");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS [identity].usp_ResetTwoFactor;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
