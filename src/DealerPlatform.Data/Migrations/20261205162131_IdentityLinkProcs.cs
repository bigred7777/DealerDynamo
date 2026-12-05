using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// The platform side of the account store (Task 11): role dp_identity, and platform.usp_AcceptInviteLink with its EXECUTE
    /// grant to dp_identity. The identity schema, its tables, its grants and identity.usp_CreateInvite come from
    /// AccountsDbContext's migrations, which the migrator applies after these.
    /// </summary>
    public partial class IdentityLinkProcs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var batch in SqlScripts.GetBatches("006_identity_role"))
                migrationBuilder.Sql(batch);

            // References [identity].Invite and [identity].Account, created later by the Accounts migration (deferred name
            // resolution). The migrator re-applies it at HEAD once both chains have run.
            foreach (var batch in SqlScripts.GetBatches("109_usp_accept_invite_link"))
                migrationBuilder.Sql(batch);

            migrationBuilder.Sql("EXEC security.usp_RebuildTenantPolicies;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // AccountsDbContext is migrated down first (it revokes dp_identity's schema grant).
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS platform.usp_AcceptInviteLink;");
            migrationBuilder.Sql("IF DATABASE_PRINCIPAL_ID(N'dp_identity') IS NOT NULL DROP ROLE dp_identity;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
